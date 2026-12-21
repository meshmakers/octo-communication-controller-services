using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Methods.Handlers;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Methods;

/// <summary>
///     Hosts the controller as the handler of every CK method declared <c>handler: pipeline</c> (AB#6879): connects one
///     shared command endpoint per such method, waits until it accepts messages, announces the instance and keeps
///     the set current.
/// </summary>
/// <remarks>
///     <para>
///         The handler SDK of common-services registers handlers statically, at service configuration time. The
///         methods of the controller are only known at run time: they are declared by the CK models of the tenants,
///         and pipelines are deployed later. The host therefore reconciles (at startup and on every heartbeat): a
///         method becomes announced when it is declared <c>handler: pipeline</c>, has no sensitive parameter and a
///         deployed pipeline with the method id as well-known name exists in a tenant; it is withdrawn when none is
///         left. It uses the same wire contract, queue names, shared endpoints and announcement events as the SDK.
///     </para>
///     <para>
///         A method that cannot be announced is logged as ERROR with the method, the tenant and the reason (once per
///         change, not every heartbeat); with <see cref="PipelineMethodOptions.FailStartupOnInvalidMethod" /> the
///         startup fails with a message that names all of them. A call to such a method is answered
///         <c>METHOD_HANDLER_NOT_AVAILABLE</c> either way.
///     </para>
///     <para>
///         Nothing is published under the gate: without a broker a publish takes up to its time limit, and the answer
///         to a discovery request and the shutdown need the gate. The messages are created under it, so an announcement
///         that leaves after a withdrawal is older than it, and a dispatcher ignores it.
///     </para>
/// </remarks>
internal sealed class PipelineMethodHost(
    IEventHubControl eventHubControl,
    CkMethodAnnouncementPublisher publisher,
    IPipelineMethodCatalog catalog,
    ICommunicationRepository repository,
    PipelineMethodHandlerInstance instance,
    PipelineMethodBusConsumer consumer,
    IOptions<PipelineMethodOptions> options,
    ILogger<PipelineMethodHost> logger)
{
    // Method queues carry caller tokens: no retry, no Fault<T> with the request, no _error/_skipped copies.
    private static readonly CommandConsumerOptions EndpointOptions = new() { SuppressFaults = true };

    /// <summary>Time for removing endpoints; without a broker they may not stop.</summary>
    private static readonly TimeSpan RemoveEndpointsTimeLimit = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, string> _loggedProblems = new(StringComparer.Ordinal);

    /// <summary>True while announcements cannot be sent; the heartbeat then repeats them sooner.</summary>
    public bool AnnouncementsFail => publisher.FailingSince != null;

    /// <summary>
    ///     Looks at the pipeline methods of all tenants, connects and announces the ones that can be served and
    ///     withdraws the ones that cannot any longer.
    /// </summary>
    /// <param name="startup">True for the run at service startup (strict mode may fail the startup).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>False when there was something to announce and it could not be sent.</returns>
    public async Task<bool> ReconcileAsync(bool startup, CancellationToken cancellationToken = default)
    {
        CkMethodHandlerWithdrawn? withdrawal = null;
        CkMethodHandlerAnnounced? announcement;
        List<EndpointHandle> removed;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (instance.Withdrawn)
            {
                return true;
            }

            var problems = new List<string>();
            var ready = new HashSet<string>(StringComparer.Ordinal);
            var seenProblems = new HashSet<string>(StringComparer.Ordinal);

            foreach (var method in catalog.GetPipelineMethods())
            {
                var problem = await CheckAsync(method, cancellationToken).ConfigureAwait(false);
                if (problem is null)
                {
                    ready.Add(method.MethodId);
                    continue;
                }

                var key = $"{method.TenantId}|{method.MethodId}";
                seenProblems.Add(key);
                var text = $"CK method '{method.MethodId}' in tenant '{method.TenantId}' is declared handler: pipeline but " +
                           $"cannot be served: {problem}";
                problems.Add(text);
                if (!_loggedProblems.TryGetValue(key, out var logged) || logged != problem)
                {
                    _loggedProblems[key] = problem;
                    logger.LogError("{Problem}. It is not announced; calls are answered METHOD_HANDLER_NOT_AVAILABLE.",
                        text);
                }
            }

            foreach (var stale in _loggedProblems.Keys.Where(k => !seenProblems.Contains(k)).ToList())
            {
                _loggedProblems.Remove(stale);
            }

            if (startup && options.Value.FailStartupOnInvalidMethod && problems.Count > 0)
            {
                throw new InvalidOperationException(
                    "Pipeline method handler cannot start: " + string.Join("; ", problems));
            }

            await ConnectAsync(ready, startup, cancellationToken).ConfigureAwait(false);
            (var gone, removed) = TakeGone(ready);
            if (gone.Count > 0)
            {
                withdrawal = instance.CreateWithdrawal(gone);
            }

            announcement = CreateAnnouncement();
        }
        finally
        {
            _gate.Release();
        }

        if (withdrawal != null)
        {
            await publisher.WithdrawAsync(withdrawal, cancellationToken).ConfigureAwait(false);
            await RemoveAsync(removed, cancellationToken).ConfigureAwait(false);
        }

        return await AnnounceAsync(announcement, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Publishes the announcement now (reply to a dispatcher's discovery request).</summary>
    /// <returns>False when there was something to announce and it could not be sent.</returns>
    public async Task<bool> AnnounceNowAsync(CancellationToken cancellationToken = default)
    {
        CkMethodHandlerAnnounced? announcement;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            announcement = CreateAnnouncement();
        }
        finally
        {
            _gate.Release();
        }

        return await AnnounceAsync(announcement, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Publishes the withdrawal and removes all endpoints (graceful shutdown).</summary>
    public async Task WithdrawAllAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<(string MethodId, EndpointHandle Handle)> endpoints;
        CkMethodHandlerWithdrawn withdrawal;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            endpoints = instance.TakeAllEndpoints();
            withdrawal = instance.CreateWithdrawal(endpoints.Select(e => e.MethodId).ToList());
        }
        finally
        {
            _gate.Release();
        }

        if (endpoints.Count == 0)
        {
            return;
        }

        if (await publisher.WithdrawAsync(withdrawal, cancellationToken).ConfigureAwait(false))
        {
            logger.LogInformation("CK pipeline method handler {InstanceId} withdrawn", instance.InstanceId);
        }

        await RemoveAsync(endpoints.Select(e => e.Handle), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Under the gate. Null when nothing is served or the instance is withdrawn.</summary>
    private CkMethodHandlerAnnounced? CreateAnnouncement()
    {
        var methodIds = instance.MethodIds;
        return instance.Withdrawn || methodIds.Count == 0 ? null : instance.CreateAnnouncement(methodIds);
    }

    private async Task<bool> AnnounceAsync(CkMethodHandlerAnnounced? announcement, CancellationToken cancellationToken)
    {
        if (announcement == null)
        {
            return true;
        }

        if (!await publisher.AnnounceAsync(announcement, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        logger.LogDebug("CK pipeline method handler {InstanceId} announced {MethodCount} method(s)",
            instance.InstanceId, announcement.MethodIds.Count);
        return true;
    }

    private async Task<string?> CheckAsync(PipelineMethodDefinition method, CancellationToken cancellationToken)
    {
        if (method.RefusalReason is { } refusal)
        {
            return method.SensitiveParameters.Count > 0
                ? $"{refusal} (parameters: {string.Join(", ", method.SensitiveParameters)})"
                : $"{refusal} (the result is sensitive)";
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pipeline = await repository.GetPipelineByWellKnownNameAsync(method.TenantId,
                method.PipelineWellKnownName).ConfigureAwait(false);
            if (pipeline is null)
            {
                return $"{PipelineMethodReasons.PipelineNotDeployed} (no pipeline with the well-known name " +
                       $"'{method.PipelineWellKnownName}')";
            }

            return pipeline.DeploymentState == Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated
                .System.Communication.v4.RtDeploymentStateEnum.Deployed
                ? null
                : $"{PipelineMethodReasons.PipelineNotDeployed} (pipeline '{method.PipelineWellKnownName}' is in " +
                  $"state {pipeline.DeploymentState})";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // a store problem is not a statement about the pipeline: keep the current state, try again next time
            logger.LogWarning(e, "Checking the pipeline of CK method {MethodId} in tenant {TenantId} failed",
                method.MethodId, method.TenantId);
            return instance.HasEndpoint(method.MethodId) ? null : "pipeline-lookup-failed";
        }
    }

    private async Task ConnectAsync(HashSet<string> ready, bool startup, CancellationToken cancellationToken)
    {
        var added = new List<(string MethodId, string QueueName, EndpointHandle Handle)>();
        foreach (var methodId in ready.Where(id => !instance.HasEndpoint(id)).Order(StringComparer.Ordinal))
        {
            var queueName = CkMethodQueueNames.For(methodId);
            added.Add((methodId, queueName,
                eventHubControl.RegisterCommandConsumer(queueName, consumer.CreateHandler(), EndpointOptions)));
        }

        // one budget for all new endpoints: N slow queues must not stretch the startup to N times the timeout
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Value.EndpointReadyTimeout);
        foreach (var (methodId, queueName, handle) in added)
        {
            try
            {
                await handle.WaitUntilReadyAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await DisposeQuietlyAsync(handle).ConfigureAwait(false);
                var message =
                    $"CK method {methodId}: endpoint {queueName} did not accept messages within " +
                    $"{options.Value.EndpointReadyTimeout}; the method is not announced.";
                if (startup && options.Value.FailStartupOnInvalidMethod)
                {
                    throw new TimeoutException(message);
                }

                logger.LogError("{Message} The next heartbeat tries again.", message);
                continue;
            }

            instance.AddEndpoint(methodId, handle);
            logger.LogInformation("CK method {MethodId} pipeline handler endpoint {QueueName} ready", methodId,
                queueName);
        }
    }

    /// <summary>Under the gate: takes the methods without a pipeline out of the instance.</summary>
    private (List<string> MethodIds, List<EndpointHandle> Handles) TakeGone(HashSet<string> ready)
    {
        var gone = instance.MethodIds.Where(id => !ready.Contains(id)).ToList();
        var handles = new List<EndpointHandle>();
        foreach (var methodId in gone)
        {
            logger.LogWarning("CK method {MethodId} is no longer served by a pipeline: withdrawn", methodId);
            if (instance.RemoveEndpoint(methodId) is { } handle)
            {
                handles.Add(handle);
            }
        }

        return (gone, handles);
    }

    private async Task RemoveAsync(IEnumerable<EndpointHandle> handles, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(RemoveEndpointsTimeLimit);
        foreach (var handle in handles)
        {
            await DisposeQuietlyAsync(handle, limit.Token).ConfigureAwait(false);
        }
    }

    private async Task DisposeQuietlyAsync(EndpointHandle handle, CancellationToken cancellationToken = default)
    {
        try
        {
            await handle.DisposeAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Removing a CK pipeline method endpoint failed");
        }
    }
}
