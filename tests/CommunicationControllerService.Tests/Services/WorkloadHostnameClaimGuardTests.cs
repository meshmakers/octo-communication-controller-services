using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     AB#10305: a public hostname belongs to one tenant. The seeded OIDC client octo-data-app of tenant A trusts
///     data-A.&lt;domain&gt;; if another tenant could deploy a workload under that host, its app would receive tenant A's
///     tokens. One test per abuse case (Tyr's conditions): cross-tenant claim, reserved-prefix claim, variant spelling,
///     reconcile after a conflicting claim; plus the one exemption, the shared adapter layout.
/// </summary>
internal class WorkloadHostnameClaimGuardTests
{
    private static readonly DateTime Older = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Newer = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly IAdapterCache _adapterCache = Substitute.For<IAdapterCache>();
    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly WorkloadHostnameClaimGuard _guard;

    public WorkloadHostnameClaimGuardTests()
    {
        _adapterCache.GetEnabledTenantIds().Returns(["acme", "beta"]);
        _repository.GetWorkloadsAsync(Arg.Any<string>()).Returns([]);
        var optionsMonitor = Substitute.For<IOptionsMonitor<CommunicationControllerOptions>>();
        optionsMonitor.CurrentValue.Returns(new CommunicationControllerOptions());
        _guard = new WorkloadHostnameClaimGuard(NullLogger<WorkloadHostnameClaimGuard>.Instance, _adapterCache,
            _repository, new WorkloadTemplateResolver(optionsMonitor));
    }

    private static RtApplication App(string hostname, DateTime? created = null) => new()
    {
        RtId = OctoObjectId.GenerateNewId(),
        CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId,
        Name = "app",
        IngressEnabled = true,
        Hostname = hostname,
        RtCreationDateTime = created,
    };

    private static RtAdapter Adapter(string hostname, DateTime? created = null)
    {
        var adapter = Helper.RtEntityCreator.CreateAdapter();
        adapter.IngressEnabled = true;
        adapter.Hostname = hostname;
        adapter.RtCreationDateTime = created;
        return adapter;
    }

    private void Workloads(string tenantId, params RtDeployableWorkload[] workloads) =>
        _repository.GetWorkloadsAsync(tenantId).Returns(workloads);

    [Test]
    public async Task CrossTenantClaim_OnAHostAnotherTenantOwns_IsRefused()
    {
        Workloads("acme", App("shop.example.test", Older));

        var conflict = await _guard.FindConflictAsync("beta", App("shop.example.test", Newer));

        await Assert.That(conflict).IsNotNull();
        await Assert.That(conflict!).Contains("another tenant");
        // The other tenant's id never reaches the deploying tenant.
        await Assert.That(conflict).DoesNotContain("acme");
    }

    [Test]
    public async Task OwnClaim_OnAHostNoOtherTenantClaims_Passes()
    {
        Workloads("acme", App("shop.example.test", Older));

        await Assert.That(await _guard.FindConflictAsync("acme", App("shop.example.test", Newer))).IsNull();
        await Assert.That(await _guard.FindConflictAsync("beta", App("other.example.test", Newer))).IsNull();
    }

    [Test]
    public async Task ReservedPrefix_DataHostOfAnotherTenant_IsRefusedEvenWhenNobodyClaimsIt()
    {
        // The token-theft path of AB#10305: acme's data app is still Undeployed, nothing claims the host.
        var conflict = await _guard.FindConflictAsync("beta", App("data-acme.example.test"));

        await Assert.That(conflict).IsNotNull();
        await Assert.That(conflict!).Contains("reserved");
    }

    [Test]
    public async Task ReservedPrefix_OwnDataHost_Passes()
    {
        await Assert.That(await _guard.FindConflictAsync("acme", App("data-acme.example.test"))).IsNull();
        await Assert.That(await _guard.FindConflictAsync("acme", App("data-acme.{{domain.default}}"))).IsNull();
    }

    [Test]
    [Arguments("DATA-ACME.example.test")]
    [Arguments("data-acme.example.test.")]
    [Arguments(" Data-Acme.Example.Test ")]
    public async Task VariantSpelling_OfAReservedHost_IsRefused(string hostname)
    {
        await Assert.That(await _guard.FindConflictAsync("beta", App(hostname))).IsNotNull();
    }

    [Test]
    [Arguments("SHOP.bücher.example")]
    [Arguments("shop.xn--bcher-kva.example.")]
    public async Task VariantSpelling_OfAnOwnedHost_IsRefused(string hostname)
    {
        // Unicode and punycode name the same host; so do case and a trailing dot.
        Workloads("acme", App("shop.bücher.example", Older));

        await Assert.That(await _guard.FindConflictAsync("beta", App(hostname, Newer))).IsNotNull();
    }

    [Test]
    public async Task Reconcile_AfterAConflictingClaim_RefusesTheNewerClaimNotTheOwner()
    {
        // Both claims exist already (made before this check): the guard runs at every reconcile, too, and the
        // oldest claim keeps the host whichever tenant reconciles.
        var owner = App("shop.example.test", Older);
        var squatter = App("shop.example.test", Newer);
        Workloads("acme", owner);
        Workloads("beta", squatter);

        await Assert.That(await _guard.FindConflictAsync("beta", squatter)).IsNotNull();
        await Assert.That(await _guard.FindConflictAsync("acme", owner)).IsNull();
    }

    [Test]
    public async Task SharedAdapterLayout_AdaptersOfSeveralTenantsOnOneHost_Pass()
    {
        Workloads("acme", Adapter("adapter.example.test", Older));

        await Assert.That(await _guard.FindConflictAsync("beta", Adapter("adapter.example.test", Newer))).IsNull();
    }

    [Test]
    public async Task SharedAdapterLayout_IsTheOnlyExemption_AnApplicationMayNotJoinIt()
    {
        Workloads("acme", Adapter("adapter.example.test", Older));

        await Assert.That(await _guard.FindConflictAsync("beta", App("adapter.example.test", Newer))).IsNotNull();
    }

    [Test]
    public async Task SharedAdapterLayout_AnAdapterMayNotJoinAnotherTenantsApplicationHost()
    {
        Workloads("acme", App("shop.example.test", Older));

        await Assert.That(await _guard.FindConflictAsync("beta", Adapter("shop.example.test", Newer))).IsNotNull();
    }

    [Test]
    public async Task UnreadableOtherTenant_FailsClosed()
    {
        _repository.GetWorkloadsAsync("acme").ThrowsAsync(new InvalidOperationException("down"));

        var conflict = await _guard.FindConflictAsync("beta", App("shop.example.test"));

        await Assert.That(conflict).IsNotNull();
        await Assert.That(conflict!).DoesNotContain("acme");
    }

    [Test]
    public async Task WorkloadWithoutIngress_ClaimsNothing()
    {
        var app = App("data-acme.example.test");
        app.IngressEnabled = false;

        await Assert.That(await _guard.FindConflictAsync("beta", app)).IsNull();
    }

    [Test]
    public async Task InvalidHostname_IsRefused()
    {
        await Assert.That(await _guard.FindConflictAsync("beta", App("bad_host!.example.test"))).IsNotNull();
    }

    [Test]
    [Arguments("data-acme.example.test", "acme")]
    [Arguments("data-.example.test", null)]
    [Arguments("mydata-acme.example.test", null)]
    [Arguments("data-acme", "acme")]
    public async Task ReservedTenant_IsReadFromTheFirstLabel(string host, string? tenant)
    {
        await Assert.That(WorkloadHostnameClaims.ReservedTenant(host)).IsEqualTo(tenant);
    }
}
