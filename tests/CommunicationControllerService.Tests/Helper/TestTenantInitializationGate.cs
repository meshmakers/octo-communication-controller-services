using Meshmakers.Octo.Backend.CommunicationControllerServices.BackgroundServices;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;

/// <summary>
///     A startup initialization pass the test completes, fails or cancels. <see cref="Completed" /> is a pass that has
///     already ended (the state of every test that does not look at the startup).
/// </summary>
internal sealed class TestTenantInitializationGate : ITenantInitializationGate
{
    private readonly TaskCompletionSource _pass = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _reads;

    /// <summary>
    ///     How often the pass was looked at. The production wait reads <see cref="WhenCompleted" /> before it waits, so a
    ///     count above zero shows that a worker reached the gate.
    /// </summary>
    public int Reads => Volatile.Read(ref _reads);

    public Task WhenCompleted
    {
        get
        {
            Interlocked.Increment(ref _reads);
            return _pass.Task;
        }
    }

    public static TestTenantInitializationGate Completed()
    {
        var gate = new TestTenantInitializationGate();
        gate.Complete();
        return gate;
    }

    public static TestTenantInitializationGate Running() => new();

    public void Complete() => _pass.TrySetResult();

    public void Fail() => _pass.TrySetException(new InvalidOperationException("system tenant setup failed"));

    public void Cancel() => _pass.TrySetCanceled();

    /// <summary>
    ///     Waits until a worker reached the gate, so a negative assertion afterwards cannot pass only because the worker
    ///     has not started yet. Fails when nothing reads the gate within 10 s.
    /// </summary>
    public async Task WaitUntilReachedAsync()
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Reads == 0)
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("No worker reached the startup initialization gate within 10 s");
            }

            await Task.Delay(10);
        }
    }
}
