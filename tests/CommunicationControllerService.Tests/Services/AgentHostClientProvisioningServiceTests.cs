using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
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
///     AB#11118: the host client of an agent host workload is a client_credentials client with scope octo_api and the
///     single role AgentSessionReporter, nobody may act as it; every rotation gives it a fresh secret; a revoke leaves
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
    public async Task Rotate_SendsAClientCredentialsClientWithOnlyTheReporterRole_AndStoresOnlyTheId()
    {
        var credentials = await _sut.RotateAsync(TenantId, WorkloadRtId);

        var client = SentClients().Single();
        using var _ = Assert.Multiple();
        await Assert.That(client.ClientId).IsEqualTo($"octo-agent-host-workload-{WorkloadRtId}");
        await Assert.That(client.AllowedGrantTypes).IsEquivalentTo(new[] { "client_credentials" });
        await Assert.That(client.AllowedScopes).IsEquivalentTo(new[] { "octo_api" });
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
            await _sut.RotateAsync(TenantId, WorkloadRtId);
            await _sut.RevokeAsync(TenantId, WorkloadRtId);

            var secrets = SentClients().Select(c => c.ClientSecret!).ToList();
            using var _ = Assert.Multiple();
            await Assert.That(memoryTarget.Logs.Count).IsGreaterThan(0);
            await Assert.That(memoryTarget.Logs.Any(l => secrets.Any(s => l.Contains(s, StringComparison.Ordinal))))
                .IsFalse();
        }
        finally
        {
            NLog.LogManager.Configuration = previousConfiguration;
        }
    }
}
