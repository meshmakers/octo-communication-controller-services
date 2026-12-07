using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.Runtime.Engine.Secrets;
using Meshmakers.Octo.Sdk.Common.Encryption;
using MartinCostello.Logging.XUnit;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.DeploymentSites;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Services.Defaults;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Notifications.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Fixtures;

/// <summary>
/// Base fixture that provides a service collection and service provider.
/// This is the foundation for all integration test fixtures.
/// </summary>
public abstract class ServiceCollectionFixture : ITestOutputHelperAccessor, IAsyncLifetime
{
    private bool _isInitialized;

    /// <summary>In-memory CK catalog for models a test installs through the service path.</summary>
    public TestCkModelCatalog TestCkModelCatalog { get; } = new();

    protected ServiceCollectionFixture()
    {
        Services = new ServiceCollection();

        // Add infrastructure with short service name (MongoDB app name limit is 128 bytes)
        Services.AddOctoServiceInfrastructure("CommCtrlTests", _ => { });

        // Add CK models FIRST (order matters: base models first, then dependent models)
        // IMPORTANT: CK models must be registered before AddMongoDbRuntimeRepository()
        // to ensure BSON class maps are available for typed entity deserialization
        Services.AddCkModelSystemV2();
        Services.AddCkModelSystemBotV3();
        Services.AddCkModelSystemCommunicationV4();
        Services.AddCkModelSystemNotificationV2();

        // Add runtime engine with MongoDB AFTER CK models
        Services.AddRuntimeEngine()
            .AddMongoDbRuntimeRepository();

        // Historic or published System models (System.Bot 3.4.0, System.Communication 3.x / 4.10.0) are installed
        // through the service path from this in-memory catalog: the caller overload of ImportCkModelAsync refuses
        // service-managed models.
        Services.AddSingleton(TestCkModelCatalog);
        Services.AddSingleton<ICatalog>(TestCkModelCatalog);

        // AB#5537: a generated key ring (per fixture, never fixed key material) — the engine
        // encrypts Secret attributes on write and the controller reveals them for adapters and
        // workloads through IWorkloadEncryptionService.
        var secretKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        Services.Configure<SecretEncryptionOptions>(options =>
        {
            options.Keys ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            options.Keys["k1"] = secretKey;
            options.ActiveKeyId = "k1";
            options.LegacyV1Key = secretKey;
        });
        Services.AddSingleton<IInstanceSecretCrypto, InstanceSecretCrypto>();
        Services.AddSingleton<IWorkloadEncryptionService, WorkloadEncryptionService>();
        Services.AddSingleton<IExecutionEnvelope, ExecutionEnvelope>();

        // Add communication controller services
        Services.AddSingleton<ICommunicationRepository, CommunicationRepository>();
        Services.AddSingleton<ICommunicationEventService, CommunicationEventService>();
        Services.AddSingleton<IPipelineSchemaValidator, PipelineSchemaValidator>();
        Services.AddSingleton<IPipelineDefinitionService, PipelineDefinitionService>();
        // AB#4984: AdapterService/DeploymentSiteService take the on-demand capability service. The real
        // implementation is pure over the repository/cache/parser registered above, so the
        // integration tests exercise the real trigger classification.
        Services.AddSingleton<IWorkloadOnDemandCapabilityService, WorkloadOnDemandCapabilityService>();
        // AB#4924: "whose node descriptors decide what this adapter can run" — the adapter's own
        // when dedicated, the lending pool's members' when Leased. Real implementation over the
        // adapter cache and the pool connection manager registered below.
        Services.AddSingleton<IAdapterNodeCapabilityService, AdapterNodeCapabilityService>();
        // AB#4924: AdapterService takes the execution-class resolver, which classifies a
        // pipeline's trigger nodes when the definition is saved. Real implementation over the
        // capability service above, so the integration tests exercise the real classification
        // rather than a stub that cannot disagree with production.
        Services.AddSingleton<IPipelineExecutionClassService, PipelineExecutionClassService>();
        // AB#5027: AdapterService takes the pipeline service-account resolver. Real implementation
        // over the repository registered above, so the association traversal is exercised for real.
        Services.AddSingleton<IPipelineServiceAccountResolver, PipelineServiceAccountResolver>();
        // AB#5111: AdapterService takes the workload template resolver to resolve the IssuerUri
        // deploy-time token in the service-account projection. Real implementation over default
        // (empty) options — with no ServiceUrls configured the {{service.authority}} token falls
        // back to AuthorityUrl, which is exactly the local-dev shape.
        Services.AddOptions<CommunicationControllerOptions>();
        Services.AddSingleton<IWorkloadTemplateResolver, WorkloadTemplateResolver>();
        // AB#5027 phase 2: DeploymentSiteService takes the provisioning service. Substituted here — the real
        // one talks to the identity service over the distribution event hub, which the integration
        // fixture does not run; the repository-side entity + edge write it performs is covered
        // directly by Repository/PipelineServiceAccountRepositoryTests.
        Services.AddSingleton(Substitute.For<IPipelineServiceAccountProvisioningService>());
        // AB#5112: AdapterService takes the identity-client reader (hardened deploy guard) and the
        // guard options. Substituted for the same reason as the provisioning service above — the
        // real reader talks HTTP to the identity service, which the fixture does not run. It is
        // stubbed to answer Unavailable (a bare substitute would return null and NRE), which the
        // guard treats as non-blocking by contract — exactly the identity-less deployment shape.
        var identityClientReader = Substitute.For<IIdentityClientReader>();
        identityClientReader
            .GetClientAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>())
            .Returns(IdentityClientLookup.Unavailable("integration fixture runs no identity service"));
        identityClientReader
            .GetActorClientIdsAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(IdentityClientActorsLookup.Unavailable("integration fixture runs no identity service"));
        Services.AddSingleton(identityClientReader);
        Services.AddOptions<ServiceAccountGuardOptions>();
        Services.AddSingleton<IServiceAccountHealthService, ServiceAccountHealthService>();
        // AB#5113: the rights analysis is pure over the repository/resolver/parser registered
        // above — real implementation, no identity REST involved (the System.Identity reads go
        // through the tenant repository).
        Services.AddSingleton<IServiceAccountRightsAnalysisService, ServiceAccountRightsAnalysisService>();
        Services.AddSingleton<IAdapterConnectionTracker, AdapterConnectionTracker>();
        // AB#5618: AdapterService stamps status reports with the controller clock (Program.cs
        // registers TimeProvider.System the same way).
        Services.AddSingleton(TimeProvider.System);
        Services.AddSingleton<IAdapterService, AdapterService>();
        Services.AddSingleton<IWorkloadHostnameIndexRefreshSignal, WorkloadHostnameIndexRefreshSignal>();
        Services.AddSingleton<ISecretDefaultProvisioningService, SecretDefaultProvisioningService>();
        Services.AddSingleton<IDeploymentSiteService, DeploymentSiteService>();
        Services.AddSingleton<IPipelineDebugService, PipelineDebugService>();
        Services.AddTransient<ITriggerManagementService, TriggerManagementService>();

