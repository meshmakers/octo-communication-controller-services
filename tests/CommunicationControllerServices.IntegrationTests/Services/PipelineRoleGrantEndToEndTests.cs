using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands.Payloads;
using Meshmakers.Octo.Services.Notifications.Generated.System.Notification.v2;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Services;

/// <summary>
///     AB#6550 (criterion "Integration test: install fixture blueprint, reconcile, assert identity roles, uninstall, assert
///     removal") against a real MongoDB: the published System.Identity model is installed in the test tenant, the blueprint
///     install is reproduced by writing its seed entities stamped with <c>rtBlueprintSource</c> as the engine's import
///     stamps them, and the real resolver, evaluator, provisioning service and repository run the reconcile. Identity is
///     the command the controller sends (<c>CreateIdentityDataCommandRequest</c>): the roles it names are what identity's
///     declarative sync sets on the client (identity-side behaviour is covered in octo-identity-services). The installed
///     blueprint list and its seed come from stubs of the engine's blueprint services, because this fixture runs no
///     blueprint catalog.
/// </summary>
[Collection("CommunicationController")]
public class PipelineRoleGrantEndToEndTests(CommunicationControllerFixture fixture)
{
    private const string IdentityModelResource = "ck-system.identity-2.30.0.json";
    private const string PublishedSystemFullName = "System-2.8.0";

    private readonly List<CreateIdentityDataCommandRequest> _sent = [];
    private readonly ICommunicationEventService _events = Substitute.For<ICommunicationEventService>();
    private readonly ITenantBlueprintInstallations _installations = Substitute.For<ITenantBlueprintInstallations>();
    private readonly IBlueprintService _blueprints = Substitute.For<IBlueprintService>();

