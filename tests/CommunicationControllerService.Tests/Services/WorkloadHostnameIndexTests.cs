using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     AB#4923: the activator can only attribute an inbound request through this index, so a miss
///     is a 404 for a request the client expected to reach an adapter.
/// </summary>
internal class WorkloadHostnameIndexTests
{
    private const string TenantId = "acme";

    private readonly IAdapterCache _adapterCache = Substitute.For<IAdapterCache>();
    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly WorkloadHostnameIndex _index;
    private readonly ListLogger _logger = new();

    public WorkloadHostnameIndexTests()
    {
        _adapterCache.GetEnabledTenantIds().Returns([TenantId]);

        var controllerOptions = new CommunicationControllerOptions();
        // AB#10305: the platform domain; adapter.<it> is the one host adapters of several tenants share.
        controllerOptions.Domains["default"] = "prod-1.octo-mesh.com";
        var options = Microsoft.Extensions.Options.Options.Create(controllerOptions);
        // Real resolver: hostname templates are part of what the index has to get right, and the
        // resolver is pure.
        var optionsMonitor = Substitute.For<IOptionsMonitor<CommunicationControllerOptions>>();
        optionsMonitor.CurrentValue.Returns(options.Value);
        var resolver = new WorkloadTemplateResolver(optionsMonitor);
        _index = new WorkloadHostnameIndex(_logger, _adapterCache,
            _repository, resolver, options);
    }

    private RtAdapter IngressWorkload(string hostname)
    {
        var adapter = RtEntityCreator.CreateAdapter();
        adapter.IngressEnabled = true;
        adapter.Hostname = hostname;
        return adapter;
    }

    private void ReturnWorkloads(params RtDeployableWorkload[] workloads)
    {
        _repository.GetWorkloadsAsync(TenantId).Returns(workloads);
    }

    [Test]
    public async Task IngressEnabledWorkload_IsResolvableByItsHostname()
    {
        // Arrange
        var adapter = IngressWorkload("adapter-acme.test-2.mm.cloud");
        ReturnWorkloads(adapter);

        // Act
        await _index.RefreshAsync();

        // Assert
        await Assert.That(_index.TryResolve("adapter-acme.test-2.mm.cloud", out var target)).IsTrue();
        await Assert.That(target!.TenantId).IsEqualTo(TenantId);
        await Assert.That(target.WorkloadRtId).IsEqualTo(adapter.RtId);
    }

    [Test]
    public async Task HostnameMatch_IsCaseInsensitive()
    {
        // Arrange — DNS is case-insensitive, and a client is free to send any casing.
        ReturnWorkloads(IngressWorkload("Adapter-Acme.test-2.mm.cloud"));

        // Act
        await _index.RefreshAsync();

        // Assert
        await Assert.That(_index.TryResolve("adapter-acme.TEST-2.mm.cloud", out _)).IsTrue();
    }

    [Test]
    public async Task WorkloadWithoutIngress_IsNotIndexed()
    {
        // Arrange — a cluster-internal workload has no public hostname to be reached under.
        var adapter = IngressWorkload("adapter-acme.test-2.mm.cloud");
        adapter.IngressEnabled = false;
        ReturnWorkloads(adapter);

        // Act
        await _index.RefreshAsync();

        // Assert
        await Assert.That(_index.TryResolve("adapter-acme.test-2.mm.cloud", out _)).IsFalse();
    }

    [Test]
    public async Task UnknownHost_IsAMiss()
    {
        // Arrange — the controller's own API hostname is the common case and must fall through.
        ReturnWorkloads(IngressWorkload("adapter-acme.test-2.mm.cloud"));

        // Act
        await _index.RefreshAsync();

        // Assert
        await Assert.That(_index.TryResolve("communication.test-2.mm.cloud", out _)).IsFalse();
        await Assert.That(_index.TryResolve(null, out _)).IsFalse();
    }