        // Same wiring as Program.cs: IConfigurationService is the per-tenant serialized service over the creator.
        Services.AddCommunicationConfigurationService();
        Services.AddSingletonMultipleInterfaces<DeploymentSiteHubCache, IDeploymentSiteCache, IDeploymentSiteCachePublish>();
        Services.AddSingletonMultipleInterfaces<AdapterCache, IAdapterCache, IAdapterCachePublish>();

        // Legacy IPoolHubCallbacks/PoolHubCallbacks were removed when /poolHub
        // collapsed into /operatorHub — tenant pre-update fan-out now flows
        // through IOperatorConnectionManager.
        Services.AddSingleton<IAdapterHubCallbacks, AdapterHubCallbacks>();

        // Add notification services
        Services.AddScoped<IEventRepository, EventRepository>();

        // Reset tenant notification to default implementation without using RabbitMQ
        Services.AddSingleton<ITenantNotifications, DefaultTenantNotifications>();

        // Add mock command clients (required by TriggerManagementService and DefaultConfigurationCreatorService)
        // These are normally provided by the distribution event hub but are not needed for integration tests
        Services.AddSingleton(Substitute.For<ICommandClient<RemoveRecurringJobsByScheduleGroupRequest>>());
        Services.AddSingleton(Substitute.For<ICommandClient<CreateIdentityDataCommandRequest>>());
        Services.AddSingleton(Substitute.For<IRoutedCommandClient<ExecutePipelineRequest>>());
        Services.AddSingleton(Substitute.For<IDistributionEventHubService>());

