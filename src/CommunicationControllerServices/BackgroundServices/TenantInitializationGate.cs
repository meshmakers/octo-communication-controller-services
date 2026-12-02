using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.BackgroundServices;

/// <summary>
///     The end of the startup initialization pass, as the hosted services of the controller see it. The
///     controller runs the pass in the background (<c>RunTenantInitializationInBackground</c>), so its hosted services
///     start while the tenants are still being set up and before the distribution event hub runs. A hosted service that
///     touches tenants, the CK cache or the bus, or that judges adapters and operators by their reconnects, waits for
///     <see cref="WhenCompleted" /> before its first work.
/// </summary>
/// <remarks>
///     A seam over <see cref="TenantInitializationState" /> (whose transitions only <c>HostedInitializer</c> may set),
///     so tests can complete or fail the pass.
/// </remarks>
internal interface ITenantInitializationGate
{
    /// <summary>
    ///     Completes when the pass completed; faults when it failed; is canceled when the host stopped before its end.
    /// </summary>
    Task WhenCompleted { get; }
}

/// <summary>The gate of the running host: <see cref="TenantInitializationState.WhenCompleted" />.</summary>
internal sealed class TenantInitializationGate(TenantInitializationState state) : ITenantInitializationGate
{
    /// <inheritdoc />
    public Task WhenCompleted => state.WhenCompleted;
}

/// <summary>Waiting for the gate, and its registration.</summary>
internal static class TenantInitializationGateExtensions
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    ///     Waits until the startup initialization pass completed. <c>true</c>: go on. <c>false</c>: the host is stopping
    ///     (<paramref name="stoppingToken" />, or the pass was canceled by the shutdown) or the pass failed, which stops
    ///     the host as well; the caller ends its work without touching tenants or the bus.
    /// </summary>
    public static async Task<bool> WaitForTenantInitializationAsync(this ITenantInitializationGate gate,
        string serviceName, CancellationToken stoppingToken)
    {
        if (gate.WhenCompleted.IsCompletedSuccessfully)
        {
            return !stoppingToken.IsCancellationRequested;
        }

        Logger.Info("{Service} waits for the startup initialization pass before its first run", serviceName);
        try
        {
            await gate.WhenCompleted.WaitAsync(stoppingToken).ConfigureAwait(false);
            return !stoppingToken.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "{Service} not started: the startup initialization pass failed", serviceName);
            return false;
        }
    }

    /// <summary>Registers <see cref="ITenantInitializationGate" /> once (needs <see cref="TenantInitializationState" />).</summary>
    public static IServiceCollection AddTenantInitializationGate(this IServiceCollection services)
    {
        services.TryAddSingleton<ITenantInitializationGate, TenantInitializationGate>();
        return services;
    }
}