    [Test]
    public async Task UnresolvableHostnamePlaceholder_IsSkippedWithoutFailingTheRefresh()
    {
        // Arrange — the entity stores the template; an unconfigured domain cannot be matched
        // against a real Host header, so the entry is dropped rather than indexed verbatim.
        ReturnWorkloads(IngressWorkload("adapter.{{domain.nope}}"), IngressWorkload("good.test-2.mm.cloud"));

        // Act
        await _index.RefreshAsync();

        // Assert
        await Assert.That(_index.TryResolve("adapter.{{domain.nope}}", out _)).IsFalse();
        await Assert.That(_index.TryResolve("good.test-2.mm.cloud", out _)).IsTrue();
    }

    [Test]
    public async Task UnreadableTenant_DoesNotEmptyTheIndex()
    {
        // Arrange — an index that collapses on one bad tenant would 404 every other tenant's
        // hibernated workloads.
        _adapterCache.GetEnabledTenantIds().Returns([TenantId, "broken"]);
        ReturnWorkloads(IngressWorkload("adapter-acme.test-2.mm.cloud"));
        _repository.GetWorkloadsAsync("broken")
            .Returns<IReadOnlyCollection<RtDeployableWorkload>>(_ => throw new InvalidOperationException("boom"));

        // Act
        await _index.RefreshAsync();

        // Assert
        await Assert.That(_index.TryResolve("adapter-acme.test-2.mm.cloud", out _)).IsTrue();
    }

    /// <summary>
    ///     The forwarding address is the workload's Service, which the operator names after the helm
    ///     release. These cases pin the rule against the operator's <c>K8sNaming.DnsName</c> — the
    ///     two implementations are separate and only a test keeps them honest.
    /// </summary>
    [Test]
    [Arguments("meshdev", "670000000000000000000002", "meshdev-670000000000000000000002")]
    [Arguments("ACME", "670000000000000000000002", "acme-670000000000000000000002")]
    [Arguments("a b", "670000000000000000000002", "a-b-670000000000000000000002")]
    [Arguments("-lead-", "670000000000000000000002", "lead-670000000000000000000002")]
    public async Task ReleaseName_MatchesTheOperatorsRule(string tenantId, string workloadRtId, string expected)
    {
        await Assert.That(WorkloadHostnameIndex.ReleaseName(tenantId, workloadRtId)).IsEqualTo(expected);
    }

    [Test]
    public async Task ReleaseName_IsCappedAtHelmsReleaseNameLimit()
    {
        var name = WorkloadHostnameIndex.ReleaseName(new string('t', 60), "670000000000000000000002");

        await Assert.That(name.Length).IsLessThanOrEqualTo(53);
        await Assert.That(name.EndsWith('-')).IsFalse();
    }

    [Test]
    public async Task AdapterPool_IsNeverIndexed_EvenWithIngressEnabled()
    {
        // AB#4924. This index publishes an address built from the release name alone, resolved in
        // the CONTROLLER's namespace — and a pool runs in the platform namespace. An entry for one
        // would point the activator at a Service that is not there, or at a same-named one that is.
        // A pool is reached by being leased, never by an inbound request, so it has no hostname to
        // claim in the first place.
        var pool = new RtAdapterPool
        {
            RtId = Meshmakers.Octo.ConstructionKit.Contracts.OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkAdapterPoolTypeId,
            Name = "acme-pool",
            IngressEnabled = true,
            Hostname = "pool-acme.test-2.mm.cloud",
        };
        ReturnWorkloads(pool);

        await _index.RefreshAsync();

        await Assert.That(_index.TryResolve("pool-acme.test-2.mm.cloud", out _)).IsFalse();
    }