        // AB#4918: AdapterService and TriggerManagementService take the on-demand lifecycle
        // service (wake gates / Configured hook). The integration tests exercise repository and
        // config flows, not the lifecycle state machine — a substitute keeps every gate a no-op
        // (same pattern as the command clients above).
        Services.AddSingleton(Substitute.For<IWorkloadLifecycleService>());

        // AB#4924 §14: TriggerManagementService and LeaseService now take the lifecycle configuration
        // service for the per-tenant leasing kill switch. The REAL one, not a substitute — it reads
        // the tenant key-value store this fixture already provides, and a substitute would make every
        // integration assertion about the switch a tautology about the substitute. A tenant that never
        // set the flag answers false, which is exactly the default under test.
        Services.AddSingleton<ILifecycleConfigurationService, LifecycleConfigurationService>();

        // Add mock SignalR hub contexts (required by hub callbacks). PoolHub
        // is gone — its responsibilities collapsed into OperatorHub.
        Services.AddSingleton(Substitute.For<IHubContext<AdapterHub>>());
        Services.AddSingleton(Substitute.For<IHubContext<OperatorHub>>());

        // AB#4924 increment 6: the lease path. Registered here as well as in Program.cs because this
        // fixture composes the graph by hand — a service the host resolves but this fixture does not
        // register fails at resolution time, in a test that has nothing to do with the change. That
        // gap has already shipped four red integration tests on this branch once.
        Services.AddSingleton(Substitute.For<IHubContext<AdapterPoolHub>>());
        Services.AddSingleton<IAdapterPoolConnectionManager, AdapterPoolConnectionManager>();
        // AB#7473: the provenance gate of GrantLeaseAsync is exercised against real MongoDB, so the lease service
        // is resolvable here. The tenant-tree and credential collaborators sit behind the gate and are substituted.
        Services.AddSingleton(Substitute.For<ITenantLendingScopeResolver>());
        Services.AddSingleton(Substitute.For<ITenantDatabaseCredentialResolver>());
        Services.AddSingleton<ILeaseSchedulerWakeSignal, LeaseSchedulerWakeSignal>();
        // AB#7476: the controller-owned single-use claim records (system database).
        Services.AddSingleton<IExecutionLeaseClaimStore, ExecutionLeaseClaimStore>();
        Services.AddSingleton<ILeaseService, LeaseService>();

        // AB#4924 increment 7: the queue and its scheduler. Same rule as the line above — the host
        // resolves ILeaseSchedulerService from ExecutionCleanupBackgroundService and from
        // AdapterPoolController, so a fixture that does not register it fails somewhere unrelated.
        Services.AddSingleton<ILeaseSchedulerService, LeaseSchedulerService>();

        // Add logging with xUnit output
        Services.AddLogging(loggingBuilder =>
        {
            loggingBuilder.ClearProviders();
            loggingBuilder.SetMinimumLevel(LogLevel.Trace);
            loggingBuilder.AddXUnit(this);
        });
    }

    public ServiceCollection Services { get; }

    public ServiceProvider? Provider { get; private set; }

    public Xunit.ITestOutputHelper? OutputHelper { get; set; }

    public void EnsureInitialized()
    {
        if (!_isInitialized)
        {
            throw new InvalidOperationException("Fixture is not initialized. Call InitializeAsync first.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeServicesAsync();

        if (Provider is not null)
        {
            await Provider.DisposeAsync();
        }
    }

    public async ValueTask InitializeAsync()
    {
        if (_isInitialized)
        {
            return;
        }

        await InitializeServicesAsync();
    }

    protected virtual Task InitializeServicesAsync()
    {
        Provider = Services.BuildServiceProvider();
        _isInitialized = true;

        return Task.CompletedTask;
    }

    protected abstract Task DisposeServicesAsync();

    public T GetService<T>() where T : notnull
    {
        EnsureInitialized();
        return Provider!.GetRequiredService<T>();
    }

    public ISystemContext GetSystemContext()
    {
        EnsureInitialized();
        return Provider!.GetRequiredService<ISystemContext>();
    }
}