    [Fact]
    public async Task Install_Reconcile_IdentityRoles_Uninstall_Removal()
    {
        var tenantId = fixture.TestTenantId;
        await EnsureSystemIdentityAsync();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var blueprint = new BlueprintId($"RoleGrantE2E{suffix}-1.0.0");
        var roleName = $"E2EReader{suffix}";
        var repository = fixture.GetService<ICommunicationRepository>();
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(tenantId);

        // An adapter of the tenant; the sweep creates its own pipeline service account (declarative from birth).
        RtAdapter adapter;
        var roleRtId = OctoObjectId.GenerateNewId();
        var grantRtId = OctoObjectId.GenerateNewId();
        using (var session = await tenantRepository.GetSessionAsync())
        {
            session.StartTransaction();
            adapter = await tenantRepository.CreateTransientRtEntityAsync<RtAdapter>();
            adapter.RtId = OctoObjectId.GenerateNewId();
            adapter.Name = $"e2e-adapter-{suffix}";
            await tenantRepository.InsertOneRtEntityAsync(session, adapter);
            await session.CommitTransactionAsync();
        }

        // --- Install: the seed entities as the blueprint import writes them (role and grant, stamped).
        var role = new RtEntity("System.Identity/Role", roleRtId) { RtWellKnownName = roleName };
        role.SetAttributeRawValue("Name", roleName);
        role.SetAttributeRawValue("NormalizedName", roleName.ToUpperInvariant());
        role.SetAttributeRawValue(PipelineRoleGrantResolver.BlueprintSourceAttribute, blueprint.FullName);
        using (var session = await tenantRepository.GetSessionAsync())
        {
            session.StartTransaction();
            await tenantRepository.InsertOneRtEntityAsync(session, new RtCkId<CkTypeId>("System.Identity/Role"), role);
            var grant = await tenantRepository.CreateTransientRtEntityAsync<RtPipelineRoleGrant>();
            grant.RtId = grantRtId;
            grant.RtWellKnownName = $"e2e-grant-{suffix}";
            grant.GrantedRoleNames = new AttributeStringValueList([roleName]);
            grant.GrantScope = RtPipelineRoleGrantScopeEnum.ListedAdapters;
            grant.AdapterReferences = new AttributeStringValueList([adapter.RtId.ToString()]);
            grant.SetAttributeRawValue(PipelineRoleGrantResolver.BlueprintSourceAttribute, blueprint.FullName);
            await tenantRepository.InsertOneRtEntityAsync(session, grant);
            await session.CommitTransactionAsync();
        }

        GivenInstalled(blueprint, Seed(grantRtId, roleRtId, roleName, adapter.RtId));
        var sut = CreateProvisioningService(repository);

        // --- Reconcile: identity receives the granted role next to the declaration and baseline.
        await sut.EnsureTenantProvisionedAsync(tenantId);

        var clientId = PipelineServiceAccountProvisioningService.BuildClientId(adapter.RtId);
        LastRolesSentFor(clientId).Should().Contain(roleName).And.Contain("CommunicationManagement");
        var account = await repository.GetServiceAccountForAdapterAsync(tenantId, adapter.RtId);
        account.Should().NotBeNull();
        account!.BlueprintGrantedRoleNames.Should().Equal(roleName);
        account.BlueprintGrantSources.Should().Equal($"{roleName}={blueprint.FullName}");
        StoredMessages().Should().Contain(m => m.Contains($"Role '{roleName}' granted") &&
                                               m.Contains(blueprint.FullName));

        // --- A second reconcile changes nothing: same roles, no new event, provenance unchanged.
        var roleEventsBefore = StoredMessages().Count(m => m.Contains(roleName));
        await sut.EnsureTenantProvisionedAsync(tenantId);
        LastRolesSentFor(clientId).Should().Contain(roleName);
        StoredMessages().Count(m => m.Contains(roleName)).Should().Be(roleEventsBefore);

        // --- Uninstall: the import's erase removes the blueprint's entities and the installation record.
        using (var session = await tenantRepository.GetSessionAsync())
        {
            session.StartTransaction();
            await tenantRepository.DeleteOneRtEntityByRtIdAsync(session, new RtCkId<CkTypeId>("System.Identity/Role"),
                roleRtId, DeleteOptions.Erase);
            await tenantRepository.DeleteOneRtEntityByRtIdAsync(session, SystemCommunicationCkIds.RtCkPipelineRoleGrantTypeId,
                grantRtId, DeleteOptions.Erase);
            await session.CommitTransactionAsync();
        }

        GivenNothingInstalled();
        await sut.EnsureTenantProvisionedAsync(tenantId);

        // --- Removal: identity no longer receives the role, the provenance is empty, the revoke names the blueprint.
        LastRolesSentFor(clientId).Should().NotContain(roleName).And.Contain("CommunicationManagement");
        var revoked = await repository.GetServiceAccountForAdapterAsync(tenantId, adapter.RtId);
        PipelineRoleGrantResolver.Strings(revoked!.GetAttributeValueOrDefault(
            nameof(RtServiceAccountConfiguration.BlueprintGrantedRoleNames))).Should().BeEmpty();
        StoredMessages().Should().Contain(m => m.Contains($"Role '{roleName}' revoked") &&
                                               m.Contains($"blueprint '{blueprint.FullName}'"));
    }

    private PipelineServiceAccountProvisioningService CreateProvisioningService(ICommunicationRepository repository)
    {
        var commandClient = Substitute.For<ICommandClient<CreateIdentityDataCommandRequest>>();
        commandClient
            .GetResponse<EnumCommandResponse<CreateIdentityDataResult>>(
                Arg.Do<CreateIdentityDataCommandRequest>(r => _sent.Add(r)), Arg.Any<CancellationToken>(),
                Arg.Any<TimeSpan?>())
            .Returns(new EnumCommandResponse<CreateIdentityDataResult> { Response = CreateIdentityDataResult.Success });

        var services = new ServiceCollection();
        services.AddSingleton(commandClient);
        services.AddSingleton(_installations);
        services.AddSingleton(_blueprints);
        var provider = services.BuildServiceProvider();

        var resolver = new PipelineRoleGrantResolver(repository, provider.GetRequiredService<IServiceScopeFactory>(),
            fixture.GetService<ICkCacheService>());
        return new PipelineServiceAccountProvisioningService(
            repository,
            new PipelineServiceAccountResolver(repository),
            provider,
            _events,
            MsOptions.Create(new CommunicationControllerOptions
            {
                AuthorityUrl = "https://identity.example.com", PublicUrl = "https://communication.example.com"
            }),
            fixture.GetService<IWorkloadEncryptionService>(),
            roleGrantResolver: resolver);
    }

