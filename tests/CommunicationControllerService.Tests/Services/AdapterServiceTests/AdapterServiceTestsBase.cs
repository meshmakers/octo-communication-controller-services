using System.Diagnostics.CodeAnalysis;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.AdapterServiceTests;

internal abstract class AdapterServiceTestsBase
{
    protected readonly string TenantId = "tenantId";
    protected readonly string ConnectionId = "connectionId";
    protected readonly AdapterService AdapterService;
    protected readonly IAdapterHubCallbacks AdapterHubCallbacks;
    protected readonly IAdapterCache AdapterCache;
    protected readonly ICommunicationRepository CommunicationRepository;
    protected readonly IAdapterCachePublish AdapterCachePublish;
    protected readonly ICommunicationEventService CommunicationEventService;
    protected readonly IPipelineSchemaValidator PipelineSchemaValidator;
    protected readonly IPipelineDefinitionService PipelineDefinitionService;
    // Real tracker (simple, deterministic) so the Online/Offline write paths exercise real
    // liveness tracking and the reconciliation tests can observe HasLiveConnection end-to-end.
    protected readonly AdapterConnectionTracker AdapterConnectionTracker;
    protected readonly FixedTimeProvider Clock = new(DateTime.UtcNow);
    protected readonly IWorkloadLifecycleService WorkloadLifecycleService = Substitute.For<IWorkloadLifecycleService>();
    protected readonly ITriggerManagementService TriggerManagementService = Substitute.For<ITriggerManagementService>();
    // Real capability service (AB#4984) on top of the substituted repository/cache so the
    // OnDemand deploy gates run the real trigger classification against real YAML.
    protected readonly IWorkloadOnDemandCapabilityService OnDemandCapabilityService;
    // Real resolver (AB#5027) on top of the substituted repository so the deploy gate and the
    // configuration projection run the real override-beats-default resolution.
    protected readonly IPipelineServiceAccountResolver ServiceAccountResolver;
    /// <summary>
    /// AB#5027: the base arranges a properly provisioned tenant — every adapter resolves to this
    /// service account by default, so the mandatory-identity deploy gate is satisfied and the
    /// pre-existing suites keep exercising what they were written for. Tests for the gate itself
    /// re-stub <c>GetServiceAccountForAdapterAsync</c> to return null.
    /// </summary>
    protected readonly RtServiceAccountConfiguration DefaultAdapterServiceAccount;

    /// <summary>
    /// AB#5027: the shape the projected adapter default takes in a
    /// <see cref="PipelineConfigurationDto" />. Tests that pre-seed an "already deployed"
    /// configuration need it, otherwise the freshly built configuration differs from the cached
    /// one purely because of the projection.
    /// </summary>
    protected ConfigurationDto DefaultAdapterServiceAccountDto => new(
        DefaultAdapterServiceAccount.RtId,
        DefaultAdapterServiceAccount.CkTypeId!,
        DefaultAdapterServiceAccount.RtWellKnownName!,
        // AB#5537: the projection reveals the (Secret) client secret.
        DefaultAdapterServiceAccount.SerializeWithRevealedSecrets(EncryptionService, TenantId));

    protected readonly AdapterTenant AdapterTenant;

    /// <summary>
    /// AB#4924: the real pool-member registry. A leased deploy resolves its node descriptors and
    /// pipeline schema out of this, so the leased suites register a member here instead of adding
    /// an adapter to <see cref="AdapterTenant" /> — which is the whole point: a leased adapter never
    /// appears in <c>AdapterById</c>.
    /// </summary>
    protected readonly AdapterPoolConnectionManager PoolConnectionManager = new();

    /// <summary>
    /// AB#5111: the options instance behind both the service's IOptions and the real
    /// <see cref="WorkloadTemplateResolver" /> the service uses to resolve the IssuerUri token —
    /// tests mutate <c>ServiceUrls</c> / <c>AuthorityUrl</c> on it (the resolver re-snapshots per
    /// call, so no rebuild is needed).
    /// </summary>
    /// <remarks>
    /// AB#9776: <c>AuthorityUrl</c> is the issuer the default service account of
    /// <see cref="RtEntityCreator.CreateServiceAccountConfiguration" /> names, so the deploy guard's own-issuer check
    /// passes everywhere it is not the subject under test.
    /// </remarks>
    protected readonly CommunicationControllerOptions ControllerOptions = new()
    {
        AuthorityUrl = "https://identity.example.com"
    };

    /// <summary>
    /// AB#5112: the base arranges a verifiable identity — the reader answers "Found" for any
    /// client, so the hardened deploy guard passes everywhere it is not the subject under test.
    /// Guard tests re-stub this to NotFound / Unavailable.
    /// </summary>
    protected readonly IIdentityClientReader IdentityClientReader = Substitute.For<IIdentityClientReader>();

