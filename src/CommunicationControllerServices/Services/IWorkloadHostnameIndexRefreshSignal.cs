namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     Lets a tenant that starts after the warmup window (a start retry, a setup retry, Enable or an attach) pull
///     the next hostname index refresh forward. Without it the tenant's hibernated workloads cannot be woken until the next
///     regular refresh. The regular interval stays: it covers workloads deployed on another controller pod and
///     hostname edits made directly on the entity.
/// </summary>
internal interface IWorkloadHostnameIndexRefreshSignal
{
    /// <summary>
    ///     Asks for a refresh as soon as the running one, if any, has ended. Never blocks, never throws; several
    ///     requests before the next refresh collapse into one, because one refresh reads every tenant.
    /// </summary>
    /// <param name="reason">What made the refresh necessary. Logged at debug level.</param>
    void RequestRefresh(string reason);

    /// <summary>Waits for a requested refresh or the interval, whichever comes first.</summary>
    /// <returns><c>true</c> when a refresh was requested, <c>false</c> when the interval elapsed.</returns>
    Task<bool> WaitForRefreshAsync(TimeSpan interval, CancellationToken cancellationToken);
}
