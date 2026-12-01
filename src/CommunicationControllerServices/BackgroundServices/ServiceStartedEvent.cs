using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.BackgroundServices;

/// <summary>
///     AB#10297: the "started" system event of the controller. <c>ApplicationStarted</c> fires at the Kestrel bind,
///     while the startup initialization pass still runs in the background (the system tenant may still be in setup and
///     the pod is not ready), so the event is written only after the pass completed.
/// </summary>
internal static class ServiceStartedEvent
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    ///     Waits for the pass and then runs <paramref name="store" />. Writes nothing when the host stops first or the
    ///     pass fails (the host stops then too). Never throws: it runs unobserved from the <c>ApplicationStarted</c>
    ///     callback.
    /// </summary>
    public static async Task StoreWhenInitializedAsync(ITenantInitializationGate gate, Func<Task> store,
        CancellationToken stoppingToken)
    {
        try
        {
            if (!await gate.WaitForTenantInitializationAsync(nameof(ServiceStartedEvent), stoppingToken)
                    .ConfigureAwait(false))
            {
                return;
            }

            await store().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Writing the service started event failed");
        }
    }
}
