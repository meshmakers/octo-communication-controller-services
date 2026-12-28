using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     AB#10305: a public hostname belongs to one tenant. The seeded OIDC client octo-data-app of tenant A trusts
///     data-A.&lt;platform domain&gt;; if another tenant could deploy a workload serving that host, its app would receive
///     tenant A's tokens. One test per abuse case (Tyr's conditions): cross-tenant claim, reserved-prefix claim, variant
///     spelling, reconcile after a conflicting claim; every channel a host reaches Helm by (Hostname, publicUri and
///     ingress hosts in ValuesYaml and Values, adapter pools); the one exemption, the platform adapter host.
/// </summary>
internal class WorkloadHostnameClaimGuardTests
{
    private const string Domain = "prod-1.octo-mesh.com";

    private readonly IAdapterCache _adapterCache = Substitute.For<IAdapterCache>();
    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly ListLogger _logger = new();
    private readonly WorkloadHostnameClaimGuard _guard;

    public WorkloadHostnameClaimGuardTests()
    {
        _adapterCache.GetEnabledTenantIds().Returns(["acme", "beta"]);
        _repository.GetWorkloadsAsync(Arg.Any<string>()).Returns([]);
        var options = new CommunicationControllerOptions();
        options.Domains["default"] = Domain;
        var optionsMonitor = Substitute.For<IOptionsMonitor<CommunicationControllerOptions>>();
        optionsMonitor.CurrentValue.Returns(options);
        _guard = new WorkloadHostnameClaimGuard(_logger, _adapterCache,
            _repository, new WorkloadTemplateResolver(optionsMonitor));
    }

    private static T Ingress<T>(T workload, string? hostname, RtDeploymentStateEnum state)
        where T : RtDeployableWorkload
    {
        workload.RtId = OctoObjectId.GenerateNewId();
        workload.Name = "w";
        workload.IngressEnabled = hostname != null;
        workload.Hostname = hostname;
        workload.DeploymentState = state;
        return workload;
    }

    private static RtApplication App(string? hostname, RtDeploymentStateEnum state = RtDeploymentStateEnum.Deployed) =>
        Ingress(new RtApplication { CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId }, hostname, state);

    private static RtAdapter Adapter(string hostname, RtDeploymentStateEnum state = RtDeploymentStateEnum.Deployed) =>
        Ingress(new RtAdapter { CkTypeId = SystemCommunicationCkIds.RtCkAdapterTypeId }, hostname, state);

    private static RtAdapterPool Pool(string hostname) =>
        Ingress(new RtAdapterPool { CkTypeId = SystemCommunicationCkIds.RtCkAdapterPoolTypeId }, hostname,
            RtDeploymentStateEnum.Deployed);

    private static T WithValue<T>(T workload, string path, string value, bool secret = false)
        where T : RtDeployableWorkload
    {
        workload.Values = new AttributeRecordValueList<RtValueOverrideRecord>
        {
            new RtValueOverrideRecord { Path = path, Value = value, IsSecret = secret }
        };
        return workload;
    }

    private void Workloads(string tenantId, params RtDeployableWorkload[] workloads) =>
        _repository.GetWorkloadsAsync(tenantId).Returns(workloads);

    private Task<HostnameClaimCheck> Check(string tenantId, RtDeployableWorkload workload) =>
        _guard.CheckAsync(tenantId, workload);

    // ---- cross-tenant claim ------------------------------------------------------------------------------------------

    [Test]
    public async Task CrossTenantClaim_OnAHostAnotherTenantServes_IsRefused_WithoutNamingIt()
    {
        Workloads("acme", App("shop.example.test"));

        var check = await Check("beta", App("shop.example.test", RtDeploymentStateEnum.Undeployed));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
        await Assert.That(check.Refusal).DoesNotContain("acme");
    }

    [Test]
    [Arguments(RtDeploymentStateEnum.Error)]
    [Arguments(RtDeploymentStateEnum.Pending)]
    public async Task AClaimOfAnotherTenantInErrorOrPending_StillHoldsTheHost(RtDeploymentStateEnum state)
    {
        // A failed upgrade may still serve its release; only Undeployed and Disabled release a host.
        Workloads("acme", App("shop.example.test", state));

        await Assert.That((await Check("beta", App("shop.example.test", RtDeploymentStateEnum.Undeployed))).Refusal)
            .IsNotNull();
    }

    [Test]
    public async Task AnotherTenantsClaimOnAHostReservedForTheDeployingTenant_CountsForNothing()
    {
        // A squatter (written Deployed, or from before this check) cannot block the data app the host is reserved for.
        Workloads("beta", App($"data-acme.{Domain}"));

        await Assert.That((await Check("acme", App($"data-acme.{Domain}"))).Refusal).IsNull();
    }

    [Test]
    public async Task AnUndeployedClaimOfAnotherTenant_HoldsNothing()
    {
        // No creation time decides (a tenant can write it): an entity that is not Deployed or Pending blocks nobody.
        Workloads("acme", App("shop.example.test", RtDeploymentStateEnum.Undeployed));

        await Assert.That((await Check("beta", App("shop.example.test"))).Refusal).IsNull();
    }

    [Test]
    public async Task OwnHost_AndAFreeHost_Pass()
    {
        Workloads("acme", App("shop.example.test"));

        await Assert.That(await Check("acme", App("shop.example.test"))).IsEqualTo(HostnameClaimCheck.Allowed);
        await Assert.That(await Check("beta", App("other.example.test"))).IsEqualTo(HostnameClaimCheck.Allowed);
    }

    [Test]
    public async Task Reconcile_AfterAConflictingClaim_RefusesTheDeployWhileTheOtherServesTheHost()
    {
        // Both claims exist (made before this check); the guard runs at every reconcile, so the Pending one of the
        // two is refused as long as the other is Deployed.
        var serving = App("shop.example.test");
        var pending = App("shop.example.test", RtDeploymentStateEnum.Pending);
        Workloads("acme", serving);
        Workloads("beta", pending);

        await Assert.That((await Check("beta", pending)).Refusal).IsNotNull();
    }

    // ---- reserved prefix ---------------------------------------------------------------------------------------------

    [Test]
    public async Task ReservedPrefix_DataHostOfAnotherTenant_IsRefusedEvenWhenNobodyServesIt()
    {
        // The token-theft path of AB#10305: acme's data app is still Undeployed, nothing serves the host.
        var check = await Check("beta", App($"data-acme.{Domain}", RtDeploymentStateEnum.Undeployed));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("reserved");
    }

    [Test]
    public async Task ReservedPrefix_OwnDataHost_Passes()
    {
        await Assert.That((await Check("acme", App($"data-acme.{Domain}"))).Refusal).IsNull();
        await Assert.That((await Check("acme", App("data-acme.{{domain.default}}"))).Refusal).IsNull();
    }

    [Test]
    public async Task ReservedPrefix_OnlyUnderThePlatformDomain_ACustomerDomainIsNotReserved()
    {
        await Assert.That((await Check("beta", App("data-portal.customer.example"))).Refusal).IsNull();
        await Assert.That((await Check("beta", App($"data-acme.sub.{Domain}"))).Refusal).IsNull();
    }

    // ---- variant spelling --------------------------------------------------------------------------------------------

