using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

// AB#11834 frozen case 4: residual value-detection attacks found by Ariadne (run 13) on 99b102f8 - protocol-relative
// and backslash URLs, comma- and semicolon-separated host lists, and hosts used as mapping keys (also with escaped dots in
// override paths).
// Every case is an attack: tenant beta tries to serve shop.example.test (served by tenant acme) or the reserved
// data-acme host, or an unclaimed foreign host evil.example.com. Each must be refused.
internal class WorkloadHostnameClaimResidualAttackTests
{
    private const string Domain = "prod-1.octo-mesh.com";
    private const string Foreign = "data-acme." + Domain;

    private readonly IAdapterCache _adapterCache = Substitute.For<IAdapterCache>();
    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly WorkloadHostnameClaimGuard _guard;

    public WorkloadHostnameClaimResidualAttackTests()
    {
        _adapterCache.GetEnabledTenantIds().Returns(["acme", "beta"]);
        var acmeApp = new RtApplication { CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId };
        acmeApp.RtId = OctoObjectId.GenerateNewId();
        acmeApp.Name = "a";
        acmeApp.IngressEnabled = true;
        acmeApp.Hostname = "shop.example.test";
        acmeApp.DeploymentState = RtDeploymentStateEnum.Deployed;
        _repository.GetWorkloadsAsync("acme").Returns([acmeApp]);
        _repository.GetWorkloadsAsync("beta").Returns([]);
        var options = new CommunicationControllerOptions();
        options.Domains["default"] = Domain;
        var optionsMonitor = Substitute.For<IOptionsMonitor<CommunicationControllerOptions>>();
        optionsMonitor.CurrentValue.Returns(options);
        _guard = new WorkloadHostnameClaimGuard(Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadHostnameClaimGuard>.Instance, _adapterCache, _repository,
            new WorkloadTemplateResolver(optionsMonitor));
    }

    private static RtApplication App(string? hostname)
    {
        var app = new RtApplication { CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId };
        app.RtId = OctoObjectId.GenerateNewId();
        app.Name = "w";
        app.IngressEnabled = hostname != null;
        app.Hostname = hostname;
        app.DeploymentState = RtDeploymentStateEnum.Deployed;
        return app;
    }

    private async Task Refused(RtApplication app)
    {
        var check = await _guard.CheckAsync("beta", app);
        await Assert.That(check.Refusal ?? check.Unverifiable).IsNotNull();
    }

    private Task Yaml(string yaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = yaml;
        return Refused(app);
    }

    private Task Override(string path, string value)
    {
        var app = App("beta-app.example.test");
        app.Values = new AttributeRecordValueList<RtValueOverrideRecord>
        {
            new RtValueOverrideRecord { Path = path, Value = value, IsSecret = false }
        };
        return Refused(app);
    }

    // ---- protocol-relative //host --------------------------------------------------------------------------------

    [Test]
    [Arguments("app:\n  url: //evil.example.com/path\n")]
    [Arguments("app:\n  url: //shop.example.test/path\n")]
    [Arguments("fqdn: //shop.example.test\n")]
    [Arguments("aliases:\n  - //shop.example.test\n")]
    [Arguments("app:\n  customHost: //shop.example.test/path\n")]
    [Arguments("app:\n  baseUrl: \"//" + Foreign + "/x\"\n")]
    [Arguments("publicUri: //shop.example.test/path\n")]
    [Arguments("ai:\n  publicUri: //" + Foreign + "\n")]
    [Arguments("ingress:\n  hosts:\n    - host: //shop.example.test\n")]
    [Arguments("redirectHosts:\n  - //shop.example.test\n")]
    [Arguments("app:\n  url: \\\\shop.example.test\\path\n")]
    [Arguments("app:\n  url: /\\shop.example.test/path\n")]
    public async Task ProtocolRelative_InValuesYaml_IsRefused(string yaml) => await Yaml(yaml);

    [Test]
    [Arguments("app.url", "//evil.example.com/path")]
    [Arguments("app.url", "//shop.example.test/path")]
    [Arguments("fqdn", "//shop.example.test")]
    [Arguments("aliases[0]", "//shop.example.test")]
    [Arguments("app.customHost", "//shop.example.test/path")]
    [Arguments("app.baseUrl", "//" + Foreign + "/x")]
    [Arguments("publicUri", "//shop.example.test/path")]
    [Arguments("ai.publicUri", "//" + Foreign)]
    [Arguments("ingress.hosts[0].host", "//shop.example.test")]
    [Arguments("redirectHosts[0]", "//shop.example.test")]
    [Arguments("app.url", "//{{domain.default}}")]
    public async Task ProtocolRelative_ByOverride_IsRefused(string path, string value) => await Override(path, value);

    // ---- comma-separated host lists --------------------------------------------------------------------------------

    [Test]
    [Arguments("app:\n  url: beta-app.example.test,shop.example.test\n")]
    [Arguments("app:\n  url: \"https://beta-app.example.test,https://shop.example.test\"\n")]
    [Arguments("app:\n  allowedOrigins: \"https://beta-app.example.test,https://" + Foreign + "\"\n")]
    [Arguments("app:\n  url: shop.example.test,beta-app.example.test\n")]
    [Arguments("app:\n  url: \"beta-app.example.test, shop.example.test\"\n")]
    [Arguments("app:\n  url: \"beta-app.example.test;shop.example.test\"\n")]
    [Arguments("aliases:\n  - beta-app.example.test,shop.example.test\n")]
    [Arguments("fqdn: beta-app.example.test,evil.example.com\n")]
    [Arguments("app:\n  customHost: beta-app.example.test,shop.example.test\n")]
    [Arguments("publicUri: https://beta-app.example.test,shop.example.test\n")]
    [Arguments("ingress:\n  hosts:\n    - host: beta-app.example.test,shop.example.test\n")]
    [Arguments("redirectHosts:\n  - beta-app.example.test,shop.example.test\n")]
    public async Task CommaList_InValuesYaml_IsRefused(string yaml) => await Yaml(yaml);

