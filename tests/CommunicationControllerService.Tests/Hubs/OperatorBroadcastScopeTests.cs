using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs;

/// <summary>
///     AB#10133 — the tenant-crossing broadcasts of <c>/operatorHub</c> (site deployed, site undeployed, tenant
///     pre-update) carry tenant ids and site RtIds. Only the central operator identity receives all of them; an edge
///     identity only those about its own bound sites; a connection without an operator identity none. Staged by
///     <c>OperatorHubIdentity:Mode</c>: in <c>LogOnly</c> every connection still receives them.
/// </summary>
internal class OperatorBroadcastScopeTests
{
    private const string ConnCentral = "conn-central";
    private const string ConnEdge = "conn-edge";
    private const string ConnUnlisted = "conn-unlisted";
    private const string CloudTenant = "cloudtenant";
    private const string CloudSiteRtId = "65d5c447b420da3fb12381cc";
    private const string ForeignEdgeSiteRtId = "65d5c447b420da3fb12381ff";

    private const string EdgeTenant = OperatorHubIdentityFilterTests.EdgeTenant;
    private const string EdgeSiteRtId = OperatorHubIdentityFilterTests.EdgeSiteRtId;

    private sealed record Sut(
        OperatorConnectionManager Manager,
        ISingleClientProxy Central,
        ISingleClientProxy Edge,
        ISingleClientProxy Unlisted);

    private static Sut Create(OperatorHubIdentityMode mode)
    {
        var options = OperatorHubIdentityFilterTests.IdentityOptions(mode);
        var guard = new OperatorHubIdentityGuard(() => options, OperatorHubIdentityFilterTests.SystemTenant);
        var hub = Substitute.For<IHubContext<OperatorHub>>();
        var central = Substitute.For<ISingleClientProxy>();
        var edge = Substitute.For<ISingleClientProxy>();
        var unlisted = Substitute.For<ISingleClientProxy>();
        hub.Clients.Client(ConnCentral).Returns(central);
        hub.Clients.Client(ConnEdge).Returns(edge);
        hub.Clients.Client(ConnUnlisted).Returns(unlisted);

        var manager = new OperatorConnectionManager(hub, null, guard);
        Register(manager, ConnCentral,
            new OperatorIdentity(OperatorIdentityKind.Central, OperatorHubIdentityFilterTests.CentralClient, null));
        Register(manager, ConnEdge,
            new OperatorIdentity(OperatorIdentityKind.Edge, OperatorHubIdentityFilterTests.EdgeClient, null));
        Register(manager, ConnUnlisted,
            new OperatorIdentity(OperatorIdentityKind.None, "some-client", "client_not_listed"));
        return new Sut(manager, central, edge, unlisted);
    }

    private static void Register(OperatorConnectionManager manager, string connectionId, OperatorIdentity identity)
    {
        manager.AddOperator(connectionId);
        manager.SetOperatorIdentity(connectionId, identity);
    }

    private static Task<int> CountAsync(ISingleClientProxy proxy, string method)
    {
        return Task.FromResult(proxy.ReceivedCalls()
            .Count(c => c.GetMethodInfo().Name == nameof(ISingleClientProxy.SendCoreAsync) &&
                        (string)c.GetArguments()[0]! == method));
    }

    private static async Task BroadcastAllAsync(OperatorConnectionManager manager, string tenantId, string siteRtId)
    {
        await manager.NotifyDeploymentSiteDeployedAsync(
            new DeployedDeploymentSiteDto { TenantId = tenantId, DeploymentSiteRtId = siteRtId });
        await manager.NotifyDeploymentSiteUndeployedAsync(tenantId, siteRtId);
        await manager.NotifyPreUpdateTenantAsync(tenantId);
    }

    private static readonly string[] Broadcasts =
    [
        nameof(IOperatorHubCallbacks.DeploymentSiteDeployedAsync),
        nameof(IOperatorHubCallbacks.DeploymentSiteUndeployedAsync),
        nameof(IOperatorHubCallbacks.PreUpdateTenantAsync)
    ];