    /// <summary>
    /// AB#5112: mutable guard options (default: identity-client check ON, matching production);
    /// the option-disabled pass-through test flips <see cref="ServiceAccountGuardOptions.CheckIdentityClient" />.
    /// </summary>
    protected readonly ServiceAccountGuardOptions GuardOptions = new();

    /// <summary>
    /// AB#5128: the ambient HTTP context the elevation guard reads the caller principal from.
    /// Default: no HttpContext (a system-initiated deploy), so suites that never touch elevation
    /// are unaffected. Elevation tests call <see cref="SetCaller" /> to install a caller with or
    /// without the UserManagement role.
    /// </summary>
    protected readonly IHttpContextAccessor HttpContextAccessor = Substitute.For<IHttpContextAccessor>();

    /// <summary>
    /// AB#5537: generated key ring + the controller's real reveal point — the configuration
    /// projection reveals Secret attributes through it.
    /// </summary>
    protected readonly TestSecretEncryption SecretEncryption = TestSecretEncryption.Create();

    protected IWorkloadEncryptionService EncryptionService => SecretEncryption.EncryptionService;

    protected AdapterServiceTestsBase() : this(null)
    {
    }

    /// <summary>
    /// AB#5827: suites that exercise the interplay of registration and tenant pre/post-update need
    /// the REAL <see cref="Caches.Adapters.AdapterCache" /> — the substitute hands out one fixed
    /// <see cref="AdapterTenant" /> forever, so the instance swap the race is about cannot happen.
    /// With a real cache the tenant is enabled through it and <see cref="AdapterTenant" /> is the
    /// instance current at construction time.
    /// </summary>
    [SuppressMessage("Substitute creation", "NS2002:Constructor parameters count mismatch.")]
    protected AdapterServiceTestsBase(IAdapterCache? realAdapterCache)
    {
        AdapterHubCallbacks = Substitute.For<IAdapterHubCallbacks>();
        AdapterCache = realAdapterCache ?? Substitute.For<IAdapterCache>();
        CommunicationRepository = Substitute.For<ICommunicationRepository>();
        AdapterCachePublish = Substitute.For<IAdapterCachePublish>();
        CommunicationEventService = Substitute.For<ICommunicationEventService>();
        PipelineSchemaValidator = Substitute.For<IPipelineSchemaValidator>();
        // Real parser (pure, dependency-free) so deprecated-node detection works against real YAML
        PipelineDefinitionService = new PipelineDefinitionService();
        var options = Substitute.For<IOptions<CommunicationControllerOptions>>();
        options.Value.Returns(ControllerOptions);
        var optionsMonitor = Substitute.For<IOptionsMonitor<CommunicationControllerOptions>>();
        optionsMonitor.CurrentValue.Returns(ControllerOptions);
        AdapterConnectionTracker = new AdapterConnectionTracker();
        OnDemandCapabilityService = new WorkloadOnDemandCapabilityService(CommunicationRepository,
            AdapterCache, PipelineDefinitionService);
        ServiceAccountResolver = new PipelineServiceAccountResolver(CommunicationRepository);
        DefaultAdapterServiceAccount = RtEntityCreator.CreateServiceAccountConfiguration();
        var guardOptions = Substitute.For<IOptions<ServiceAccountGuardOptions>>();
        guardOptions.Value.Returns(GuardOptions);
        AdapterService = new AdapterService(CommunicationRepository, AdapterCache, AdapterHubCallbacks,
            CommunicationEventService, PipelineSchemaValidator, PipelineDefinitionService,
            AdapterConnectionTracker, options, WorkloadLifecycleService, OnDemandCapabilityService,
            // Real service (AB#4924): the execution class is resolved from real YAML on the deploy
            // path, so a substitute would hide exactly the wiring this is meant to exercise.
            new PipelineExecutionClassService(
                new AdapterNodeCapabilityService(AdapterCache, PoolConnectionManager, CommunicationRepository), PipelineDefinitionService),
            // Real service (AB#4924), same reasoning: it decides whether the deploy path validates
            // and classifies against the adapter's own descriptors or the lending pool's.
            new AdapterNodeCapabilityService(AdapterCache, PoolConnectionManager, CommunicationRepository),
            ServiceAccountResolver,
            // Real resolver (AB#5111), same reasoning as the service-account resolver above: the
            // IssuerUri token resolution in the configuration projection runs the real machinery.
            new WorkloadTemplateResolver(optionsMonitor),
            IdentityClientReader, HttpContextAccessor, guardOptions,
            // AB#5537: the real reveal point over a generated key ring, so the configuration
            // projection runs ConfigurationSecretSerializer exactly as in production.
            EncryptionService,
            // AB#5618: status reports are stamped with the controller clock; fixed so tests can assert it.
            Clock,
            CreateServiceScopeFactory());
        AdapterTenant = realAdapterCache?.AddOrUpdateTenant(TenantId) ?? new AdapterTenant(AdapterCachePublish, TenantId);

        // AB#5128: NSubstitute recursively auto-mocks HttpContext (non-null) by default, which
        // would look like a caller with no roles; make the default an explicit null so the base
        // represents a system-initiated deploy until a test calls SetCaller.
        HttpContextAccessor.HttpContext.Returns((HttpContext?)null);

        if (realAdapterCache == null)
        {
            InitAdapterCache();
        }

        InitAdapterServiceAccount();
        InitIdentityClientReader();
        InitSignalChannels();
        SimulateAdapterDeploymentCallback();
    }