    [Test]
    [Arguments("DATA-ACME.PROD-1.OCTO-MESH.COM")]
    [Arguments("data-acme.prod-1.octo-mesh.com.")]
    [Arguments(" Data-Acme.Prod-1.Octo-Mesh.Com ")]
    public async Task VariantSpelling_OfAReservedHost_IsRefused(string hostname)
    {
        await Assert.That((await Check("beta", App(hostname))).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("SHOP.bücher.example")]
    [Arguments("shop.xn--bcher-kva.example.")]
    public async Task VariantSpelling_OfAServedHost_IsRefused(string hostname)
    {
        // Unicode and punycode name the same host; so do case and a trailing dot.
        Workloads("acme", App("shop.bücher.example"));

        await Assert.That((await Check("beta", App(hostname))).Refusal).IsNotNull();
    }

    [Test]
    public async Task InvalidHostname_IsRefused()
    {
        await Assert.That((await Check("beta", App("bad_host!.example.test"))).Refusal).IsNotNull();
    }

    // ---- every channel a host reaches Helm by ----------------------------------------------------------------------

    [Test]
    [Arguments("publicUri", "https://data-acme.prod-1.octo-mesh.com")]
    [Arguments("ingress.hosts[0].host", "data-acme.prod-1.octo-mesh.com")]
    public async Task ValueOverride_SettingAReservedHost_IsRefused(string path, string value)
    {
        var app = WithValue(App("beta-app.example.test"), path, value);

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    public async Task ValueOverride_SettingAHost_WithIngressOff_IsStillChecked()
    {
        var app = WithValue(App(null), "publicUri", "https://data-acme.{{domain.default}}");

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("data-https://acme.prod-1.octo-mesh.com")]
    [Arguments("http://beta-app.example.test")]
    [Arguments("https://beta-app.example.test:8443")]
    [Arguments("https://user@beta-app.example.test")]
    [Arguments("https://beta-app.example.test/path")]
    [Arguments("https://https://beta-app.example.test")]
    public async Task PublicUri_NotExactlyHttpsHost_FailsClosed(string publicUri)
    {
        // The charts derive the Ingress host with replace "https://" "" | trimSuffix "/": "data-https://acme.<domain>"
        // would render data-acme.<domain> while System.Uri reads the host acme.<domain>.
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), "publicUri", publicUri))).Refusal)
            .IsNotNull();

        var app = App("beta-app.example.test");
        app.ValuesYaml = $"publicUri: \"{publicUri}\"\n";
        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("https://beta-app.example.test")]
    [Arguments("https://beta-app.example.test/")]
    public async Task PublicUri_HttpsHost_IsReadAsThatHost(string publicUri)
    {
        await Assert.That(WorkloadHostnameClaims.HostOfPublicUri(publicUri)).IsEqualTo("beta-app.example.test");
    }

    [Test]
    [Arguments("<<: {publicUri: \"https://data-acme.prod-1.octo-mesh.com\"}\n")]
    [Arguments("base: &b {host: data-acme.prod-1.octo-mesh.com}\ningress:\n  hosts:\n    - *b\n")]
    [Arguments("ingress:\n  <<: {hostname: data-acme.prod-1.octo-mesh.com}\n")]
    public async Task ValuesYaml_WithMergeKeysOrAnchors_FailsClosed(string valuesYaml)
    {
        // Helm resolves merge keys and aliases; this reader does not, so they are refused.
        var app = App(null);
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    public async Task SecretValueOverride_OnAHostPath_FailsClosed()
    {
        var app = WithValue(App("beta-app.example.test"), "publicUri", "https://beta-app.example.test", secret: true);

        await Assert.That((await Check("beta", app)).Refusal!).Contains("must not be secret");
    }

    [Test]
    [Arguments("publicUri: https://data-acme.prod-1.octo-mesh.com\n")]
    [Arguments("ingress:\n  enabled: true\n  hosts:\n    - host: data-acme.prod-1.octo-mesh.com\n")]
    [Arguments("ingress:\n  hostname: data-acme.prod-1.octo-mesh.com\n")]
    public async Task ValuesYaml_SettingAReservedHost_IsRefused(string valuesYaml)
    {
        var app = App(null);
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    public async Task UnreadableValuesYaml_FailsClosed()
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = "ingress: [ {";

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    public async Task OtherTenantsHostInItsValues_CountsAsItsClaim()
    {
        Workloads("acme", WithValue(App(null), "publicUri", "https://shop.example.test"));

        await Assert.That((await Check("beta", App("shop.example.test"))).Refusal).IsNotNull();
    }

    [Test]
    public async Task AdapterPool_IsCheckedLikeAnyWorkload()
    {
        await Assert.That((await Check("beta", Pool($"data-acme.{Domain}"))).Refusal).IsNotNull();

        Workloads("acme", Pool("pool.example.test"));
        await Assert.That((await Check("beta", App("pool.example.test"))).Refusal).IsNotNull();
    }

    // ---- the one exemption: the platform adapter host --------------------------------------------------------------

    [Test]
    public async Task SharedAdapterHost_AdaptersOfSeveralTenants_Pass()
    {
        Workloads("acme", Adapter($"adapter.{Domain}"));

        await Assert.That((await Check("beta", Adapter("adapter.{{domain.default}}"))).Refusal).IsNull();
    }

    [Test]
    public async Task AnActiveApplicationOfAnotherTenantOnTheAdapterHost_DoesNotStopTheAdapters()
    {
        // A written Deployed state on an application with Hostname adapter.<domain> must not block every tenant.
        Workloads("acme", App($"adapter.{Domain}"));

        await Assert.That((await Check("beta", Adapter($"adapter.{Domain}"))).Refusal).IsNull();
    }

    // ---- AB#10485 invariant: no tenant workload can route a host it does not own --------------------------------
    // Under Traefik a host-less Ingress rule matches every host, and router.priority lifts a router above the
    // platform's routers. One test per abuse case: an empty host in each channel, and each refused router key.

    [Test]
    public async Task Takeover_EmptyPublicUriOverride_WithRouterPriority_IsRefused()
    {
        // Kassandra round 1, finding 1: the override publicUri "" wins over the operator's https://<Hostname>, the
        // ValuesYaml lets admission accept a TLS entry without a host and lifts the router's priority.
        var app = WithValue(App("beta-app.example.test"), "publicUri", "");
        app.ValuesYaml = "ingress:\n  tlsExtra:\n    - secretName: x\n  annotations:\n" +
                         "    traefik.ingress.kubernetes.io/router.priority: \"1000000\"\n";

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    public async Task Takeover_EmptyPublicUriOverride_Alone_IsRefused()
    {
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), "publicUri", ""))).Refusal)
            .IsNotNull();
    }

    [Test]
    public async Task Takeover_RouterPriority_Alone_IsRefused()
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = "ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.priority: \"1000000\"\n";

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("publicUri", "")]
    [Arguments("publicUri", "   ")]
    [Arguments("PublicUri", "")]
    [Arguments("ingress.hosts[0].host", "")]
    [Arguments("ingress.hostname", " ")]
    public async Task EmptyHostOverride_FailsClosed(string path, string value)
    {
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), path, value))).Refusal).IsNotNull();
    }

    [Test]
    public async Task EmptyHostOverride_WithIngressOff_FailsClosed()
    {
        // ValuesYaml or the chart may switch the Ingress on; an empty host is refused whatever IngressEnabled says.
        await Assert.That((await Check("beta", WithValue(App(null), "publicUri", ""))).Refusal).IsNotNull();
    }

    [Test]
    public async Task NullHostOverride_FailsClosed()
    {
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), "publicUri", null!))).Refusal)
            .IsNotNull();
    }

    [Test]
    [Arguments("ingress:\n  hosts:\n    - host: \"\"\n")]
    [Arguments("ingress:\n  hosts:\n    - host:\n")]
    [Arguments("ingress:\n  hostname: \"  \"\n")]
    public async Task EmptyIngressHost_InValuesYaml_FailsClosed(string valuesYaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    // Tyr finding 1 on ce4fa2b0 (introduced, high): a refusal of the new checks must not drop another tenant's claim.
    // acme's active workload carries a now-refused key or an empty host next to its real ValuesYaml host; beta's
    // deploy of that host must still be refused, and acme's own redeploy must still fail closed.
    [Test]
    [Arguments("ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.middlewares: x@kubernetescrd\n" +
               "  hosts:\n    - host: shop.example.test\n")]
    [Arguments("ingress:\n  hosts:\n    - host: shop.example.test\n  annotations:\n" +
               "    traefik.ingress.kubernetes.io/router.priority: \"10\"\n")]
    [Arguments("podAnnotations:\n  traefik.ingress.kubernetes.io/router.priority: \"10\"\n" +
               "ingress:\n  hosts:\n    - host: shop.example.test\n")]
    [Arguments("ingress:\n  annotations:\n    nginx.ingress.kubernetes.io/server-alias: other.example.test\n" +
               "  hosts:\n    - host: shop.example.test\n")]
    [Arguments("ingress:\n  hosts:\n    - host: \"\"\n    - host: shop.example.test\n")]
    [Arguments("ingress:\n  hostname: \" \"\n  hosts:\n    - host: shop.example.test\n")]
    public async Task AnotherTenantsClaim_SurvivesARefusedKeyOrEmptyHostInItsValuesYaml(string valuesYaml)
    {
        var acmeApp = App(null);
        acmeApp.ValuesYaml = valuesYaml;
        Workloads("acme", acmeApp);

        // Refused for the host conflict itself, not for a reason of acme's own values.
        var claim = await Check("beta", App("shop.example.test"));
        await Assert.That(claim.Refusal).IsNotNull();
        await Assert.That(claim.Refusal!).Contains("another tenant");
        await Assert.That(claim.Refusal!).DoesNotContain("acme");
        await Assert.That(claim.Refusal!).DoesNotContain("ValuesYaml");

        // Control: acme's refused values do not leak into beta's check of an unrelated host.
        await Assert.That(await Check("beta", App("unrelated.example.test"))).IsEqualTo(HostnameClaimCheck.Allowed);

        var ownRedeploy = App(null);
        ownRedeploy.ValuesYaml = valuesYaml;
        await Assert.That((await Check("acme", ownRedeploy)).Refusal).IsNotNull();
    }

    // T16 (Tyr, review of d163f7c1): a YAML null host reads as the string "null" or "~" and would pass as a
    // single-label host, while the chart renders a host-less rule.
    [Test]
    [Arguments("ingress:\n  hosts:\n    - host: null\n")]
    [Arguments("ingress:\n  hosts:\n    - host: ~\n")]
    [Arguments("ingress:\n  hostname: Null\n")]
    [Arguments("ingress:\n  hostname: NULL\n")]
    [Arguments("ingress:\n  hosts:\n    - host: \"null\"\n")]
    [Arguments("publicUri: null\n")]
    [Arguments("publicUri: ~\n")]
    public async Task NullSpellingHost_InValuesYaml_FailsClosed(string valuesYaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    // T17: a hosts item without a host key renders a host-less rule (a helm-create style chart).
    [Test]
    [Arguments("ingress:\n  hosts:\n    - paths:\n        - path: /a/very/long/path\n")]
    [Arguments("ingress:\n  hosts:\n    - host: shop.example.test\n    - paths:\n        - path: /\n")]
    [Arguments("ingress:\n  Hosts:\n    - paths: []\n")]
    public async Task HostsItemWithoutAHost_InValuesYaml_FailsClosed(string valuesYaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    public async Task HostsItemWithAHost_AndTlsHosts_InValuesYaml_AreAllowed()
    {
        // No over-blocking: the usual shape of a hosts item and a tls hosts list pass.
        var app = App("beta-app.example.test");
        app.ValuesYaml = "ingress:\n  hosts:\n    - host: beta-app.example.test\n      paths:\n        - path: /\n" +
                         "  tls:\n    - hosts:\n        - beta-app.example.test\n      secretName: x\n";

        await Assert.That((await Check("beta", app)).Refusal).IsNull();
    }

    // AB#10485 must-fix (Kassandra on 8fac8d8d): only a key that is exactly "host" with a hostname counts. A chart that
    // reads .host renders a host-less rule for {hostname: x}, one that guards with "if .host" for {host: {}} / [].
    [Test]
    [Arguments("ingress:\n  hosts:\n    - hostname: beta-app.example.test\n      paths:\n        - path: /long\n")]
    [Arguments("ingress:\n  hosts:\n    - host: {}\n      paths:\n        - path: /\n")]
    [Arguments("ingress:\n  hosts:\n    - host: []\n      paths:\n        - path: /\n")]
    [Arguments("ingress:\n  hosts:\n    - host: [beta-app.example.test]\n")]
    [Arguments("ingress:\n  hosts:\n    - hosts: beta-app.example.test\n")]
    [Arguments("ingress:\n  hosts:\n    - virtualHost: beta-app.example.test\n")]
    [Arguments("ingress:\n  hosts:\n    - host: beta-app.example.test\n    - hostName: beta-app.example.test\n")]
    public async Task HostsItemWithoutAnExactHostKey_InValuesYaml_FailsClosed(string valuesYaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        var check = await Check("beta", app);
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("hosts item without a 'host'");
    }

    [Test]
    [Arguments("ingress:\n  hosts:\n    - host: beta-app.example.test\n")]
    [Arguments("ingress:\n  hosts:\n    - host: beta-app.example.test\n      hostAlias: beta-app.example.test\n")]
    public async Task HostsItemWithAnExactHostKey_InValuesYaml_IsAllowed(string valuesYaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNull();
    }

    // AB#10485 must-fix (review app on d163f7c1): ValuesYaml or an override switches the Ingress on while nothing names a
    // host; the chart renders its default host or a host-less rule.
    [Test]
    [Arguments("ingress:\n  enabled: true\n")]
    [Arguments("ingress:\n  enabled: True\n  annotations: {}\n")]
    [Arguments("ingress:\n  enabled: yes\n")]
    [Arguments("ingress:\n  enabled: on\n")]
    [Arguments("ingress:\n  enabled: \"false\"\n")]
    [Arguments("ingress:\n  enabled: 'no'\n")]
    [Arguments("ingress:\n  enabled: 1\n")]
    [Arguments("ingress:\n  enabled: {a: b}\n")]
    [Arguments("ingress:\n  enabled: true\n  className: traefik\n  hosts: []\n")]
    [Arguments("ingress:\n  enabled: true\n  tls:\n    - hosts: []\n")]
    public async Task IngressSwitchedOn_WithoutAnyHost_InValuesYaml_FailsClosed(string valuesYaml)
    {
        var app = App(null);
        app.ValuesYaml = valuesYaml;

        var check = await Check("beta", app);
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("without any host");
    }

    [Test]
    [Arguments("true")]
    [Arguments("false")]
    [Arguments("")]
    public async Task IngressSwitchedOn_WithoutAnyHost_ByOverride_FailsClosed(string value)
    {
        // The operator writes text overrides quoted: even "false" or "" renders as a non-empty or text value.
        var check = await Check("beta", WithValue(App(null), "ingress.enabled", value));
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("without any host");
    }

    [Test]
    [Arguments("ingress:\n  enabled: false\n")]
    [Arguments("ingress:\n  enabled: no\n")]
    [Arguments("ingress:\n  enabled: OFF\n")]
    [Arguments("ingress:\n  enabled: 0\n")]
    [Arguments("ingress:\n  enabled: ~\n")]
    [Arguments("ingress:\n  enabled:\n")]
    [Arguments("replicaCount: 2\n")]
    public async Task IngressOff_WithoutAHost_InValuesYaml_IsAllowed(string valuesYaml)
    {
        var app = App(null);
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNull();
    }

    [Test]
    [Arguments(null, "ingress:\n  enabled: true\n  hosts:\n    - host: beta-app.example.test\n")]
    [Arguments(null, "publicUri: https://beta-app.example.test\ningress:\n  enabled: true\n")]
    [Arguments("beta-app.example.test", "ingress:\n  enabled: true\n")]
    public async Task IngressSwitchedOn_WithAHost_IsAllowed(string? hostname, string valuesYaml)
    {
        var app = App(hostname);
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNull();
    }

    // AB#10485 must-fix (Tyr, pre-existing): hosts set outside the ingress section are not read, so they are refused.
    [Test]
    [Arguments("extraObjects:\n  - apiVersion: networking.k8s.io/v1\n    kind: Ingress\n    spec:\n      rules:\n        - host: shop.example.test\n")]
    [Arguments("ExtraManifests: []\n")]
    [Arguments("extraDeploy: \"x\"\n")]
    [Arguments("httpRoute:\n  enabled: true\n  hostnames:\n    - shop.example.test\n")]
    [Arguments("gateway:\n  listeners: []\n")]
    [Arguments("ingressRoute:\n  dashboard:\n    enabled: true\n")]
    [Arguments("routes:\n  - match: Host(`shop.example.test`)\n")]
    [Arguments("server:\n  route:\n    hostnames: [shop.example.test]\n")]
    [Arguments("anything:\n  nested:\n    kind: HTTPRoute\n")]
    [Arguments("anything:\n  - kind: ingressroute\n")]
    [Arguments("config: |\n  apiVersion: traefik.io/v1alpha1\n  kind: IngressRoute\n  spec: {}\n")]
    [Arguments("manifests: \"{kind: Ingress, spec: {}}\"\n")]
    [Arguments("manifest: \"kind: 'Gateway'\"\n")]
    public async Task RoutingOutsideTheIngressSection_InValuesYaml_FailsClosed(string valuesYaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("extraObjects[0].kind")]
    [Arguments("extraObjects")]
    [Arguments("HTTPROUTE.enabled")]
    [Arguments("httpRoute.hostnames[0]")]
    [Arguments("server.route.hostnames")]
    [Arguments("gateway\\.x")]
    public async Task RoutingOutsideTheIngressSection_ByOverridePath_FailsClosed(string path)
    {
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), path, "x"))).Refusal)
            .IsNotNull();
    }

    [Test]
    public async Task RoutingObject_EmbeddedInAnOverrideValue_FailsClosed()
    {
        var app = WithValue(App("beta-app.example.test"), "config.extra",
            "apiVersion: gateway.networking.k8s.io/v1\nkind: HTTPRoute\nspec:\n  hostnames: [shop.example.test]\n");

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("kind: Deployment\nreplicaCount: 1\n")]
    // AB#11834 value detection: the URL names a shared platform host here; a foreign one is refused by value.
    [Arguments("config:\n  kind: ConfigMap\n  routeTimeout: 30\n  gatewayUrl: https://connect." + Domain + "\n")]
    [Arguments("hostAliases:\n  - ip: 10.0.0.1\n    hostnames: [db.local]\n")]
    [Arguments("database:\n  host: mongo.octo.svc\n")]
    [Arguments("description: \"a kind word for every route\"\n")]
    public async Task OrdinaryValues_AreNotTakenForRouting(string valuesYaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNull();
    }

    [Test]
    public async Task RoutingKeyOfAnotherTenant_KeepsItsIngressClaims()
    {
        var acmeApp = App(null);
        acmeApp.ValuesYaml = "extraObjects: []\ningress:\n  enabled: true\n  hosts:\n    - host: shop.example.test\n";
        Workloads("acme", acmeApp);

        var claim = await Check("beta", App("shop.example.test"));
        await Assert.That(claim.Refusal).IsNotNull();
        await Assert.That(claim.Refusal!).Contains("another tenant");
    }

    [Test]
    public async Task HostsItemWithoutAHost_OfAnotherTenant_KeepsItsOtherClaims()
    {
        var acmeApp = App(null);
        acmeApp.ValuesYaml = "ingress:\n  hosts:\n    - paths:\n        - path: /\n    - host: shop.example.test\n";
        Workloads("acme", acmeApp);

        var check = await Check("beta", App("shop.example.test"));
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
    }

    // T21: the router-key scan fails closed at its depth limit instead of passing what it cannot read.
    [Test]
    public async Task RouterKeyScan_PastTheDepthLimit_FailsClosed()
    {
        YamlDotNet.RepresentationModel.YamlNode node = new YamlDotNet.RepresentationModel.YamlMappingNode(
            new YamlDotNet.RepresentationModel.YamlScalarNode("traefik.ingress.kubernetes.io/router.priority"),
            new YamlDotNet.RepresentationModel.YamlScalarNode("1000000"));
        for (var i = 0; i < WorkloadHostnameClaims.MaxValuesYamlDepth + 2; i++)
        {
            node = new YamlDotNet.RepresentationModel.YamlMappingNode(
                new YamlDotNet.RepresentationModel.YamlScalarNode("n"), node);
        }

        await Assert.That(WorkloadHostnameClaims.FindRefusedTraefikRouterKey(node, 0)).IsNotNull();
        await Assert.That(ReferenceEquals(WorkloadHostnameClaims.FindRefusedTraefikRouterKey(node, 0),
            WorkloadHostnameClaims.RouterKeyScanTooDeep)).IsTrue();
    }

    [Test]
    public async Task RouterKeyNestedPastTheDepthLimit_InValuesYaml_FailsClosed()
    {
        var yaml = string.Empty;
        for (var i = 0; i < WorkloadHostnameClaims.MaxValuesYamlDepth + 2; i++)
        {
            yaml += new string(' ', i * 2) + "n:\n";
        }

        yaml += new string(' ', (WorkloadHostnameClaims.MaxValuesYamlDepth + 2) * 2) +
                "traefik.ingress.kubernetes.io/router.priority: \"1000000\"\n";
        var app = App("beta-app.example.test");
        app.ValuesYaml = yaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    // T22: a host override of "null" or "~" is no host (a values reader may take it as YAML null).
    [Test]
    [Arguments("publicUri", "null")]
    [Arguments("publicUri", "~")]
    [Arguments("publicUri", " NULL ")]
    [Arguments("ingress.hosts[0].host", "null")]
    [Arguments("ingress.hostname", "~")]
    public async Task NullSpellingHostOverride_FailsClosed(string path, string value)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), path, value));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("empty public host");
    }

    // Ariadne on 8fac8d8d: Helm decodes a YAML tag (a !!binary key or host becomes its decoded text) while the guard
    // read the raw base64, so a router.priority key and a foreign host both rendered. Every explicit tag fails closed.
    [Test]
    // Ariadne's two repros (comment 6798425 on AB#10485), verbatim forms.
    [Arguments("ingress:\n  annotations:\n    ? !!binary dHJhZWZpay5pbmdyZXNzLmt1YmVybmV0ZXMuaW8vcm91dGVyLnByaW9yaXR5\n" +
               "    : \"99999\"\n")]
    [Arguments("ingress:\n  hosts:\n    - host: !!binary dmljdGltLmV4YW1wbGUuY29t\n      paths:\n        - path: /\n")]
    [Arguments("ingress:\n  hosts:\n    - host: !!binary c2hvcC5leGFtcGxlLnRlc3Q=\n")]
    [Arguments("ingress:\n  hosts:\n    - host: !!binary ZGF0YS1hY21lLnByb2QtMS5vY3RvLW1lc2guY29t\n")]
    [Arguments("publicUri: !!binary aHR0cHM6Ly9zaG9wLmV4YW1wbGUudGVzdA==\n")]
    [Arguments("ingress:\n  hosts:\n    - host: !!str shop.example.test\n")]
    [Arguments("ingress:\n  hosts:\n    - host: ! shop.example.test\n")]
    [Arguments("ingress:\n  hosts:\n    - host: !custom shop.example.test\n")]
    [Arguments("%TAG !e! tag:example.com,2000:\n---\ningress:\n  hosts:\n    - host: !e!host shop.example.test\n")]
    [Arguments("ingress: !!map\n  hosts:\n    - host: beta-app.example.test\n")]
    [Arguments("podAnnotations:\n  !!str traefik.ingress.kubernetes.io/router.priority: \"10\"\n")]
    public async Task ExplicitYamlTag_InValuesYaml_FailsClosed(string valuesYaml)
    {
        // acme serves shop.example.test, so a decoded foreign host would also be a conflict.
        Workloads("acme", App("shop.example.test"));
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        var check = await Check("beta", app);
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("explicit YAML tags");
    }

    [Test]
    public async Task ExplicitYamlTag_Check_PassesUntaggedValues()
    {
        // No over-blocking: quoted, plain and block scalars carry no tag.
        var app = App("beta-app.example.test");
        app.ValuesYaml = "ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.tls: \"true\"\n" +
                         "  hosts:\n    - host: 'beta-app.example.test'\n      paths:\n        - path: /\n" +
                         "note: |\n  some text\n";

        await Assert.That((await Check("beta", app)).Refusal).IsNull();
    }

    // T18-T20 (AB#10305 cases) through the AB#10485 channels: a reserved data host, a variant spelling and a
    // reconcile after a conflict stay refused when the host comes from ValuesYaml next to allowlisted Traefik keys.
    [Test]
    public async Task ReservedPrefix_DataHostOfAnotherTenant_ViaValuesYamlWithAllowlistedTraefikKeys_IsRefused()
    {
        var app = App(null, RtDeploymentStateEnum.Undeployed);
        app.ValuesYaml = "ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.entrypoints: websecure\n" +
                         "    traefik.ingress.kubernetes.io/router.tls: \"true\"\n" +
                         $"  hosts:\n    - host: data-acme.{Domain}\n";

        var check = await Check("beta", app);
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("reserved");
    }

    [Test]
    [Arguments("SHOP.EXAMPLE.TEST")]
    [Arguments("shop.example.test.")]
    [Arguments("Shop.Example.Test")]
    public async Task VariantSpelling_OfAnotherTenantsValuesYamlHost_IsRefused(string hostname)
    {
        var acmeApp = App(null);
        acmeApp.ValuesYaml = "ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.tls: \"true\"\n" +
                             "  hosts:\n    - host: shop.example.test\n";
        Workloads("acme", acmeApp);

        var app = App(null);
        app.ValuesYaml = $"ingress:\n  hosts:\n    - host: \"{hostname}\"\n";

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
        await Assert.That((await Check("beta", App(hostname))).Refusal).IsNotNull();
    }

    [Test]
    public async Task VariantSpelling_PunycodeOfAServedHost_InValuesYaml_IsRefused()
    {
        // The IDN form and its punycode name the same host: the punycode spelling in ValuesYaml of a host another
        // tenant serves as Unicode is refused.
        Workloads("acme", App("shop.bücher.example"));
        var app = App(null);
        app.ValuesYaml = "ingress:\n  hosts:\n    - host: shop.xn--bcher-kva.example\n";

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    public async Task Reconcile_AfterAConflictingClaim_ViaValuesYaml_RefusesTheDeployWhileTheOtherServesTheHost()
    {
        // Both claims exist; acme's serving workload sets the host in ValuesYaml next to a now-refused router key. At
        // every reconcile of beta's Pending workload the guard still sees acme's claim and refuses beta.
        var serving = App(null);
        serving.ValuesYaml = "ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.priority: \"10\"\n" +
                             "  hosts:\n    - host: shop.example.test\n";
        var pending = App(null, RtDeploymentStateEnum.Pending);
        pending.ValuesYaml = "ingress:\n  hosts:\n    - host: shop.example.test\n";
        Workloads("acme", serving);
        Workloads("beta", pending);

        var first = await Check("beta", pending);
        var second = await Check("beta", pending);
        await Assert.That(first.Refusal).IsNotNull();
        await Assert.That(first.Refusal!).Contains("another tenant");
        await Assert.That(second.Refusal).IsEqualTo(first.Refusal);
    }

    [Test]
    [Arguments("traefik.ingress.kubernetes.io/router.priority: \"1000000\"")]
    [Arguments("traefik.ingress.kubernetes.io/router.rule: \"PathPrefix(`/`)\"")]
    [Arguments("traefik.ingress.kubernetes.io/router.rulesyntax: v2")]
    [Arguments("traefik.ingress.kubernetes.io/router.tls.domains.0.sans: data-acme.prod-1.octo-mesh.com")]
    [Arguments("traefik.ingress.kubernetes.io/router.tls.domains[0].sans: data-acme.prod-1.octo-mesh.com")]
    [Arguments("traefik.ingress.kubernetes.io/router.pathmatcher: PathPrefix")]
    [Arguments("traefik.ingress.kubernetes.io/router.observability.accesslogs: \"false\"")]
    [Arguments("Traefik.Ingress.Kubernetes.IO/Router.Priority: \"1000000\"")]
    public async Task TraefikRouterKeyOutsideTheAllowlist_InValuesYaml_FailsClosed(string annotation)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = "ingress:\n  annotations:\n    " + annotation + "\n";

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("podAnnotations:\n  traefik.ingress.kubernetes.io/router.priority: \"1000000\"\n")]
    [Arguments("global:\n  ingressAnnotations:\n    traefik.ingress.kubernetes.io/router.priority: \"1000000\"\n")]
    [Arguments("extraObjects:\n  - metadata:\n      annotations:\n        traefik.ingress.kubernetes.io/router.rule: x\n")]
    public async Task TraefikRouterKey_OutsideTheIngressSection_FailsClosed(string valuesYaml)
    {
        // A chart may take its Ingress annotations from any key, so the whole ValuesYaml is read.
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("traefik.ingress.kubernetes.io/router.entrypoints: websecure")]
    [Arguments("traefik.ingress.kubernetes.io/router.tls: \"true\"")]
    [Arguments("traefik.ingress.kubernetes.io/router.tls.certresolver: le")]
    [Arguments("traefik.ingress.kubernetes.io/router.tls.options: default@kubernetescrd")]
    public async Task AllowlistedTraefikRouterKey_InValuesYaml_IsAllowed(string annotation)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = "ingress:\n  annotations:\n    " + annotation + "\n";

        await Assert.That((await Check("beta", app)).Refusal).IsNull();
    }

    [Test]
    [Arguments("router.priority", true)]
    [Arguments("router.rulesyntax", true)]
    [Arguments("router.tls.domains.0.main", true)]
    [Arguments("traefik.ingress.kubernetes.io/router.tls.router.priority", true)]
    [Arguments("router.tls", false)]
    [Arguments("router.tls.certresolver", false)]
    [Arguments("traefik.ingress.kubernetes.io/router.entrypoints", false)]
    [Arguments("myrouter.priority", false)]
    [Arguments("nginx.ingress.kubernetes.io/proxy-body-size", false)]
    public async Task IsRefusedTraefikRouterKey_AllowsOnlyTheAllowlist(string key, bool refused)
    {
        await Assert.That(WorkloadHostnameClaims.IsRefusedTraefikRouterKey(key)).IsEqualTo(refused);
    }

    [Test]
    [Arguments("ingress.annotations.nginx\\.ingress\\.kubernetes\\.io/server-alias", "data-acme.prod-1.octo-mesh.com")]
    [Arguments("ingress.annotations.nginx\\.ingress\\.kubernetes\\.io/server-snippet", "server_name data-acme.prod-1.octo-mesh.com;")]
    // AB#10485: Traefik router keys outside the allowlist. The operator splits a value override path on every '.', so
    // such a path cannot produce a dotted annotation key; the guard still refuses it (defence in depth). The real
    // channel, ValuesYaml, is covered by HostAddingIngressAnnotation_InValuesYaml_FailsClosed.
    [Arguments("ingress.annotations.traefik\\.ingress\\.kubernetes\\.io/router\\.tls\\.domains\\.0\\.main", "data-acme.prod-1.octo-mesh.com")]
    [Arguments("ingress.annotations.traefik\\.ingress\\.kubernetes\\.io/router\\.tls\\.domains\\.0\\.sans", "data-acme.prod-1.octo-mesh.com")]
    [Arguments("ingress.annotations.traefik\\.ingress\\.kubernetes\\.io/router\\.middlewares", "octo-host-rewrite@kubernetescrd")]
    [Arguments("ingress.annotations.traefik\\.ingress\\.kubernetes\\.io/router\\.rule", "Host(`data-acme.prod-1.octo-mesh.com`)")]
    [Arguments("ingress.annotations.Traefik\\.ingress\\.kubernetes\\.io/Router\\.Middlewares", "octo-host-rewrite@kubernetescrd")]
    public async Task HostAddingIngressAnnotation_InValues_FailsClosed(string path, string value)
    {
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), path, value))).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("ingress:\n  annotations:\n    nginx.ingress.kubernetes.io/server-alias: data-acme.prod-1.octo-mesh.com\n")]
    [Arguments("ingress:\n  annotations:\n    nginx.ingress.kubernetes.io/configuration-snippet: 'more_set_headers \"x: y\";'\n")]
    [Arguments("ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.tls.domains.0.main: data-acme.prod-1.octo-mesh.com\n")]
    [Arguments("ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.middlewares: octo-host-rewrite@kubernetescrd\n")]
    [Arguments("ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.rule: \"Host(`data-acme.prod-1.octo-mesh.com`)\"\n")]
    [Arguments("ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.priority: \"1000000\"\n")]
    public async Task HostAddingIngressAnnotation_InValuesYaml_FailsClosed(string valuesYaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("ingress.annotations.traefik\\.ingress\\.kubernetes\\.io/router\\.entrypoints", "websecure")]
    [Arguments("ingress.annotations.nginx\\.ingress\\.kubernetes\\.io/proxy-body-size", "25m")]
    public async Task OtherIngressAnnotation_InValues_IsAllowed(string path, string value)
    {
        // AB#10485: the allowlisted router keys and ordinary proxy settings stay allowed.
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), path, value))).Refusal).IsNull();
    }

    [Test]
    public async Task IngressSectionNestedTooDeeply_FailsClosed()
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = "ingress:\n" + string.Concat(Enumerable.Range(1, 20).Select(i => new string(' ', i * 2) + "a" + i + ":\n")) +
                         new string(' ', 42) + "host: data-acme.prod-1.octo-mesh.com\n";

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();
    }

    [Test]
    public async Task ReservationMessage_NamesNoTenant()
    {
        var check = await Check("beta", App($"data-acme.{Domain}"));

        await Assert.That(check.Refusal!).DoesNotContain("'acme'");
    }

    [Test]
    public async Task AnotherTenantsDedicatedAdapterHost_MayNotBeJoinedByAnAdapter()
    {
        Workloads("acme", Adapter("acme-adapter.example.test"));

        await Assert.That((await Check("beta", Adapter("acme-adapter.example.test"))).Refusal).IsNotNull();
    }

    [Test]
    public async Task SharedAdapterHost_AnApplicationOrAPoolMayNotJoinIt()
    {
        Workloads("acme", Adapter($"adapter.{Domain}"));

        await Assert.That((await Check("beta", App($"adapter.{Domain}"))).Refusal).IsNotNull();
        await Assert.That((await Check("beta", Pool($"adapter.{Domain}"))).Refusal).IsNotNull();
    }

    [Test]
    public async Task AnAdapterMayNotJoinAnotherTenantsApplicationHost()
    {
        Workloads("acme", App("shop.example.test"));

        await Assert.That((await Check("beta", Adapter("shop.example.test"))).Refusal).IsNotNull();
    }

    // ---- failing closed ---------------------------------------------------------------------------------------------

    [Test]
    public async Task UnreadableOtherTenant_IsUnverifiable_NotARefusal_AndNamesNobody()
    {
        _repository.GetWorkloadsAsync("acme").ThrowsAsync(new InvalidOperationException("down"));

        var check = await Check("beta", App("shop.example.test"));

        await Assert.That(check.Refusal).IsNull();
        await Assert.That(check.Unverifiable).IsNotNull();
        await Assert.That(check.Unverifiable!).DoesNotContain("acme");
    }

    // ---- AB#10305 follow-up (Teiresias and review app on #142) -------------------------------------------------

    [Test]
    public async Task FreeSharedAdapterHost_IsForAdaptersOnly()
    {
        // No adapter is active on the host yet (a new cluster): a non-adapter still may not take it.
        await Assert.That((await Check("beta", App($"adapter.{Domain}"))).Refusal).IsNotNull();
        await Assert.That((await Check("beta", Pool($"adapter.{Domain}"))).Refusal).IsNotNull();
        await Assert.That((await Check("beta", Adapter($"adapter.{Domain}"))).Refusal).IsNull();
    }

    [Test]
    [Arguments("ingress.hosts[0].paths[0].path", "/acme")]
    [Arguments("tenantId", "acme")]
    public async Task AdapterOnTheSharedHost_SettingItsIngressPathOrTenantId_IsRefused(string path, string value)
    {
        var adapter = WithValue(Adapter($"adapter.{Domain}"), path, value);

        await Assert.That((await Check("beta", adapter)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("tenantId: acme\n")]
    [Arguments("ingress:\n  hosts:\n    - paths:\n        - path: /acme\n")]
    public async Task AdapterOnTheSharedHost_SettingItsIngressPathOrTenantIdInValuesYaml_IsRefused(string valuesYaml)
    {
        var adapter = Adapter($"adapter.{Domain}");
        adapter.ValuesYaml = valuesYaml;

        await Assert.That((await Check("beta", adapter)).Refusal).IsNotNull();
    }

    [Test]
    public async Task IngressPathOverride_OnADedicatedHost_IsNoHost()
    {
        // Only the last path segment decides: a path or pathType override is not read as a host.
        var app = App("beta-app.example.test");
        app.Values = new AttributeRecordValueList<RtValueOverrideRecord>
        {
            new RtValueOverrideRecord { Path = "ingress.hosts[0].paths[0].path", Value = "/api", IsSecret = false },
            new RtValueOverrideRecord { Path = "ingress.hosts[0].paths[0].pathType", Value = "Prefix", IsSecret = false }
        };
        Workloads("acme", WithValue(App("acme-app.example.test"), "ingress.hosts[0].paths[0].pathType", "Prefix"));

        await Assert.That(await Check("beta", app)).IsEqualTo(HostnameClaimCheck.Allowed);
    }

    [Test]
    [Arguments("ingress.hosts[0]", "data-acme.prod-1.octo-mesh.com")]
    [Arguments("ingress.hosts[0].host", "data-acme.prod-1.octo-mesh.com")]
    public async Task IngressHostOverride_ByLastSegment_IsStillRead(string path, string value)
    {
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), path, value))).Refusal)
            .IsNotNull();
    }

    [Test]
    public async Task UnresolvablePlaceholder_InAHostValue_FailsClosed()
    {
        var app = WithValue(App("beta-app.example.test"), "publicUri", "https://data-acme.{{domain.nope}}");

        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();

        var yaml = App("beta-app.example.test");
        yaml.ValuesYaml = "publicUri: https://x.{{domain.nope}}\n";
        await Assert.That((await Check("beta", yaml)).Refusal).IsNotNull();
    }

    [Test]
    public async Task OversizedOrDeeplyNestedValuesYaml_FailsClosed_AndAnotherTenantsCannotAbortTheCheck()
    {
        var deep = App("beta-app.example.test");
        deep.ValuesYaml = new string('[', 100) + new string(']', 100);
        await Assert.That((await Check("beta", deep)).Refusal).IsNotNull();

        var large = App("beta-app.example.test");
        large.ValuesYaml = "a: " + new string('x', WorkloadHostnameClaims.MaxValuesYamlLength) + "\n";
        await Assert.That((await Check("beta", large)).Refusal).IsNotNull();

        // Another tenant's undeployed workload with a hostile ValuesYaml is neither parsed into a tree nor fatal.
        var hostile = App(null, RtDeploymentStateEnum.Undeployed);
        hostile.ValuesYaml = new string('[', 100_000);
        Workloads("acme", hostile);
        await Assert.That(await Check("beta", App("beta-app.example.test"))).IsEqualTo(HostnameClaimCheck.Allowed);
    }

    [Test]
    [Arguments("ingress.hosts[0].paths[0].path", "path")]
    [Arguments("ingress.hosts[0]", "hosts[0]")]
    [Arguments("ingress.extraRules.x[\\.host", "host")]
    public async Task LastPathSegment_SplitsOnEveryDotLikeTheOperator(string path, string expected)
    {
        await Assert.That(WorkloadHostnameClaims.LastPathSegment(path)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("ingress: [ {")]
    [Arguments("deep")]
    public async Task AnotherTenantsUnreadableValuesYaml_KeepsItsHostnameClaim(string valuesYaml)
    {
        // Kassandra round 1 (follow-up): a typo or an oversized ValuesYaml must not make a served host look free.
        var serving = App("shop.example.test");
        serving.ValuesYaml = valuesYaml == "deep" ? new string('[', 100) + new string(']', 100) : valuesYaml;
        Workloads("acme", serving);

        await Assert.That((await Check("beta", App("shop.example.test"))).Refusal).IsNotNull();
    }

    [Test]
    public async Task WorkloadWithoutAnyHost_ClaimsNothing()
    {
        await Assert.That(await Check("beta", App(null))).IsEqualTo(HostnameClaimCheck.Allowed);
    }

    [Test]
    [Arguments("data-acme.prod-1.octo-mesh.com", "acme")]
    [Arguments("data-.prod-1.octo-mesh.com", null)]
    [Arguments("mydata-acme.prod-1.octo-mesh.com", null)]
    [Arguments("data-acme.other.example", null)]
    public async Task ReservedTenant_IsReadFromTheFirstLabelUnderAPlatformDomain(string host, string? tenant)
    {
        await Assert.That(WorkloadHostnameClaims.ReservedTenant(host, [Domain])).IsEqualTo(tenant);
    }

    // ---- scheme-less publicUri: normalised to https://<host> for the check, never weakened -------------------------

    [Test]
    public async Task SchemeLessPublicUri_OwnHost_Passes_LogsAWarning_AndLeavesTheHelmValueUnchanged()
    {
        // An app blueprint seeds publicUri without a scheme; the deploy must pass and Helm get the value as written.
        var app = WithValue(App("accounting.example.test"), "publicUri", "accounting.example.test");

        var check = await Check("beta", app);

        await Assert.That(check).IsEqualTo(HostnameClaimCheck.Allowed);
        await Assert.That(app.Values!.Single().Value).IsEqualTo("accounting.example.test");
        var warning = _logger.Entries.Single(e => e.Level == LogLevel.Warning);
        await Assert.That(warning.Message).Contains("[beta]");
        await Assert.That(warning.Message).Contains(app.RtId.ToString());
        await Assert.That(warning.Message).Contains("'accounting.example.test' has no scheme");
    }

    [Test]
    [Arguments("publicUri: accounting.example.test\n")]
    [Arguments("publicUri: accounting.example.test/\n")]
    public async Task SchemeLessPublicUri_InValuesYaml_IsReadAsThatHost(string valuesYaml)
    {
        var app = App(null);
        app.ValuesYaml = valuesYaml;
        var stored = app.ValuesYaml;

        await Assert.That(await Check("beta", app)).IsEqualTo(HostnameClaimCheck.Allowed);
        await Assert.That(app.ValuesYaml).IsEqualTo(stored);
        await Assert.That(_logger.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    public async Task SchemeLessPublicUri_OwnReservedDataHost_Passes()
    {
        var app = WithValue(App(null), "publicUri", "data-beta.{{domain.default}}");

        await Assert.That(await Check("beta", app)).IsEqualTo(HostnameClaimCheck.Allowed);
    }

    [Test]
    public async Task SchemeLessPublicUri_OnAHostAnotherTenantServes_IsRefused_WithoutNamingIt()
    {
        Workloads("acme", App("accounting.example.test"));

        var check = await Check("beta", WithValue(App(null), "publicUri", "accounting.example.test"));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
        await Assert.That(check.Refusal).DoesNotContain("acme");

        var yaml = await Check("beta", YamlPublicUri("accounting.example.test"));
        await Assert.That(yaml.Refusal).IsNotNull();
        await Assert.That(yaml.Refusal!).Contains("another tenant");
        await Assert.That(yaml.Refusal).DoesNotContain("acme");
        await Assert.That(_logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("has no scheme")))
            .IsFalse();
    }

    [Test]
    public async Task SchemeLessPublicUri_OfAnotherTenant_CountsAsItsClaim()
    {
        // Before the follow-up such a value was refused at its own deploy but read as no claim at all.
        Workloads("acme", WithValue(App(null), "publicUri", "accounting.example.test"));

        await Assert.That((await Check("beta", App("accounting.example.test"))).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("data-acme.prod-1.octo-mesh.com")]
    [Arguments("data-acme.{{domain.default}}")]
    public async Task SchemeLessPublicUri_ReservedDataHostOfAnotherTenant_IsRefused(string publicUri)
    {
        var check = await Check("beta", WithValue(App(null), "publicUri", publicUri));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("reserved");

        var yaml = await Check("beta", YamlPublicUri(publicUri));
        await Assert.That(yaml.Refusal).IsNotNull();
        await Assert.That(yaml.Refusal!).Contains("reserved");
    }

    [Test]
    [Arguments("http://beta-app.example.test")]
    [Arguments("HTTPS://beta-app.example.test")]
    [Arguments("ftp://beta-app.example.test")]
    [Arguments("user@beta-app.example.test")]
    [Arguments("user:pw@beta-app.example.test")]
    [Arguments("beta-app.example.test/path")]
    [Arguments("beta-app.example.test:8443")]
    [Arguments("beta-app.example.test?x=1")]
    [Arguments("beta-app.example.test#x")]
    [Arguments("beta app.example.test")]
    [Arguments("bad_host!.example.test")]
    [Arguments("beta-app..example.test")]
    [Arguments("//beta-app.example.test")]
    [Arguments("*.prod-1.octo-mesh.com")]
    [Arguments("null")]
    [Arguments("true")]
    [Arguments("123")]
    public async Task SchemeLessPublicUri_WithASchemeUserinfoPathPortOrUnparsable_IsRefused(string publicUri)
    {
        await Assert.That((await Check("beta", WithValue(App(null), "publicUri", publicUri))).Refusal).IsNotNull();

        var app = App(null);
        app.ValuesYaml = $"publicUri: \"{publicUri}\"\n";
        await Assert.That((await Check("beta", app)).Refusal).IsNotNull();

        // Unquoted, so YAML reads null, true and 123 as no string.
        var plain = App(null);
        plain.ValuesYaml = $"publicUri: {publicUri}\n";
        await Assert.That((await Check("beta", plain)).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("DATA-ACME.PROD-1.OCTO-MESH.COM")]
    [Arguments("data-acme.prod-1.octo-mesh.com.")]
    [Arguments(" Data-Acme.Prod-1.Octo-Mesh.Com ")]
    public async Task SchemeLessPublicUri_VariantSpellingOfAReservedHost_BehavesLikeTheNormalisedHost(string publicUri)
    {
        await Assert.That((await Check("beta", WithValue(App(null), "publicUri", publicUri))).Refusal).IsNotNull();
        await Assert.That(await Check("acme", WithValue(App(null), "publicUri", publicUri)))
            .IsEqualTo(HostnameClaimCheck.Allowed);
        await Assert.That((await Check("beta", YamlPublicUri(publicUri))).Refusal).IsNotNull();
        await Assert.That(await Check("acme", YamlPublicUri(publicUri))).IsEqualTo(HostnameClaimCheck.Allowed);
    }

    [Test]
    [Arguments("SHOP.bücher.example")]
    [Arguments("shop.xn--bcher-kva.example.")]
    public async Task SchemeLessPublicUri_VariantSpellingOfAServedHost_BehavesLikeTheNormalisedHost(string publicUri)
    {
        Workloads("acme", App("shop.bücher.example"));

        await Assert.That((await Check("beta", WithValue(App(null), "publicUri", publicUri))).Refusal).IsNotNull();
        await Assert.That(await Check("acme", WithValue(App(null), "publicUri", publicUri)))
            .IsEqualTo(HostnameClaimCheck.Allowed);
        await Assert.That((await Check("beta", YamlPublicUri(publicUri))).Refusal).IsNotNull();
        await Assert.That(await Check("acme", YamlPublicUri(publicUri))).IsEqualTo(HostnameClaimCheck.Allowed);
    }

    [Test]
    [Arguments("beta-app.example.test", "beta-app.example.test")]
    [Arguments(" beta-app.example.test/ ", "beta-app.example.test")]
    [Arguments("https://beta-app.example.test", null)]
    [Arguments("http://beta-app.example.test", null)]
    [Arguments("user@beta-app.example.test", null)]
    [Arguments("beta-app.example.test:443", null)]
    [Arguments("beta-app.example.test/x", null)]
    [Arguments("/", null)]
    [Arguments("localhost", null)]
    [Arguments("true", null)]
    public async Task HostOfSchemeLessPublicUri_ReadsOnlyABareHost(string value, string? host)
    {
        await Assert.That(WorkloadHostnameClaims.HostOfSchemeLessPublicUri(value)).IsEqualTo(host);
    }

    // ---- per-adapter-type shared hosts adapter-<type>.<platform domain>: reserved like adapter.<domain> ----------

    [Test]
    [Arguments("adapter-finapi.{{domain.default}}")]
    [Arguments("adapter-eda.prod-1.octo-mesh.com")]
    [Arguments("ADAPTER-EDA.prod-1.octo-mesh.com.")]
    public async Task AdapterTypeHost_AdaptersOfSeveralTenants_Pass(string hostname)
    {
        Workloads("acme", Adapter($"adapter-finapi.{Domain}"), Adapter($"adapter-eda.{Domain}"));

        await Assert.That(await Check("beta", Adapter(hostname))).IsEqualTo(HostnameClaimCheck.Allowed);
    }

    [Test]
    [Arguments("adapter-eda.{{domain.DEFAULT}}", "adapter-eda.{{domain.default}}")]
    [Arguments("adapter-eda.{{domain.default}}", "ADAPTER-EDA.{{DOMAIN.DEFAULT}}")]
    [Arguments("adapter-eda.{{domain.DEFAULT}}", "adapter-eda.prod-1.octo-mesh.com")]
    public async Task AdapterTypeHost_IsDecidedOnTheResolvedHost_WhateverThePlaceholderSpelling(string stored,
        string deploying)
    {
        // Blueprints write the placeholder in both cases; the rule works on the resolved, normalised host.
        Workloads("acme", Adapter(stored));

        using var multiple = Assert.Multiple();
        await Assert.That(await Check("beta", Adapter(deploying))).IsEqualTo(HostnameClaimCheck.Allowed);
        await Assert.That((await Check("beta", App(deploying))).Refusal).IsNotNull();
    }

    [Test]
    public async Task AdapterTypeHost_AnApplicationOrAPoolMayNotJoinAdapters()
    {
        Workloads("acme", Adapter($"adapter-finapi.{Domain}"));

        await Assert.That((await Check("beta", App($"adapter-finapi.{Domain}"))).Refusal).IsNotNull();
        await Assert.That((await Check("beta", Pool($"adapter-finapi.{Domain}"))).Refusal).IsNotNull();
    }

    [Test]
    public async Task FreeAdapterTypeHost_IsForAdaptersOnly()
    {
        // No application host can be named adapter-<something> under a platform domain, so none can be joined.
        await Assert.That((await Check("beta", App($"adapter-shop.{Domain}"))).Refusal).IsNotNull();
        await Assert.That((await Check("beta", Pool($"adapter-shop.{Domain}"))).Refusal).IsNotNull();
        await Assert.That((await Check("beta", Adapter($"adapter-shop.{Domain}"))).Refusal).IsNull();
    }

    [Test]
    [Arguments(RtDeploymentStateEnum.Deployed)]
    [Arguments(RtDeploymentStateEnum.Pending)]
    [Arguments(RtDeploymentStateEnum.Error)]
    [Arguments(RtDeploymentStateEnum.Undeployed)]
    public async Task AdapterTypeHost_AnotherTenantsApplication_DoesNotStopTheAdapters(RtDeploymentStateEnum state)
    {
        // A written active state on an application must not take the shared host from every tenant's adapters.
        Workloads("acme", App($"adapter-finapi.{Domain}", state));

        await Assert.That((await Check("beta", Adapter($"adapter-finapi.{Domain}"))).Refusal).IsNull();
    }

    [Test]
    public async Task AdapterTypeHost_ApplicationsOfTwoTenants_AreRefused()
    {
        Workloads("acme", App($"adapter-finapi.{Domain}"));

        await Assert.That((await Check("beta", App($"adapter-finapi.{Domain}"))).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("adapter-finapi.example.test")]
    [Arguments("adapter-finapi.sub.prod-1.octo-mesh.com")]
    [Arguments("adapterfinapi.prod-1.octo-mesh.com")]
    [Arguments("finapi-adapter.prod-1.octo-mesh.com")]
    [Arguments("x-adapter-finapi.prod-1.octo-mesh.com")]
    public async Task AdaptersOfTwoTenants_OnAHostOutsideThePattern_AreStillRefused(string hostname)
    {
        Workloads("acme", Adapter(hostname));

        await Assert.That((await Check("beta", Adapter(hostname))).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("adapter-finapi.example.test")]
    [Arguments("finapi-adapter.prod-1.octo-mesh.com")]
    public async Task ApplicationOnAHostOutsideThePattern_KeepsTheOneTenantRule(string hostname)
    {
        await Assert.That(await Check("beta", App(hostname))).IsEqualTo(HostnameClaimCheck.Allowed);

        Workloads("acme", App(hostname));
        await Assert.That((await Check("beta", Adapter(hostname))).Refusal).IsNotNull();
    }

    [Test]
    [Arguments("adapter-finapi.prod-1.octo-mesh.com", true)]
    [Arguments("adapter-eda.prod-1.octo-mesh.com", true)]
    [Arguments("adapter-a.prod-1.octo-mesh.com", true)]
    [Arguments("adapter.prod-1.octo-mesh.com", false)]
    [Arguments("adapter-.prod-1.octo-mesh.com", false)]
    [Arguments("adapter-finapi.example.test", false)]
    [Arguments("adapter-finapi.sub.prod-1.octo-mesh.com", false)]
    [Arguments("adapterx.prod-1.octo-mesh.com", false)]
    [Arguments("data-adapter-x.prod-1.octo-mesh.com", false)]
    public async Task IsAdapterTypeHost_MatchesOnlyAdapterDashTypeUnderAPlatformDomain(string host, bool expected)
    {
        await Assert.That(WorkloadHostnameClaims.IsAdapterTypeHost(host, [Domain])).IsEqualTo(expected);
    }

    [Test]
    [Arguments("adapter.prod-1.octo-mesh.com", true)]
    [Arguments("adapter-finapi.prod-1.octo-mesh.com", true)]
    [Arguments("finapi-adapter.prod-1.octo-mesh.com", false)]
    [Arguments("adapter.example.test", false)]
    public async Task IsSharedAdapterHost_CoversThePlatformAndThePerTypeHosts(string host, bool expected)
    {
        await Assert.That(WorkloadHostnameClaims.IsSharedAdapterHost(host, [Domain])).IsEqualTo(expected);
    }

    [Test]
    [Arguments("ingress.hosts[0].paths[0].path", "/acme")]
    [Arguments("tenantId", "acme")]
    public async Task AdapterOnAnAdapterTypeHost_SettingItsIngressPathOrTenantId_IsRefused_AlsoWhenAlone(string path,
        string value)
    {
        // A path set while alone (another tenant's, or a catch-all) would take that tenant's requests once it joins.
        var adapter = WithValue(Adapter($"adapter-finapi.{Domain}"), path, value);

        await Assert.That((await Check("beta", adapter)).Refusal).IsNotNull();
    }

    [Test]
    public async Task AdapterOnAnAdapterTypeHost_SettingItsIngressPathInValuesYaml_IsRefused()
    {
        var adapter = Adapter($"adapter-eda.{Domain}");
        adapter.ValuesYaml = "ingress:\n  hosts:\n    - paths:\n        - path: /\n";

        await Assert.That((await Check("beta", adapter)).Refusal).IsNotNull();
    }

    // ---- AB#11834: host sources below the top level (Tyr's frozen abuse cases) ---------------------------------------
    // Invariant: a workload never serves a host it does not hold; every host source the platform charts render is read
    // at any depth and claimed, and every other key that holds a host is refused. Each case in ValuesYaml and in Values.

    private const string Foreign = "data-acme." + Domain;

    private static RtApplication Yaml(string? hostname, string valuesYaml)
    {
        var app = App(hostname);
        app.ValuesYaml = valuesYaml;
        return app;
    }

    [Test]
    [Arguments("ai:\n  publicUri: https://" + Foreign + "\n  ingress:\n    enabled: true\n")]
    [Arguments("ai:\n  publicUri: https://" + Foreign + "\n")]
    [Arguments("mcp:\n  publicUri: https://" + Foreign + "\n  ingress:\n    enabled: true\n")]
    [Arguments("services:\n  identity:\n    publicUri: https://" + Foreign + "\n")]
    [Arguments("services:\n  studio:\n    publicUri: " + Foreign + "\n")]
    public async Task NestedPublicUri_OnAForeignHost_InValuesYaml_IsRefused(string valuesYaml)
    {
        var check = await Check("beta", Yaml("beta-app.example.test", valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("reserved");
    }

    [Test]
    [Arguments("ai.publicUri")]
    [Arguments("mcp.publicUri")]
    [Arguments("services.identity.publicUri")]
    [Arguments("services.platformServices.publicUri")]
    public async Task NestedPublicUri_OnAForeignHost_ByOverridePath_IsRefused(string path)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), path, "https://" + Foreign));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("reserved");
    }

    [Test]
    [Arguments("ai:\n  publicUri: https://shop.example.test\n  ingress:\n    enabled: true\n")]
    [Arguments("mcp:\n  ingress:\n    enabled: true\n    tlsExtra:\n      - hosts: [shop.example.test]\n")]
    [Arguments("services:\n  bot:\n    publicUri: https://shop.example.test\n")]
    public async Task NestedHostOfAnotherTenant_CountsAsItsClaim(string acmeValuesYaml)
    {
        Workloads("acme", Yaml(null, acmeValuesYaml));

        var check = await Check("beta", App("shop.example.test"));
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
    }

    [Test]
    [Arguments("worker:\n  tenants:\n    - id: beta\n  previewIngress:\n    enabled: true\n    domain: " + Domain + "\n")]
    [Arguments("worker:\n  previewIngress:\n    domain: preview.example.test\n")]
    [Arguments("worker:\n  previewIngress:\n    enabled: true\n")]
    public async Task PreviewIngress_InValuesYaml_IsRefused(string valuesYaml)
    {
        var check = await Check("beta", Yaml("beta-app.example.test", valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("previewIngress");
    }

    [Test]
    [Arguments("worker.previewIngress.domain", Domain)]
    [Arguments("worker.previewIngress.enabled", "true")]
    [Arguments("worker.previewIngress.domain", "")]
    public async Task PreviewIngress_ByOverridePath_IsRefused(string path, string value)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), path, value));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("previewIngress");
    }

    [Test]
    [Arguments("worker:\n  tailscale:\n    enabled: true\n    hostnamePattern: octo-worker-acme\n")]
    [Arguments("worker:\n  tailscale:\n    hostname: octo-worker-acme\n")]
    [Arguments("worker:\n  tenants:\n    - id: beta\n      tailscaleHostname: octo-worker-acme\n")]
    [Arguments("agent:\n  tailscale:\n    hostname: \"victim\"\n")]
    public async Task TailscaleHostname_InValuesYaml_IsRefused(string valuesYaml)
    {
        var check = await Check("beta", Yaml("beta-app.example.test", valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("does not read");
    }

    [Test]
    [Arguments("worker.tailscale.hostnamePattern")]
    [Arguments("worker.tailscale.hostname")]
    [Arguments("worker.tenants[0].tailscaleHostname")]
    public async Task TailscaleHostname_ByOverridePath_IsRefused(string path)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), path, "octo-worker-acme"));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("does not read");
    }

    [Test]
    [Arguments("worker:\n  tenants:\n    - id: acme\n")]
    [Arguments("worker:\n  tenants:\n    - id: beta\n    - id: acme\n")]
    [Arguments("worker:\n  tenants:\n    - resources: {}\n")]
    public async Task TenantList_NamingAnotherTenant_InValuesYaml_IsRefused(string valuesYaml)
    {
        var check = await Check("beta", Yaml("beta-app.example.test", valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
    }

    [Test]
    [Arguments("acme")]
    [Arguments("beta.evil")]
    public async Task TenantList_NamingAnotherTenant_ByOverridePath_IsRefused(string id)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), "worker.tenants[0].id", id));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
    }

    // Frozen case 2 in the mapping form (Ariadne, run 10): a chart's range over worker.tenants reads the id of every map
    // value, and the operator splits override paths on every dot, so worker.tenants.x.id builds that mapping.
    [Test]
    [Arguments("worker:\n  tenants:\n    x:\n      id: acme\n")]
    [Arguments("worker:\n  tenants:\n    beta:\n      id: beta\n    x:\n      id: acme\n")]
    [Arguments("worker:\n  tenants:\n    x:\n      resources: {}\n")]
    [Arguments("worker:\n  tenants:\n    x: acme\n")]
    public async Task TenantMap_NamingAnotherTenant_InValuesYaml_IsRefused(string valuesYaml)
    {
        var check = await Check("beta", Yaml("beta-app.example.test", valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
    }

    [Test]
    [Arguments("worker.tenants.x.id", "acme")]
    [Arguments("worker.tenants.beta.id", "acme")]
    [Arguments("worker.tenants.id", "acme")]
    public async Task TenantMap_NamingAnotherTenant_ByDottedOverridePath_IsRefused(string path, string id)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), path, id));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
    }

    [Test]
    public async Task TenantMap_OfTheOwnTenant_IsAllowed()
    {
        await Assert.That((await Check("beta", Yaml("beta-app.example.test", "worker:\n  tenants:\n    x:\n      id: beta\n")))
            .Refusal).IsNull();
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), "worker.tenants.x.id", "beta")))
            .Refusal).IsNull();
    }

    [Test]
    public async Task TenantMap_InTheList_AndInTheOverride_EachFormIsChecked()
    {
        // The override map replaces the ValuesYaml list in Helm's merge: each form is checked on its own.
        var app = WithValue(Yaml("beta-app.example.test", "worker:\n  tenants:\n    - id: beta\n"), "worker.tenants.x.id",
            "acme");

        var check = await Check("beta", app);
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
    }

    [Test]
    public async Task TenantList_OfTheOwnTenant_IsAllowed()
    {
        await Assert.That((await Check("beta", Yaml("beta-app.example.test", "worker:\n  tenants:\n    - id: beta\n"))).Refusal)
            .IsNull();
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), "worker.tenants[0].id", "beta")))
            .Refusal).IsNull();
    }

    [Test]
    [Arguments("worker:\n  previewIngress:\n    extraAnnotations:\n      nginx.ingress.kubernetes.io/server-alias: shop.example.test\n")]
    [Arguments("worker:\n  extraAnnotations:\n    nginx.ingress.kubernetes.io/server-snippet: \"server_name shop.example.test;\"\n")]
    [Arguments("a:\n  b:\n    - c:\n        nginx.ingress.kubernetes.io/configuration-snippet: x\n")]
    [Arguments("podAnnotations:\n  nginx.ingress.kubernetes.io/server-alias: shop.example.test\n")]
    public async Task ServerAliasOrSnippet_AtAnyDepth_InValuesYaml_IsRefused(string valuesYaml)
    {
        var check = await Check("beta", Yaml("beta-app.example.test", valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
    }

    [Test]
    [Arguments("worker.previewIngress.extraAnnotations.nginx\\.ingress\\.kubernetes\\.io/server-alias")]
    [Arguments("worker.extraAnnotations.nginx\\.ingress\\.kubernetes\\.io/server-snippet")]
    [Arguments("ai.ingress.annotations.nginx\\.ingress\\.kubernetes\\.io/configuration-snippet")]
    [Arguments("mcp.ingress.annotations.traefik\\.ingress\\.kubernetes\\.io/router\\.priority")]
    public async Task ServerAliasOrSnippet_AtAnyDepth_ByOverridePath_IsRefused(string path)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), path, "shop.example.test"));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("server configuration");
    }

    [Test]
    [Arguments("app:\n  customHost: " + Foreign + "\n")]
    [Arguments("serviceDefaults:\n  domain: example.test\n")]
    [Arguments("routing:\n  domains:\n    shop: shop.example.test\n")]
    [Arguments("frontend:\n  hostname: \"https://shop.example.test/\"\n")]
    [Arguments("virtualHosts:\n  - shop.example.test\n")]
    public async Task UnknownKeyHoldingAHost_InValuesYaml_IsRefused(string valuesYaml)
    {
        var check = await Check("beta", Yaml("beta-app.example.test", valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("does not read");
    }

    [Test]
    [Arguments("app.customHost", Foreign)]
    [Arguments("serviceDefaults.domain", "example.test")]
    [Arguments("frontend.hostname", "https://shop.example.test")]
    [Arguments("virtualHosts[0]", "shop.example.test")]
    public async Task UnknownKeyHoldingAHost_ByOverridePath_IsRefused(string path, string value)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), path, value));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("does not read");
    }

    // Frozen case 4 by value (Ariadne, run 10): a key whose name says nothing about hosts (fqdn, app.publicUrl) that holds
    // a public host or URL is refused, unless the workload claims the host itself or it is a shared platform host.
    [Test]
    [Arguments("fqdn: shop.example.test\n")]
    [Arguments("app:\n  publicUrl: https://shop.example.test/\n")]
    [Arguments("app:\n  publicUrl: https://" + Foreign + "\n")]
    [Arguments("site:\n  vhost: \"shop.example.test:443\"\n")]
    [Arguments("aliases:\n  - shop.example.test\n")]
    [Arguments("app:\n  url: wss://user@shop.example.test/socket\n")]
    [Arguments("app:\n  url: https://acme-adapter." + Domain + "\n")]
    [Arguments("app:\n  url: https://bücher.example.test\n")]
    public async Task UnknownKeyHoldingAPublicHost_ByValue_InValuesYaml_IsRefused(string valuesYaml)
    {
        var check = await Check("beta", Yaml("beta-app.example.test", valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("does not read");
    }

    [Test]
    [Arguments("fqdn", "shop.example.test")]
    [Arguments("app.publicUrl", "https://shop.example.test")]
    [Arguments("app.publicUrl", "https://data-acme.{{domain.default}}")]
    [Arguments("aliases[0]", "shop.example.test")]
    public async Task UnknownKeyHoldingAPublicHost_ByValue_ByOverridePath_IsRefused(string path, string value)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), path, value));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("does not read");
    }

    [Test]
    [Arguments("app:\n  publicUrl: https://beta-app.example.test/\n")]
    [Arguments("app:\n  url: https://data-beta." + Domain + "\n")]
    [Arguments("app:\n  url: https://beta-adapter." + Domain + "\n")]
    [Arguments("image:\n  repository: registry.example.test/octo/app\n  tag: 1.2.3\n")]
    [Arguments("contactEmail: admin@example.test\nsender: ops@example.test\n")]
    [Arguments("config:\n  configFile: settings.json\n  mountPath: /etc/app\n  name: app.config.json\n")]
    [Arguments("version: 3.6.1-beta\nrelease: r3.6.1\nratio: 0.75\nlocale: de-AT\nzone: Europe/Vienna\n")]
    [Arguments("db: mongodb://mongo-0.mongo.octo.svc.cluster.local:27017\ncache: redis:6379\nip: 10.0.0.5\n")]
    [Arguments("note: \"see the guide at shop.example.test\"\n")]
    public async Task ValuesThatNameNoForeignPublicHost_ByValue_AreAllowed(string valuesYaml)
    {
        await Assert.That((await Check("beta", Yaml("beta-app.example.test", valuesYaml))).Refusal).IsNull();
    }

    [Test]
    [Arguments("app.publicUrl", "https://beta-app.example.test")]
    [Arguments("image.repository", "registry.example.test/octo/app")]
    [Arguments("app.url", "https://{{context.tenantid}}-adapter.{{domain.default}}")]
    public async Task OverridesThatNameNoForeignPublicHost_ByValue_AreAllowed(string path, string value)
    {
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), path, value))).Refusal).IsNull();
    }

    // T38 (Tyr on fbcdb0fb, Kassandra finding 4): a secret override is read for value detection too; the refusal
    // does not quote the secret value.
    [Test]
    [Arguments("app.publicUrl", "https://shop.example.test")]
    [Arguments("fqdn", "shop.example.test")]
    [Arguments("app.baseUrl", "https://data-acme." + Domain + "/x")]
    public async Task SecretOverride_HoldingAForeignHost_IsRefused_WithoutQuotingIt(string path, string value)
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), path, value, secret: true));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("secret");
        await Assert.That(check.Refusal!).DoesNotContain(value);
    }

    [Test]
    [Arguments("app.publicUrl", "https://beta-app.example.test")]
    [Arguments("db.password", "s3cr3t-value")]
    public async Task SecretOverride_WithoutAForeignHost_IsAllowed(string path, string value)
    {
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), path, value, secret: true)))
            .Refusal).IsNull();
    }

    // ---- re-scan regression set (AB#11834, Odysseus' CheckAsync run on 7683bc5b, comment 6803028) --------------------
    // The 10 running workloads that head refused; none of them may be refused at its next reconcile. Hosts as stored,
    // no secret values.

    private const string Test2Domain = "test-2.mm.cloud";

    private WorkloadHostnameClaimGuard GuardFor(string domain, IReadOnlyDictionary<string, string>? serviceUrls = null)
    {
        var options = new CommunicationControllerOptions();
        options.Domains["default"] = domain;
        foreach (var (name, url) in serviceUrls ?? new Dictionary<string, string>())
        {
            options.ServiceUrls[name] = url;
        }

        var optionsMonitor = Substitute.For<IOptionsMonitor<CommunicationControllerOptions>>();
        optionsMonitor.CurrentValue.Returns(options);
        return new WorkloadHostnameClaimGuard(_logger, _adapterCache, _repository,
            new WorkloadTemplateResolver(optionsMonitor));
    }

    private const string LandingWebsiteYaml =
        "publicUri: https://www.meshmakers.io\n" +
        "redirectHosts:\n  - cyber.meshmakers.io\n  - accounting.meshmakers.io\n  - energy.meshmakers.io\n" +
        "ingress:\n  annotations:\n    external-dns.alpha.kubernetes.io/cloudflare-proxied: \"true\"\n";

    [Test]
    [Arguments("gerald-demo-1202")]
    [Arguments("reimar-demo-1202")]
    [Arguments("ab9575n8")]
    [Arguments("ab9575u1")]
    [Arguments("ab9575u4")]
    [Arguments("ab9575u5")]
    [Arguments("ab9575u6")]
    [Arguments("ab10572t1")]
    public async Task RescanSet_Test2DataApp_AdminPanelUriOnThePlatformHost_IsAllowed(string tenantId)
    {
        // Blueprint Data App (rtId 68b200000000000000000001, chart octo-mesh-demo-app): adminPanelUri names the platform
        // services host of the cluster, in ValuesYaml and as a Values override.
        var guard = GuardFor(Test2Domain);
        var inYaml = Yaml(null, $"adminPanelUri: https://platform.{Test2Domain}\n");
        var byPath = WithValue(App(null), "adminPanelUri", "https://platform.{{domain.default}}");

        await Assert.That((await guard.CheckAsync(tenantId, inYaml)).Refusal).IsNull();
        await Assert.That((await guard.CheckAsync(tenantId, byPath)).Refusal).IsNull();
    }

    [Test]
    public async Task RescanSet_Test2AiSandboxMeshAdapter_LlmGatewayUrlOnTheAiHost_IsAllowed()
    {
        // Mesh Adapter of tenant ai-sandbox (rtId 670000000000000000000002): llmGatewayUrl names the AI service host.
        var guard = GuardFor(Test2Domain);
        var inYaml = Yaml(null, $"llmGatewayUrl: ai.{Test2Domain}\n");
        var byPath = WithValue(App(null), "llmGatewayUrl", $"ai.{Test2Domain}");

        await Assert.That((await guard.CheckAsync("ai-sandbox", inYaml)).Refusal).IsNull();
        await Assert.That((await guard.CheckAsync("ai-sandbox", byPath)).Refusal).IsNull();
    }

    [Test]
    public async Task RescanSet_Prod1LandingWebsite_RedirectHostsOfTheOwner_AreAllowed_AndCountAsItsClaims()
    {
        // Meshmakers Website of tenant landing on prod-1 (rtId ab0000000000000000000002, chart meshmakers-website).
        var website = Yaml(null, LandingWebsiteYaml);

        await Assert.That((await Check("landing", website)).Refusal).IsNull();

        // The redirect hosts are the website's claims: another tenant cannot take one of them (the same values stored
        // in tenant acme, as the enabled tenants of this fixture are acme and beta).
        Workloads("acme", Yaml(null, LandingWebsiteYaml));
        var check = await Check("beta", App("cyber.meshmakers.io"));
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
    }

    [Test]
    [Arguments("platform")]
    [Arguments("studio")]
    [Arguments("ai")]
    [Arguments("mcp")]
    public async Task PlatformHostLabels_UnderAPlatformDomain_AreAllowedByValue(string label)
    {
        await Assert.That((await Check("beta", Yaml(null, $"app:\n  url: https://{label}.{Domain}/x\n"))).Refusal)
            .IsNull();
    }

    [Test]
    [Arguments("https://platform.example.test")]
    [Arguments("https://ai.example.test")]
    [Arguments("https://studio.shop.example.test")]
    public async Task PlatformHostLabels_OutsideThePlatformDomains_AreRefusedByValue(string url)
    {
        var check = await Check("beta", Yaml(null, $"app:\n  url: {url}\n"));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("does not read");
    }

    [Test]
    public async Task ConfiguredServiceUrlHosts_AreAllowedByValue_OtherHostsOfTheirDomainAreNot()
    {
        // A cluster whose service URLs live outside the platform domain: their hosts are platform hosts.
        var guard = GuardFor(Domain, new Dictionary<string, string>
        {
            ["authority"] = "https://login.platform-services.example.test/",
            ["llmGateway"] = "https://llm.example.test:8443"
        });

        await Assert.That((await guard.CheckAsync("beta",
            Yaml(null, "auth:\n  authorityUrl: https://login.platform-services.example.test/realms/x\n"))).Refusal).IsNull();
        await Assert.That((await guard.CheckAsync("beta",
            WithValue(App(null), "llm.gatewayUrl", "llm.example.test"))).Refusal).IsNull();
        await Assert.That((await guard.CheckAsync("beta",
            Yaml(null, "auth:\n  otherUrl: https://evil.platform-services.example.test\n"))).Refusal).IsNotNull();
    }

    [Test]
    public async Task RedirectHosts_OfAHostAnotherTenantServes_IsRefused()
    {
        Workloads("acme", App("shop.example.test"));

        var inYaml = await Check("beta", Yaml(null, "redirectHosts:\n  - shop.example.test\n"));
        var byPath = await Check("beta", WithValue(App(null), "redirectHosts", "shop.example.test"));

        await Assert.That(inYaml.Refusal).IsNotNull();
        await Assert.That(inYaml.Refusal!).Contains("another tenant");
        await Assert.That(byPath.Refusal).IsNotNull();
        await Assert.That(byPath.Refusal!).Contains("another tenant");
    }

    [Test]
    public async Task RedirectHosts_OfAHostReservedForAnotherTenant_IsRefused()
    {
        await Assert.That((await Check("beta", Yaml(null, $"redirectHosts:\n  - {Foreign}\n"))).Refusal).IsNotNull();
        await Assert.That((await Check("beta", WithValue(App(null), "site.redirectHosts", Foreign))).Refusal)
            .IsNotNull();
    }

    [Test]
    [Arguments("redirectHosts: shop.example.test\n")]
    [Arguments("redirectHosts:\n  - https://shop.example.test\n")]
    [Arguments("redirectHosts:\n  - shop.example.test/x\n")]
    [Arguments("redirectHosts:\n  - \"shop.example.test:443\"\n")]
    [Arguments("redirectHosts:\n  - \"*.example.test\"\n")]
    [Arguments("redirectHosts:\n  - host: shop.example.test\n")]
    [Arguments("redirectHosts:\n  shop: shop.example.test\n")]
    [Arguments("redirectHosts:\n  - redis-0\n")]
    public async Task RedirectHosts_ThatAreNoListOfBareHosts_AreRefused(string valuesYaml)
    {
        var check = await Check("beta", Yaml(null, valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("bare host");
    }

    [Test]
    [Arguments("redirectHosts", "https://shop.example.test")]
    [Arguments("redirectHosts[0]", "")]
    public async Task RedirectHosts_OverrideThatIsNoBareHost_IsRefused(string path, string value)
    {
        var check = await Check("beta", WithValue(App(null), path, value));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("bare host");
    }

    [Test]
    public async Task RedirectHosts_SecretOverride_IsRefused()
    {
        var check = await Check("beta", WithValue(App(null), "redirectHosts", "shop.example.test", secret: true));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("must not be secret");
    }

    [Test]
    [Arguments("redirectHosts: []\n")]
    [Arguments("redirectHosts:\n  - \"\"\n  - beta-shop.example.test\n")]
    [Arguments("redirectHosts: null\n")]
    public async Task RedirectHosts_EmptyOrOwnHosts_AreAllowed(string valuesYaml)
    {
        await Assert.That((await Check("beta", Yaml(null, valuesYaml))).Refusal).IsNull();
    }

    [Test]
    public async Task RedirectHosts_UnderATailscaleSection_StaysRefused()
    {
        await Assert.That((await Check("beta", WithValue(App(null), "tailscale.redirectHosts", "shop.example.test")))
            .Refusal).IsNotNull();
        await Assert.That((await Check("beta", Yaml(null, "tailscale:\n  redirectHosts:\n    - shop.example.test\n")))
            .Refusal).IsNotNull();
    }

    [Test]
    [Arguments("hostNetwork: true\n")]
    [Arguments("database:\n  host: \"mongo.octo.svc.cluster.local:27017\"\n")]
    [Arguments("backend:\n  host: http://10.0.0.5:8080\n  hostPort: 8080\n")]
    [Arguments("cache:\n  hosts: [redis-0, redis-1]\n")]
    [Arguments("ai:\n  sessionTranscripts:\n    tenants:\n      acme:\n        enabled: true\n")]
    [Arguments("ai:\n  publicUri: https://beta-ai.example.test\n  ingress:\n    enabled: true\n")]
    public async Task ValuesThatNameNoServedHost_AreAllowed(string valuesYaml)
    {
        await Assert.That((await Check("beta", Yaml("beta-app.example.test", valuesYaml))).Refusal).IsNull();
    }

    [Test]
    [Arguments("hostNetwork", "false")]
    [Arguments("database.host", "mongo.octo.svc")]
    [Arguments("backend.hostPort", "8080")]
    public async Task OverridesThatNameNoServedHost_AreAllowed(string path, string value)
    {
        await Assert.That((await Check("beta", WithValue(App("beta-app.example.test"), path, value))).Refusal).IsNull();
    }

    [Test]
    [Arguments("ai:\n  ingress:\n    enabled: true\n")]
    [Arguments("mcp:\n  ingress:\n    enabled: fAlse\n")]
    [Arguments("publicUri: https://beta-app.example.test\nai:\n  ingress:\n    enabled: true\n")]
    public async Task NestedIngressSwitchedOn_WithoutAHostOfItsOwn_FailsClosed(string valuesYaml)
    {
        // The top-level Hostname or publicUri does not name the host of ai.ingress: the chart renders ai.publicUri.
        var check = await Check("beta", Yaml("beta-app.example.test", valuesYaml));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("without any host");
    }

    [Test]
    public async Task NestedIngressSwitchedOn_ByOverride_WithoutAHostOfItsOwn_FailsClosed()
    {
        var check = await Check("beta", WithValue(App("beta-app.example.test"), "mcp.ingress.enabled", "true"));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("mcp.ingress.enabled");
    }

    // AB#10485 major (Kassandra round 1): Helm takes only the exact go-yaml v2 spellings as false.
    [Test]
    [Arguments("fAlse")]
    [Arguments("nO")]
    [Arguments("oFF")]
    [Arguments("FaLsE")]
    [Arguments("nULL")]
    public async Task IngressEnabled_CaseVariantOfFalse_CountsAsOn(string spelling)
    {
        var check = await Check("beta", Yaml(null, $"ingress:\n  enabled: {spelling}\n"));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("without any host");
    }

    [Test]
    [Arguments("false")]
    [Arguments("False")]
    [Arguments("FALSE")]
    [Arguments("No")]
    [Arguments("Off")]
    [Arguments("N")]
    [Arguments("Null")]
    public async Task IngressEnabled_ExactFalseSpelling_CountsAsOff(string spelling)
    {
        await Assert.That((await Check("beta", Yaml(null, $"ingress:\n  enabled: {spelling}\n"))).Refusal).IsNull();
    }

    // Regression fixtures from the cluster scan of AB#11834 (Odysseus, comment 6802762): forms running workloads use on
    // staging-1, prod-1, prod-2 and test-2. The new reading must keep accepting them at their next reconcile.
    [Test]
    [Arguments("meshAdapterUri: https://adapter.{{domain.default}}\nedaAdapterUrl: https://adapter-eda.{{domain.default}}\n")]
    [Arguments("finApiAdapterUrl: https://adapter-finapi.prod-1.octo-mesh.com\nmeshAdapterUrl: https://adapter.prod-1.octo-mesh.com\n")]
    [Arguments("config:\n  adapterUrl: https://{{context.tenantid}}-adapter.{{domain.default}}\n")]
    [Arguments("adapterUpstream: \"{tenant}-adapter.prod-1.octo-mesh.com\"\n")]
    [Arguments("assetRepositoryUri: https://assets.{{domain.default}}\nidentityUri: https://connect.{{domain.default}}\nreportingUri: https://reporting.{{domain.default}}\n")]
    [Arguments("privacyUri: https://www.meshmakers.io/privacy\ntermsUri: https://www.meshmakers.io/terms\n")]
    public async Task ScannedAdapterAndPlatformUrls_InEveryTenant_AreAllowed(string valuesYaml)
    {
        // The same values in two tenants: URLs the app calls are no hosts it serves.
        Workloads("acme", Yaml(null, valuesYaml));

        await Assert.That((await Check("beta", Yaml(null, valuesYaml))).Refusal).IsNull();
    }

    [Test]
    [Arguments("meshAdapterUrl", "https://adapter.{{domain.default}}")]
    [Arguments("finApiAdapterUrl", "https://adapter-finapi.prod-1.octo-mesh.com")]
    [Arguments("config.adapterUrl", "https://{{context.tenantid}}-adapter.{{domain.default}}")]
    public async Task ScannedAdapterUrls_ByOverridePath_AreAllowed(string path, string value)
    {
        Workloads("acme", WithValue(App(null), path, value));

        await Assert.That((await Check("beta", WithValue(App(null), path, value))).Refusal).IsNull();
    }

    [Test]
    [Arguments("energy-community.{{domain.default}}")]
    [Arguments("energy.{{domain.default}}")]
    [Arguments("energy-insights.{{domain.default}}")]
    public async Task ScannedFixedAppPublicUri_OfOneTenant_IsAllowed(string host)
    {
        await Assert.That((await Check("beta", Yaml(null, $"publicUri: https://{host}\n"))).Refusal).IsNull();
        await Assert.That((await Check("beta", WithValue(App(null), "publicUri", $"https://{host}"))).Refusal).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TopLevelPublicUri_OfAnotherTenant_KeepsItsExistingOneTenantRule(bool asOverride)
    {
        // Unchanged by AB#11834: a top-level publicUri was already a claim. Two tenants on one fixed app host (the
        // energy-insights case of the scan) stay refused for the later deploy, as before this fix.
        const string host = "energy-insights.{{domain.default}}";
        RtApplication Of() => asOverride
            ? WithValue(App(null), "publicUri", $"https://{host}")
            : Yaml(null, $"publicUri: https://{host}\n");
        Workloads("acme", Of());

        var check = await Check("beta", Of());
        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains("another tenant");
    }

    [Test]
    public async Task ScannedOwnerPrefixedHostname_WithTheSamePublicUri_IsAllowed()
    {
        // prod-1 tenant bernkopf: Hostname and Values publicUri name the same owner-prefixed host.
        var app = WithValue(App("bernkopf-accounting.meshmakers.cloud"), "publicUri",
            "https://bernkopf-accounting.meshmakers.cloud");

        await Assert.That((await Check("bernkopf", app)).Refusal).IsNull();
    }

    private static RtApplication YamlPublicUri(string publicUri)
    {
        var app = App(null);
        app.ValuesYaml = $"publicUri: \"{publicUri}\"\n";
        return app;
    }

    private sealed class ListLogger : ILogger<WorkloadHostnameClaimGuard>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
