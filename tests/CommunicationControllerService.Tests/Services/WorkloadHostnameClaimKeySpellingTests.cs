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

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

// AB#11834, review app round on fbcdb0fb: keys the guard reads spelt another way than Helm reads them (Helm keys are
// case-sensitive), keys that differ only in case or blanks, YAML merge keys, and Tyr's frozen abuse cases without a
// test (T36-T42). His three later residuals (ingress.domain, value-safe subtrees, blank lists) are Known limitations.
// Tenant acme serves shop.example.test and the Energy app host energy-insights.<domain>; tenant beta attacks.
internal class WorkloadHostnameClaimKeySpellingTests
{
    private const string Domain = "prod-1.octo-mesh.com";
    private const string Foreign = "data-acme." + Domain;
    private const string AcmeEnergyHost = "energy-insights." + Domain;

    private readonly IAdapterCache _adapterCache = Substitute.For<IAdapterCache>();
    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly WorkloadHostnameClaimGuard _guard;
    private readonly ListLogger _logger = new();

    public WorkloadHostnameClaimKeySpellingTests()
    {
        _adapterCache.GetEnabledTenantIds().Returns(["acme", "beta"]);
        var acmeShop = App("shop.example.test");
        var acmeEnergy = App(null);
        acmeEnergy.ValuesYaml = $"publicUri: https://{AcmeEnergyHost}\n";
        _repository.GetWorkloadsAsync("acme").Returns([acmeShop, acmeEnergy]);
        _repository.GetWorkloadsAsync("beta").Returns([]);
        var options = new CommunicationControllerOptions();
        options.Domains["default"] = Domain;
        var optionsMonitor = Substitute.For<IOptionsMonitor<CommunicationControllerOptions>>();
        optionsMonitor.CurrentValue.Returns(options);
        _guard = new WorkloadHostnameClaimGuard(_logger, _adapterCache, _repository,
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

    private static RtApplication Yaml(string yaml)
    {
        var app = App("beta-app.example.test");
        app.ValuesYaml = yaml;
        return app;
    }

    private static RtApplication Override(string path, string value, bool secret = false)
    {
        var app = App("beta-app.example.test");
        app.Values = new AttributeRecordValueList<RtValueOverrideRecord>
        {
            new RtValueOverrideRecord { Path = path, Value = value, IsSecret = secret }
        };
        return app;
    }

    private async Task Refused(RtApplication app, string? reason = null)
    {
        var check = await _guard.CheckAsync("beta", app);
        await Assert.That(check.Refusal).IsNotNull();
        if (reason != null)
        {
            await Assert.That(check.Refusal!).Contains(reason);
        }
    }

    private async Task Allowed(RtApplication app)
    {
        var check = await _guard.CheckAsync("beta", app);
        await Assert.That(check.Refusal).IsNull();
        await Assert.That(check.Unverifiable).IsNull();
    }

    // ---- keys spelt another way than the chart reads them (Kassandra 1-3, Teiresias 1) --------------------------------

    [Test]
    [Arguments("ingress:\n  hosts:\n    - Host: beta-app.example.test\n      paths: [{path: /}]\n")]
    [Arguments("ingress:\n  hosts:\n    - \" host\": beta-app.example.test\n")]
    [Arguments("ingress:\n  hosts:\n    - HOST: beta-app.example.test\n")]
    [Arguments("ingress:\n  Enabled: true\n  hosts:\n    - host: beta-app.example.test\n")]
    [Arguments("ingress:\n  Enabled: true\n  className: traefik\n  hosts: []\n")]
    [Arguments("ingress:\n  tls:\n    - Hosts: [beta-app.example.test]\n")]
    [Arguments("Ingress:\n  hosts:\n    - host: shop.example.test\n")]
    [Arguments("PublicUri: https://beta-app.example.test\n")]
    [Arguments("ai:\n  PublicUri: https://beta-app.example.test\n")]
    [Arguments("worker:\n  tenants:\n    - Id: beta\n")]
    [Arguments("worker:\n  tenants:\n    - \"id \": beta\n")]
    [Arguments("worker:\n  tenants:\n    x:\n      ID: beta\n")]
    [Arguments("worker:\n  Tenants:\n    - id: acme\n")]
    [Arguments("RedirectHosts:\n  - beta-app.example.test\n")]
    public async Task MisspeltGuardedKey_InValuesYaml_IsRefused(string yaml) =>
        await Refused(Yaml(yaml), "case-sensitive");

    [Test]
    [Arguments("ingress.hosts[0].Host", "beta-app.example.test")]
    [Arguments("ingress.hosts[0]. host", "beta-app.example.test")]
    [Arguments("ingress.Enabled", "true")]
    [Arguments("ai.ingress.hosts[0].HOST", "beta-app.example.test")]
    [Arguments("worker.tenants[0].Id", "beta")]
    [Arguments("worker.tenants.x.ID", "beta")]
    [Arguments("PublicUri", "https://beta-app.example.test")]
    [Arguments("ai.PublicUri", "https://beta-app.example.test")]
    public async Task MisspeltGuardedKey_ByOverride_IsRefused(string path, string value) =>
        await Refused(Override(path, value), "case-sensitive");

    [Test]
    [Arguments("worker:\n  tenants:\n    - {Id: beta, id: acme}\n")]
    [Arguments("worker:\n  tenants:\n    - {id: beta, Id: acme}\n")]
    [Arguments("worker:\n  tenants:\n    - {\" id\": beta, id: acme}\n")]
    [Arguments("worker:\n  tenants:\n    x: {Id: beta, id: acme}\n")]
    [Arguments("ingress:\n  hosts:\n    - {host: beta-app.example.test, Host: shop.example.test}\n")]
    [Arguments("app:\n  url: https://beta-app.example.test\n  URL: x\n")]
    public async Task KeysDifferingOnlyInCaseOrBlanks_InValuesYaml_AreRefused(string yaml) =>
        await Refused(Yaml(yaml), "differ only in case");

    // ---- T36: YAML merge key hides ingress.enabled -------------------------------------------------------------------

    [Test]
    [Arguments("ingress:\n  <<: {enabled: true}\n")]
    [Arguments("base: &b {enabled: true}\ningress:\n  <<: *b\n")]
    [Arguments("ingress:\n  <<: [{enabled: true}]\n")]
    [Arguments("ingress:\n  enabled: false\n  <<: {hosts: [{host: shop.example.test}]}\n")]
    public async Task MergeKey_InValuesYaml_IsRefused(string yaml) => await Refused(Yaml(yaml), "merge keys");

    [Test]
    [Arguments("ingress.<<.enabled", "true")]
    [Arguments("ai.ingress. <<.hosts[0].host", "shop.example.test")]
    public async Task MergeKey_ByOverride_IsRefused(string path, string value) =>
        await Refused(Override(path, value), "merge key");

    // ---- T37: an Energy app host another tenant serves, named by value ----------------------------------------------

    [Test]
    public async Task EnergyAppHost_ServedByAnotherTenant_ByValue_IsRefused()
    {
        await Refused(Yaml($"app:\n  url: https://{AcmeEnergyHost}\n"), "another tenant");
        await Refused(Override("fqdn", AcmeEnergyHost), "another tenant");
    }

    // T38 (Ariadne on 40f08080, comment 6803351): a secret override naming that host is refused, and neither the
    // refusal nor the log quotes the value or any part of it, the host included; they name the key path only.
    [Test]
    [Arguments("fqdn", AcmeEnergyHost)]
    [Arguments("app.publicUrl", "https://" + AcmeEnergyHost + "/dashboard?tenant=beta")]
    [Arguments("app.callbackUrl", "//" + AcmeEnergyHost)]
    public async Task EnergyAppHost_ServedByAnotherTenant_BySecretValue_IsRefused_WithoutQuotingIt(string path,
        string value)
    {
        var check = await _guard.CheckAsync("beta", Override(path, value, secret: true));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains($"'{path}'");
        await Assert.That(check.Refusal!).Contains("a secret value names a hostname served by another tenant");
        var warnings = _logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
        await Assert.That(warnings.Count).IsEqualTo(1);
        await Assert.That(warnings[0]).Contains($"'{path}'");
        foreach (var text in new[] { check.Refusal!, warnings[0] })
        {
            await Assert.That(text).DoesNotContain(value);
            await Assert.That(text).DoesNotContain(AcmeEnergyHost);
            await Assert.That(text).DoesNotContain("energy-insights");
            await Assert.That(text).DoesNotContain(Domain);
        }
    }

    [Test]
    public async Task EnergyAppHost_ServedByAnotherTenant_ByPlainValue_StillNamesTheHost()
    {
        var check = await _guard.CheckAsync("beta", Override("app.publicUrl", $"https://{AcmeEnergyHost}/x"));

        await Assert.That(check.Refusal).IsNotNull();
        await Assert.That(check.Refusal!).Contains($"'{AcmeEnergyHost}'");
    }

    [Test]
    public async Task EnergyAppHost_NobodyServes_ByValue_StaysAllowed() =>
        await Allowed(Yaml($"app:\n  url: https://energy-community.{Domain}\n"));

    // ---- T39: placeholder host in ValuesYaml --------------------------------------------------------------------------

    [Test]
    [Arguments("app:\n  url: https://data-acme.{{domain.default}}/x\n")]
    [Arguments("site:\n  baseUrl: \"//data-acme.{{domain.default}}\"\n")]
    [Arguments("redirectHosts:\n  - data-acme.{{domain.default}}\n")]
    public async Task PlaceholderForeignHost_InValuesYaml_IsRefused(string yaml) => await Refused(Yaml(yaml));

    // ---- T40: explicit YAML tags ---------------------------------------------------------------------------------------

    [Test]
    [Arguments("ingress:\n  hosts:\n    - host: !!str beta-app.example.test\n")]
    [Arguments("app:\n  url: !!binary c2hvcC5leGFtcGxlLnRlc3Q=\n")]
    [Arguments("? !!str ingress\n: {enabled: true}\n")]
    public async Task ExplicitYamlTag_InValuesYaml_IsRefused(string yaml) => await Refused(Yaml(yaml), "explicit YAML tags");

    // ---- T41: depth limit ----------------------------------------------------------------------------------------------

    [Test]
    public async Task ValuesYaml_NestedPastTheDepthLimit_IsRefused()
    {
        var depth = WorkloadHostnameClaims.MaxValuesYamlDepth + 2;
        var yaml = string.Concat(Enumerable.Range(0, depth).Select(i => new string(' ', i * 2) + $"k{i}:\n")) +
                   new string(' ', depth * 2) + "ingress: {enabled: true}\n";

        await Refused(Yaml(yaml), "nested too deeply");
    }

    [Test]
    public async Task ValuesYaml_JustInsideTheDepthLimit_IsRead()
    {
        // The scan really reads at the limit: a foreign host nested just inside it is still found and refused.
        var depth = WorkloadHostnameClaims.MaxValuesYamlDepth - 2;
        var yaml = string.Concat(Enumerable.Range(0, depth).Select(i => new string(' ', i * 2) + $"k{i}:\n")) +
                   new string(' ', depth * 2) + "url: https://shop.example.test\n";

        await Refused(Yaml(yaml), "shop.example.test");
    }

    // ---- T42: null hosts -----------------------------------------------------------------------------------------------

    [Test]
    [Arguments("ingress:\n  enabled: true\n  hosts:\n    - host: ~\n")]
    [Arguments("ingress:\n  enabled: true\n  hosts:\n    - host: null\n")]
    [Arguments("publicUri: ~\n")]
    [Arguments("ai:\n  publicUri: null\n")]
    [Arguments("mcp:\n  publicUri: Null\n  ingress:\n    enabled: true\n")]
    public async Task NullHost_InValuesYaml_IsRefused(string yaml) => await Refused(Yaml(yaml));

    [Test]
    [Arguments("ingress.hosts[0].host", "null")]
    [Arguments("ingress.hosts[0].host", "~")]
    [Arguments("ai.publicUri", "~")]
    [Arguments("publicUri", "NULL")]
    public async Task NullHost_ByOverride_IsRefused(string path, string value) => await Refused(Override(path, value));

    // ---- legitimate forms stay allowed -----------------------------------------------------------------------------

    [Test]
    [Arguments("ingress:\n  enabled: true\n  hosts:\n    - host: beta-app.example.test\n      paths: [{path: /}]\n  tls:\n    - hosts: [beta-app.example.test]\n      secretName: beta-tls\n")]
    [Arguments("worker:\n  tenants:\n    - id: beta\n")]
    [Arguments("image:\n  name: ghcr.io/meshmakers/app\n  tag: \"1.0\"\n")]
    [Arguments("config:\n  mountPath: /etc/app/settings.json\n  adminEmail: admin@example.test\n")]
    [Arguments("app:\n  greeting: \"Hello world. See you\"\n")]
    [Arguments("features:\n  Enabled: true\n  Id: 7\n")]
    public async Task LegitimateForms_InValuesYaml_StayAllowed(string yaml) => await Allowed(Yaml(yaml));

    [Test]
    [Arguments("ingress.hosts[0].host", "beta-app.example.test")]
    [Arguments("worker.tenants[0].id", "beta")]
    [Arguments("image.repository", "ghcr.io/meshmakers/app")]
    public async Task LegitimateForms_ByOverride_StayAllowed(string path, string value) =>
        await Allowed(Override(path, value));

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