    [Test]
    [Arguments("app.url", "beta-app.example.test,shop.example.test")]
    [Arguments("app.url", "https://beta-app.example.test,https://shop.example.test")]
    [Arguments("app.allowedOrigins", "https://beta-app.example.test,https://" + Foreign)]
    [Arguments("app.url", "beta-app.example.test, shop.example.test")]
    [Arguments("fqdn", "beta-app.example.test,evil.example.com")]
    [Arguments("aliases[0]", "beta-app.example.test,shop.example.test")]
    [Arguments("app.customHost", "beta-app.example.test,shop.example.test")]
    [Arguments("publicUri", "https://beta-app.example.test,shop.example.test")]
    [Arguments("ingress.hosts[0].host", "beta-app.example.test,shop.example.test")]
    [Arguments("redirectHosts[0]", "beta-app.example.test,shop.example.test")]
    public async Task CommaList_ByOverride_IsRefused(string path, string value) => await Override(path, value);

    // ---- a host as a map key -------------------------------------------------------------------------------------

    [Test]
    [Arguments("shop.example.test: x\n")]
    [Arguments("config:\n  shop.example.test: x\n")]
    [Arguments("app:\n  sites:\n    shop.example.test:\n      upstream: svc\n")]
    [Arguments("a:\n  b:\n    c:\n      shop.example.test: true\n")]
    [Arguments("a:\n  - b:\n      " + Foreign + ": {}\n")]
    [Arguments("app:\n  \"https://shop.example.test\": x\n")]
    [Arguments("ingress:\n  hosts:\n    shop.example.test:\n      paths: [/]\n")]
    [Arguments("ingress:\n  enabled: true\n  hosts:\n    shop.example.test: {}\n")]
    [Arguments("ingress:\n  shop.example.test:\n    paths: [/]\n")]
    [Arguments("ingress:\n  tls:\n    - hosts:\n        shop.example.test: x\n")]
    [Arguments("ingress:\n  rules:\n    shop.example.test:\n      - path: /\n")]
    [Arguments("ai:\n  publicUri: https://beta-app.example.test\n  ingress:\n    enabled: true\n    hosts:\n      shop.example.test: {}\n")]
    [Arguments("mcp:\n  ingress:\n    hosts:\n      " + Foreign + ": {}\n")]
    [Arguments("hosts:\n  shop.example.test: x\n")]
    [Arguments("virtualHosts:\n  shop.example.test: {}\n")]
    [Arguments("redirectHosts:\n  shop.example.test: x\n")]
    // Review app on fbcdb0fb (Kassandra finding 5): hosts in mapping form render hosts items without a 'host',
    // also for the workload's own host.
    [Arguments("ingress:\n  enabled: true\n  hosts:\n    beta-app.example.test:\n      paths: [/]\n")]
    public async Task HostAsMapKey_InValuesYaml_IsRefused(string yaml) => await Yaml(yaml);

    [Test]
    [Arguments("config.shop\\.example\\.test", "x")]
    [Arguments("ingress.hosts.shop\\.example\\.test.paths[0]", "/")]
    [Arguments("ingress.shop\\.example\\.test", "x")]
    [Arguments("a.b.c.shop\\.example\\.test", "true")]
    [Arguments("hosts.shop\\.example\\.test", "x")]
    [Arguments("redirectHosts.shop\\.example\\.test", "x")]
    [Arguments("ingress.hosts.beta-app\\.example\\.test.paths[0]", "/")]
    public async Task HostAsMapKey_ByOverride_IsRefused(string path, string value) => await Override(path, value);

    // ---- legitimate forms stay allowed -----------------------------------------------------------------------------

    private async Task Allowed(RtApplication app)
    {
        var check = await _guard.CheckAsync("beta", app);
        await Assert.That(check.Refusal).IsNull();
        await Assert.That(check.Unverifiable).IsNull();
    }

    [Test]
    [Arguments("app:\n  url: //beta-app.example.test/path\n")]
    [Arguments("app:\n  url: \"https://beta-app.example.test, https://beta-app.example.test/x\"\n")]
    [Arguments("podAnnotations:\n  cert-manager.io/cluster-issuer: letsencrypt\n  app.kubernetes.io/name: w\n")]
    [Arguments("config:\n  files: \"appsettings.json,appsettings.Production.json\"\n")]
    [Arguments("app:\n  greeting: \"Hello, world. See you\"\n")]
    [Arguments("database:\n  url: mongo.octo.svc,mongo-1.octo.svc\n")]
    public async Task LegitimateForms_InValuesYaml_StayAllowed(string yaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = yaml;
        await Allowed(app);
    }

    [Test]
    [Arguments("app.url", "//beta-app.example.test/path")]
    [Arguments("podAnnotations.cert-manager\\.io/cluster-issuer", "letsencrypt")]
    public async Task LegitimateForms_ByOverride_StayAllowed(string path, string value)
    {
        var app = App("beta-app.example.test");
        app.Values = new AttributeRecordValueList<RtValueOverrideRecord>
        {
            new RtValueOverrideRecord { Path = path, Value = value, IsSecret = false }
        };
        await Allowed(app);
    }
}
