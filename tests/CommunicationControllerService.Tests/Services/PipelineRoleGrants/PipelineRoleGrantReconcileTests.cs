using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands.Payloads;
using Meshmakers.Octo.Services.Notifications.Generated.System.Notification.v2;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.PipelineRoleGrants;

/// <summary>
///     AB#6550: what the service-account reconcile sends to identity once blueprint role grants exist - the union of
///     declaration, baseline and granted roles on a declarative adapter account - and the abuse cases A9-A12 of the
///     invariant: a foreign-identity account is no target (A9), an unreadable grant plan changes no role (A10), a legacy
///     account takes no grant (A11), a user-initiated pass without UserManagement changes no role (A12). Also provenance:
///     events on grant and revoke, nothing written on an unchanged pass.
/// </summary>
internal class PipelineRoleGrantReconcileTests
{
    private const string TenantId = "tenantId";
    private const string AuthorityUrl = "https://identity.example.com";
    private const string PublicUrl = "https://communication.example.com";
    private const string ExistingSecret = "existing-secret";
    private const string ShopRole = "ShopReader";

    private readonly ICommunicationRepository _communicationRepository = Substitute.For<ICommunicationRepository>();

    private readonly ICommandClient<CreateIdentityDataCommandRequest> _commandClient =
        Substitute.For<ICommandClient<CreateIdentityDataCommandRequest>>();

    private readonly ICommunicationEventService _eventService = Substitute.For<ICommunicationEventService>();
    private readonly IPipelineRoleGrantResolver _grantResolver = Substitute.For<IPipelineRoleGrantResolver>();
    private readonly PipelineServiceAccountProvisioningService _sut;

    public PipelineRoleGrantReconcileTests()
    {
        _commandClient
            .GetResponse<EnumCommandResponse<CreateIdentityDataResult>>(
                Arg.Any<CreateIdentityDataCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(new EnumCommandResponse<CreateIdentityDataResult> { Response = CreateIdentityDataResult.Success });

        var services = new ServiceCollection();
        services.AddSingleton(_commandClient);

        var controllerOptions = new CommunicationControllerOptions { AuthorityUrl = AuthorityUrl, PublicUrl = PublicUrl };
        _sut = new PipelineServiceAccountProvisioningService(
            _communicationRepository,
            new PipelineServiceAccountResolver(_communicationRepository),
            services.BuildServiceProvider(),
            _eventService,
            Options.Create(controllerOptions),
            TestSecretEncryption.Create().EncryptionService,
            roleGrantResolver: _grantResolver);
    }

    private static PipelineRoleGrantPlan PlanGranting(RtAdapter adapter, params string[] roles)
    {
        var inputs = new PipelineRoleGrantInputs(
            [
                new PipelineRoleGrantInput("6a0e00000000000000000b01", "shop-grant", "Shop-1.0.0", roles, false,
                    [adapter.RtId.ToString()], true, PipelineRoleGrantSeedMatch.Matches)
            ],
            new Dictionary<string, string> { ["Shop"] = "Shop-1.0.0" },
            roles.Select((r, i) => new PipelineRoleGrantRoleInput($"6a0e0000000000000000c0{i}", r, r.ToUpperInvariant(),
                r, "Shop-1.0.0")).ToList(),
            new Dictionary<string, IReadOnlyCollection<string>>(),
            [],
            [new PipelineRoleGrantAdapterInput(adapter.RtId.ToString(), null)],
            new Dictionary<string, IReadOnlyCollection<string>>());
        return PipelineRoleGrantEvaluator.Evaluate(inputs);
    }

    private RtServiceAccountConfiguration ArrangeAccount(RtAdapter adapter,
        Action<RtServiceAccountConfiguration>? mutate = null)
    {
        var serviceAccount = new RtServiceAccountConfiguration
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkServiceAccountConfigurationTypeId,
            RtWellKnownName = PipelineServiceAccountProvisioningService.BuildWellKnownName(adapter.RtId),
            ClientId = PipelineServiceAccountProvisioningService.BuildClientId(adapter.RtId),
            ClientSecret = SecretTestValues.Stored(ExistingSecret),
            AssignedRoleNames = new AttributeStringValueList([CommonConstants.CommunicationManagementRole]),
            AllowDelegation = true
        };
        mutate?.Invoke(serviceAccount);

        _communicationRepository.GetServiceAccountForAdapterAsync(TenantId, adapter.RtId).Returns(serviceAccount);
        _communicationRepository.GetServiceAccountByWellKnownNameAsync(TenantId, serviceAccount.RtWellKnownName!)
            .Returns(serviceAccount);
        return serviceAccount;
    }

