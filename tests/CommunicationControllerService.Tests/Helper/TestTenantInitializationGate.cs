using Meshmakers.Octo.Backend.CommunicationControllerServices.BackgroundServices;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;

/// <summary>
///     AB#10297: a startup initialization pass the test completes, fails or cancels. <see cref="Completed" /> is a pass
///     that has already ended (the state of every test that does not look at the startup).
/// </summary>
internal sealed class TestTenantInitializationGate : ITenantInitializationGate
{
    private readonly TaskCompletionSource _pass = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WhenCompleted => _pass.Task;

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
}
