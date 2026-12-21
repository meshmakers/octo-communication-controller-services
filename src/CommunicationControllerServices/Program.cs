using Duende.IdentityModel;
using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.BackgroundServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.DeploymentSites;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Configuration;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Consumers;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Extensions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Middleware;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Resources;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.WorkloadConfig;
using Meshmakers.Octo.Sdk.Common.Encryption;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Extensions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Meshmakers.Octo.Services.Infrastructure.Blueprints;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Notifications.Generated.System.Notification.v2;
using Meshmakers.Octo.Services.Notifications.Services;
using Meshmakers.Octo.Services.Observability;
using Meshmakers.Octo.Services.Swagger.Configuration;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NLog;
using NLog.Web;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

// AB#5866: capture the process start before anything else. The broadcast consumers drop messages
// stamped before this instant; the value used to be a lazily initialised static that only got set
// by the first consumed message, so that message was always dropped as "old".
var controllerStartTime = new ControllerStartTime(DateTime.UtcNow);

// NLog: set up the logger first to catch all errors
var nLogFactory = LogManager.Setup().RegisterNLogWeb().LoadConfigurationFromFile("nlog.config").LogFactory;
// AB#10133: a gate's connection refusal is logged once, at Warning, by the gate - not a second time at Error by
// SignalR's HubConnectionHandler (see HubConnectionRefusal).
HubConnectionRefusal.InstallLogFilter(nLogFactory);
var logger = nLogFactory.GetCurrentClassLogger();