    private DistClientDto SentClient()
    {
        var call = _commandClient.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(ICommandClient<CreateIdentityDataCommandRequest>.GetResponse));
        return ((CreateIdentityDataCommandRequest)call.GetArguments()[0]!).Clients!.Single();
    }

    private IReadOnlyList<string> StoredEventMessages(RtEventLevelsEnum level) =>
        _eventService.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICommunicationEventService.StoreEventAsync) &&
                        (RtEventLevelsEnum)c.GetArguments()[1]! == level)
            .Select(c => (string)c.GetArguments()[2]!)
            .ToList();

    // ---------------------------------------------------------------- union and provenance

    [Test]
    public async Task DeclarativeAccount_ReceivesDeclarationBaselineAndGrantedRoles()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        var account = ArrangeAccount(adapter);
        _grantResolver.ResolveAsync(TenantId).Returns(PlanGranting(adapter, ShopRole));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await Assert.That(SentClient().AssignedRoleNames).IsEquivalentTo(new[]
            { CommonConstants.CommunicationManagementRole, CommonConstants.StreamDataReaderRole, ShopRole });
        await _communicationRepository.Received(1).SetBlueprintGrantedRoleNamesAsync(TenantId, account.RtId,
            Arg.Is<IReadOnlyList<string>>(l => l.SequenceEqual(new[] { ShopRole })),
            Arg.Is<IReadOnlyList<string>>(l => l.SequenceEqual(new[] { ShopRole + "=Shop-1.0.0" })));
        var granted = StoredEventMessages(RtEventLevelsEnum.Information);
        await Assert.That(granted.Count).IsEqualTo(1);
        await Assert.That(granted[0]).Contains($"Role '{ShopRole}' granted").And.Contains("Shop-1.0.0")
            .And.Contains("source: blueprint grant");
    }

    [Test]
    public async Task UnchangedGrant_WritesNoProvenanceAndNoEvent()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter, sa =>
        {
            sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]);
            sa.BlueprintGrantSources = new AttributeStringValueList([$"{ShopRole}=Shop-1.0.0"]);
        });
        _grantResolver.ResolveAsync(TenantId).Returns(PlanGranting(adapter, ShopRole));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await _communicationRepository.DidNotReceiveWithAnyArgs()
            .SetBlueprintGrantedRoleNamesAsync(default!, default!, default!, default!);
        await _communicationRepository.DidNotReceiveWithAnyArgs().SavePipelineServiceAccountAsync(
            default!, default!, default!, default);
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information)).IsEmpty();
    }

    [Test]
    public async Task GrantGone_RoleLeavesTheWire_AndTheRevokeIsRecorded()
    {
        // After an uninstall (or an update that dropped the role) the plan no longer names it: the role is not sent,
        // identity's declarative sync removes the edge, the provenance is cleared and a revoke event names the role.
        var adapter = RtEntityCreator.CreateAdapter();
        var account = ArrangeAccount(adapter,
            sa => sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]));
        _grantResolver.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Empty);

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await Assert.That(SentClient().AssignedRoleNames).IsEquivalentTo(new[]
            { CommonConstants.CommunicationManagementRole, CommonConstants.StreamDataReaderRole });
        await _communicationRepository.Received(1).SetBlueprintGrantedRoleNamesAsync(TenantId, account.RtId,
            Arg.Is<IReadOnlyList<string>>(l => l.Count == 0), Arg.Any<IReadOnlyList<string>>());
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information).Single())
            .Contains($"Role '{ShopRole}' revoked");
    }

    // ---------------------------------------------------------------- catalog outage: never grant, never block a revoke

    private static PipelineRoleGrantPlan PlanWithGrant(RtAdapter adapter, string[] roles, bool enabled,
        PipelineRoleGrantSeedMatch seedMatch) =>
        PipelineRoleGrantEvaluator.Evaluate(new PipelineRoleGrantInputs(
            [
                new PipelineRoleGrantInput("6a0e00000000000000000b01", "shop-grant", "Shop-1.0.0", roles, false,
                    [adapter.RtId.ToString()], enabled, seedMatch)
            ],
            new Dictionary<string, string> { ["Shop"] = "Shop-1.0.0" },
            roles.Select((r, i) => new PipelineRoleGrantRoleInput($"6a0e0000000000000000c0{i}", r, r.ToUpperInvariant(),
                r, "Shop-1.0.0")).ToList(),
            new Dictionary<string, IReadOnlyCollection<string>>(),
            [],
            [new PipelineRoleGrantAdapterInput(adapter.RtId.ToString(), null)],
            new Dictionary<string, IReadOnlyCollection<string>>()));

    [Test]
    public async Task CatalogUnreadable_DisabledGrant_RevokesTheRoleAndRecordsIt()
    {
        // The tenant disabled the grant while the blueprint catalog is down. The resolver does not read the seed of a
        // disabled grant (NotChecked), so the revoke works from the provenance alone.
        var adapter = RtEntityCreator.CreateAdapter();
        var account = ArrangeAccount(adapter,
            sa => sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]));
        _grantResolver.ResolveAsync(TenantId).Returns(PlanWithGrant(adapter, [ShopRole], enabled: false,
            PipelineRoleGrantSeedMatch.NotChecked));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await Assert.That(SentClient().AssignedRoleNames).IsEquivalentTo(new[]
            { CommonConstants.CommunicationManagementRole, CommonConstants.StreamDataReaderRole });
        await _communicationRepository.Received(1).SetBlueprintGrantedRoleNamesAsync(TenantId, account.RtId,
            Arg.Is<IReadOnlyList<string>>(l => l.Count == 0), Arg.Any<IReadOnlyList<string>>());
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information).Single())
            .Contains($"Role '{ShopRole}' revoked");
    }

    [Test]
    public async Task CatalogUnreadable_EnabledGrant_GrantsNothingAndRevokesNothing()
    {
        // The grant is enabled but its installed seed cannot be read: the role the account already holds from it
        // stays, a role the grant names but never granted is not added, and the declared roles stay as declared.
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter, sa =>
        {
            sa.AssignedRoleNames = new AttributeStringValueList([CommonConstants.CommunicationManagementRole, "OpsReader"]);
            sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]);
        });
        _grantResolver.ResolveAsync(TenantId).Returns(PlanWithGrant(adapter, [ShopRole, "ShopWriter"], enabled: true,
            PipelineRoleGrantSeedMatch.SeedUnreadable));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await Assert.That(SentClient().AssignedRoleNames).IsEquivalentTo(new[]
        {
            CommonConstants.CommunicationManagementRole, "OpsReader", CommonConstants.StreamDataReaderRole, ShopRole
        });
        await _communicationRepository.DidNotReceiveWithAnyArgs()
            .SetBlueprintGrantedRoleNamesAsync(default!, default!, default!, default!);
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information)).IsEmpty();
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Warning).Single())
            .Contains("grants nothing this pass").And.Contains("could not be read");
    }

    [Test]
    public async Task CatalogUnreadable_GrantOfAnotherBlueprintNamingTheRole_DoesNotBlockItsRevoke()
    {
        // G1 of Shop granted ShopReader and is now disabled. G2 of another blueprint is enabled, its seed cannot be read
        // and it names ShopReader too (a reused role or a tenant-side edit). ShopReader is not G2's own role, so G2 holds
        // nothing and the revoke of G1 goes through.
        var adapter = RtEntityCreator.CreateAdapter();
        var account = ArrangeAccount(adapter,
            sa => sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]));
        var plan = PipelineRoleGrantEvaluator.Evaluate(new PipelineRoleGrantInputs(
            [
                new PipelineRoleGrantInput("6a0e00000000000000000b01", "shop-grant", "Shop-1.0.0", [ShopRole], false,
                    [adapter.RtId.ToString()], false, PipelineRoleGrantSeedMatch.NotChecked),
                new PipelineRoleGrantInput("6a0e00000000000000000b02", "other-grant", "Other-2.0.0", [ShopRole], false,
                    [adapter.RtId.ToString()], true, PipelineRoleGrantSeedMatch.SeedUnreadable)
            ],
            new Dictionary<string, string> { ["Shop"] = "Shop-1.0.0", ["Other"] = "Other-2.0.0" },
            [new PipelineRoleGrantRoleInput("6a0e0000000000000000c001", ShopRole, ShopRole.ToUpperInvariant(), ShopRole,
                "Shop-1.0.0")],
            new Dictionary<string, IReadOnlyCollection<string>>(),
            [],
            [new PipelineRoleGrantAdapterInput(adapter.RtId.ToString(), null)],
            new Dictionary<string, IReadOnlyCollection<string>>()));
        _grantResolver.ResolveAsync(TenantId).Returns(plan);

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await Assert.That(SentClient().AssignedRoleNames!).DoesNotContain(ShopRole);
        await _communicationRepository.Received(1).SetBlueprintGrantedRoleNamesAsync(TenantId, account.RtId,
            Arg.Is<IReadOnlyList<string>>(l => l.Count == 0), Arg.Any<IReadOnlyList<string>>());
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information).Single())
            .Contains($"Role '{ShopRole}' revoked");
    }

    [Test]
    public async Task CatalogUnreadable_EnabledGrant_NeverAddsARoleTheAccountDoesNotHold()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter);
        _grantResolver.ResolveAsync(TenantId).Returns(PlanWithGrant(adapter, [ShopRole], enabled: true,
            PipelineRoleGrantSeedMatch.SeedUnreadable));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        await Assert.That(SentClient().AssignedRoleNames!).DoesNotContain(ShopRole);
    }

    [Test]
    public async Task GrantedRoleAlsoDeclared_StaysOnTheWireAfterTheGrantIsGone()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter, sa =>
        {
            sa.AssignedRoleNames = new AttributeStringValueList([CommonConstants.CommunicationManagementRole, ShopRole]);
            sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]);
        });
        _grantResolver.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Empty);

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        await Assert.That(SentClient().AssignedRoleNames!).Contains(ShopRole);
    }

    [Test]
    public async Task TenantSweep_ResolvesThePlanOnce_ForEveryAdapter()
    {
        var adapterA = RtEntityCreator.CreateAdapter();
        var adapterB = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapterA);
        ArrangeAccount(adapterB);
        _communicationRepository.GetAdaptersAsync(TenantId).Returns([adapterA, adapterB]);
        _communicationRepository.GetServiceAccountsAsync(TenantId).Returns([]);
        _grantResolver.ResolveAsync(TenantId).Returns(PlanGranting(adapterA, ShopRole));

        await _sut.EnsureTenantProvisionedAsync(TenantId);

        var sent = _commandClient.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICommandClient<CreateIdentityDataCommandRequest>.GetResponse))
            .Select(c => ((CreateIdentityDataCommandRequest)c.GetArguments()[0]!).Clients!.Single())
            .ToDictionary(c => c.ClientId);

        using var _ = Assert.Multiple();
        await _grantResolver.Received(1).ResolveAsync(TenantId);
        await Assert.That(sent[PipelineServiceAccountProvisioningService.BuildClientId(adapterA.RtId)].AssignedRoleNames!)
            .Contains(ShopRole);
        await Assert.That(sent[PipelineServiceAccountProvisioningService.BuildClientId(adapterB.RtId)].AssignedRoleNames!
            .Contains(ShopRole)).IsFalse();
    }

    // ---------------------------------------------------------------- abuse cases A9 - A12

    [Test]
    [Arguments("https://identity.other-installation.example.com", null)]
    [Arguments(null, "anotherTenant")]
    public async Task A9_AccountWithForeignIssuerOrTenant_IsNotATarget(string? issuerUri, string? tenantId)
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter, sa =>
        {
            if (issuerUri != null)
            {
                sa.IssuerUri = issuerUri;
            }

            if (tenantId != null)
            {
                sa.TenantId = tenantId;
            }
        });
        _grantResolver.ResolveAsync(TenantId).Returns(PlanGranting(adapter, ShopRole));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await Assert.That(SentClient().AssignedRoleNames!.Contains(ShopRole)).IsFalse();
        await _grantResolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!);
    }

    [Test]
    public async Task A10_UnreadableGrantPlan_SendsNoRoleChangeAtAll()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter, sa => sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]));
        _grantResolver.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Unreadable("roles could not be read"));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        // null on the wire: identity adds nothing and removes nothing.
        await Assert.That(SentClient().AssignedRoleNames).IsNull();
        await _communicationRepository.DidNotReceiveWithAnyArgs()
            .SetBlueprintGrantedRoleNamesAsync(default!, default!, default!, default!);
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Warning).Single())
            .Contains("changed no role").And.Contains("roles could not be read");
    }

    [Test]
    public async Task A11_LegacyAccount_TakesNoGrant()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter, sa => sa.AssignedRoleNames = null);
        _grantResolver.ResolveAsync(TenantId).Returns(PlanGranting(adapter, ShopRole));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        // Legacy: roles unmanaged, so nothing on the wire - also no granted role.
        await Assert.That(SentClient().AssignedRoleNames).IsNull();
        await _grantResolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!);
        await _communicationRepository.DidNotReceiveWithAnyArgs()
            .SetBlueprintGrantedRoleNamesAsync(default!, default!, default!, default!);
    }

    [Test]
    public async Task A12_UserReconcileWithoutUserManagement_ChangesNoRole()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter);
        _grantResolver.ResolveAsync(TenantId).Returns(PlanGranting(adapter, ShopRole));

        var result = await _sut.ReconcileAdapterAsync(TenantId, adapter,
            ServiceAccountReconcileContext.User(callerHasUserManagementRole: false));

        using var _ = Assert.Multiple();
        await Assert.That(result.RoleChangesSkipped).IsTrue();
        await Assert.That(SentClient().AssignedRoleNames).IsNull();
        await _grantResolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!);
    }

    [Test]
    public async Task UserReconcileWithUserManagement_MaterialisesTheGrant()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter);
        _grantResolver.ResolveAsync(TenantId).Returns(PlanGranting(adapter, ShopRole));

        await _sut.ReconcileAdapterAsync(TenantId, adapter,
            ServiceAccountReconcileContext.User(callerHasUserManagementRole: true));

        await Assert.That(SentClient().AssignedRoleNames!).Contains(ShopRole);
    }

    [Test]
    public async Task StandaloneAccount_NeverTakesAnAdapterGrant()
    {
        // A pipeline with its own (Uses-linked) account is not covered by an adapter grant.
        var configuration = new RtServiceAccountConfiguration
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkServiceAccountConfigurationTypeId,
            RtWellKnownName = "shop-dedicated-account",
            ClientId = "shop-dedicated-client",
            ClientSecret = SecretTestValues.Stored(ExistingSecret),
            AssignedRoleNames = new AttributeStringValueList([CommonConstants.CommunicationManagementRole])
        };
        _communicationRepository.GetAdapterForServiceAccountAsync(TenantId, configuration.RtId)
            .Returns((RtAdapter?)null);
        _communicationRepository.GetPipelinesUsingServiceAccountAsync(TenantId, configuration.RtId).Returns([]);

        await _sut.ReconcileConfigurationAsync(TenantId, configuration, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await _grantResolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!);
        await Assert.That(SentClient().AssignedRoleNames).IsEquivalentTo(new[]
            { CommonConstants.CommunicationManagementRole, CommonConstants.StreamDataReaderRole });
    }

    // ---------------------------------------------------------------- F3: revoke events name the blueprint

    [Test]
    public async Task Revoke_AfterUninstall_NamesTheBlueprintFromTheStoredSources()
    {
        // The grant is gone (uninstall): only the provenance knows which blueprint gave the role.
        var adapter = RtEntityCreator.CreateAdapter();
        var account = ArrangeAccount(adapter, sa =>
        {
            sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]);
            sa.BlueprintGrantSources = new AttributeStringValueList([$"{ShopRole}=Shop-1.0.0"]);
        });
        _grantResolver.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Empty);

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await _communicationRepository.Received(1).SetBlueprintGrantedRoleNamesAsync(TenantId, account.RtId,
            Arg.Is<IReadOnlyList<string>>(l => l.Count == 0), Arg.Is<IReadOnlyList<string>>(l => l.Count == 0));
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information).Single())
            .Contains($"Role '{ShopRole}' revoked").And.Contains("blueprint 'Shop-1.0.0'");
    }

    [Test]
    public async Task Revoke_OfAProvenanceWithoutSources_SaysTheBlueprintIsNotRecorded()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter, sa => sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]));
        _grantResolver.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Empty);

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information).Single())
            .Contains("blueprint not recorded");
    }

    [Test]
    public async Task UpdateThatKeepsTheRole_StoresTheNewBlueprintVersion_WithoutAnEvent()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        var account = ArrangeAccount(adapter, sa =>
        {
            sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]);
            sa.BlueprintGrantSources = new AttributeStringValueList([$"{ShopRole}=Shop-0.9.0"]);
        });
        _grantResolver.ResolveAsync(TenantId).Returns(PlanGranting(adapter, ShopRole));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        using var _ = Assert.Multiple();
        await _communicationRepository.Received(1).SetBlueprintGrantedRoleNamesAsync(TenantId, account.RtId,
            Arg.Is<IReadOnlyList<string>>(l => l.SequenceEqual(new[] { ShopRole })),
            Arg.Is<IReadOnlyList<string>>(l => l.SequenceEqual(new[] { ShopRole + "=Shop-1.0.0" })));
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information)).IsEmpty();
    }

    [Test]
    public async Task UnchangedRolesAndSources_WriteNothing()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter, sa =>
        {
            sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]);
            sa.BlueprintGrantSources = new AttributeStringValueList([$"{ShopRole}=Shop-1.0.0"]);
        });
        _grantResolver.ResolveAsync(TenantId).Returns(PlanGranting(adapter, ShopRole));

        await _sut.ReconcileAdapterAsync(TenantId, adapter, ServiceAccountReconcileContext.System);

        await _communicationRepository.DidNotReceiveWithAnyArgs()
            .SetBlueprintGrantedRoleNamesAsync(default!, default!, default!, default!);
    }

    [Test]
    public async Task Provenance_RoundTripsAndSkipsMalformedEntries()
    {
        var parsed = PipelineRoleGrantProvenance.Parse(["B=App-1.0.0", "A=App-1.0.0", "A=Other-2.0.0", "broken", "=x", "y="]);

        await Assert.That(PipelineRoleGrantProvenance.Format(parsed))
            .IsEquivalentTo(new[] { "A=App-1.0.0", "A=Other-2.0.0", "B=App-1.0.0" });
    }

    // ---------------------------------------------------------------- O3: removed adapter loses its granted roles

    private RtServiceAccountConfiguration OrphanAccount(OctoObjectId removedAdapterRtId)
    {
        var configuration = new RtServiceAccountConfiguration
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkServiceAccountConfigurationTypeId,
            RtWellKnownName = PipelineServiceAccountProvisioningService.BuildWellKnownName(removedAdapterRtId),
            ClientId = PipelineServiceAccountProvisioningService.BuildClientId(removedAdapterRtId),
            ClientSecret = SecretTestValues.Stored(ExistingSecret),
            AssignedRoleNames = new AttributeStringValueList([CommonConstants.CommunicationManagementRole]),
            AllowDelegation = true,
            BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]),
            BlueprintGrantSources = new AttributeStringValueList([$"{ShopRole}=Shop-1.0.0"])
        };
        _communicationRepository.GetAdapterForServiceAccountAsync(TenantId, configuration.RtId)
            .Returns((RtAdapter?)null);
        return configuration;
    }

    [Test]
    public async Task Sweep_AccountOfARemovedAdapter_LosesItsGrantedRolesWithoutASecretOnTheWire()
    {
        var removedAdapterRtId = OctoObjectId.GenerateNewId();
        var orphan = OrphanAccount(removedAdapterRtId);
        _communicationRepository.GetAdaptersAsync(TenantId).Returns([]);
        _communicationRepository.GetServiceAccountsAsync(TenantId).Returns([orphan]);
        _grantResolver.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Empty);

        await _sut.EnsureTenantProvisionedAsync(TenantId);

        using var _ = Assert.Multiple();
        var client = SentClient();
        await Assert.That(client.ClientId).IsEqualTo(orphan.ClientId);
        await Assert.That(client.AssignedRoleNames).IsEquivalentTo(new[]
            { CommonConstants.CommunicationManagementRole, CommonConstants.StreamDataReaderRole });
        await Assert.That(client.ClientSecret).IsNull();
        await _communicationRepository.Received(1).SetBlueprintGrantedRoleNamesAsync(TenantId, orphan.RtId,
            Arg.Is<IReadOnlyList<string>>(l => l.Count == 0), Arg.Is<IReadOnlyList<string>>(l => l.Count == 0));
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information).Single())
            .Contains($"Role '{ShopRole}' revoked").And.Contains($"removed adapter '{removedAdapterRtId}'")
            .And.Contains("blueprint 'Shop-1.0.0'");
    }

    [Test]
    public async Task Sweep_AccountStillLinkedToAnAdapter_IsNotTreatedAsRemoved()
    {
        var removedAdapterRtId = OctoObjectId.GenerateNewId();
        var orphan = OrphanAccount(removedAdapterRtId);
        _communicationRepository.GetAdapterForServiceAccountAsync(TenantId, orphan.RtId)
            .Returns(RtEntityCreator.CreateAdapter());
        _communicationRepository.GetAdaptersAsync(TenantId).Returns([]);
        _communicationRepository.GetServiceAccountsAsync(TenantId).Returns([orphan]);
        _grantResolver.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Empty);

        await _sut.EnsureTenantProvisionedAsync(TenantId);

        await _communicationRepository.DidNotReceiveWithAnyArgs()
            .SetBlueprintGrantedRoleNamesAsync(default!, default!, default!, default!);
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information)).IsEmpty();
    }

    [Test]
    public async Task Sweep_AccountWithoutProvenanceOrForAStandaloneName_IsLeftAlone()
    {
        var removed = OrphanAccount(OctoObjectId.GenerateNewId());
        removed.BlueprintGrantedRoleNames = new AttributeStringValueList([]);
        var standalone = OrphanAccount(OctoObjectId.GenerateNewId());
        standalone.RtWellKnownName = "shop-dedicated-account";
        _communicationRepository.GetAdaptersAsync(TenantId).Returns([]);
        _communicationRepository.GetServiceAccountsAsync(TenantId).Returns([removed, standalone]);
        _grantResolver.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Empty);

        await _sut.EnsureTenantProvisionedAsync(TenantId);

        await _communicationRepository.DidNotReceiveWithAnyArgs()
            .SetBlueprintGrantedRoleNamesAsync(default!, default!, default!, default!);
    }

    [Test]
    public async Task OwnerRtIdOfAdapterAccount_ReadsOnlyTheDeterministicName()
    {
        var id = OctoObjectId.GenerateNewId();
        using var _ = Assert.Multiple();
        await Assert.That(PipelineServiceAccountProvisioningService.OwnerRtIdOfAdapterAccount(
            PipelineServiceAccountProvisioningService.BuildWellKnownName(id))).IsEqualTo(id.ToString());
        await Assert.That(PipelineServiceAccountProvisioningService.OwnerRtIdOfAdapterAccount("pipeline-service-account-x"))
            .IsNull();
        await Assert.That(PipelineServiceAccountProvisioningService.OwnerRtIdOfAdapterAccount("shop-dedicated-account"))
            .IsNull();
        await Assert.That(PipelineServiceAccountProvisioningService.OwnerRtIdOfAdapterAccount(null)).IsNull();
    }

    [Test]
    public async Task Sweep_PlantedConfigurationNamingAnotherClient_ChangesNoClientAndWarns()
    {
        // A configuration with the adapter-account name of a removed (or never existing) adapter that names another,
        // live client: the sweep must not send that client a role set.
        var removedAdapterRtId = OctoObjectId.GenerateNewId();
        var planted = OrphanAccount(removedAdapterRtId);
        planted.ClientId = "octo-pipeline-sa-6a0e000000000000000a0001";
        planted.AssignedRoleNames = new AttributeStringValueList([CommonConstants.CommunicationManagementRole]);
        _communicationRepository.GetAdaptersAsync(TenantId).Returns([]);
        _communicationRepository.GetServiceAccountsAsync(TenantId).Returns([planted]);
        _grantResolver.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Empty);

        await _sut.EnsureTenantProvisionedAsync(TenantId);

        using var _ = Assert.Multiple();
        var sentClients = _commandClient.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICommandClient<CreateIdentityDataCommandRequest>.GetResponse))
            .SelectMany(c => ((CreateIdentityDataCommandRequest)c.GetArguments()[0]!).Clients ?? [])
            .Select(c => c.ClientId)
            .ToList();
        await Assert.That(sentClients).IsEmpty();
        await _communicationRepository.DidNotReceiveWithAnyArgs()
            .SetBlueprintGrantedRoleNamesAsync(default!, default!, default!, default!);
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Warning).Single())
            .Contains("names the client 'octo-pipeline-sa-6a0e000000000000000a0001'");
        await Assert.That(StoredEventMessages(RtEventLevelsEnum.Information)).IsEmpty();
    }
}
