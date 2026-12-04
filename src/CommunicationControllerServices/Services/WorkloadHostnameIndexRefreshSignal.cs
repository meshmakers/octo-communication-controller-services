using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <inheritdoc cref="IWorkloadHostnameIndexRefreshSignal" />
internal sealed class WorkloadHostnameIndexRefreshSignal(TimeProvider timeProvider)
    : IWorkloadHostnameIndexRefreshSignal, IDisposable
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly SemaphoreSlim _requested = new(0, 1);

    /// <inheritdoc />
    public void RequestRefresh(string reason)
    {
        try
        {
            _requested.Release();
            Logger.Debug("Activator hostname index refresh requested: {Reason}", reason);
        }
        catch (SemaphoreFullException)
        {
            Logger.Debug("Activator hostname index refresh already pending: {Reason}", reason);
        }
        catch (ObjectDisposedException)
        {
            Logger.Debug("Activator hostname index refresh requested during shutdown: {Reason}", reason);
        }
    }

    /// <inheritdoc />
    public async Task<bool> WaitForRefreshAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var intervalElapsed = new CancellationTokenSource(interval, timeProvider);
        using var waitEnded =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, intervalElapsed.Token);
        try
        {
            await _requested.WaitAsync(waitEnded.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _requested.Dispose();
    }
}
