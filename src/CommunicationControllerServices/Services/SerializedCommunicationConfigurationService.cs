using System.Collections.Concurrent;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Services;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     The controller's <see cref="IConfigurationService" />: the inner service (<see cref="DefaultConfigurationCreatorService" />
///     in production) with the enable and disable of one tenant serialized in this process.
///     <para>
///     Invariant: at most one enable or disable of a tenant runs at a time in this process, and a disable succeeds on a
///     tenant whose Communication flag is stored more than once. A starter tenant gets Communication enabled twice at
///     nearly the same moment - by the blueprint capability reconciler (<c>BlueprintAppliedConsumer</c>, a broadcast
///     consumer) and by an explicit enable through REST or MCP. The base enable reads "not enabled" in both transactions,
///     so each inserted its own flag document (the configuration has no unique key), and the base disable's delete-one
///     then failed with "Entity filter returns not exactly one entity" (HTTP 500), so the tenant could not be deleted.
///     </para>
///     <para>
///     An enable that had to wait for another enable or disable of the same tenant and then finds Communication enabled
///     succeeds without enabling again (the caller's goal is reached); an enable that did not wait keeps the base
///     contract ("already enabled" is refused). A disable first collapses duplicate flag documents to one
///     (<see cref="CollapseDuplicateFlagsAsync" />), then runs the base disable, so its pre-disable blocker (409) and its
///     "already disabled" answer are unchanged.
///     </para>
///     <para>
///     The gate is per process. With several controller replicas, concurrent enables on different replicas can still
///     store the flag twice; the disable tolerates that.
///     </para>
/// </summary>
internal sealed class SerializedCommunicationConfigurationService(
    IConfigurationService inner,
    ISystemContext systemContext,
    ILogger<SerializedCommunicationConfigurationService> logger) : IConfigurationService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> TenantGates =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task InitializeAsync() => inner.InitializeAsync();

    /// <inheritdoc />
    public Task SetupAsync(string tenantId) => inner.SetupAsync(tenantId);

    /// <inheritdoc />
    public bool DeferTenantStart
    {
        get => inner.DeferTenantStart;
        set => inner.DeferTenantStart = value;
    }

    /// <inheritdoc />
    public Task StartDeferredTenantsAsync() => inner.StartDeferredTenantsAsync();

    /// <inheritdoc />
    public Task RetryFailedTenantsAsync() => inner.RetryFailedTenantsAsync();

    /// <inheritdoc />
    public Task<bool> IsEnabledAsync(string tenantId) => inner.IsEnabledAsync(tenantId);

    /// <inheritdoc />
    public bool CanBeEnabled() => inner.CanBeEnabled();

    /// <inheritdoc />
    public async Task EnableAsync(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var gate = GateOf(tenantId);
        var waited = !await gate.WaitAsync(0);
        if (waited)
        {
            await gate.WaitAsync();
        }

        try
        {
            if (waited && await inner.IsEnabledAsync(tenantId))
            {
                logger.LogInformation(
                    "Communication is enabled for tenant '{TenantId}' after this enable waited for another enable or disable of it; nothing to do",
                    tenantId);
                return;
            }

            await inner.EnableAsync(tenantId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task DisableAsync(string tenantId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var gate = GateOf(tenantId);
        await gate.WaitAsync();
        try
        {
            await CollapseDuplicateFlagsAsync(systemContext, tenantId, logger);
            await inner.DisableAsync(tenantId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    ///     Keeps one Communication flag document (<see cref="Constants.CommunicationControllerServiceEnabledKey" />) of the
    ///     tenant - the one with the lowest RtId - and erases the others. Returns how many it erased (0 when there is at
    ///     most one).
    /// </summary>
    internal static async Task<int> CollapseDuplicateFlagsAsync(ISystemContext systemContext, string tenantId,
        ILogger logger)
    {
        var tenantContext = await systemContext.FindTenantContextAsync(tenantId);
        var repository = tenantContext.GetTenantRepositoryAsAdmin();
        using var session = await tenantContext.GetAdminSessionAsync();
        session.StartTransaction();
        try
        {
            var query = RtEntityQueryOptions.Create()
                .FieldFilter(nameof(RtTenantConfiguration.RtWellKnownName), FieldFilterOperator.Equals,
                    Constants.CommunicationControllerServiceEnabledKey);
            var flags = (await repository.GetRtEntitiesByTypeAsync<RtTenantConfiguration>(session, query)).Items
                .OrderBy(f => f.RtId.ToString(), StringComparer.Ordinal)
                .ToList();
            foreach (var duplicate in flags.Skip(1))
            {
                await repository.DeleteOneRtEntityByRtIdAsync<RtTenantConfiguration>(session, duplicate.RtId,
                    DeleteOptions.Erase);
            }

            await session.CommitTransactionAsync();
            if (flags.Count > 1)
            {
                logger.LogWarning(
                    "Tenant '{TenantId}' stored the Communication flag {Count} times (concurrent enables); kept {KeptRtId}, erased the rest",
                    tenantId, flags.Count, flags[0].RtId);
            }

            return Math.Max(0, flags.Count - 1);
        }
        catch
        {
            await session.AbortTransactionAsync();
            throw;
        }
    }

    /// <summary>The wrapped service (<see cref="DefaultConfigurationCreatorService" /> in production); for the registration test.</summary>
    internal IConfigurationService Inner => inner;

    private static SemaphoreSlim GateOf(string tenantId) => TenantGates.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));
}

/// <summary>Registers the controller's <see cref="IConfigurationService" />.</summary>
internal static class CommunicationConfigurationServiceRegistration
{
    /// <summary>
    ///     <see cref="DefaultConfigurationCreatorService" /> as itself and as <see cref="IDefaultConfigurationCreatorService" />,
    ///     and <see cref="IConfigurationService" /> as <see cref="SerializedCommunicationConfigurationService" /> over the
    ///     same scoped instance, so the blueprint capability reconciler, the enable/disable endpoints and the method
    ///     handlers share the per-tenant gate.
    /// </summary>
    public static IServiceCollection AddCommunicationConfigurationService(this IServiceCollection services)
    {
        services.AddScopedMultipleInterfaces<DefaultConfigurationCreatorService, IDefaultConfigurationCreatorService>();
        services.AddScoped<IConfigurationService>(p => new SerializedCommunicationConfigurationService(
            p.GetRequiredService<DefaultConfigurationCreatorService>(), p.GetRequiredService<ISystemContext>(),
            p.GetRequiredService<ILogger<SerializedCommunicationConfigurationService>>()));
        return services;
    }
}