    [Test]
    public async Task AdapterPool_DoesNotDisplaceAnAdapterClaimingTheSameHostname()
    {
        // The pool is skipped before the first-one-wins map insert, so an adapter that legitimately
        // owns the hostname keeps it regardless of enumeration order.
        var pool = new RtAdapterPool
        {
            RtId = Meshmakers.Octo.ConstructionKit.Contracts.OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkAdapterPoolTypeId,
            Name = "acme-pool",
            IngressEnabled = true,
            Hostname = "shared.test-2.mm.cloud",
        };
        var adapter = IngressWorkload("shared.test-2.mm.cloud");
        ReturnWorkloads(pool, adapter);

        await _index.RefreshAsync();

        await Assert.That(_index.TryResolve("shared.test-2.mm.cloud", out var target)).IsTrue();
        await Assert.That(target!.WorkloadRtId).IsEqualTo(adapter.RtId);
    }

    // ---- AB#5300: a host shared by several tenants -------------------------------------------

    private RtAdapter IngressWorkloadOf(string tenantId, string hostname, string name = "Mesh Adapter")
    {
        var adapter = IngressWorkload(hostname);
        adapter.Name = name;
        _repository.GetWorkloadsAsync(tenantId).Returns([adapter]);
        return adapter;
    }

    private void GivenTenants(params string[] tenantIds) =>
        _adapterCache.GetEnabledTenantIds().Returns(tenantIds);

    /// <summary>
    ///     🔴 The defect: prod-1's eight accounting adapters all sit on adapter.prod-1.octo-mesh.com
    ///     with one ingress rule /&lt;tenantId&gt; each. Host alone resolved to whichever tenant was
    ///     indexed first, so a request for a hibernated adapter woke the WRONG one.
    /// </summary>
    [Test]
    public async Task SharedHost_ResolvesByTheTenantInThePath()
    {
        GivenTenants("acme", "beta");
        var acme = IngressWorkloadOf("acme", "adapter.prod-1.octo-mesh.com");
        var beta = IngressWorkloadOf("beta", "adapter.prod-1.octo-mesh.com");

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/beta/state", out var b)).IsTrue();
        await Assert.That(b!.WorkloadRtId).IsEqualTo(beta.RtId);
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/acme", out var a)).IsTrue();
        await Assert.That(a!.WorkloadRtId).IsEqualTo(acme.RtId);
        // Tenant ids are lowercased on the ingress path; the entity may spell them otherwise.
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/BETA/x", out var upper)).IsTrue();
        await Assert.That(upper!.TenantId).IsEqualTo("beta");
    }

    [Test]
    public async Task SharedHost_UnknownTenantInThePath_IsAMissNotAGuess()
    {
        GivenTenants("acme", "beta");
        IngressWorkloadOf("acme", "adapter.prod-1.octo-mesh.com");
        IngressWorkloadOf("beta", "adapter.prod-1.octo-mesh.com");

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/gamma/state", out var ignored1)).IsFalse();
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/", out var ignored2)).IsFalse();
        // The host-only overload cannot tell the claimants apart either: ambiguous is a miss.
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", out var ignored3)).IsFalse();
    }