    /// <summary>A Cloud site of another tenant: the central identity receives every broadcast, the edge none.</summary>
    [Test]
    public async Task CloudSite_ReachesOnlyTheCentralIdentity_WhenEnforcing()
    {
        var sut = Create(OperatorHubIdentityMode.Enforce);

        await BroadcastAllAsync(sut.Manager, CloudTenant, CloudSiteRtId);

        using var _ = Assert.Multiple();
        foreach (var method in Broadcasts)
        {
            await Assert.That(await CountAsync(sut.Central, method)).IsEqualTo(1);
            await Assert.That(await CountAsync(sut.Edge, method)).IsEqualTo(0);
            await Assert.That(await CountAsync(sut.Unlisted, method)).IsEqualTo(0);
        }
    }

    /// <summary>
    ///     A site of the edge's own tenant that is not in its binding list: no site broadcast for the edge. The tenant
    ///     pre-update reaches it, because one of its bound sites is in that tenant.
    /// </summary>
    [Test]
    public async Task ForeignSiteOfTheBoundTenant_SendsNoSiteBroadcastToTheEdge_WhenEnforcing()
    {
        var sut = Create(OperatorHubIdentityMode.Enforce);

        await BroadcastAllAsync(sut.Manager, EdgeTenant, ForeignEdgeSiteRtId);

        using var _ = Assert.Multiple();
        await Assert.That(await CountAsync(sut.Edge, nameof(IOperatorHubCallbacks.DeploymentSiteDeployedAsync)))
            .IsEqualTo(0);
        await Assert.That(await CountAsync(sut.Edge, nameof(IOperatorHubCallbacks.DeploymentSiteUndeployedAsync)))
            .IsEqualTo(0);
        await Assert.That(await CountAsync(sut.Edge, nameof(IOperatorHubCallbacks.PreUpdateTenantAsync)))
            .IsEqualTo(1);
        foreach (var method in Broadcasts)
        {
            await Assert.That(await CountAsync(sut.Central, method)).IsEqualTo(1);
            await Assert.That(await CountAsync(sut.Unlisted, method)).IsEqualTo(0);
        }
    }

    /// <summary>The edge's own bound site: the edge receives every broadcast, and so does the central identity.</summary>
    [Test]
    public async Task OwnBoundSite_ReachesTheEdgeAndTheCentralIdentity_WhenEnforcing()
    {
        var sut = Create(OperatorHubIdentityMode.Enforce);

        await BroadcastAllAsync(sut.Manager, EdgeTenant, EdgeSiteRtId);

        using var _ = Assert.Multiple();
        foreach (var method in Broadcasts)
        {
            await Assert.That(await CountAsync(sut.Central, method)).IsEqualTo(1);
            await Assert.That(await CountAsync(sut.Edge, method)).IsEqualTo(1);
            await Assert.That(await CountAsync(sut.Unlisted, method)).IsEqualTo(0);
        }
    }

    /// <summary>A connection whose identity was never recorded is no operator identity: nothing when enforcing.</summary>
    [Test]
    public async Task ConnectionWithoutRecordedIdentity_ReceivesNothing_WhenEnforcing()
    {
        var sut = Create(OperatorHubIdentityMode.Enforce);
        sut.Manager.SetOperatorIdentity(ConnUnlisted, OperatorIdentity.NotResolved);
        sut.Manager.RemoveOperator(ConnUnlisted);
        sut.Manager.AddOperator(ConnUnlisted);

        await BroadcastAllAsync(sut.Manager, CloudTenant, CloudSiteRtId);

        foreach (var method in Broadcasts)
        {
            await Assert.That(await CountAsync(sut.Unlisted, method)).IsEqualTo(0);
        }
    }

    /// <summary>LogOnly changes no outcome: every connection still receives every broadcast (and is logged).</summary>
    [Test]
    public async Task LogOnly_EveryConnectionStillReceivesEveryBroadcast()
    {
        var sut = Create(OperatorHubIdentityMode.LogOnly);

        await BroadcastAllAsync(sut.Manager, CloudTenant, CloudSiteRtId);

        using var _ = Assert.Multiple();
        foreach (var method in Broadcasts)
        {
            await Assert.That(await CountAsync(sut.Central, method)).IsEqualTo(1);
            await Assert.That(await CountAsync(sut.Edge, method)).IsEqualTo(1);
            await Assert.That(await CountAsync(sut.Unlisted, method)).IsEqualTo(1);
        }
    }
}