try
{
    logger.Debug("init main");

    var builder = WebApplication.CreateBuilder(args);

    builder.AddObservability()
        .AddSystemContextHealthCheck()
        .AddAdapterHealthChecks();

    builder.Services.Configure<OctoSystemConfiguration>(options =>
        builder.Configuration.GetSection("System").Bind(options));
    builder.Services.Configure<CommunicationControllerOptions>(options =>
        builder.Configuration.GetSection("CommunicationController").Bind(options));
    // Bind blueprint variable context (octo.version/environment/systemTenantId) so the
    // default IBlueprintVariableProvider surfaces values from helm-injected
    // OCTO_BLUEPRINTS__* environment variables instead of falling back to defaults.
    builder.Services.Configure<OctoBlueprintVariablesOptions>(options =>
        builder.Configuration.GetSection(OctoBlueprintVariablesOptions.SectionName).Bind(options));
    builder.Services.AddOctoTenantIdRouteConstraint();

    // NLog: Setup NLog for Dependency injection
    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(LogLevel.Trace);
    builder.Host.UseNLog();

    // additional providers here needed.
    // allow environment variables to override values from other providers.
    builder.Configuration.AddEnvironmentVariables("OCTO_").AddCommandLine(args)
        .AddUserSecrets(typeof(Program).Assembly, true);

    builder.Services.AddSingleton(controllerStartTime);
    builder.Services.AddSingleton<ICommunicationRepository, CommunicationRepository>();
    builder.Services.AddSingleton<ICommunicationEventService, CommunicationEventService>();
    builder.Services.AddSingleton<IInstanceSecretCrypto, InstanceSecretCrypto>();
    builder.Services.AddSingleton<IWorkloadEncryptionService, WorkloadEncryptionService>();
    builder.Services.AddSingleton<IExecutionEnvelope, ExecutionEnvelope>();
    // AB#7476: the controller-owned single-use lease claims (system database, not a CK entity).
    builder.Services.AddSingleton<IExecutionLeaseClaimStore, ExecutionLeaseClaimStore>();
    builder.Services.AddSingleton<IWorkloadTemplateResolver, WorkloadTemplateResolver>();
    builder.Services.AddSingleton<IWorkloadConfigFileBuilder, WorkloadConfigFileBuilder>();
    builder.Services.AddSingleton<IShutdownState, HostApplicationShutdownState>();
    builder.Services.AddSingleton<ILifecycleConfigurationService, LifecycleConfigurationService>();
    builder.Services.AddSingleton<IWorkloadLifecycleService, WorkloadLifecycleService>();
    builder.Services.AddSingleton<IWorkloadOnDemandCapabilityService, WorkloadOnDemandCapabilityService>();
    // AB#4924 - resolves the tenant subtree an adapter pool may lend to. Singleton because it
    // caches the tenant-tree walk for 30s; the walk opens an admin session per descendant and
    // must not run per work item.
    builder.Services.AddSingleton<ITenantLendingScopeResolver, TenantLendingScopeResolver>();
    // AB#4924 - answers "whose node descriptors decide what this adapter can run": the adapter's own
    // when dedicated, the lending pool's members' when Leased. Singleton, and it reads only in-memory
    // registries (the adapter cache and the pool connection manager).
    builder.Services.AddSingleton<IAdapterNodeCapabilityService, AdapterNodeCapabilityService>();
    // AB#4924 - resolves a pipeline's scheduling class from its trigger node, on save.
    builder.Services.AddSingleton<IPipelineExecutionClassService, PipelineExecutionClassService>();
    builder.Services.AddSingleton<IPipelineServiceAccountResolver, PipelineServiceAccountResolver>();
    // AB#4924 - resolves the BORROWER's database credential for a lease. Singleton and stateless; it
    // reads the tenant record and this installation's datasource configuration. This is the only
    // place a tenant database credential is produced for a pool member, and the only line AB#5255
    // has to change.
    builder.Services.AddSingleton<ITenantDatabaseCredentialResolver, TenantDatabaseCredentialResolver>();
    // AB#6550: reads and judges the blueprint role grants (PipelineRoleGrant) for the service-account reconcile, the
    // health and the roleGrants endpoint.
    builder.Services.AddSingleton<IPipelineRoleGrantResolver, PipelineRoleGrantResolver>();
    builder.Services.AddSingleton<IPipelineRoleGrantReportService, PipelineRoleGrantReportService>();
    builder.Services
        .AddSingleton<IPipelineServiceAccountProvisioningService, PipelineServiceAccountProvisioningService>();
    builder.Services
        .AddSingleton<IServiceAccountImpersonationSwitchService, ServiceAccountImpersonationSwitchService>();
    // AB#11118 - the per-workload host client of an agent host workload: rotated on deploy, revoked on undeploy.
    builder.Services.AddSingleton<IAgentHostClientProvisioningService, AgentHostClientProvisioningService>();

    // AB#5271 - keeps each borrowing tenant's LentAdapterPool mirrors in step with what its
    // ancestors and siblings lend it. Singleton and stateless, next to the service-account
    // provisioning it mirrors in shape; both are driven from the same tenant-start hook.
    builder.Services
        .AddSingleton<IAdapterPoolMirrorProvisioningService, AdapterPoolMirrorProvisioningService>()
        .AddSingleton<ISecretDefaultProvisioningService, SecretDefaultProvisioningService>();

    // AB#5112: identity-health aggregate + hardened deploy guard. The reader answers "does the
    // identity client exist / what does it carry" by forwarding the calling user's bearer token to
    // the identity REST API — see IIdentityClientReader for why neither the bus (write-only
    // command) nor the SDK service client (second transport, no bootstrap credential) can carry
    // this read. The tight timeout bounds what an unreachable identity service may cost a deploy:
    // the guard treats a failed lookup as non-blocking, but only after it has failed.
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddHttpClient(IdentityClientReader.HttpClientName,
        client => client.Timeout = TimeSpan.FromSeconds(10));
    builder.Services.AddSingleton<IIdentityClientReader, IdentityClientReader>();
    builder.Services.AddSingleton<IServiceAccountHealthService, ServiceAccountHealthService>();

    // AB#5113: read-only rights analysis — touched CK types × data policies × declared roles.
    // Pure tenant-repository reads (System.Communication and System.Identity RT collections),
    // no identity REST involved.
    builder.Services.AddSingleton<IServiceAccountRightsAnalysisService, ServiceAccountRightsAnalysisService>();

    // AB#5143: tenant self-service Signal channel. The bridge (bbernhard/signal-cli-rest-api) is
    // unauthenticated and cluster-internal — this controller is the ONLY component allowed to call
    // it. A bridge register can legitimately take 10-30s while signal-cli talks to the Signal
    // servers, hence the 60s timeout.
    builder.Services.AddHttpClient(SignalBridgeClient.HttpClientName,
        client => client.Timeout = TimeSpan.FromSeconds(60));
    builder.Services.AddSingleton<ISignalBridgeClient, SignalBridgeClient>();
    builder.Services.AddSingleton<ISignalChannelService, SignalChannelService>();
    builder.Services.AddSingleton<IWorkloadHostnameIndex, WorkloadHostnameIndex>();
    builder.Services.AddSingleton<IWorkloadHostnameIndexRefreshSignal, WorkloadHostnameIndexRefreshSignal>();
    builder.Services.AddSingleton<IWorkloadHostnameClaimGuard, WorkloadHostnameClaimGuard>();
    // allow-list of Helm repositories, image registries and cluster-secret charts per cluster
    // (helm values services.communication.workloadAllowList, OCTO_WORKLOADALLOWLIST__*); Audit only when Mode is unset,
    // any other value than Audit or Enforce stops the start.
    builder.Services.AddWorkloadAllowList(builder.Configuration);
    builder.Services.AddSingleton<IAdapterConnectionTracker, AdapterConnectionTracker>();
    builder.Services.AddSingleton<IPipelineSchemaValidator, PipelineSchemaValidator>();
    builder.Services.AddSingleton<IExpressionValidationService, ExpressionValidationService>();
    builder.Services.AddSingleton<IPipelineDefinitionService, PipelineDefinitionService>();
    builder.Services.AddSingleton<IAdapterService, AdapterService>();
    // AB#11118: one lock per process for deploy, undeploy and chart version writes of a workload.
    builder.Services.AddSingleton(WorkloadOperationLock.Shared);
    builder.Services.AddSingleton<IDeploymentSiteService, DeploymentSiteService>();
    // AB#8452: deploys the default site and adapter of a fresh tenant whose starter blueprint needs AI.
    builder.Services.AddSingleton<IStarterDeploymentService, StarterDeploymentService>();
    builder.Services.AddSingleton<IPipelineDebugService, PipelineDebugService>();
    // AB#5583: the statistics windows are clock-hour aligned; AB#5618: status reports are stamped
    // with the controller clock. Injectable for tests.
    builder.Services.TryAddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<IPipelineExecutionService, PipelineExecutionService>();
    builder.Services.AddTransient<ITriggerManagementService, TriggerManagementService>();
    // AB#6879: the controller is the handler of every CK method declared `execution.handler: pipeline`: it
    // starts the pipeline whose well-known name equals the method id and maps its result to the method envelope.
    builder.Services.AddPipelineMethodHandler(builder.Configuration);
    // AB#8595: the controller is also the handler (`handler: service`) of the Adapter, DeployableWorkload and
    // AdapterPool methods of System.Communication; since AB#9048 the REST endpoints are facades of them. Methods:Communication:Enabled
    // switches the host off (the REST endpoints keep working).
    var communicationMethodsHosted = builder.Services.AddCommunicationCkMethodHost(builder.Configuration);
    builder.Services.AddSingleton<INotificationRepository, NotificationRepository>();
    builder.Services.AddTransient<INotificationScheduleService, NotificationScheduleService>();

    // IConfigurationService serializes enable/disable per tenant (the blueprint capability reconciler and an explicit
    // enable race on a starter tenant) and tolerates a duplicated Communication flag on disable.
    builder.Services.AddCommunicationConfigurationService();
    builder.Services.AddSingletonMultipleInterfaces<DeploymentSiteHubCache, IDeploymentSiteCache, IDeploymentSiteCachePublish>();
    builder.Services.AddSingletonMultipleInterfaces<AdapterCache, IAdapterCache, IAdapterCachePublish>();

    builder.Services.AddSingleton<IOperatorConnectionManager, OperatorConnectionManager>();
    // AB#4924 increment 6 - the lease wire contract. The connection manager is a singleton for the
    // same reason IOperatorConnectionManager is: a SignalR connection lives on one controller pod, so
    // the registry of who is reachable is per instance by construction. LeaseService owns the grant
    // and release transitions on top of it; it deliberately holds no queue - scheduling is
    // increment 7.
    builder.Services.AddSingleton<IAdapterPoolConnectionManager, AdapterPoolConnectionManager>();
    builder.Services.AddSingleton<ILeaseService, LeaseService>();
    // AB#4924 §9.6 — shared by the scheduler's background service (waiter) and by LeaseService /
    // TriggerManagementService (requesters), so it must be one instance.
    builder.Services.AddSingleton<ILeaseSchedulerWakeSignal, LeaseSchedulerWakeSignal>();
    builder.Services.AddSingleton<ILeaseSchedulerService, LeaseSchedulerService>();
    builder.Services.AddSingleton<IAdapterHubCallbacks, AdapterHubCallbacks>();

    // Add background service for pipeline execution metrics. Statistics folding runs inside
    // ExecutionCleanupBackgroundService since AB#4370 (fold-then-prune), so no separate
    // statistics service is registered any more.
    // The hosted services below wait for the startup initialization pass, which runs in the background.
    builder.Services.AddTenantInitializationGate();
    builder.Services.AddHostedService<ExecutionCleanupBackgroundService>();

    // Reconciles adapters stuck at a stale Online state with no live SignalR connection (AB#4699).
    builder.Services.AddHostedService<AdapterOfflineReconciliationBackgroundService>();
    // Retries adapter pipeline-service-account provisioning that failed because identity was down (AB#8145).
    builder.Services.AddHostedService<PipelineServiceAccountProvisioningRetryBackgroundService>();
    // Same for deployment sites persisted Online that no operator connection owns (AB#6418).
    builder.Services.AddHostedService<DeploymentSiteOfflineReconciliationBackgroundService>();
    builder.Services.AddHostedService<WorkloadLifecycleWatchdogBackgroundService>();
    builder.Services.AddHostedService<LeaseSchedulerBackgroundService>();

    // Publishes the deployment / communication / configuration state of adapters, applications and
    // pools as OTel gauges for tenants that opted in (AB#5432).
    builder.Services.AddHostedService<WorkloadStateMetricsBackgroundService>();

    // HTTP activator (AB#4923): hostname index plus the client that forwards a held request to the
    // woken workload. The client gets no timeout of its own — the wake already ran to completion by
    // the time it is used, and an adapter route may legitimately be a long-runner; the ingress's
    // proxy-read-timeout is the bound that matters.
    builder.Services.AddHostedService<WorkloadHostnameIndexBackgroundService>();
    builder.Services.AddHttpClient(WorkloadActivatorMiddleware.HttpClientName,
        client => client.Timeout = Timeout.InfiniteTimeSpan);

    // Add execution report background processor - decouples heavy DB writes from SignalR hub
    // method processing so that execution reports don't block deployment results
    builder.Services.AddSingleton<PipelineExecutionReportProcessor>();
    builder.Services.AddSingleton<IPipelineExecutionReportQueue>(sp =>
        sp.GetRequiredService<PipelineExecutionReportProcessor>());
    builder.Services.AddHostedService(sp =>
        sp.GetRequiredService<PipelineExecutionReportProcessor>());

    // Add services to the container.
    builder.Services.AddCors();
    builder.Services.AddControllers();
    // Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
    builder.Services.AddSignalR(o =>
        {
            o.EnableDetailedErrors = true;
            o.MaximumReceiveMessageSize = 1024 * 1024 * 100;
        })
        // AB#5059: /operatorHub is the tenant-crossing control plane of the operator fleet and had
        // no authorization whatsoever — no [Authorize], no FallbackPolicy, no RequireAuthorization().
        // The filter applies Constants.SystemCommunicationApiPolicy to every connection, staged
        // behind OCTO_OPERATORHUBAUTHORIZATION__MODE because the operator fleet did not send a usable
        // token when it was written. LogOnly is the default and changes no outcome; see
        // OperatorHubAuthorizationOptions for the full reasoning.
        .AddHubOptions<OperatorHub>(o => o.AddFilter<OperatorHubAuthorizationFilter>())
        // AB#5063: the same treatment for /{tenantId}/adapterHub, which was equally unguarded — but
        // with a second check the operator hub does not need: the connecting adapter must belong to
        // the tenant whose hub path it uses. TenantAuthorizationMiddleware cannot do that here; it
        // returns early on any request without an "Authorization: Bearer" header, and a SignalR
        // client sends its token as ?access_token= on the WebSocket / SSE transports. Also staged
        // (OCTO_ADAPTERHUBAUTHORIZATION__MODE), because an adapter connects anonymously today — see
        // AdapterHubAuthorizationOptions.
        // Both filters are registered per hub rather than globally: the two hubs evaluate different
        // policies and only one of them is tenant-addressed.
        .AddHubOptions<AdapterHub>(o => o.AddFilter<AdapterHubAuthorizationFilter>())
        // AB#4924: /adapterPoolHub is the management channel of adapter pool members. It is mounted
        // next to /operatorHub rather than under /{tenantId}/adapterHub because a pool member belongs
        // to NO tenant - it is handed one per lease - and AdapterHubAuthorizationFilter exists
        // precisely to bind a connection to its route tenant. Its own gate applies the adapter hub's
        // read-write policy (concept Q4 rejected the system policy as too much authority) and binds
        // the connection to the LENDING tenant in its token; the borrower's authority arrives on the
        // lease instead. Staged behind OCTO_ADAPTERPOOLHUBAUTHORIZATION__MODE like the other two.
        .AddHubOptions<AdapterPoolHub>(o => o.AddFilter<AdapterPoolHubAuthorizationFilter>());

    // AB#5059 / AB#5063: bound as configuration so an environment can be armed without a release.
    builder.Services.Configure<OperatorHubAuthorizationOptions>(
        builder.Configuration.GetSection(OperatorHubAuthorizationOptions.SectionName));
    // AB#10133: the operator identity of /operatorHub (a listed client in the system tenant), the site binding and
    // the diagnostics policy, staged by OCTO_OPERATORHUBIDENTITY__MODE (LogOnly by default).
    builder.Services.AddOperatorHubIdentity(builder.Configuration);
    builder.Services.Configure<AdapterHubAuthorizationOptions>(
        builder.Configuration.GetSection(AdapterHubAuthorizationOptions.SectionName));
    builder.Services.Configure<AdapterPoolHubAuthorizationOptions>(
        builder.Configuration.GetSection(AdapterPoolHubAuthorizationOptions.SectionName));
    // AB#5528 phase 3: decision counter of both hub gates (octo.communication.hub.authorization.decisions),
    // the go / no-go signal for arming Enforce per cluster. See HubAuthorizationMetrics.
    builder.Services.AddHubAuthorizationMetrics();

    // AB#5112: rollout switch of the hardened deploy guard's identity-client check — bound as
    // configuration for the same reason as the hub gates above: an environment can be loosened
    // (OCTO_SERVICEACCOUNTGUARD__CHECKIDENTITYCLIENT=false) without a release.
    builder.Services.Configure<ServiceAccountGuardOptions>(
        builder.Configuration.GetSection(ServiceAccountGuardOptions.SectionName));
    // AB#5537 / AB#5114: guard of the impersonation switch — clearing secrets is opt-in per environment.
    builder.Services.Configure<ServiceAccountImpersonationOptions>(
        builder.Configuration.GetSection(ServiceAccountImpersonationOptions.SectionName));

    builder.Services.ConfigureOptions<ConfigureDistributionEventHubOptions>();
    builder.Services.ConfigureOptions<ConfigureJwtBearerOptions>();
    builder.Services.ConfigureOptions<ConfigureOpenIdConnectOptions>();
    builder.Services.ConfigureOptions<ConfigureOctoOpenApiOptions>();

    builder.Services.AddOctoServiceInfrastructure("CommunicationControllerServices",
        c =>
        {
            c.AddCommandClient<CreateIdentityDataCommandRequest>(QueueNames.CreateIdentityDataCommand);
            c.AddCommandClient<RemoveRecurringJobsByScheduleGroupRequest>(QueueNames
                .RemoveRecurringJobsByScheduleGroupCommand);
            c.AddRoutedCommandClient<ExecutePipelineRequest>();

            // c.AddBroadcastEventConsumer<ComControllerAdapterUpdateConsumer, ComControllerAdapterUpdate>();
            c.AddBroadcastEventConsumer<TenantManagementConsumer, PreUpdateTenant>();
            c.AddBroadcastEventConsumer<TenantManagementConsumer, PosUpdateTenant>();
            c.AddBroadcastEventConsumer<TenantManagementConsumer, PreDeleteTenant>();
            c.AddBroadcastEventConsumer<TenantManagementConsumer, PosCreateTenant>();

            // AB#5111: reconcile pipeline service accounts after a blueprint apply — the only
            // entity-creating bulk path the controller can observe (see BlueprintAppliedConsumer
            // for why there is no finer-grained entity-change subscription).
            c.AddBroadcastEventConsumer<BlueprintAppliedConsumer, BlueprintApplied>();

            // AB#6631: an update rewrites pipeline entities in place; the same consumer pushes the
            // changed definitions to the adapters that run them, so a changed route authorization
            // takes effect without an undeploy/deploy of the data flow.
            c.AddBroadcastEventConsumer<BlueprintAppliedConsumer, BlueprintUpdated>();

            // AB#6550: an uninstall erases the blueprint's role grants; the same consumer runs the service-account sweep,
            // which takes the granted roles away again.
            c.AddBroadcastEventConsumer<BlueprintAppliedConsumer, BlueprintUninstalled>();

            // AB#4918: durable co-wake queue. Cron companion schedules of pipelines on OnDemand
            // workloads land here; a wake tick fired while the controller restarts must survive,
            // so this is a routed (durable, named) endpoint — not a temporary command queue.
            c.AddRoutedEventConsumer<LifecycleWakeConsumer, LifecycleWakeMessage>(
                PipelineQueueNames.LifecycleWakeQueue);
            // AB#5278: durable lease-trigger queue. Cron schedules of pipelines on Leased adapters
            // land here instead of on the adapter's own trigger queue (which nobody consumes) and
            // become queued work items. Durable for the same reason as the co-wake queue above.
            c.AddRoutedEventConsumer<LeaseTriggerConsumer, LeaseTriggerMessage>(
                PipelineQueueNames.LeaseTriggerQueue);

            // AB#6879: answers the discovery requests of method dispatchers with an immediate announcement of
            // the pipeline-handled CK methods this controller serves.
            c.AddPipelineMethodDiscovery();

            // AB#8595: the same for the service-handled System.Communication methods (only when they are hosted).
            if (communicationMethodsHosted)
            {
                c.AddCommunicationMethodDiscovery();
            }
        })
        // Per-tenant CK model upgrades (~10 min on a test cluster) must not block the Kestrel bind, or the
        // startup probe kills the pod mid-upgrade. The pass runs in the background, /healthz/ready stays 503 until it
        // ended. Every hosted service registered after the initializer was checked; the ones that touch tenants or the
        // bus, or judge anything by reconnects, wait for the pass (ITenantInitializationGate, table in
        // docs/startup-and-readiness.md).
        .RunTenantInitializationInBackground();

    // AB#9578: BlueprintAppliedConsumer enables Communication for a tenant whose installed blueprint needs it.
    builder.Services.AddBlueprintCapabilityReconciler(builder.Configuration);

    builder.Services.AddRuntimeEngine()
        .AddMongoDbRuntimeRepository()
        // Persist blueprint installations + history as System.BlueprintInstallation /
        // System.BlueprintHistory CK entities in the tenant database. Without this the engine
        // defaults to in-memory stores — the apply succeeds and Mongo gets the seed entities,
        // but no installation row is recorded, so Studio can't list the tenant's blueprints and
        // the per-startup auto-update can't detect "already applied at this version".
        .AddMongoBlueprintSupport();
    // AB#6550: the role grant resolver reads installed seeds from the same catalogs the asset repository installs from.
    builder.Services.AddBlueprintCatalogConfiguration(builder.Configuration);

    builder.Services.AddCkModelSystemCommunicationV4();
    // Auto-import System.Communication at its embedded version into every tenant on resolve (engine
    // descriptor mechanism), decoupled from the blueprint floors. Production previously imported the
    // model only via the System.Communication.Release/MainLatest blueprint floors, so a CK-model bump
    // left non-comm tenants stale until the floor was bumped too; the descriptor keeps every tenant at
    // the embedded version. Bumping ConstructionKit/ckModel.yaml now propagates on its own.
    builder.Services.AddSingleton<IServiceManagedCkModelDescriptor>(
        _ => new ServiceManagedCkModelDescriptor(
            Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4
                .SystemCommunicationCkIds.CkModelId));

    // Register the System.Communication blueprint embedded with the CK-model package. OctoMesh
    // convention: blueprints named "System.*" are service-managed (BlueprintId.IsServiceManaged
    // returns true) — the Communication Controller auto-applies this on tenant enable / startup,
    // Studio surfaces it as read-only. The optional HelloCommunication demo lives in
    // samples/Blueprints/ and is admin-installable through a regular catalog (LocalFileSystem,
    // GitHub) — not embedded here.
    // Embedded blueprints — both registered, DefaultConfigurationCreatorService picks
    // the right one per tenant via each blueprint's requires.octo.environment block.
    builder.Services.AddBlueprintSystemCommunicationReleaseV2();
    builder.Services.AddBlueprintSystemCommunicationMainLatestV2();
    builder.Services.AddBlueprintSystemCommunicationNotificationsV1();

    builder.Services.AddOctoNotification();

    // AB#5054: start the *user*-token half of the tenant gate in its migration mode. AB#5054 set
    // TokenValidationParameters.AuthenticationType = "Bearer" (ConfigureJwtBearerOptions), which is
    // what makes TenantAuthorizationMiddleware run at all here — before that it was a silent no-op
    // on every bearer request, so neither the user check nor the AB#5032 service-token audit log
    // ever produced anything. The service half has always been staged; the user half was not, so
    // switching the label on would flip it from "never checked" to "always 403" in one step.
    //
    // A static sweep of this service's callers found no cross-tenant user-token caller (Studio
    // re-mints per tenant and guards the route client-side, octo-cli derives the URL tenant and the
    // acr_values from the same context value, octo-mcp-service RFC 8693-exchanges before calling).
    // That is an argument, not the evidence — and the evidence is exactly what this gate has never
    // produced here. One release in LogOnly writes it, at zero behavioural cost; then arm the
    // environment with OCTO_TENANTAUTHORIZATION__USERTOKENENFORCEMENT=Enforce. The code default is
    // deliberately registered BEFORE the section binding, so configuration wins over it.
    builder.Services.AddOctoTenantAuthorization(o =>
        o.UserTokenEnforcement = UserTokenTenantEnforcementMode.LogOnly);

    // AB#5032: lets an operator narrow the client-credentials exemption of
    // UseOctoTenantAuthorization() per environment (OCTO_TENANTAUTHORIZATION__…). The defaults
    // reproduce the previous behaviour and only add the audit log.
    builder.Services.AddOctoTenantAuthorization(builder.Configuration);

    // 🔴 AB#5054 — no configuration delegate here. Audience, claim types, issuer and the "Bearer"
    // AuthenticationType all live in ConfigureJwtBearerOptions (registered above). A delegate here
    // runs LAST in the options factory, so an assignment to TokenValidationParameters silently
    // discards what the configurator set — including the label TenantAuthorizationMiddleware keys
    // its whole tenant check off, which turns the gate back into a no-op with no compile error and
    // no red test. See the remarks on ConfigureJwtBearerOptions.
    builder.Services.AddAuthentication().AddJwtBearer();


    // The policies of the service (CommunicationWriteAuthorization.AddCommunicationAuthorizationPolicies): the
    // tenant write policy requires scope octo_api plus CommunicationManagement or TenantManagement, the role half staged
    // by CommunicationWriteAuthorization:Mode (LogOnly by default, Enforce per cluster by configuration); the read
    // policy requires either API scope plus a reader role, staged by CommunicationReadAuthorization:Mode (AuditOnly by
    // default).
    builder.Services.AddAuthorization(options => options.AddCommunicationAuthorizationPolicies());
    // AB#7319: handler and 403 reason writer of the central tenant role policy.
    builder.Services.AddOctoTenantRoleAuthorization();
    builder.Services.AddCommunicationWriteAuthorization(builder.Configuration);
    // The read policy's staged reader check (CommunicationReadAuthorization:Mode, AuditOnly by default). Without this
    // handler every read endpoint is refused (fail closed).
    builder.Services.AddCommunicationReadAuthorization(builder.Configuration);

    builder.Services.AddOctoApiVersioningAndDocumentation(options =>
    {
        options.Scopes = new Dictionary<string, string>
        {
            {
                CommonConstants.OctoApiFullAccess,
                CommonConstants.OctoApiFullAccessDisplayName
            },
            {
                CommonConstants.OctoApiReadOnly,
                CommonConstants.OctoApiReadOnlyDisplayName
            }
        };

        options.PolicyScopeMapping = SwaggerPolicyScopes.Create();

        options.XmlDocDataTransferObjectAssemblies =
            [typeof(AdapterConfigurationDto).Assembly, typeof(RtEntityId).Assembly];
        options.XmlDocOperationAssemblies = [typeof(Program).Assembly];

        options.ApiTitle = CommunicationControllerTexts.Api_Title;
        options.ApiDescription = CommunicationControllerTexts.Api_Description;

        options.ClientId = CommonConstants.CommunicationControllerServicesSwaggerClientId;
        options.AppName = CommunicationControllerTexts.SwaggerClient_Description;
    }).AddVersion();

    var app = builder.Build();
    // AB#6740: the hub decision counter's zero baseline is emitted by a hosted service after the
    // MeterProvider exists (AddHubAuthorizationMetrics); resolving the singleton here would be too early.

    app.MapObservability();

    // Configure the HTTP request pipeline.
    if (app.Environment.IsDevelopment())
    {
        //  app.UseDeveloperExceptionPage();
    }

    // AB#4923: runs first because the requests it handles belong to an adapter's URL space, not the
    // controller's — neither this service's auth policies nor its route table apply to them. Every
    // other request falls through on a single dictionary miss.
    app.UseMiddleware<WorkloadActivatorMiddleware>();

    app.UseCors();

    app.UseAuthentication();
    app.UseAuthorization();
    app.UseOctoTenantAuthorization();
    app.UseOctoApiVersioningAndDocumentation();

    app.MapHub<AdapterHub>("/{tenantId:tenantId}/adapterHub");
    app.MapHub<OperatorHub>("/operatorHub");
    app.MapHub<AdapterPoolHub>("/adapterPoolHub");
    app.MapControllerRoute(name: "default",
        pattern: "{tenantId:tenantId}/system/v{version:apiVersion}/{controller}/{action}/{id?}");

    // Log service start event. ApplicationStarted fires at the Kestrel bind, while the initialization pass
    // still runs in the background; the event is written once the pass completed (not at all when it failed).
    app.Lifetime.ApplicationStarted.Register(() =>
        _ = ServiceStartedEvent.StoreWhenInitializedAsync(app.Services.GetRequiredService<ITenantInitializationGate>(),
            () => app.Services.GetRequiredService<IEventRepository>().StoreSystemInformationEvent(
                RtEventSourcesEnum.CommunicationService, "Communication Controller Services started."),
            app.Lifetime.ApplicationStopping));

    app.Run();
}
catch (Exception ex)
{
    //NLog: catch setup errors
    logger.Error(ex, "Stopped program because of exception");
    throw;
}
finally
{
    // Ensure to flush and stop internal timers/threads before application-exit (Avoid segmentation fault on Linux)
    LogManager.Shutdown();
}
