using Meshmakers.Octo.Common.DistributionEventHub.Consumers;
using Meshmakers.Octo.Common.DistributionEventHub.Configuration;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Backend.CommunicationControllerServices.BackgroundServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Meshmakers.Octo.Services.Methods.Authorization;
using Meshmakers.Octo.Services.Methods.Handlers;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Methods;

/// <summary>
///     First reconcile at startup. Order 40: after <c>TenantStartupInitializationService</c> (30) has started the
///     tenants, so the CK caches are loaded and the communication-enabled tenants are known.
/// </summary>
internal sealed class PipelineMethodHostInitializer(
    PipelineMethodHost host,
    IOptions<PipelineMethodOptions> options,
    ILogger<PipelineMethodHostInitializer> logger) : IAsyncInitializationService
{
    public int Order => 40;

    public async Task InitializeAsync()
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("The CK pipeline method handler is disabled (PipelineMethods:Enabled=false)");
            return;
        }

        try
        {
            await host.ReconcileAsync(true).ConfigureAwait(false);
        }
        catch (InvalidOperationException e) when (options.Value.FailStartupOnInvalidMethod)
        {
            logger.LogCritical(e, "Startup failed: {Message}", e.Message);
            throw;
        }
        catch (Exception e) when (!options.Value.FailStartupOnInvalidMethod)
        {
            // the controller serves much more than methods: a problem here must not take it down
            logger.LogError(e, "The CK pipeline method handler could not start; it retries on the next heartbeat");
        }
    }
}

/// <summary>
///     Heartbeat: re-checks the pipelines and re-announces every interval, repeats an announcement that could not be sent
///     sooner, and withdraws on graceful shutdown.
/// </summary>
/// <remarks>
///     The controller runs its startup initialization pass in the background
///     (<c>RunTenantInitializationInBackground</c>), so this hosted service starts before the tenants are set up and
///     before the distribution event hub runs. The loop therefore awaits
///     <see cref="ITenantInitializationGate.WhenCompleted" /> before its first tick (the first reconcile is
///     <see cref="PipelineMethodHostInitializer" />, Order 40, inside the pass). A failed or canceled pass ends the
///     loop: the host is stopping.
/// </remarks>
internal sealed class PipelineMethodHeartbeatService(
    PipelineMethodHost host,
    IOptions<PipelineMethodOptions> options,
    TimeProvider timeProvider,
    ITenantInitializationGate initializationGate,
    ILogger<PipelineMethodHeartbeatService> logger) : IHostedService, IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.Value.Enabled)
        {
            _loop = Task.Run(() => RunAsync(_stopping.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // host shutdown timeout
            }
        }

        if (options.Value.Enabled)
        {
            await host.WithdrawAllAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!await initializationGate.WaitForTenantInitializationAsync(nameof(PipelineMethodHeartbeatService),
                cancellationToken).ConfigureAwait(false))
        {
            return; // stopping, or the pass failed or was canceled by the shutdown
        }

        var interval = options.Value.HeartbeatInterval;
        var retryDelay = interval < CkMethodAnnouncementPublisher.RetryDelay
            ? interval
            : CkMethodAnnouncementPublisher.RetryDelay;
        // the first reconcile, at startup, may have failed to announce already
        var sent = !host.AnnouncementsFail;
        var reconciledAt = timeProvider.GetTimestamp();
        try
        {
            while (true)
            {
                await Task.Delay(sent ? interval : retryDelay, timeProvider, cancellationToken).ConfigureAwait(false);
                try
                {
                    // a repeated announcement does not look at the pipelines again before the interval is over
                    if (sent || timeProvider.GetElapsedTime(reconciledAt) >= interval)
                    {
                        reconciledAt = timeProvider.GetTimestamp();
                        sent = await host.ReconcileAsync(false, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        sent = await host.AnnounceNowAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "CK pipeline method handler heartbeat failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping
        }
    }

    // Not disposed: the host may dispose this service before StopAsync runs, which must still cancel it.
    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
    }
}

/// <summary>Answers a dispatcher's <see cref="CkMethodHandlerDiscoveryRequested" /> with an immediate announcement.</summary>
internal sealed class PipelineMethodDiscoveryConsumer(
    PipelineMethodHost host,
    ILogger<PipelineMethodDiscoveryConsumer> logger) : IDistributedConsumer<CkMethodHandlerDiscoveryRequested>
{
    public async Task ConsumeAsync(IDistributedContext<CkMethodHandlerDiscoveryRequested> context)
    {
        logger.LogDebug("CK method discovery requested by {RequestingInstanceId}",
            context.Message.RequestingInstanceId);
        try
        {
            await host.AnnounceNowAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Answering the CK method discovery request failed");
        }
    }
}

/// <summary>Registration of the pipeline method handler (AB#6879).</summary>
internal static class PipelineMethodServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the pipeline method handler host, invoker and options (section <c>PipelineMethods</c>).
    ///     The discovery consumer is registered with <see cref="AddPipelineMethodDiscovery" /> in the event hub
    ///     configuration.
    /// </summary>
    public static IServiceCollection AddPipelineMethodHandler(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<PipelineMethodOptions>(configuration.GetSection(PipelineMethodOptions.SectionName));
        services.AddControllerCkMethodCallerTokenValidation();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPipelineMethodCatalog, PipelineMethodCatalog>();
        services.AddSingleton<PipelineMethodHandlerInstance>();
        services.AddSingleton<IPipelineMethodInvoker, PipelineMethodInvoker>();
        services.AddSingleton<PipelineMethodBusConsumer>();
        services.AddCkMethodAnnouncements();
        services.AddSingleton<PipelineMethodHost>();
        services.AddInitializationService<PipelineMethodHostInitializer>();
        services.AddTenantInitializationGate();
        services.AddHostedService<PipelineMethodHeartbeatService>();
        return services;
    }

    /// <summary>
    ///     The caller token validation of every method host of the controller (pipeline handler AB#6879, service handlers
    ///     AB#8595): the forwarded caller token is re-validated with the settings of the HTTP API of this service (shared
    ///     helper of octo-common-services). Authority defaults to <c>CommunicationController:AuthorityUrl</c>;
    ///     <c>Methods:Token</c> overrides it. Registered once, however many hosts call it.
    /// </summary>
    public static IServiceCollection AddControllerCkMethodCallerTokenValidation(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(ControllerCkMethodTokenMarker)))
        {
            return services;
        }

        services.AddSingleton<ControllerCkMethodTokenMarker>();
        services.AddCkMethodCallerTokenValidation();
        services.AddOptions<CkMethodTokenOptions>()
            .Configure<IOptions<CommunicationControllerOptions>>((token, controller) =>
            {
                if (string.IsNullOrWhiteSpace(token.Authority) && string.IsNullOrWhiteSpace(token.MetadataAddress))
                {
                    token.Authority = controller.Value.AuthorityUrl;
                }
            });
        return services;
    }

    /// <summary>Lets the controller answer discovery requests of dispatchers (call in the event hub configuration).</summary>
    public static void AddPipelineMethodDiscovery(this IDistributionEventHubConfiguration configuration)
    {
        configuration.AddBroadcastEventConsumer<PipelineMethodDiscoveryConsumer, CkMethodHandlerDiscoveryRequested>();
    }
}

/// <summary>Marks that <see cref="PipelineMethodServiceCollectionExtensions.AddControllerCkMethodCallerTokenValidation" /> ran.</summary>
internal sealed class ControllerCkMethodTokenMarker;