    [Test]
    public async Task DedicatedHost_ResolvesRegardlessOfThePath()
    {
        // nginx has already matched the ingress rule; under a host with one claimant there is
        // nobody else the request could be meant for. Unchanged behaviour (AB#4923).
        ReturnWorkloads(IngressWorkload("familyos-adapter.prod-1.octo-mesh.com"));

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("familyos-adapter.prod-1.octo-mesh.com", "/familyos/state", out var ignored4)).IsTrue();
        await Assert.That(_index.TryResolve("familyos-adapter.prod-1.octo-mesh.com", "/whatever", out var ignored5)).IsTrue();
        await Assert.That(_index.TryResolve("familyos-adapter.prod-1.octo-mesh.com", null, out var ignored6)).IsTrue();
    }

    // ---- AB#10305: a hostname belongs to one tenant ------------------------------------------

    private RtApplication ApplicationOf(string tenantId, string hostname, RtDeploymentStateEnum state)
    {
        var app = new RtApplication
        {
            RtId = Meshmakers.Octo.ConstructionKit.Contracts.OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId,
            Name = "app",
            IngressEnabled = true,
            Hostname = hostname,
            DeploymentState = state,
        };
        _repository.GetWorkloadsAsync(tenantId).Returns([app]);
        return app;
    }

    [Test]
    public async Task ApplicationsOfTwoTenantsOnOneHost_OnlyTheServingTenantIsRouted()
    {
        // Another tenant's undeployed entity on the host never takes the route, whatever path the request carries.
        GivenTenants("acme", "beta");
        var serving = ApplicationOf("acme", "shop.example.test", RtDeploymentStateEnum.Deployed);
        ApplicationOf("beta", "SHOP.example.test.", RtDeploymentStateEnum.Undeployed);

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("shop.example.test", out var target)).IsTrue();
        await Assert.That(target!.WorkloadRtId).IsEqualTo(serving.RtId);
        await Assert.That(_index.TryResolve("shop.example.test", "/beta", out var viaPath)).IsTrue();
        await Assert.That(viaPath!.TenantId).IsEqualTo("acme");
    }

    [Test]
    public async Task ApplicationsOfTwoTenantsBothDeployedOnOneHost_RouteNobody()
    {
        // A conflict that predates the deploy check: the activator does not guess (fails closed).
        GivenTenants("acme", "beta");
        ApplicationOf("acme", "shop.example.test", RtDeploymentStateEnum.Deployed);
        ApplicationOf("beta", "shop.example.test", RtDeploymentStateEnum.Deployed);

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("shop.example.test", out var ignored1)).IsFalse();
        await Assert.That(_index.TryResolve("shop.example.test", "/acme", out var ignored2)).IsFalse();
    }

    [Test]
    public async Task AdaptersOfTwoTenantsOnADedicatedHost_RouteNobody()
    {
        // Only the platform adapter host adapter.<platform domain> is shared by path.
        GivenTenants("acme", "beta");
        IngressWorkloadOf("acme", "acme-adapter.prod-1.octo-mesh.com").DeploymentState = RtDeploymentStateEnum.Deployed;
        IngressWorkloadOf("beta", "acme-adapter.prod-1.octo-mesh.com").DeploymentState = RtDeploymentStateEnum.Deployed;

        await _index.RefreshAsync();

        await Assert.That(_index.TryResolve("acme-adapter.prod-1.octo-mesh.com", "/acme", out _)).IsFalse();
    }

    [Test]
    public async Task AnUndeployedApplicationOnTheSharedAdapterHost_DoesNotStopTheAdapters()
    {
        // Only active claims count for the exemption, too.
        GivenTenants("acme", "beta", "gamma");
        var acme = IngressWorkloadOf("acme", "adapter.prod-1.octo-mesh.com");
        acme.DeploymentState = RtDeploymentStateEnum.Deployed;
        IngressWorkloadOf("beta", "adapter.prod-1.octo-mesh.com").DeploymentState = RtDeploymentStateEnum.Deployed;
        ApplicationOf("gamma", "adapter.prod-1.octo-mesh.com", RtDeploymentStateEnum.Undeployed);

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/acme", out var target)).IsTrue();
        await Assert.That(target!.WorkloadRtId).IsEqualTo(acme.RtId);
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/gamma", out var ignored)).IsFalse();
    }

    [Test]
    public async Task AnActiveApplicationOnTheSharedAdapterHost_DoesNotStopTheAdapters()
    {
        GivenTenants("acme", "beta", "gamma");
        var acme = IngressWorkloadOf("acme", "adapter.prod-1.octo-mesh.com");
        acme.DeploymentState = RtDeploymentStateEnum.Deployed;
        IngressWorkloadOf("beta", "adapter.prod-1.octo-mesh.com").DeploymentState = RtDeploymentStateEnum.Deployed;
        ApplicationOf("gamma", "adapter.prod-1.octo-mesh.com", RtDeploymentStateEnum.Deployed);

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/acme", out var target)).IsTrue();
        await Assert.That(target!.WorkloadRtId).IsEqualTo(acme.RtId);
        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/gamma", out var ignored)).IsFalse();
    }

    [Test]
    public async Task ASingleTenantsApplicationOnTheAdapterHost_IsNotRouted()
    {
        GivenTenants("acme");
        ApplicationOf("acme", "adapter.prod-1.octo-mesh.com", RtDeploymentStateEnum.Deployed);

        await _index.RefreshAsync();

        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/acme", out _)).IsFalse();
    }

    // ---- per-adapter-type shared hosts adapter-<type>.<platform domain> ------------------------------

    private RtAdapter DeployedAdapterOf(string tenantId, string hostname)
    {
        var adapter = IngressWorkloadOf(tenantId, hostname);
        adapter.DeploymentState = RtDeploymentStateEnum.Deployed;
        return adapter;
    }

    /// <summary>
    ///     The defect: every claim on adapter-finapi.&lt;domain&gt; and adapter-eda.&lt;domain&gt; was dropped
    ///     with "nobody is routed", so the activator could not wake a hibernated adapter there.
    /// </summary>
    [Test]
    [Arguments("adapter-finapi.{{domain.default}}", "adapter-finapi.prod-1.octo-mesh.com")]
    [Arguments("adapter-eda.prod-1.octo-mesh.com", "ADAPTER-EDA.prod-1.octo-mesh.com.")]
    [Arguments("adapter-eda.{{domain.DEFAULT}}", "adapter-eda.prod-1.octo-mesh.com")]
    public async Task AdapterTypeHost_AdaptersOfTwoTenants_AreBothRoutedByPath_WithoutAConflictWarning(
        string claimed, string requested)
    {
        GivenTenants("acme", "beta");
        var acme = DeployedAdapterOf("acme", claimed);
        var beta = DeployedAdapterOf("beta", claimed);

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve(requested, "/acme/state", out var a)).IsTrue();
        await Assert.That(a!.WorkloadRtId).IsEqualTo(acme.RtId);
        await Assert.That(_index.TryResolve(requested, "/beta", out var b)).IsTrue();
        await Assert.That(b!.WorkloadRtId).IsEqualTo(beta.RtId);
        await Assert.That(_index.TryResolve(requested, "/gamma", out _)).IsFalse();
        await Assert.That(_logger.Entries.Where(e => e.Level == LogLevel.Warning)).IsEmpty();
    }

    [Test]
    public async Task AdapterTypeHost_AnActiveApplicationOfAnotherTenant_DoesNotStopTheAdapters()
    {
        // Reserved like adapter.<domain>: a written Deployed state on an application cannot take the host from the
        // adapters of every tenant, and the application itself is not routed there.
        GivenTenants("acme", "beta", "gamma");
        var acme = DeployedAdapterOf("acme", "adapter-finapi.prod-1.octo-mesh.com");
        DeployedAdapterOf("beta", "adapter-finapi.prod-1.octo-mesh.com");
        ApplicationOf("gamma", "adapter-finapi.prod-1.octo-mesh.com", RtDeploymentStateEnum.Deployed);

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("adapter-finapi.prod-1.octo-mesh.com", "/acme", out var target)).IsTrue();
        await Assert.That(target!.WorkloadRtId).IsEqualTo(acme.RtId);
        await Assert.That(_index.TryResolve("adapter-finapi.prod-1.octo-mesh.com", "/beta", out _)).IsTrue();
        await Assert.That(_index.TryResolve("adapter-finapi.prod-1.octo-mesh.com", "/gamma", out _)).IsFalse();
    }

    [Test]
    public async Task AdapterTypeHost_PlaceholderSpellingsOfOneHost_AreOneSharedHost()
    {
        GivenTenants("acme", "beta");
        var acme = DeployedAdapterOf("acme", "adapter-eda.{{domain.DEFAULT}}");
        var beta = DeployedAdapterOf("beta", "adapter-eda.{{domain.default}}");

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("adapter-eda.prod-1.octo-mesh.com", "/acme", out var a)).IsTrue();
        await Assert.That(a!.WorkloadRtId).IsEqualTo(acme.RtId);
        await Assert.That(_index.TryResolve("adapter-eda.prod-1.octo-mesh.com", "/beta", out var b)).IsTrue();
        await Assert.That(b!.WorkloadRtId).IsEqualTo(beta.RtId);
        await Assert.That(_logger.Entries.Where(e => e.Level == LogLevel.Warning)).IsEmpty();
    }

    [Test]
    public async Task AdapterTypeHost_ASingleTenantsApplication_IsNotRouted()
    {
        GivenTenants("acme");
        ApplicationOf("acme", "adapter-shop.prod-1.octo-mesh.com", RtDeploymentStateEnum.Deployed);

        await _index.RefreshAsync();

        await Assert.That(_index.TryResolve("adapter-shop.prod-1.octo-mesh.com", "/acme", out _)).IsFalse();
    }

    [Test]
    public async Task AdaptersOfTwoTenants_OnAHostOutsideTheAdapterTypePattern_RouteNobody()
    {
        GivenTenants("acme", "beta");
        DeployedAdapterOf("acme", "finapi-adapter.prod-1.octo-mesh.com");
        DeployedAdapterOf("beta", "finapi-adapter.prod-1.octo-mesh.com");

        await _index.RefreshAsync();

        await Assert.That(_index.TryResolve("finapi-adapter.prod-1.octo-mesh.com", "/acme", out _)).IsFalse();
    }

    [Test]
    public async Task DataHostReservedForAnotherTenant_IsNotRouted()
    {
        GivenTenants("acme", "beta");
        _repository.GetWorkloadsAsync("acme").Returns([]);
        ApplicationOf("beta", "data-acme.prod-1.octo-mesh.com", RtDeploymentStateEnum.Deployed);

        await _index.RefreshAsync();

        await Assert.That(_index.TryResolve("data-acme.prod-1.octo-mesh.com", out _)).IsFalse();
    }

    [Test]
    public async Task HostLookup_IsNormalised()
    {
        ReturnWorkloads(IngressWorkload("shop.xn--bcher-kva.example"));

        await _index.RefreshAsync();

        using var multiple = Assert.Multiple();
        await Assert.That(_index.TryResolve("SHOP.bücher.example.", out var ignored1)).IsTrue();
        await Assert.That(_index.TryResolve("shop.xn--bcher-kva.example", out var ignored2)).IsTrue();
    }

    [Test]
    public async Task SameTenantTwiceOnOneHost_FirstWins()
    {
        // The one ambiguity the path cannot resolve: both would render "/acme".
        var first = IngressWorkload("adapter.prod-1.octo-mesh.com");
        first.Name = "first";
        var second = IngressWorkload("adapter.prod-1.octo-mesh.com");
        second.Name = "second";
        ReturnWorkloads(first, second);

        await _index.RefreshAsync();

        await Assert.That(_index.TryResolve("adapter.prod-1.octo-mesh.com", "/acme", out var target)).IsTrue();
        await Assert.That(target!.WorkloadRtId).IsEqualTo(first.RtId);
    }

    [Test]
    [Arguments("/acme/state", "acme")]
    [Arguments("/acme", "acme")]
    [Arguments("acme/x", "acme")]
    [Arguments("//acme", "acme")]
    [Arguments("/", null)]
    [Arguments("", null)]
    [Arguments(null, null)]
    public async Task FirstPathSegment_IsTheTenantOnTheAdapterIngressRule(string? path, string? expected)
    {
        await Assert.That(WorkloadHostnameIndex.FirstPathSegment(path)).IsEqualTo(expected);
    }

    private sealed class ListLogger : ILogger<WorkloadHostnameIndex>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
