using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands.Payloads;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     AB#11118: the host client of an agent host workload is a client_credentials client with the single scope
///     octo_agent_host (AB#11225, before: octo_api) and the single role AgentSessionReporter, nobody may act as it; every rotation gives it a fresh secret; a revoke leaves
///     it no grant type and no scope, so the token endpoint issues nothing for it. Literals on purpose: the identity
///     side and the AI service's enrolment check rely on them.
/// </summary>
internal class AgentHostClientProvisioningServiceTests
{
    private const string TenantId = "tenantId";
    private static readonly OctoObjectId WorkloadRtId = OctoObjectId.GenerateNewId();

    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();

    private readonly ICommandClient<CreateIdentityDataCommandRequest> _commandClient =
        Substitute.For<ICommandClient<CreateIdentityDataCommandRequest>>();

    private readonly AgentHostClientProvisioningService _sut;

    public AgentHostClientProvisioningServiceTests()
    {
        ArrangeIdentity(CreateIdentityDataResult.Success);
        ArrangeRoles(Role("TenantAdministrator"), Role("AgentSessionReporter"));
        ArrangeApiScopes(ApiScope("octo_api"), ApiScope("octo_agent_host"));
        _repository.GetClientsByIdPrefixAsync(TenantId, Arg.Any<string>()).Returns(Array.Empty<RtEntity>());
        var services = new ServiceCollection();
        services.AddSingleton(_commandClient);
        _sut = new AgentHostClientProvisioningService(_repository, services.BuildServiceProvider(),
            Options.Create(new CommunicationControllerOptions { PublicUrl = "https://communication.example.com" }));
    }