    private IServiceScopeFactory CreateServiceScopeFactory()
    {
        var serviceScopeFactory = Substitute.For<IServiceScopeFactory>();
        serviceScopeFactory.CreateScope().ServiceProvider.GetService(typeof(ITriggerManagementService))
            .Returns(TriggerManagementService);
        return serviceScopeFactory;
    }

    /// <summary>
    /// AB#5145: the configuration projection reads the tenant's SignalChannel on every pipeline —
    /// default to "no channel" explicitly so the pre-existing suites keep their configuration
    /// shapes. Projection tests re-stub <c>GetSignalChannelsAsync</c>.
    /// </summary>
    [SuppressMessage("Non-substitutable member", "NS1004:Argument matcher used with a non-virtual member of a class.")]
    private void InitSignalChannels()
    {
        CommunicationRepository
            .GetSignalChannelsAsync(Arg.Any<string>())
            .Returns([]);
    }
    
    [SuppressMessage("Non-substitutable member", "NS1004:Argument matcher used with a non-virtual member of a class.")]
    private void InitAdapterCache()
    {
        AdapterCache.TryGetTenant(TenantId, out Arg.Any<AdapterTenant?>())
            .Returns(x =>
            {
                x[1] = AdapterTenant;
                return true;
            });
    }

    /// <summary>
    /// AB#5027: default the tenant to "adapter has a service account linked", so the mandatory
    /// deploy gate passes everywhere it is not the subject under test.
    /// </summary>
    [SuppressMessage("Non-substitutable member", "NS1004:Argument matcher used with a non-virtual member of a class.")]
    private void InitAdapterServiceAccount()
    {
        CommunicationRepository
            .GetServiceAccountForAdapterAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>())
            .Returns(DefaultAdapterServiceAccount);
    }

    /// <summary>
    /// AB#5112: default the identity to "client exists", so the hardened guard passes everywhere
    /// it is not the subject under test (mirrors <see cref="InitAdapterServiceAccount" />).
    /// </summary>
    private void InitIdentityClientReader()
    {
        IdentityClientReader
            .GetClientAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
            .Returns(callInfo => new IdentityClientLookup(IdentityClientLookupStatus.Found,
                new ClientDto { ClientId = callInfo.ArgAt<string>(1) }, null, null));
    }

    [SuppressMessage("Non-substitutable member", "NS1004:Argument matcher used with a non-virtual member of a class.")]
    private void SimulateAdapterDeploymentCallback()
    {
        AdapterHubCallbacks.AdapterConfigurationUpdatedAsync(Arg.Any<string>(), Arg.Any<AdapterConfigurationDto>())
            .Returns(callInfo =>
            {
                var adapterConfiguration = callInfo.Arg<AdapterConfigurationDto>();
                _ = Task.Run(async () =>
                {
                    await AdapterService.UpdateConfigurationStateAsync(TenantId, adapterConfiguration.AdapterRtEntityId,
                        new DeploymentResult { IsSuccess = true });
                });
                return Task.CompletedTask;
            });
    }
    
    protected void InitAdapterConfiguration(RtAdapter rtAdapter, RtDataFlow rtDataFlow,
        List<RtPipeline> rtPipelines)
    {
        CommunicationRepository.GetAdapterAsync(TenantId, rtAdapter.ToRtEntityId())
            .Returns(rtAdapter);
        CommunicationRepository.GetPipelinesAsync(TenantId, rtAdapter.ToRtEntityId())
            .Returns(rtPipelines);
        foreach (var rtPipeline in rtPipelines)
        {
            CommunicationRepository.GetDataFlowByPipelineAsync(TenantId, rtPipeline.RtId)
                .Returns(rtDataFlow);
        }
    }

    /// <summary>
    /// AB#5128: installs an HTTP caller principal on the ambient context so the elevation guard
    /// sees a caller. Pass <paramref name="withUserManagementRole"/> to grant the elevation role
    /// (emitted under the raw <c>role</c> claim, exactly as the JWT pipeline delivers it — see
    /// <c>PrincipalRoleExtensions</c>).
    /// </summary>
    protected void SetCaller(bool withUserManagementRole)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "test-caller") };
        if (withUserManagementRole)
        {
            claims.Add(new Claim("role", CommonConstants.UserManagementRole));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
        var httpContext = new DefaultHttpContext { User = principal };
        HttpContextAccessor.HttpContext.Returns(httpContext);
    }
}