    private void GivenInstalled(BlueprintId blueprint, IReadOnlyList<RtEntityTcDto> seed)
    {
        _installations.GetInstalledAsync(fixture.TestTenantId, Arg.Any<CancellationToken>())
            .Returns([
                new BlueprintInstallation
                {
                    BlueprintId = blueprint, InstalledAt = DateTime.UtcNow, LastUpdatedAt = DateTime.UtcNow
                }
            ]);
        _blueprints.ReadSeedEntitiesAsync(fixture.TestTenantId, blueprint, Arg.Any<CancellationToken>())
            .Returns(seed);
    }

    private void GivenNothingInstalled() =>
        _installations.GetInstalledAsync(fixture.TestTenantId, Arg.Any<CancellationToken>())
            .Returns(new List<BlueprintInstallation>());

    /// <summary>The seed the installed blueprint declares (what <c>ReadSeedEntitiesAsync</c> returns).</summary>
    private static IReadOnlyList<RtEntityTcDto> Seed(OctoObjectId grantRtId, OctoObjectId roleRtId, string roleName,
        OctoObjectId adapterRtId)
    {
        var grant = new RtEntityTcDto
        {
            RtId = grantRtId, CkTypeId = new RtCkId<CkTypeId>("System.Communication/PipelineRoleGrant")
        };
        grant.Attributes.Add(new RtAttributeTcDto
        {
            Id = new RtCkId<CkAttributeId>("System.Communication/GrantedRoleNames"), Value = new List<object> { roleName }
        });
        grant.Attributes.Add(new RtAttributeTcDto
        {
            Id = new RtCkId<CkAttributeId>("System.Communication/GrantScope"), Value = "ListedAdapters"
        });
        grant.Attributes.Add(new RtAttributeTcDto
        {
            Id = new RtCkId<CkAttributeId>("System.Communication/AdapterReferences"),
            Value = new List<object> { adapterRtId.ToString() }
        });
        var role = new RtEntityTcDto { RtId = roleRtId, CkTypeId = new RtCkId<CkTypeId>("System.Identity/Role") };
        role.Attributes.Add(new RtAttributeTcDto { Id = new RtCkId<CkAttributeId>("System/Name"), Value = roleName });
        return [grant, role];
    }

    private IReadOnlyList<string> LastRolesSentFor(string clientId) =>
        _sent.SelectMany(r => r.Clients ?? []).Last(c => c.ClientId == clientId).AssignedRoleNames ?? [];

    private List<string> StoredMessages() =>
        _events.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICommunicationEventService.StoreEventAsync))
            .Select(c => (string)c.GetArguments()[2]!)
            .ToList();

    /// <summary>Installs the published System.Identity model through the service path, once per tenant.</summary>
    private async Task EnsureSystemIdentityAsync()
    {
        var tenantContext = await fixture.GetTestTenantContextAsync();
        var json = (await ReadResourceAsync(IdentityModelResource))
            .Replace(PublishedSystemFullName, SystemCkIds.CkModelId.ToString(), StringComparison.Ordinal);
        var deserializeResult = new OperationResult();
        var model = await fixture.GetService<ICkJsonSerializer>()
            .DeserializeCompiledModelRootAsync(json, IdentityModelResource, deserializeResult);
        deserializeResult.HasErrors.Should().BeFalse(deserializeResult.GetMessages());
        if (await tenantContext.IsCkModelExistingAsync(model.ModelId))
        {
            return;
        }

        var result = await fixture.TestCkModelCatalog.ImportThroughServicePathAsync(tenantContext, model);
        result.HasErrors.Should().BeFalse(result.GetMessages());
    }

    private static async Task<string> ReadResourceAsync(string suffix)
    {
        var assembly = typeof(PipelineRoleGrantEndToEndTests).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(suffix, StringComparison.Ordinal));
        await using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }
}