    private void ArrangeIdentity(CreateIdentityDataResult result)
    {
        _commandClient
            .GetResponse<EnumCommandResponse<CreateIdentityDataResult>>(Arg.Any<CreateIdentityDataCommandRequest>(),
                Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(new EnumCommandResponse<CreateIdentityDataResult> { Response = result });
    }

    internal static RtEntity Role(string name, bool normalizedOnly = false)
    {
        var role = new RtEntity { RtId = OctoObjectId.GenerateNewId() };
        if (!normalizedOnly)
        {
            role.SetAttributeValue("Name", AttributeValueTypesDto.String, name);
        }

        role.SetAttributeValue("NormalizedName", AttributeValueTypesDto.String, name.ToUpperInvariant());
        return role;
    }

    private static RtEntity ApiScope(string name, bool? enabled = true)
    {
        var scope = new RtEntity { RtId = OctoObjectId.GenerateNewId() };
        scope.SetAttributeValue("Name", AttributeValueTypesDto.String, name);
        if (enabled != null)
        {
            scope.SetAttributeValue("Enabled", AttributeValueTypesDto.Boolean, enabled.Value);
        }

        return scope;
    }

    private void ArrangeApiScopes(params RtEntity[] scopes)
    {
        _repository.GetApiScopesAsync(TenantId).Returns(scopes);
    }

    private void ArrangeRoles(params RtEntity[] roles)
    {
        _repository.GetRolesAsync(TenantId).Returns(roles);
    }

    private List<DistClientDto> SentClients()
    {
        return _commandClient.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICommandClient<CreateIdentityDataCommandRequest>.GetResponse))
            .Select(c => ((CreateIdentityDataCommandRequest)c.GetArguments()[0]!).Clients!.Single())
            .ToList();
    }

    [Test]
    public async Task Rotate_SendsAClientCredentialsClientWithOnlyTheHostScopeAndTheReporterRole_AndStoresOnlyTheId()
    {
        var credentials = await _sut.RotateAsync(TenantId, WorkloadRtId);

        var client = SentClients().Single();
        using var _ = Assert.Multiple();
        await Assert.That(client.ClientId).IsEqualTo($"octo-agent-host-workload-{WorkloadRtId}");
        await Assert.That(client.AllowedGrantTypes).IsEquivalentTo(new[] { "client_credentials" });
        // AB#11225: never octo_api - the secret lives on customer or edge machines.
        await Assert.That(client.AllowedScopes).IsEquivalentTo(new[] { "octo_agent_host" });
        await Assert.That(client.AssignedRoleNames!).IsEquivalentTo(new[] { "AgentSessionReporter" });
        await Assert.That(client.MayActAsClientIds).IsNull();
        await Assert.That(client.AllowOfflineAccess).IsFalse();
        await Assert.That(client.RequireClientSecret).IsTrue();
        await Assert.That(client.ClientSecret).IsEqualTo(credentials.ClientSecret);
        await Assert.That(credentials.ClientSecret.Length).IsGreaterThanOrEqualTo(64);
        await Assert.That(credentials.ClientId).IsEqualTo(client.ClientId);
        await _repository.Received(1).SetAgentHostWorkloadHostClientIdAsync(TenantId, WorkloadRtId, client.ClientId);
    }

    [Test]
    public async Task Rotate_RoleFoundByItsNormalizedName_Provisions()
    {
        ArrangeRoles(Role("AgentSessionReporter", normalizedOnly: true));

        await _sut.RotateAsync(TenantId, WorkloadRtId);

        await Assert.That(SentClients().Count).IsEqualTo(1);
    }

    [Test]
    public async Task AbuseCase_RoleMissingBeforeEnableAi_RefusesAndCreatesNoClient()
    {
        // Identity would create the client without the role and still answer Success (seen on the lane stack).
        ArrangeRoles(Role("TenantAdministrator"), Role("AgentSessionReporterX"));

        var e = await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() =>
            _sut.RotateAsync(TenantId, WorkloadRtId));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("Enable AI services in the tenant first");
        await Assert.That(e.Message).Contains("AgentSessionReporter");
        await Assert.That(SentClients()).IsEmpty();
        await _repository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
    }

    [Test]
    public async Task AbuseCase_RolesUnreadable_RefusesAndCreatesNoClient()
    {
        _repository.GetRolesAsync(TenantId).ThrowsAsync(new InvalidOperationException("database down"));

        await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() => _sut.RotateAsync(TenantId, WorkloadRtId));

        using var _ = Assert.Multiple();
        await Assert.That(SentClients()).IsEmpty();
        await _repository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Revoke_DoesNotNeedTheRole()
    {
        ArrangeRoles();

        await _sut.RevokeAsync(TenantId, WorkloadRtId);

        await Assert.That(SentClients().Count).IsEqualTo(1);
    }

    [Test]
    public async Task Rotate_Twice_GivesTwoDifferentSecrets()
    {
        var first = await _sut.RotateAsync(TenantId, WorkloadRtId);
        var second = await _sut.RotateAsync(TenantId, WorkloadRtId);

        await Assert.That(second.ClientSecret).IsNotEqualTo(first.ClientSecret);
    }

    [Test]
    public async Task Revoke_LeavesNoGrantTypeNoScopeAndAnUnknownSecret_AndClearsTheId()
    {
        var running = await _sut.RotateAsync(TenantId, WorkloadRtId);

        await _sut.RevokeAsync(TenantId, WorkloadRtId);

        var revoked = SentClients().Last();
        using var _ = Assert.Multiple();
        await Assert.That(revoked.ClientId).IsEqualTo($"octo-agent-host-workload-{WorkloadRtId}");
        await Assert.That(revoked.AllowedGrantTypes).IsEmpty();
        await Assert.That(revoked.AllowedScopes).IsEmpty();
        await Assert.That(revoked.AssignedRoleNames).IsNull();
        await Assert.That(revoked.ClientSecret).IsNotNull().And.IsNotEqualTo(running.ClientSecret);
        await _repository.Received(1).SetAgentHostWorkloadHostClientIdAsync(TenantId, WorkloadRtId, null);
    }

    [Test]
    [Arguments(CreateIdentityDataResult.FailedTenantHasNoIdentityCk)]
    [Arguments(CreateIdentityDataResult.Undefined)]
    public async Task Rotate_RefusedByIdentity_ThrowsWithoutSecretAndStoresNothing(CreateIdentityDataResult result)
    {
        ArrangeIdentity(result);

        var e = await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() =>
            _sut.RotateAsync(TenantId, WorkloadRtId));

        var sent = SentClients().Single().ClientSecret!;
        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("refused");
        await Assert.That(e.Message).DoesNotContain(sent);
        await _repository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Revoke_IdentityDoesNotAnswer_ThrowsAndKeepsTheId()
    {
        _commandClient
            .GetResponse<EnumCommandResponse<CreateIdentityDataResult>>(Arg.Any<CreateIdentityDataCommandRequest>(),
                Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .ThrowsAsync(new TimeoutException("no answer"));

        await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() => _sut.RevokeAsync(TenantId, WorkloadRtId));

        await _repository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Credentials_ToString_LeavesTheSecretOut()
    {
        var credentials = new AgentHostClientCredentials("octo-agent-host-workload-1", "do-not-print-me");

        await Assert.That(credentials.ToString()).DoesNotContain("do-not-print-me");
    }

    [Test]
    [NotInParallel(nameof(NLog.LogManager))]
    public async Task AbuseCase_RotateAndRevoke_LogNoSecret()
    {
        var memoryTarget = new NLog.Targets.MemoryTarget("agent-host-client-probe")
        {
            Layout = "${message} ${exception:format=tostring}"
        };
        var previousConfiguration = NLog.LogManager.Configuration;
        var probeConfiguration = new NLog.Config.LoggingConfiguration();
        probeConfiguration.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, memoryTarget);
        NLog.LogManager.Configuration = probeConfiguration;
        try
        {
            ArrangeIdentity(CreateIdentityDataResult.SuccessIdentityDataSeedPending);
            var refusal = await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() =>
                _sut.RotateAsync(TenantId, WorkloadRtId));
            await _sut.RevokeAsync(TenantId, WorkloadRtId);

            var secrets = SentClients().Select(c => c.ClientSecret!).ToList();
            using var _ = Assert.Multiple();
            await Assert.That(memoryTarget.Logs.Count).IsGreaterThan(0);
            await Assert.That(memoryTarget.Logs.Any(l => secrets.Any(s => l.Contains(s, StringComparison.Ordinal))))
                .IsFalse();
            await Assert.That(secrets.Any(s => refusal!.Message.Contains(s, StringComparison.Ordinal))).IsFalse();
        }
        finally
        {
            NLog.LogManager.Configuration = previousConfiguration;
        }
    }

    [Test]
    public async Task AbuseCase_SeedPendingOnRotate_IsARefusal_NoClientHandedOutWithoutTheRole()
    {
        ArrangeIdentity(CreateIdentityDataResult.SuccessIdentityDataSeedPending);

        var e = await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() =>
            _sut.RotateAsync(TenantId, WorkloadRtId));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("without role 'AgentSessionReporter'");
        await _repository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
    }

    [Test]
    public async Task SeedPendingOnRevoke_IsStillARevoke()
    {
        ArrangeIdentity(CreateIdentityDataResult.SuccessIdentityDataSeedPending);

        await _sut.RevokeAsync(TenantId, WorkloadRtId);

        await _repository.Received(1).SetAgentHostWorkloadHostClientIdAsync(TenantId, WorkloadRtId, null);
    }

    [Test]
    public async Task Rotate_HostClientIdWriteFails_IsReportedAsAProvisioningRefusalWithoutTheSecret()
    {
        _repository.SetAgentHostWorkloadHostClientIdAsync(TenantId, WorkloadRtId, Arg.Any<string?>())
            .ThrowsAsync(new InvalidOperationException("mongo down"));

        var e = await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() =>
            _sut.RotateAsync(TenantId, WorkloadRtId));

        var secret = SentClients().Single().ClientSecret!;
        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("could not be written on agent host workload");
        await Assert.That(e.Message.Contains(secret, StringComparison.Ordinal)).IsFalse();
        await Assert.That(e.InnerException).IsTypeOf<InvalidOperationException>();
    }

    [Test]
    public async Task Revoke_HostClientIdWriteFails_IsReportedAsAProvisioningRefusal()
    {
        _repository.SetAgentHostWorkloadHostClientIdAsync(TenantId, WorkloadRtId, null)
            .ThrowsAsync(new InvalidOperationException("mongo down"));

        var e = await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() =>
            _sut.RevokeAsync(TenantId, WorkloadRtId));

        await Assert.That(e!.Message).Contains("was revoked in identity");
    }

    [Test]
    public async Task Revoke_WorkloadDeletedMeanwhile_IsARevoke()
    {
        _repository.SetAgentHostWorkloadHostClientIdAsync(TenantId, WorkloadRtId, null)
            .ThrowsAsync(new InvalidOperationException("write failed",
                EntityNotFoundException.IdNotFound("RtEntity", WorkloadRtId.ToString())));

        await _sut.RevokeAsync(TenantId, WorkloadRtId);

        await Assert.That(SentClients().Single().AllowedGrantTypes).IsEmpty();
    }

    [Test]
    public async Task AbuseCase_Rotate_WorkloadDeletedMeanwhile_HandsOutNoSecret()
    {
        _repository.SetAgentHostWorkloadHostClientIdAsync(TenantId, WorkloadRtId, Arg.Any<string?>())
            .ThrowsAsync(EntityNotFoundException.IdNotFound("RtEntity", WorkloadRtId.ToString()));

        await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() =>
            _sut.RotateAsync(TenantId, WorkloadRtId));
    }

    private static RtEntity Client(string clientId, params string[] grantTypes)
    {
        var client = new RtEntity { RtId = OctoObjectId.GenerateNewId() };
        client.SetAttributeValue("ClientId", AttributeValueTypesDto.String, clientId);
        client.SetAttributeValue("AllowedGrantTypes", AttributeValueTypesDto.StringArray, grantTypes.ToList());
        return client;
    }

    private static RtEntity HostClient(OctoObjectId workloadRtId, params string[] scopes)
    {
        var client = Client($"octo-agent-host-workload-{workloadRtId}", "client_credentials");
        client.SetAttributeValue("AllowedScopes", AttributeValueTypesDto.StringArray, scopes.ToList());
        return client;
    }

    [Test]
    public async Task RevokeOrphaned_RevokesOnlyValidClientsOfDeletedAgentHosts()
    {
        var deleted = OctoObjectId.GenerateNewId();
        var existing = OctoObjectId.GenerateNewId();
        var alreadyRevoked = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-").Returns([
            Client($"octo-agent-host-workload-{deleted}", "client_credentials"),
            Client($"octo-agent-host-workload-{existing}", "client_credentials"),
            Client($"octo-agent-host-workload-{alreadyRevoked}"),
            Client("octo-agent-host-workload-not-an-id", "client_credentials")
        ]);
        _repository.GetWorkloadByRtIdAsync(TenantId, deleted).Returns((RtDeployableWorkload?)null);
        _repository.GetWorkloadByRtIdAsync(TenantId, existing).Returns(new RtAgentHostWorkload { RtId = existing });

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        var sent = SentClients();
        using var _ = Assert.Multiple();
        await Assert.That(revoked).IsEquivalentTo(new[] { $"octo-agent-host-workload-{deleted}" });
        await Assert.That(sent.Count).IsEqualTo(1);
        await Assert.That(sent[0].ClientId).IsEqualTo($"octo-agent-host-workload-{deleted}");
        await Assert.That(sent[0].AllowedGrantTypes).IsEmpty();
        await Assert.That(sent[0].AllowedScopes).IsEmpty();
        await Assert.That(sent[0].AssignedRoleNames).IsNull();
        await _repository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
    }

    [Test]
    public async Task AbuseCase_RevokeOrphaned_AFailedWorkloadReadIsNoOrphan()
    {
        // A tenant that reloads its CK cache must not look like a tenant without agent hosts.
        var live = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-").Returns([
            Client($"octo-agent-host-workload-{live}", "client_credentials")
        ]);
        _repository.GetWorkloadByRtIdAsync(TenantId, live).ThrowsAsync(new InvalidOperationException("reloading"));

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(revoked).IsEmpty();
        await Assert.That(SentClients()).IsEmpty();
    }

    private static RtEntity AgentClient(string clientId)
    {
        var client = Client(clientId, "client_credentials");
        client.SetAttributeValue("AllowedScopes", AttributeValueTypesDto.StringArray,
            new List<string> { "octo_agent" });
        return client;
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task AbuseCase_RevokeOrphaned_AnArchivedAgentHostIsDeleted(bool stateArchived, bool archiveTime)
    {
        // The default delete of GraphQL, Studio and MCP is ARCHIVE: the repository still returns the entity by rtId.
        var archived = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-").Returns([
            Client($"octo-agent-host-workload-{archived}", "client_credentials")
        ]);
        _repository.GetWorkloadByRtIdAsync(TenantId, archived).Returns(new RtAgentHostWorkload
        {
            RtId = archived,
            RtState = stateArchived ? RtState.Archived : RtState.Active,
            RtArchivedDateTime = archiveTime ? DateTime.UtcNow : null
        });

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        var sent = SentClients();
        using var _ = Assert.Multiple();
        await Assert.That(revoked).IsEquivalentTo(new[] { $"octo-agent-host-workload-{archived}" });
        await Assert.That(sent.Count).IsEqualTo(1);
        await Assert.That(sent[0].AllowedGrantTypes).IsEmpty();
        await Assert.That(sent[0].AllowedScopes).IsEmpty();
    }

    [Test]
    public async Task RevokeOrphaned_AnActiveAgentHostIsAlive()
    {
        var live = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-").Returns([
            Client($"octo-agent-host-workload-{live}", "client_credentials")
        ]);
        _repository.GetWorkloadByRtIdAsync(TenantId, live)
            .Returns(new RtAgentHostWorkload { RtId = live, RtState = RtState.Active });

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        await Assert.That(revoked).IsEmpty();
        await Assert.That(SentClients()).IsEmpty();
    }

    [Test]
    public async Task RevokeOrphaned_AnAgentClientUnderThePrefixIsLeftAloneAndNotReportedAsRevoked()
    {
        // Identity would answer Success to an edges-only request and change nothing.
        var gone = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-").Returns([
            AgentClient($"octo-agent-host-workload-{gone}")
        ]);
        _repository.GetWorkloadByRtIdAsync(TenantId, gone).Returns((RtDeployableWorkload?)null);

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        await Assert.That(revoked).IsEmpty();
        await Assert.That(SentClients()).IsEmpty();
    }

    [Test]
    public async Task AbuseCase_RotateOverAnExistingAgentClient_RefusesAndSendsNothing()
    {
        // Identity treats it edges-only: it would store no secret and answer Success, the pod would get a dead secret.
        var clientId = $"octo-agent-host-workload-{WorkloadRtId}";
        _repository.GetClientsByIdPrefixAsync(TenantId, clientId).Returns([AgentClient(clientId)]);

        var e = await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() =>
            _sut.RotateAsync(TenantId, WorkloadRtId));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("octo_agent");
        await Assert.That(SentClients()).IsEmpty();
        await _repository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Rotate_AnAgentClientWithALongerIdUnderTheSamePrefix_DoesNotRefuse()
    {
        var clientId = $"octo-agent-host-workload-{WorkloadRtId}";
        _repository.GetClientsByIdPrefixAsync(TenantId, clientId).Returns([
            AgentClient($"{clientId}-other"), Client(clientId, "client_credentials")
        ]);

        await _sut.RotateAsync(TenantId, WorkloadRtId);

        await Assert.That(SentClients().Count).IsEqualTo(1);
    }

    [Test]
    public async Task AbuseCase_RotateWithUnreadableClients_RefusesAndSendsNothing()
    {
        _repository.GetClientsByIdPrefixAsync(TenantId, $"octo-agent-host-workload-{WorkloadRtId}")
            .ThrowsAsync(new InvalidOperationException("database down"));

        await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() => _sut.RotateAsync(TenantId, WorkloadRtId));

        await Assert.That(SentClients()).IsEmpty();
    }

    // AB#11225: the host client's scope must exist in the tenant before a client gets it (identity would store an
    // unknown scope and answer Success; the pod's token requests would then fail).
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AbuseCase_RotateWithoutAnEnabledHostScope_RefusesAndCreatesNoClient(bool presentButDisabled)
    {
        if (presentButDisabled)
        {
            ArrangeApiScopes(ApiScope("octo_api"), ApiScope("octo_agent_host", enabled: false));
        }
        else
        {
            ArrangeApiScopes(ApiScope("octo_api"), ApiScope("octo_agent_hostx"));
        }

        var e = await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() =>
            _sut.RotateAsync(TenantId, WorkloadRtId));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("octo_agent_host");
        await Assert.That(e.Message).Contains("System.Identity.Bootstrap 1.17.0");
        await Assert.That(SentClients()).IsEmpty();
        await _repository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
    }

    [Test]
    public async Task AbuseCase_RotateWithUnreadableApiScopes_RefusesAndCreatesNoClient()
    {
        _repository.GetApiScopesAsync(TenantId).ThrowsAsync(new InvalidOperationException("database down"));

        await Assert.ThrowsAsync<AgentHostClientProvisioningException>(() => _sut.RotateAsync(TenantId, WorkloadRtId));

        await Assert.That(SentClients()).IsEmpty();
    }

    [Test]
    public async Task Rotate_HostScopeWithoutAnEnabledAttribute_Provisions()
    {
        // An entity without the attribute is not disabled; only an explicit false refuses.
        ArrangeApiScopes(ApiScope("octo_agent_host", enabled: null));

        await _sut.RotateAsync(TenantId, WorkloadRtId);

        await Assert.That(SentClients().Single().AllowedScopes).IsEquivalentTo(new[] { "octo_agent_host" });
    }

    private void ArrangeLiveAgentHost(OctoObjectId workloadRtId)
    {
        _repository.GetWorkloadByRtIdAsync(TenantId, workloadRtId)
            .Returns(new RtAgentHostWorkload { RtId = workloadRtId, RtState = RtState.Active });
    }

    // AB#11225 migration: a live host client that still carries octo_api gets exactly octo_agent_host, its role, and
    // no secret - identity keeps the stored one, so the running pod keeps working.
    [Test]
    [Arguments("octo_api")]
    [Arguments("octo_api,octo_agent_host")]
    [Arguments("octo_api.read_only")]
    public async Task Sweep_LiveHostClientWithAnotherScope_IsRescopedWithoutANewSecret(string scopes)
    {
        var live = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-")
            .Returns([HostClient(live, scopes.Split(','))]);
        ArrangeLiveAgentHost(live);

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        var sent = SentClients();
        using var _ = Assert.Multiple();
        await Assert.That(revoked).IsEmpty();
        await Assert.That(sent.Count).IsEqualTo(1);
        await Assert.That(sent[0].ClientId).IsEqualTo($"octo-agent-host-workload-{live}");
        await Assert.That(sent[0].ClientSecret).IsNull();
        await Assert.That(sent[0].RequireClientSecret).IsTrue();
        await Assert.That(sent[0].AllowedScopes).IsEquivalentTo(new[] { "octo_agent_host" });
        await Assert.That(sent[0].AllowedGrantTypes).IsEquivalentTo(new[] { "client_credentials" });
        await Assert.That(sent[0].AssignedRoleNames!).IsEquivalentTo(new[] { "AgentSessionReporter" });
        await Assert.That(sent[0].MayActAsClientIds).IsNull();
        await Assert.That(sent[0].AllowOfflineAccess).IsFalse();
        await _repository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Sweep_HostClientAlreadyOnTheHostScope_SendsNothing()
    {
        var live = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-")
            .Returns([HostClient(live, "octo_agent_host")]);
        ArrangeLiveAgentHost(live);

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(revoked).IsEmpty();
        await Assert.That(SentClients()).IsEmpty();
    }

    [Test]
    public async Task Sweep_TwoRuns_RescopeOnce()
    {
        // Idempotent: the second sweep reads the client as identity stored it after the first.
        var live = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-")
            .Returns([HostClient(live, "octo_api")], [HostClient(live, "octo_agent_host")]);
        ArrangeLiveAgentHost(live);

        await _sut.RevokeOrphanedAsync(TenantId);
        await _sut.RevokeOrphanedAsync(TenantId);

        await Assert.That(SentClients().Count).IsEqualTo(1);
    }

    // Abuse case: a re-scope request for an agent client (octo_agent) - identity would take it edges-only.
    [Test]
    public async Task AbuseCase_Sweep_AgentClientOfALiveWorkload_IsNotRescoped()
    {
        var live = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-")
            .Returns([HostClient(live, "octo_agent", "octo_api")]);
        ArrangeLiveAgentHost(live);

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(revoked).IsEmpty();
        await Assert.That(SentClients()).IsEmpty();
    }

    [Test]
    public async Task Sweep_RevokedClientOfALiveWorkload_IsNotRescoped()
    {
        // A revoked client has no grant type; giving it a scope back would be a half re-enable.
        var live = OctoObjectId.GenerateNewId();
        var revokedClient = Client($"octo-agent-host-workload-{live}");
        revokedClient.SetAttributeValue("AllowedScopes", AttributeValueTypesDto.StringArray,
            new List<string> { "octo_api" });
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-").Returns([revokedClient]);
        ArrangeLiveAgentHost(live);

        await _sut.RevokeOrphanedAsync(TenantId);

        await Assert.That(SentClients()).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AbuseCase_Sweep_WithoutTheHostScopeInTheTenant_RescopesNothing(bool unreadable)
    {
        // Fail closed: a client re-scoped to a scope the tenant does not know could no longer get a token.
        var live = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-")
            .Returns([HostClient(live, "octo_api")]);
        ArrangeLiveAgentHost(live);
        if (unreadable)
        {
            _repository.GetApiScopesAsync(TenantId).ThrowsAsync(new InvalidOperationException("database down"));
        }
        else
        {
            ArrangeApiScopes(ApiScope("octo_api"));
        }

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(revoked).IsEmpty();
        await Assert.That(SentClients()).IsEmpty();
    }

    [Test]
    public async Task Sweep_ARefusedRescope_DoesNotStopTheSweep()
    {
        // Best effort per client: the next client is still re-scoped, the orphan still revoked, and the API scopes
        // are read once per sweep.
        var failing = OctoObjectId.GenerateNewId();
        var other = OctoObjectId.GenerateNewId();
        var deleted = OctoObjectId.GenerateNewId();
        _repository.GetClientsByIdPrefixAsync(TenantId, "octo-agent-host-workload-").Returns([
            HostClient(failing, "octo_api"), HostClient(other, "octo_api"), HostClient(deleted, "octo_api")
        ]);
        ArrangeLiveAgentHost(failing);
        ArrangeLiveAgentHost(other);
        _repository.GetWorkloadByRtIdAsync(TenantId, deleted).Returns((RtDeployableWorkload?)null);
        var failingClientId = $"octo-agent-host-workload-{failing}";
        _commandClient
            .GetResponse<EnumCommandResponse<CreateIdentityDataResult>>(
                Arg.Is<CreateIdentityDataCommandRequest>(r => r.Clients!.Single().ClientId == failingClientId),
                Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .ThrowsAsync(new TimeoutException("no answer"));

        var revoked = await _sut.RevokeOrphanedAsync(TenantId);

        var sent = SentClients();
        using var _ = Assert.Multiple();
        await Assert.That(revoked).IsEquivalentTo(new[] { $"octo-agent-host-workload-{deleted}" });
        await Assert.That(sent.Count).IsEqualTo(3);
        await Assert.That(sent.Single(c => c.ClientId == $"octo-agent-host-workload-{other}").AllowedScopes)
            .IsEquivalentTo(new[] { "octo_agent_host" });
        await _repository.Received(1).GetApiScopesAsync(TenantId);
    }
}
