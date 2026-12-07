using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
/// The per-tenant gate of <see cref="SerializedCommunicationConfigurationService" /> without a database: the order of
/// concurrent enables, the pass-through of the inner contract, and that the gate is released after a failure. The
/// duplicate-flag repair runs against MongoDB in the integration tests.
/// </summary>
internal class SerializedCommunicationConfigurationServiceTests
{
    private static SerializedCommunicationConfigurationService CreateSut(IConfigurationService inner) =>
        new(inner, Substitute.For<ISystemContext>(), NullLogger<SerializedCommunicationConfigurationService>.Instance);

    private static string NewTenant() => "unit-" + Guid.NewGuid().ToString("N")[..8];

    [Test]
    public async Task SecondEnable_WaitsForTheFirst_AndSkipsTheInnerEnable_WhenCommunicationIsThenOn()
    {
        var tenant = NewTenant();
        var inner = Substitute.For<IConfigurationService>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inner.EnableAsync(tenant).Returns(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        inner.IsEnabledAsync(tenant).Returns(true);
        var sut = CreateSut(inner);

        var first = sut.EnableAsync(tenant);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = sut.EnableAsync(tenant);
        await Assert.That(second.IsCompleted).IsFalse();

        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        await inner.Received(1).EnableAsync(tenant);
    }

    [Test]
    public async Task EnableThatDidNotWait_PassesTheInnerRefusalThrough()
    {
        var tenant = NewTenant();
        var inner = Substitute.For<IConfigurationService>();
        inner.EnableAsync(tenant).ThrowsAsync(new InvalidOperationException("already enabled"));
        inner.IsEnabledAsync(tenant).Returns(true);

        await Assert.That(async () => await CreateSut(inner).EnableAsync(tenant)).Throws<InvalidOperationException>();
        await inner.DidNotReceive().IsEnabledAsync(tenant);
    }

    [Test]
    public async Task FailedEnable_ReleasesTheGate_SoTheNextEnableRuns()
    {
        var tenant = NewTenant();
        var inner = Substitute.For<IConfigurationService>();
        inner.EnableAsync(tenant).Returns(Task.FromException(new InvalidOperationException("boom")), Task.CompletedTask);
        var sut = CreateSut(inner);

        await Assert.That(async () => await sut.EnableAsync(tenant)).Throws<InvalidOperationException>();
        await sut.EnableAsync(tenant).WaitAsync(TimeSpan.FromSeconds(10));

        await inner.Received(2).EnableAsync(tenant);
    }

    [Test]
    public async Task EnablesOfDifferentTenants_DoNotWaitForEachOther()
    {
        var a = NewTenant();
        var b = NewTenant();
        var inner = Substitute.For<IConfigurationService>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inner.EnableAsync(a).Returns(_ => release.Task);
        var sut = CreateSut(inner);

        var first = sut.EnableAsync(a);
        await sut.EnableAsync(b).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(first.IsCompleted).IsFalse();
        release.SetResult();
        await first;
    }

    [Test]
    public async Task ReadsAndLifecycleCalls_GoStraightToTheInnerService()
    {
        var tenant = NewTenant();
        var inner = Substitute.For<IConfigurationService>();
        inner.IsEnabledAsync(tenant).Returns(true);
        inner.CanBeEnabled().Returns(true);
        var sut = CreateSut(inner);

        await Assert.That(await sut.IsEnabledAsync(tenant)).IsTrue();
        await Assert.That(sut.CanBeEnabled()).IsTrue();
        await sut.SetupAsync(tenant);
        sut.DeferTenantStart = true;

        await inner.Received(1).SetupAsync(tenant);
        await Assert.That(inner.DeferTenantStart).IsTrue();
        await Assert.That(sut.Inner).IsSameReferenceAs(inner);
    }

    [Test]
    public async Task EmptyTenantId_IsRefused()
    {
        var sut = CreateSut(Substitute.For<IConfigurationService>());

        await Assert.That(async () => await sut.EnableAsync(" ")).Throws<ArgumentException>();
        await Assert.That(async () => await sut.DisableAsync("")).Throws<ArgumentException>();
    }
}
