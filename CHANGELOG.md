# Changelog

## Unreleased

- **AB#11359** New: a manual run the `concurrency` setting of its trigger refuses is answered with 409 and the body fields
  `errorCode` (for example `PIPELINE_RUN_ACTIVE`) and `activeExecutionId` by `POST Pipeline/execute`, and with the error
  parameters `refusalCode` and `activeExecutionId` by `Pipeline.Execute-1`; it is stored as a warning event, not as an
  error. A deployment warns when only some triggers of a pipeline have the setting, when their groups differ, and for
  `whenBusy: Reject` on a trigger nobody waits for. Docs: `docs/pipeline-endpoints.md`.

- **AB#11834** Fix (Feature AB#10485, review app round on fbcdb0fb): the hostname claim check refuses keys it reads
  spelt another way than Helm reads them (`Host`, `" host"`, `Id`, `PublicUri`, `Enabled` in an ingress section) and
  keys of one mapping that differ only in case or blanks (`{Id: own, id: acme}`), a `<<` merge segment in an override
  path, and `ingress.hosts` in mapping form (host-less rules); a `hosts` item counts only with the exact key `host`.
  Value detection now reads secret overrides (without quoting them); an `energy-*` host passes by value only while no
  other tenant serves it. Tests: `WorkloadHostnameClaimKeySpellingTests` (Tyr's T36-T42, Kassandra's and Teiresias'
  forms); the tests that pinned `{Host: x}`, the hosts mapping form and unread secret overrides as allowed now expect
  a refusal.

- **AB#11834** Fix (Feature AB#10485, frozen case 4, Ariadne run 13): value detection of the hostname claim check reads
  protocol-relative values (`//host`, `\\host`, `/\host`), splits values on `,` and `;` and reads every part (a list
  part that may be a host but cannot be read fails closed), and reads hosts used as mapping keys at every depth, also
  with escaped dots in override paths; under an `ingress` section such a key counts as the workload's claim. Tests:
  `WorkloadHostnameClaimResidualAttackTests` (67 attacks refused, legitimate forms allowed).

- **AB#11834** Fix (Feature AB#10485): the hostname claim check no longer refuses the running workloads of the re-scan
  (comment 6803028). Value detection allows the hosts of the configured service URLs and the platform hosts `platform`,
  `studio`, `ai` and `mcp` under a configured platform domain (Data App `adminPanelUri`, Mesh Adapter `llmGatewayUrl`), and
  `redirectHosts` (meshmakers-website) is read as the workload's claims instead of being refused as an unread host key: the
  owner's own hosts pass, another tenant's host or one reserved for another tenant is refused, anything but a list of bare
  hosts fails closed. Docs: `docs/helm-workload-deploy.md`.

- **AB#11755** Refactor: the controller's messaging runs on the hub package `Meshmakers.Octo.Common.DistributionEventHub`
  without MassTransit: broadcast and routed events on Wolverine, commands and their clients on the hub's own RabbitMQ.Client
  code (the `redelivered` flag is kept), Hangfire scheduling (`TriggerManagementService`, `NotificationScheduleService`) on
  the command host with the MassTransit job type names. Wire format, exchange and queue names are unchanged, so a controller
  of this release and a replica of the release before it exchange events and commands on one broker. New health data on the
  check `masstransit-bus` (name kept) and the checks `EventHubEvents` / `EndpointRecovery`. Known limitation: one-off sends,
  pause and resume of schedules go to the `_skipped` queue. Tests that used MassTransit observers use the hub's own
  abstractions.

- **AB#11350** Fix: the pipeline methods are announced again after a broker outage without a restart of the controller. A
  publish has a time limit, a failed announcement is repeated after 2 s, and `PipelineMethodHost` no longer publishes while it
  holds the lock that the discovery answer and the shutdown need. Health check `CkMethodAnnouncements` (`Degraded`, no `ready`
  tag). Needs the octo-common-services package with `CkMethodAnnouncementPublisher`. Docs: `docs/ck-method-pipeline-handler.md`.

- **AB#10378** (Feature AB#10378, security) — a workload (adapter or Application) can declare a config file rendered
  from the attributes of a mesh entity: `DeployableWorkload.ConfigFile` (System.Communication 4.30.0, additive) with
  `{{entity.<attribute>}}` / `{{entity.<attribute>.<member>}}` placeholders next to `{{service.*}}`, `{{domain.*}}`
  and `{{context.tenantId}}`, escaped for the context each placeholder stands in by `FileType` (Json, Yaml, Text): an inserted value never adds a key or item, closes a string or changes the type the CK gives it; a placeholder in a context that cannot be escaped (an unquoted JSON string value, part of a longer plain YAML scalar, a YAML block scalar) is refused, and a rendered file whose structure differs from a neutral reference render is refused as well. The entity is named by rtId or found through
  an association with the workload's deployment site. The rendered file goes to the operator as the non-secret
  overrides `configFile.name` / `configFile.content` (the generic `octo-mesh-app` chart of octo-helm-core mounts it
  from a ConfigMap); SECRET attributes are never rendered and reach the pod only through `SecretProjections` as secret
  overrides `secretEnv.<Name>` / `secretFiles.<Name>`. An unknown placeholder, a missing attribute, a SECRET reference,
  a file that does not parse, an ambiguous entity or an entity of a platform-model (`System*`) type or of a type derived from one (only the generic roots `System/Entity` and `System/Configuration` are allowed as ancestors) refuses the deploy before the
  operator is told and sets the workload to `Error`; messages name attributes, never values. Docs:
  `docs/workload-template-resolution.md`. **Rollout:** the operator with the salted secret checksum (AB#10378) and
  octo-helm-core with `octo-mesh-app` come with it; workloads without `ConfigFile` are unchanged.

- AB#11317 Fix: a state write over several entities skips an entity that was deleted meanwhile, logs it with its rtId and
  goes on with the others. Covered: the pipelines of an adapter's acknowledged, unregistered, disconnected, pushed or
  undeployed configuration, the adapter's own state on its acknowledgement and in a push to several adapters, the
  operator's reverse-sync (`RestoreDeployedStateAsync`), the workloads of the deployment-state recompute and the triggers
  of a schedule removal or deploy. Before, one erased entity stopped the rest of such a loop. A trigger deleted while it
  is scheduled gets its recurring jobs cancelled and is no failure of the deploy. The undeploy of a data flow with
  several pipelines on one adapter writes each state once and no longer sets the adapter's pipelines of other data flows
  to `Undeployed` for a moment. The reverse-sync no longer writes an archived workload, but
  keeps tracking it, so the undeploy of the tenant still reaches its release. The undeploy of a site no longer reports
  the host client of a deleted agent host as still valid after revoking it, and the sync of buffered executions succeeds
  for an adapter deleted meanwhile. **Release order:** this version must run
  before octo-construction-kit-engine-mongodb refuses updates of archived entities (AB#11317); it works with both
  engine versions.

- **AB#11225** (Feature AB#11219, security) — the host client `octo-agent-host-workload-<rtId>` of an agent host
  workload gets the scope `octo_agent_host` only, no longer `octo_api`: its secret lives on customer or edge machines,
  and the new scope opens only the AI service's host channel (asset repository, MCP, this controller and the other AI
  service routes refuse it). A deploy is refused before any client is written when the tenant has no enabled API scope
  `octo_agent_host` (System.Identity.Bootstrap 1.17.0, identity #392). The host client sweep (tenant load, site
  registration) re-scopes every live host client that still carries another scope to `octo_agent_host` with role
  `AgentSessionReporter`, **without a new secret** (identity keeps the stored one), idempotent and logged per client;
  agent clients (`octo_agent`) and revoked clients are left alone. **Rollout precondition:** identity with
  System.Identity.Bootstrap 1.17.0 and the ai-services and octo-cli changes of AB#11225 first; until a tenant holds
  the scope, its deploys of agent hosts are refused and nothing is re-scoped.

- AB#11227 Refactor: the reader roles of the read authorization (AB#11222) use `CommonConstants.TenantReaderRole` of
  octo-sdk instead of the controller's own `CommunicationReadAuthorization.TenantReaderRole` (removed; same value
  "TenantReader"). The chart value for the mode is `communicationReadAuthorization.mode` of octo-helm-core (AB#11227).

- **Security: cluster secrets only for listed charts and images, in every allow-list mode** (AB#10774; #172, restored
  after its revert #178, AB#10774 comment 6783805). A deploy with
  `ReceivesClusterSecrets` is held to every rule of the workload allow-list (`helmRepositories`, `imageRegistries`,
  `clusterSecretCharts`) in `Audit` as well and refused before the operator is told, so the flag no longer hands the
  cluster's shared MongoDB and CrateDB credentials and its secret key ring to an unlisted chart, or to an image from an
  unlisted registry set in the workload's values, in any mode.
  Deploys without the flag keep the mode; which Secrets a workload's pod references is not checked here (see *Not
  covered* in the docs). **Rollout precondition:** before this
  version reaches a cluster, its `services.communication.workloadAllowList` lists every flagged workload's repository
  URL (`helmRepositories`), image registries (`imageRegistries`) and (repository, chart) pair (`clusterSecretCharts`),
  at least `octo-mesh-adapter` and `octo-eda-adapter`. **After the upgrade:** find
  the releases that already hold the credentials and act on them by the steps under *After the upgrade* in
  `docs/helm-workload-deploy.md`; the controller log alone misses some.

- **AB#11222** (Feature AB#11219, security; **breaking once a cluster enforces**) — the read endpoints of the tenant
  API (`TenantCommunicationApiReadOnlyPolicy`, e.g. `GET DeploymentSite`) require, besides the scope `octo_api` or
  `octo_api.read_only`, one of the reader roles `CommunicationManagement`, `TenantManagement`, `Development`,
  `WorkloadDeployment` or `TenantReader` (the new read-only role of System.Identity.Bootstrap). Staged by
  `CommunicationReadAuthorization:Mode` (`OCTO_COMMUNICATIONREADAUTHORIZATION__MODE`): `AuditOnly` (default) lets a
  role-less reader pass and logs `Communication read call without a reader role would be refused …` (caller kind,
  `client_id`, token tenant, roles, route; never the `sub` or the token); `Enforce` refuses it with `403` and code
  `CommunicationReaderRoleRequired`; `Off` keeps the scope-only behaviour. Any other mode value (a typo such as `Enforced`, a number) stops the service at
  start with a clear error. **Operators:** grant `TenantReader` (or another
  reader role) to every reader the survey lines name before switching a cluster to `Enforce`, and arm read `Enforce`
  only where the write check is already `Enforce`. Docs:
  `docs/hub-authorization-gates.md`.
- **AB#11118** (Feature AB#11020, in progress) — System.Communication **4.29.0** adds the final type `AgentHostWorkload`
  (a pod that hosts AI agent sessions) with the MethodOnly runtime-state attribute `HostClientId`; additive minor on
  4.28.0, service-managed, no migration. The wire mapping has an explicit kind per subtype and refuses an unknown one
  instead of sending it as an Adapter. Operators declare their workload kinds (`DeclareSupportedWorkloadTypesAsync`);
  a deploy of a kind the site's operator did not declare is refused with a message (a reconciliation writes it as
  Error), and neither the live send nor the replay of queued notifications sends it. `ReceivesClusterSecrets` is forced
  off for agent hosts. Deployment state, warnings, lifecycle writes and operator reports cover the new type.
  Every deploy of an agent host rotates its own host client `octo-agent-host-workload-<rtId>` (client_credentials,
  `octo_api`, role `AgentSessionReporter`, no MayActAs) after every check that can refuse it, sends id and secret only
  secret-flagged (`secrets.hostClientId`, `secrets.hostClientSecret`) plus `agentHost.tenantId`, `agentHost.hostId`
  and `agentHost.kind`, and stores only the client id in `HostClientId`. Undeploy revokes the client first (no grant
  type, no scope, unknown secret; fail closed); a site undeploy revokes it best effort. A deploy into a tenant without
  the role `AgentSessionReporter` (AI services not enabled) is refused before any client is written ("Enable AI
  services in the tenant first"); a reconciliation writes the refusal as Error. A deploy queued for a site no operator
  owns keeps the secret only in the controller's process memory, never in a database or the bus. Deploy, undeploy and
  the chart version write of one workload are serialised in the controller process, so two deploys cannot rotate twice
  and arrive in the opposite order. A deploy whose event reaches no operator after the rotation (owner changed, send
  failed) is reported as Error, not Pending. A site undeploy also revokes agent hosts it knows only from the
  repository (deployed before a controller restart). A deleted agent host's client is revoked on the next tenant load
  or site registration (no delete hook in the controller); an archived agent host (the default ARCHIVE delete of
  GraphQL, Studio and MCP) counts as deleted, and a deploy or reconciliation of an archived workload is refused as
  `WorkloadNotFound` before any provisioning; the re-dispatch of Pending workloads on a site registration skips
  archived workloads of every kind, so they no longer log a warning on every registration. A rotation over an existing client of that id with scope `octo_agent`
  is refused before anything is sent (identity would answer `Success` and store nothing). Reserved agent host Helm
  values of the entity are dropped with a warning that names the paths and reaches `LastDeploymentWarning` and the
  caller. The plaintext secret also passes the identity command bus once (identity stores only its hash). An identity answer `SuccessIdentityDataSeedPending` (client
  without its role) and a failed `HostClientId` write are refusals. Known limitations: revoked, not deleted; roles and
  MayActAs edges sync additively; an operator-side refusal after the rotation breaks the running pod until the next
  successful deploy (keeping the old secret valid needs identity changes).
- **AB#10626, AB#10627** (Feature AB#8585, security) — System.Communication **4.28.0** adds the optional plain
  `AiConfiguration.BaseUrl` (provider endpoint next to the write-only `ApiKey`) and the type `McpConfiguration`
  (`ServerUrl`, `ServiceAccountConfigurationName`, `AllowCallerDelegation`, `AllowAllTools`, `AllowedToolNames`, the
  optional Secret `AccessToken`, marked `securitySensitive`): the tenant admin's ceiling for MCP tool use of AI query
  nodes. Additive minor on 4.27.0, service-managed, no migration. The deploy-time elevation gate counts an
  `LlmQuery@1` / `AnthropicAiQuery@1` that names any `McpConfiguration` (`mcpConfigurationNames`) as a `ServiceAccount`
  elevation unless it delegates to the caller, like `mcpServiceAccountConfigName`: a pipeline whose node can obtain a
  service-account token is deployed only by a caller with `UserManagement`.
- **AB#6550** (security) — a blueprint grants its own roles to the adapters' pipeline service accounts: System.Communication
  **4.27.0** adds `PipelineRoleGrant` (`GrantedRoleNames`, `GrantScope` ListedAdapters/AllAdapters, `AdapterReferences`,
  tenant-owned `Enabled`) and the runtime-state provenance `ServiceAccountConfiguration.BlueprintGrantedRoleNames`. The
  reconcile sends `declaration ∪ baseline ∪ granted roles` to a declarative adapter account, after checking every grant
  against the installed blueprint's seed (read with the engine's shared `BlueprintSeedElementIds`; a seed that sets an
  attribute twice is never trusted), the own-roles rule (no platform role, exactly one role entity seeded by the same
  blueprint whose normalized name is its upper-case name, as identity looks it up) and the role's data reach (only data
  that only this blueprint protects, base and derived types expanded through the CK cache, unknown types refused);
  an unreadable seed never grants and never blocks a revoke (a disabled grant is judged without its seed; an
  enabled grant with an unreadable seed only keeps the roles the accounts already hold from it);
  standalone, legacy and
  foreign-identity accounts never take a grant, an unreadable plan changes no role. Grant and revoke are tenant events.
  `BlueprintUninstalled` and delete-only blueprint events now run the sweep. New `GET {tenantId}/v1/serviceAccount/roleGrants`;
  health and rights analysis count granted roles as expected. The controller binds the blueprint catalog sections
  (`LocalFileSystemBlueprintCatalog`, `PrivateOctoGitHubBlueprints`, `PublicOctoGitHubBlueprints`) like the asset
  repository, so it reads installed seeds from the same catalogs. Sample `samples/Blueprints/PipelineRoleGrantDemo`.
  Docs: `docs/blueprint-pipeline-role-grants.md`.
  Revoke events name the blueprint id and version from the new runtime-state attribute
  `ServiceAccountConfiguration.BlueprintGrantSources` (`<role>=<blueprint>`), also after an uninstall erased the grant.
  The tenant sweep takes the granted roles away from the account of a removed adapter (provenance only, no seed read,
  no secret on the wire; only the derived client `octo-pipeline-sa-<adapterRtId>`, a configuration naming another
  client is skipped with a warning event). Platform role names and the string-array reading come from the engine's shared
  `BlueprintPlatformRoleNames` / `BlueprintSeedElementIds.ReadStrings`, the same the asset repository's seed guard uses.
  `docs/pipeline-service-account-identity.md` marks the `AddClientToRole` step obsolete for blueprints that declare a
  grant. Integration test `PipelineRoleGrantEndToEndTests` (install, reconcile, identity roles, uninstall).

- **AB#10592** (security) — hub log lines never name the `sub`: `HubConnectionPrincipal.Describe` (adapter,
  adapter pool and operator hub filters) names connection, token kind, `client_id`, token tenant, roles and scopes;
  the route follows from the filters. `OperatorIdentity.Describe` names the identity kind, the same caller part and the
  route `/operatorHub`. The caller part (`HubConnectionPrincipal.DescribeCaller`) is shared with the communication
  write guard's line and renders client id, tenant and role names with the engine's `RtLoggableCaller` rule. Runbook
  `docs/runbooks/hub-authorization-enforce-rollout.md` shows the new line.
- AB#10483 Fix (security): the deploy-time pipeline schema validation refuses an adapter schema that uses
  `propertyDependencies` or `contentSchema` at any schema position (one fixed finding naming `NotSupportedException`),
  because the recursion and fan-out checks of `PipelineSchemaCompiler` do not follow these keywords; JsonSchema.Net
  9.6.0 evaluates neither in an admitted dialect, so the refusal keeps a library update from evaluating them unchecked.
  A property, definition or enum value of that name is still allowed.
- AB#10584 Fix: the warnings of the communication write policy (`Refused a communication write call without a writer
  role` in Enforce, the LogOnly inventory line) and of the system diagnostics policy no longer name the caller's
  `sub`; they name kind, `client_id`, token tenant, roles and route, never the token.
- AB#10425 Fix: disabling Communication on a tenant whose Communication flag is stored twice no longer fails with HTTP
  500 "Entity filter returns not exactly one entity" (a starter tenant could not be deleted with its features disabled).
  The flag was stored twice when the blueprint capability reconciler and an explicit enable (REST, MCP) enabled
  Communication at the same moment. `IConfigurationService` is now `SerializedCommunicationConfigurationService` over the
  creator: enable and disable of one tenant run one at a time in the process, an enable that waited and finds
  Communication on succeeds without enabling again, and a disable first erases duplicate flag documents and then runs the
  base disable unchanged (409 blocker and 400 "already disabled" stay). Same fix as the AI service's (AB#10246); the
  reporting service has the same pattern (AB#10559). `docs/tenant-enable-disable.md`.

- AB#9941 Fix: the deploy-time schema validation names the node path when a node matches more than one branch of a
  `oneOf` (a `Fail@1` with both `message` and `messagePath`): one finding `<node path>: Value matches <n> alternatives
  of the schema keyword 'oneOf', exactly one is allowed` per such `oneOf` (none under `not` or `contains`, where a
  match of several branches can be intended), listed before the other findings so the cap of 50 never drops it. Before,
  `oneOf` is an applicator whose error the list output leaves out, so the definition was rejected with the
  generic `/: The definition does not match the adapter's pipeline schema.` only. Every other finding is unchanged. Tests: the validation rejects a `Fail@1` without
  `message`/`messagePath`, with both, with a blank message or with an unknown property, each finding under the node's
  path (`/transformations/1...`), and accepts one with exactly one message source; the fixture
  `sdk-simulation-plug.json.gz` is regenerated from an SDK build with `Fail@1`.

- AB#10364 Fix: a tenant that starts after the activator's 2 min warmup window (start retry, setup retry after a
  failed setup, Enable, attach) is in the hostname index within seconds instead of after the next regular refresh
  (`ActivatorHostnameRefreshIntervalMinutes`, default 5 min), so its hibernated OnDemand workloads can be woken. Every
  tenant start, once the tenant is in the adapter cache, asks the index for a refresh through a coalescing signal; the
  refresh runs in the index's own loop, with the same timeout and never next to another one. With the activator disabled
  nothing is indexed, as before (`docs/startup-and-readiness.md`).

- AB#10478 Fix: `PipelineMethodHeartbeatService.StopAsync` no longer throws `ObjectDisposedException` when the host
  disposed the service first (a test host torn down from two sides, which failed full test runs now and then in host
  teardown, e.g. `CommunicationRestDeprecationTests`): `DisposeAsync` only cancels the heartbeat's token source instead
  of disposing it, so a later `StopAsync` still stops the loop and withdraws. The same fix for
  `CkMethodHandlerHeartbeatService` comes with the Meshmakers.Octo.Services.Methods package of octo-common-services.
- AB#10167 Fix: a cron trigger with an invalid cron expression (for example `not a cron`, or a seven-field Quartz
  expression with a year) reads `Error` with an error event naming the trigger and its cron, instead of `Deployed`.
  The schedule is sent asynchronously and bot-services refused it without the controller seeing it. The controller
  now checks the cron before scheduling with the rules of the scheduler (Hangfire 1.8.25 parses with Cronos 0.11.1,
  now a direct reference: five fields, or six with seconds first, or a macro such as `@daily`, which Hangfire passes
  to Cronos without counting fields), on every scheduling path (`DeployTriggers`, selected deploy, tenant start,
  `DeployDataFlow`, blueprint refresh). The tenant's other triggers are still scheduled, and an invalid cron does not
  count as a scheduling attempt, so it never makes a blueprint rebuild count as failed and retried
  (`docs/blueprint-update-and-seeded-pipelines.md`). A trigger that already ran with a valid cron and is edited to an
  invalid one reads `Error`, and its recurring jobs are removed first: `DeployDataFlow` cancels its pipeline,
  lease-queue and co-wake jobs for every pipeline it triggers and every pipeline of its data flow, so also one
  detached from it since its last deploy (the other paths remove its jobs before they schedule). No job is left only
  when every cancel succeeds; a failed cancel leaves the trigger `Error` with that failure in its error event. The
  pipelines the trigger triggers are cancelled before its data flow is read; a failed read is recorded in the
  trigger's error event and no longer counts as a data flow without pipelines (only "not found" does, also when the
  selected triggers are removed). A tenant start where every trigger that could not be scheduled has an invalid cron
  no longer fails the tenant setup: it is logged as a warning, the notification schedule is still rebuilt and the
  setup is not retried. Any other trigger failure still fails the start, so the setup retry schedules it again
  (`docs/tenant-enable-disable.md`). A `Paused` trigger with an invalid cron stays `Paused` through a tenant start and
  a blueprint update; `DeployTriggers` or its data-flow deploy ends the pause in `Error`.
- AB#9943 Fix: the deploy-time pipeline schema validation (`EnablePipelineSchemaValidation`) evaluates with
  JsonSchema.Net and the MCP server's type dispatch (`PipelineSchemaCompiler`, ported from octo-mcp-service) instead of
  NJsonSchema, which threw on a `$ref` between `$defs` entries, so every definition with a node that has an enum or a
  nested record failed, and which never validated nodes inside control nodes. Every node list the schema refers to
  `TransformationNode` is now followed, including Switch@1 cases and default with the SDK that generates them that way.
  Findings name the node path (`/transformations/1/keys: ...`); strict node configurations such as Sort@1 and Take@1 are
  rejected for a missing required setting or an unknown property (`docs/ck-method-service-handlers.md`). A finding never
  quotes a value of the definition (only keywords on an allow-list show the library's message, every other keyword is
  named only; a property key longer than 64 characters is shown as its length, the key a `propertyNames` schema checked
  is hidden), an adapter schema that cannot be built or evaluated, or that refers to a document outside itself, gives
  one fixed finding naming only the exception type instead of an exception or a download, and every definition is
  refused against a schema that keeps a self-referencing union after the type dispatch, applies a definition to itself
  twice on the same part of the definition through any other keyword, refers to itself without descending, embeds a
  resource or anchor below the root, or refers to anything but a definition of the root (no SDK-generated schema does;
  the MCP's `validate_pipeline_definition` still evaluates such a schema up to two levels of node lists). The failed
  branch of a union another branch satisfied is no finding next to an invalid node. JsonSchema.Net is referenced
  directly (9.6.0). AB#10483: the adapter's schema is bounded before any analysis (4,000,000 characters, 2,000
  definitions, 4,000 references, a chain of 16 definitions applied to the same instance, 10,000 definition applications
  when every reference is followed, so a definition applied twice per level over 40 levels is refused); `pattern` and
  `patternProperties` match with the non-backtracking engine in linear time; duplicate keys refuse the schema; `$schema`
  must name a shipped meta-schema; a finding's location shows only declared property names, array indexes and the
  unknown property of a strict node, every other key as `<property>`.
- AB#10479 Fix (security, Feature F5.3): `POST Pipeline/execute` (`PipelineController.ExecutePipeline`) moves from
  `TenantCommunicationApiReadOnlyPolicy` (scope only) to the write policy `TenantCommunicationApiReadWritePolicy`:
  scope `octo_api` and, staged by `CommunicationWriteAuthorization:Mode`, `CommunicationManagement` or
  `TenantManagement`; dry runs included. Before, any token of the tenant with either scope started a pipeline under the
  pipeline's service account, also under `Enforce`. A read-only-scope token is now refused in every mode; a role-less
  or `WorkloadDeployment`-only token under `Enforce` (`403`, code `CommunicationManagementRequired`), and logged as a
  would-be refusal under `LogOnly`. `CommunicationWriteEndpointInventoryTests` allow-lists only the two parse actions as
  non-GET reads. No CK model change (`Pipeline.Execute-1` already declares `CommunicationManagement`). Must ship before
  `Enforce` is switched on in a shared environment (AB#9354, AB#10048). Docs: `docs/hub-authorization-gates.md`,
  `docs/rest-method-facades.md`, `docs/ck-method-service-handlers.md`, `docs/DeveloperGuide.md`.
- AB#9894 New (security, Feature F5.3): the narrow CD role `WorkloadDeployment`. System.Communication 4.26.0 adds it to
  `DeployableWorkload.SetChartVersion-1` and `Deploy-1` (inherited by Adapter, Application, AdapterPool) in addition to
  `CommunicationManagement` (row M12 looser: Minor with two acknowledgements, "security: method access widened";
  service-managed, no migration, no FixAll; dependents keep `[4.x,5.0)`). Every other method keeps
  `[ CommunicationManagement ]`. The two REST endpoints of the same operations (`PATCH Workload/{id}/chart-version`,
  `POST DeploymentSite/workloads/deploy`) carry the new policy `TenantCommunicationWorkloadDeployPolicy`: the write policy
  of AB#10096 (scope `octo_api`, `CommunicationManagement` or `TenantManagement`, staged by
  `CommunicationWriteAuthorization:Mode`) plus `WorkloadDeployment`, so a CD client on the pinned REST CLI is not refused
  under `Enforce`. Every other write endpoint and both hubs refuse the role under `Enforce`. The role is seeded by
  System.Identity.Bootstrap 1.14.0 (octo-identity-services) for the group TenantOwners; the constant is
  `CommonConstants.WorkloadDeploymentRole` (octo-sdk). A tenant still on 4.25.0 refuses a token with only the new role
  (`METHOD_FORBIDDEN`) on the method path; the two REST facades serve it on their guarded direct path. Docs: `docs/hub-authorization-gates.md`, `docs/rest-method-facades.md`,
  `docs/ck-method-service-handlers.md`, `docs/E2E-CICD-WORKLOAD-ROLLOUT.md`.
- AB#10362 New: a paused cron trigger has a state of its own, System.Communication 4.25.0 adds the `DeploymentState`
  value `Paused`. `PipelineTrigger.UndeployAll` sets the triggers `Paused`; only `DeployTriggers` and a data-flow
  deploy end the pause. A blueprint install or update, a tenant stop and a tenant start (also the controller
  restart of a release) leave `Paused` triggers unscheduled; a blueprint update and a tenant start schedule the
  others, a tenant stop removes their jobs: the tenant lifecycle uses its
  own entry points (`StartScheduleAsync`, `StopScheduleAsync`) instead of the operator's, and a tenant stop sets
  the triggers `Pending` without pausing them, so a disable and enable registers the crons again. `Pending` on a trigger means only that its schedule is being rebuilt, so a
  rebuild that died after removing the schedule group (pod crash, MongoDB election) no longer leaves the tenant
  without cron jobs after the next blueprint update. Upgrade: a trigger stored `Pending` before 4.25.0 reads as not
  paused and is scheduled by the controller restart of the release (a tenant start) or the next blueprint update;
  pause such a tenant again with `UndeployAll` after the rollout
  (`docs/blueprint-update-and-seeded-pipelines.md`).
- AB#10400 Fix (hostname guard): the per-adapter-type hosts `adapter-<type>.<platform domain>` (`adapter-finapi`,
  `adapter-eda`; one `/<tenantId>` ingress path per tenant, AB#5300 layout) are shared adapter hosts again, with the
  rules of `adapter.<platform domain>`: reserved for Adapters, a non-adapter (application, pool) is refused there at
  deploy, another tenant's non-adapter claim counts for nothing (a written `Deployed` state cannot take the host from
  every tenant's adapters), the activator routes only adapters there, and an Adapter there must not set its own
  ingress path or `tenantId`. Since r3.5.91 (AB#10305) the activator index dropped every claim on these hosts
  ("nobody is routed"), so a hibernated OnDemand FinAPI adapter could not be woken, and the deploy guard refused a
  second tenant's adapter. Exactly one label after `adapter-`, directly under a configured platform domain; every
  other host keeps the one-tenant rule. An application or pool already on such a host loses its activator route and
  its next deploy is refused (`docs/helm-workload-deploy.md`).
- AB#10383 Fix (test): unit tests that failed on a loaded machine no longer depend on real time or on each other.
  `LeaseSchedulerService` reads its clock from an optional `TimeProvider` (the registered
  `TimeProvider.System` in the service, the system clock by default outside DI), and its tests advance a fixed clock instead of waiting. `PipelineMethodInvokerTests` run on
  a `FakeTimeProvider` with deadlines from that clock. Every test that swaps the NLog configuration uses the one
  `NotInParallel` key `nameof(NLog.LogManager)`. `PipelineSchemaValidatorBoundsTests` keep the allocation budget
  and use a 60 s runaway guard instead of a 10 s wall-clock budget.
- AB#10274 Fix (security, pieces B and D): a workload allow-list per cluster. Every workload deploy (Deploy-1, REST,
  starter, pending re-dispatch) is checked, right before the operator is told, against controller configuration
  `WorkloadAllowList` (helm values `services.communication.workloadAllowList`): the resolved Helm repository URL must be
  on `HelmRepositories`, every image identity in `ValuesYaml` and `Values[]` (any depth, sub-charts, container lists,
  registry keys) under an entry of `ImageRegistries`, and `ReceivesClusterSecrets` only for a (repository, chart) pair on
  `ClusterSecretCharts`. A tenant's own `HelmRepositoryConfiguration` cannot widen the lists. `Mode` is `Audit` by
  default (nothing changes; every deploy `Enforce` would refuse is logged as a warning naming the rule), `Enforce`
  refuses with the rule in the error and leaves the workload's state alone. No CK change
  (`docs/helm-workload-deploy.md`, "Workload allow-list").
- AB#5701 Fix: `PipelineTrigger.DeployAll-1` / `UndeployAll-1` fail closed on their raw parameters as REST does: an
  unknown parameter (`triggerIds`), a repeated parameter name or parameters that are all `null` are refused (`selection-invalid`) instead of
  acting on every trigger; only `{}` is the tenant-wide call, and the REST facade sends `{}` for a request without a
  body. The REST body guard no longer reads a body that is only a byte order mark as "no body"; `triggerRtIds` with a
  `null` entry is refused with `selection-invalid` instead of a generic failure. HTTP-pipeline tests for a wrong-typed
  member, duplicate keys and chunked bodies.
- AB#9387 New: `PipelineTrigger.DeployAll-1` / `UndeployAll-1` (System.Communication 4.24.0) and REST
  `POST PipelineTrigger/deploy` / `undeploy` (optional body `PipelineTriggerSelectionDto`) take an optional selection:
  `triggerRtIds`, `pipelineRtId` or `dataFlowRtId` (at most one). A limited call sets only the selected triggers `Pending`,
  cancels only their recurring jobs by schedule id (never the tenant's schedule group) and schedules only the enabled
  selected triggers again (a disabled selected trigger is set `Undeployed`, as in AB#10359); every other trigger of the tenant keeps its deployment state, rtVersion and Hangfire job. An
  invalid selection (several kinds, empty or malformed ids, an id that is no trigger / pipeline / data flow of the tenant) or
  a pipeline / data flow without triggers is refused before anything changes: the declared `*_FAILED` error with
  `reason=selection-invalid|selection-empty`, REST 400. Without a selection both behave exactly as before; same role
  (`CommunicationManagement`). The REST body fails closed: only a request without a body acts on every trigger; a body
  with an unknown (e.g. misspelled) member, without any member (`{}`, all `null`) or that is no JSON object answers 400 and
  changes nothing (`PipelineTriggerSelectionBodyGuardAttribute`). Docs: `docs/ck-method-service-handlers.md` "Trigger selection".
- AB#10054 New: the WARN line of the REST facades' guarded direct path names the caller's token kind,
  `TokenKind=user|service` (`service` = client-credentials token without `sub` claim, raw or mapped to `NameIdentifier`), so the role-less usage by service
  clients can be measured before their fallback is closed. Only the kind is logged, never the subject or client id. The Method
  audit event of the fallback carries the same kind (`CkMethodAuditRecord.TokenKind`, metadata key `tokenKind`; needs the
  octo-common-services package with AB#10054, which merges first); events of the method path are unchanged
  (`docs/rest-method-facades.md`).
- AB#10349 Fix (test): `PipelineMethodInvokerTests.APipelineThatOutlivesTheDeadlineIsAMethodTimeout` runs on a
  `FakeTimeProvider` instead of asserting wall-clock time, so a loaded machine cannot fail it. The clock is
  advanced to the 1 s deadline and never towards the 5 s method timeout.
- AB#10359 Fix: `DeployTriggers` and a tenant start set a disabled cron trigger `Undeployed` instead of `Pending`,
  so once it is enabled, the next blueprint update schedules it instead of taking it as paused. `UndeployAll` sets it
  `Paused` (`Pending` before AB#10362), so a trigger enabled while the tenant is paused stays paused
  (`docs/tenant-enable-disable.md`).
- AB#10167 Fix: a blueprint update reschedules the tenant's cron triggers. The refresh of the deployed pipelines
  ends with the full reschedule of `DeployTriggers` (`UpdateScheduleAsync`) instead of scheduling only the pipelines
  it pushed, so a trigger changed alone (cron, a trigger added to an unchanged pipeline) gets its job and a removed
  trigger loses it. This closes two known limitations of AB#9818: pipelines on adapters without a live connection
  (a hibernated OnDemand adapter gets its co-wake, a Leased adapter its lease-queue job) are scheduled too, and
  scheduling no longer stops at the first failing trigger: in `UpdateScheduleAsync` and `SchedulePipelinesAsync` a
  failing trigger is set `Error` with its error event, the others are still scheduled, and the call throws once at the
  end. A failed reschedule after the refresh is retried once; when the retry fails too, it is logged as an error and
  the tenant gets an error event naming `DeployTriggers`, and the refresh still reports its push count; when only some
  triggers failed, they read `Error` with their own events and there is no retry and no such event. A tenant event
  that cannot be stored around the reschedule is logged and neither skips it nor causes a retry; when every trigger
  that tried to schedule fails, it counts as a failed rebuild, and after the second failed attempt the triggers it
  would have scheduled (enabled, not paused, with a deployed pipeline) read `Error`. Triggers paused with `PipelineTrigger.UndeployAll` stay paused through a blueprint
  update; `RemoveScheduleAsync` restores the trigger states when it cannot remove the jobs, so an interrupted
  `DeployTriggers` does not look like a pause (`docs/blueprint-update-and-seeded-pipelines.md`).
- AB#10274 Fix (security): System.Communication 4.22.0 restricts who may write workloads and Helm repositories.
  `DeployableWorkload` (so Adapter, Application and AdapterPool) and `HelmRepositoryConfiguration` declare
  `writeAccess: { principals: [Interactive, Client] }`. A pipeline session in the mesh adapter carries no principal kind and
  is refused with message 144 (create, update, replace, delete, and an association change with such an entity at either
  end; the whole change set is rolled back), whether it runs as the adapter's service account or as a caller. So an
  `ApplyChanges@2` node on a pipeline session, also in a pipeline deployed by the System Builder, cannot rewrite a
  workload's chart, values, image keys or `ReceivesClusterSecrets`, or point it at another chart repository. Unchanged:
  GraphQL, REST and the caller path of ImportRt for signed-in users and client-credentials services, blueprint seeds and
  the controller's own system sessions. The MCP generic entity tools need octo-mcp-service with the principal-kind fix
  (same work item, merged first): before it they open sessions without a principal kind and are refused too. The
  compiled model needs engine 3.5.71 (was 3.5.67). Not covered by the block: CK methods the controller runs write on
  system sessions.
- AB#10274 Fix (security): the deploy-time elevation gate counts nodes that are elevated by construction.
  `ApplyChanges@1` and `ImportFromExcel@1` always write on a system session, which `writeAccess` never restricts: a
  `System` elevation. `McpToolCall@1`, and `AnthropicAiQuery@1` / `LlmQuery@1` with an MCP service account whose MCP
  calls are not delegated to the caller, call the MCP service with the service account's client token, which may write
  workloads through the generic entity tools, and `DeployPipeline@1` deploys another pipeline as a service account
  (the nested deploy is judged by that account's roles): a `ServiceAccount` elevation. A pipeline with such a node now needs a caller
  holding `UserManagement` to deploy (a system-initiated deploy without a caller, such as a blueprint seed, still passes).
  Switch: `OCTO_SERVICEACCOUNTGUARD__IMPLICITELEVATION` (default `true`); `false` restores the previous behaviour for
  these nodes only. Migrate `ApplyChanges@1` to `ApplyChanges@2`.
- AB#10273 New (Tyr's condition 2): the operator's report of a successful deploy carries the chart version helm
  actually installed (`WorkloadDeploymentStatusDto.InstalledChartVersion`, octo-sdk), and the controller stores it on
  the Application as `DeployedChartVersion` (System.Communication 4.23.0, MethodOnly) in the same update as the
  `Deployed` state and its `LastSuccessfulStatusAt` (`SetApplicationDeployedFromReportAsync`), so a reader never pairs
  this state with another deploy's version. The value is trimmed and taken over only without whitespace or control
  characters and up to 128 characters; a successful report without a usable version (or from an older operator)
  clears it, and so does a Deployed state set without a report (the reverse-sync of a re-registering operator); a
  failed deploy leaves it unchanged. MCP records it in the ActionRecord of a confirmed agent deploy.
- AB#10273 Fix: an Application reported `Deployed` by the operator gets `LastSuccessfulStatusAt` (and
  `ConsecutiveStatusFailures` 0), the time of the latest Deployed report (a redeploy or restore moves it forward). Until now only pipelines had it
  (AB#5618 status lines), so the time-to-first-app evaluation (octo-ai-services `ttfa_eval`) never saw a real
  Application as deployed. Other states leave both attributes untouched. Adapters and pools are unchanged.
- AB#10305 Fix (security, follow-up): a `publicUri` written as a bare host without a scheme (`accounting.example.com`,
  as the meshmakers-app Accounting blueprint seeds it) is no longer refused. The hostname guard reads it as
  `https://<host>` for the check only, with a warning naming tenant and workload, and applies the same rules (one
  tenant per host, reserved `data-<t>.<platform domain>`, normalised spelling); the value handed to Helm is unchanged.
  Another tenant's scheme-less `publicUri` now counts as its claim. Still refused: any other scheme (`http://`
  included), userinfo, a port, a path, a query or fragment, a single label (a YAML `null`, `true` or number), and a
  value that is no valid DNS hostname. The warning is logged only when the deploy is allowed.
- AB#10305 Fix (security, follow-up): `adapter.<platform domain>` is for Adapters only, also while no adapter serves it,
  and an Adapter there may not set its own ingress path or `tenantId`. The hostname guard fails closed on an
  unresolvable placeholder or a non-text value in a host field, bounds `ValuesYaml` (64 KiB, 32 levels) before parsing
  so another tenant's stored values cannot slow down a deploy (an unreadable `ValuesYaml` keeps that workload's other
  host claims), and reads a `Values` host override by the last path segment as the operator splits it
  (`...paths[0].path` and `pathType` are no hosts). The activator routes no non-adapter on the adapter host.
- AB#10305 Fix (security): a public workload hostname belongs to one tenant. Deploy and reconcile refuse a host that
  an active (not Undeployed or Disabled) workload of another tenant serves (only Adapters share
  `adapter.<platform domain>`) and a `data-<t>.<platform domain>` host of any tenant but `<t>` (the host the
  System.Ai.Starter `octo-data-app` client trusts). Checked are `Hostname` and the hosts the values set (`publicUri`,
  which must be `https://<host>`, and `ingress.*host*` in `ValuesYaml` and `Values`), adapter pools included, compared
  normalised (case, trailing dot, punycode); YAML anchors, aliases and merge keys in `ValuesYaml` fail closed. A
  refusal never changes the workload's state. The activator routes only the serving tenant. Charts from a
  tenant-registered Helm repository are not covered (`docs/helm-workload-deploy.md`).
- AB#10273 Fix: a starter tenant whose blueprint seeds an Undeployed Application on the default site (the data app of
  System.Ai.Starter 1.3.0) gets its default site and Mesh Adapter deployed again. The fresh shape of
  `StarterDeploymentService` is now: exactly one Cloud site, exactly one Adapter, and otherwise only Applications that
  are Undeployed and seeded by a platform blueprint (`RtBlueprintSource` starting with `System.`). Those Applications
  stay Undeployed. A tenant-made or deployed Application, or a second adapter, still means "not fresh". The MCP
  `create_tenant starter=true` applies the same rule.
- AB#10297 Fix: per-tenant CK model upgrades no longer block the Kestrel bind. The controller runs its startup
  initialization in the background (`RunTenantInitializationInBackground()`, octo-common-services): `/healthz/live`
  answers at once, `/healthz/ready` stays 503 until the initialization pass ended (a tenant whose setup fails goes to the
  background retry and does not keep the pod unready). On r3.5.90 the startup probe
  killed the pod after 10 minutes of upgrades on test-2 and the release failed. The hosted services that touch tenants
  or the bus, or judge adapters and operators by their reconnects, wait for the end of the pass before their first run
  (`ITenantInitializationGate`): `PipelineMethodHeartbeatService`, `ExecutionCleanupBackgroundService`, the adapter and
  deployment-site offline reconciliations (their startup grace counts from the end of the pass, so a long pass no
  longer writes adapters and sites Offline before they could reconnect), `WorkloadLifecycleWatchdogBackgroundService`,
  `WorkloadStateMetricsBackgroundService`, `LeaseSchedulerBackgroundService` (no pool resize or ceiling event while
  no member can reconnect) and `WorkloadHostnameIndexBackgroundService` (its first build and warmup polling start after
  the pass, so every started tenant is in the HTTP activator's index when the pod turns ready). The system event "Communication Controller Services started." is written
  after the pass, not at the Kestrel bind. Needs the octo-common-services release with AB#10297
  (`docs/startup-and-readiness.md`).
- AB#10270 Fix: `GET {tenantId}/v1/pipelineDebug/{pipeline}/{execution}` returns the complete debug tree of deep
  pipelines. The response failed with HTTP 500 and a truncated body once the tree was deeper than 16 levels (MVC
  default JSON depth 32, two JSON levels per tree level). The route now serialises with a copy of the MVC options with
  a depth of 256 into a buffer before writing; a tree that still fails answers 500 with a complete `ErrorResponse`.
  Other routes keep the MVC defaults (`docs/pipeline-endpoints.md`).
- AB#10171 New: System.Communication 4.21.0 adds the configuration type `PostgreSqlConfiguration` (host, port, database, user,
  TLS mode and the Secret password) for the PostgreSQL write node (AB#8674). The password reaches only the adapter, through
  the existing reveal path; the REST read path keeps the marker. `TlsMode` is the new enum `PostgreSqlTlsMode` with the
  strictest mode as key 0.
- AB#9818 Fix: cron triggers deployed with a data flow run on schedule without `DeployTriggers` or a controller
  restart. `DeployDataFlow` registers the recurring jobs of the enabled cron triggers of the pipelines it deployed,
  `UndeployDataFlow` removes them, and the blueprint refresh of deployed pipelines schedules the triggers of the
  pipelines it pushed. Jobs of other data flows are untouched. A trigger reads `Deployed` only after its jobs are
  registered (`Error` when that fails, `Undeployed` when no pipeline it starts is still deployed). A tenant start,
  an enable or `DeployTriggers` schedules a trigger only for its pipelines that are not `Undeployed`, so an undeployed
  flow does not tick again after a restart. A `SetPipelineDebugging` toggle re-pushes the configuration without
  touching the schedule. `PipelineTrigger.UndeployAll` pauses cron triggers until the next data-flow deploy, blueprint
  refresh or controller restart; only `Enabled = false` on the trigger stops it for good
  (`docs/tenant-enable-disable.md`).
- AB#10133 Fix: the operator broadcasts "site deployed" and "site undeployed" (Cloud-only commands) reach only the
  central operator identity; "tenant pre-update" also reaches an edge identity with a listed site in that tenant. Before, every registered `/operatorHub` connection, edge included, received the tenant ids and site
  RtIds of every Cloud site. Staged by `OperatorHubIdentity:Mode` like the rest of the identity step: `LogOnly`
  still sends them and logs a warning per connection that would be skipped.
- AB#10133 Fix: a refused hub connection logs one Warning, no Error. SignalR logged every gate refusal of
  `/operatorHub`, `/{tenantId}/adapterHub` and `/adapterPoolHub` (and the agent-token refusal) a second time at Error
  ("Error when dispatching 'OnConnectedAsync' on hub."), so an unlisted operator client retrying on staging-1 fired
  `ApplicationErrorLogRateHigh`. The refusal keeps its type and text and carries a marker; an NLog filter installed in
  `Program.cs` drops only SignalR's record of a marked refusal. Real dispatch errors still log Error; the decision
  counter `octo.communication.hub.authorization.decisions` is unchanged (`docs/hub-authorization-gates.md`).
- AB#10133 Fix: only the operator's own identity may use `/operatorHub`, and a connection acts only on the deployment
  sites it is bound to. Before, scope `octo_api` alone admitted every tenant client, which could list every tenant's
  Cloud sites, claim another tenant's site, receive its deploy commands with secrets in clear text and forge status
  reports. Now a connection is an operator identity only with a client-credentials token of the system tenant whose
  `client_id` is listed in `OperatorHubIdentity:CentralClientIds` or `OperatorHubIdentity:EdgeOperators[]` (with the
  edge client's `(TenantId, DeploymentSiteRtId)` pairs). The central identity registers Cloud sites and alone
  receives the cross-tenant site list and may reverse-sync deployed state. An edge identity registers only its
  listed sites. Status, progress, scale and unregister calls act only on sites the connection registered, and a
  legacy operator (no declared mode) no longer skips the site check. `system/v1/diagnostics/reconfigureLogLevel` now
  needs a system-tenant token with `TenantManagement` (`SystemDiagnosticsPolicy`). **Breaking once enforced:**
  staged by `OperatorHubIdentity:Mode` (`OCTO_OPERATORHUBIDENTITY__MODE`). `LogOnly` is the default and only logs
  (decision counter reason `not_operator_identity`). `Enforce` needs the per-cluster client list first: chart value
  and cluster values follow in octo-helm-core and octo-mesh-deployment. Builds on AB#10096 (#136) and merges after
  it (`docs/hub-authorization-gates.md`).
- AB#10096 Fix: the tenant write surface requires a role. `TenantCommunicationApiReadWritePolicy` (every tenant write
  endpoint, and the `adapterHub` / `adapterPoolHub` gates that evaluate it) now requires scope `octo_api` **and** the
  tenant role `CommunicationManagement` or `TenantManagement`. **Breaking once enforced:** a client or user with the
  scope but neither role is refused with `403` code `CommunicationManagementRequired` (hubs: reason `missing_role`).
  Staged by `CommunicationWriteAuthorization:Mode` (`OCTO_COMMUNICATIONWRITEAUTHORIZATION__MODE`): `LogOnly` is the
  default and only logs the would-be refusals with caller and roles; `Enforce` is switched per cluster by
  configuration. Known callers to grant or decide before `Enforce`: Studio notification subscriptions (any user) and the
  service-account rotateSecret flow (AdminPanelManagement), meshmakers-app DataFlow/trigger deploys, legacy pipeline
  accounts without declared roles, pool members. `GET pipeline/status` is a read and moves to the read-only policy.
  The read endpoints are unchanged; `/operatorHub` stays scope-only until AB#10133 (`docs/hub-authorization-gates.md`).
- AB#8452 New: a tenant created with a blueprint that needs System.Ai (e.g. `System.Ai.Starter`) gets its default
  Cloud deployment site and its Mesh Adapter deployed by the platform, so pipeline validation and deploys work without
  a manual `DeployDeploymentSite` / `DeployWorkload`. `BlueprintAppliedConsumer` calls the new
  `StarterDeploymentService` only for a blueprint install (`BlueprintApplied`, never an update), only when this event
  made the platform enable Communication (the tenant had it off, AB#9578), and only for a tenant with exactly one Cloud
  site hosting exactly one adapter. It deploys only what is `Undeployed`, never undeploys, and writes each auto-deploy
  to the tenant's event log and the service log. A tenant that already had Communication is never touched. Cost: one
  adapter pod per starter tenant on the central cluster.
- AB#10015 Fix: `dry_run_pipeline` / `Pipeline.Execute(isDryRun: true)` of a pipeline triggered only by
  `FromHttpRequest@2` no longer times out with "adapter did not answer": the dry run goes to
  `…-pipeline-{rtId}-http-dry-run`, which the HTTP trigger consumes (octo-mesh-adapter with AB#10015). A real execute of
  such a pipeline, and any execute of a `FromHttpRequest@1`-only pipeline, is refused at once with the reason; pipelines
  with an execute trigger or without an HTTP trigger are unchanged (`docs/pipeline-endpoints.md`).
- AB#6054 New: `adapterHub`, `operatorHub` and `adapterPoolHub` refuse an agent token (scope `octo_agent`) in every
  mode of their gates, `LogOnly` included (`HubException` `AgentTokenNotAccepted`); the HTTP pipeline refuses the
  negotiate and connect requests already (octo-common-services `UseOctoTenantAuthorization()`).
- AB#9854 Fix: the REST read of an adapter (`GET adapter/{id}`) no longer writes. It runs the same projection as a push
  and still leaves a pipeline the cross-tenant node rules refuse out of the answer, but only a push (Update
  Configuration, refresh, registration, lease, deploys) sets that pipeline to `Error` and stores the error event; before,
  every read wrote both again. New tests: the refresh drops a running pipeline whose stored definition became refused,
  and the node rules reach a `Switch@1` nested in a `Switch@1` (in a case and in `default`).

- AB#9776 Fix: a pipeline service account may only name this installation's identity service and the pipeline's own
  tenant (decision "own issuer only"). The deploy guard refuses a `ServiceAccountConfiguration` whose `IssuerUri` is not
  empty, `{{service.authority}}` or an own name (`AuthorityUrl`, the resolved `ServiceUrls` authority; compared after
  normalisation) with `PipelineServiceAccountForeignIssuer`, and one whose `TenantId` is not empty or the pipeline's
  tenant with `PipelineServiceAccountForeignTenant`. Service-account health reports both as violations (`issuer-foreign`,
  `tenant-mismatch`); the former "healthy foreign pairing" is gone. The mesh adapter enforces the same rule at run time.
  The guard checks every service account the configuration projection ships (all `Uses`-linked ones, detected by
  CkTypeId, or the adapter default), and the resolver now detects a `Uses`-linked override by CkTypeId too (it is
  loaded base-typed, so the override was never seen before; this also feeds the AB#5112 health and secret checks).
  Reconcile and rotation decide "own" with the same rule as deploy and health (case, default-port and trailing-slash
  variants, the resolved `ServiceUrls` authority, tenant without case and blanks), and the projection resolves the
  `{{service.authority}}` fallback in any spelling. Known limitation: an account edited after the deploy reaches a
  connected adapter through the adapter configuration read without a new deploy check; the adapter refuses it at run
  time and health reports it.

- AB#9767 New: deploy-time rules for the mesh adapter's cross-tenant nodes in `PipelineElevationInspector`. The deploy
  refuses (whoever deploys, also with `CheckElevation` off) a node with `identity: System` and any
  `targetTenant`/`targetTenants` setting (`PipelineSystemCrossTenantAccess`: the system identity never reaches another
  tenant), and a node with `identity: ServiceAccount` that takes its target tenant from data
  (`PipelineElevatedDataDrivenTargetTenant`): a service-account or system node may name its target tenant only
  statically (`tenantId`/`tenantIds`), not from data. Every `targetTenant.tenantIdPath` counts, whatever the path
  reads and whichever trigger starts the pipeline, and so does any other member named `...Path` or a target setting
  that is no mapping (fail closed); no path is classified as caller- or pipeline-controlled. A `Caller` node (also
  without `identity`) with a `tenantIdPath` deploys with a warning; the mesh adapter refuses a data-driven target at
  run time unless the caller is verified, and its guard checks relation, identity proof and the system refusal again.
- AB#9767 Fix: the cross-tenant rules fail closed and hold on every push, not only on deploy.
  - `identity` counts as the caller only when it is absent, `Caller` or `0` (trimmed, any case); `ServiceAccount`/`1`
    and `System`/`2` are elevated, and every other value (`'01'`, `'+2'`, `Caller, ServiceAccount`, which the
    adapter's YamlDotNet binder accepts) is refused (`PipelineNodeIdentityUnrecognised`) and counts as elevated in
    every rule.
  - The node walk (`PipelineDefinitionService`, every rule and the rights analysis) also visits the branches of
    `Switch@1`: `cases[].transformations` and `default`.
  - A definition the controller cannot read is refused (`PipelineDefinitionUnreadable`) instead of skipping the rules.
  - `CreatePipelineConfigurationAsync`, the projection behind "Update Configuration", the refresh after a blueprint,
    adapter registration, the lease and both deploys, applies the rules to the stored definition: an offending
    pipeline is left out of the push, set to the `Error` deployment state with the refusal as message and reported as
    an error event; the other pipelines still go out, and the refresh drops it from an adapter that still runs it.
- AB#9325 Test: the System.Communication migration and dependents tests install their historic and published
  System models (System.Bot 3.4.0, System.Communication 3.x / 4.10.0, System.Ai 4.6.0) through the service path
  (`ImportCkModelAsync(CkModelId)` from the in-memory test catalog `TestCkModelCatalog`) instead of the caller
  import, which the engine will refuse for every `System`/`System.*` model (`CK_SERVICE_MANAGED_MODEL`). Test code
  only; it passes with the current and the refusing engine.

- AB#9639 New: every pipeline service account (`octo-pipeline-sa-*`) is allowed the API scope `ai.llm.invoke`, so the mesh
  adapter can call the AI service's central-key LLM gateway with the account's token. The scope list is re-sent on every
  reconcile, so existing accounts get it on the next tenant start. The scope alone opens nothing: the gateway also needs
  the tenant's `KeySource=CentralKey`, a monthly cap and the central key; no user-facing client gets the scope. Identity
  registers the scope with System.Identity.Bootstrap 1.10.0; either may roll out first.

- AB#9599 Chore: NuGet dependencies raised within the .NET 10 line: NLog.Web.AspNetCore 6.3.0 and the test packages (Microsoft.NET.Test.Sdk 18.12.0, xunit.v3 4.0.3, xunit.runner.visualstudio 4.0.1, coverlet.collector 10.1.1, FluentAssertions 8.11.0, Testcontainers.MongoDb 4.17.0). TUnit stays on 1.65.68 (1.87.12 makes the NLog-capturing tests flaky); the 11.0.0 runtime-aligned packages move with AB#9580.

- AB#9308 New: System.Communication 4.20.0 adds the optional Secret attribute `AiConfiguration.ProviderEndpoint`: the AI provider
  endpoint (for example Claude via Microsoft Foundry) and the key issued for it as ONE sealed JSON value
  `{"baseUrl": "https://...", "apiKey": "..."}`; `apiKey` may be omitted or empty for keyless endpoints (local Ollama, vLLM).
  The URL cannot change without the key being supplied in the same write, so a writer who cannot read the key cannot redirect it.
  Set either `ApiKey` (the provider's default endpoint) or `ProviderEndpoint`, not both. A consumer that reads `ProviderEndpoint`
  never sends `ApiKey` to its `baseUrl`. If only `ProviderEndpoint` is set and it cannot be read, `LlmQuery@1` fails because no key
  is available; it never falls back to another endpoint. `AnthropicAiQuery@1` and older adapters read only `ApiKey`.
  `ProviderEndpoint` is read by `LlmQuery@1` from the octo-mesh-adapter release that contains the matching adapter change on.
  Ownership `Secret` (kept on re-apply, not exported;
  seeds and blueprints must omit it). Additive (a Minor against 4.19.0), no access changes, no migration. JSON key of the
  entity attribute: `providerEndpoint`.

- AB#9051 New: the 22 communication endpoints that are facades of System.Communication methods (AB#9048, AB#9049, AB#9050) are
  deprecated in wave `CommunicationWave3`: every response carries `Link: <…/technologyGuide/communication/methods>;
  rel="deprecation"`, the OpenAPI operations are `deprecated`, and `octo.rest.deprecated.calls` counts the calls per endpoint and
  client id. The `Deprecation` header follows once `restDeprecation.waves.CommunicationWave3.since` is set at the first production
  delivery; there is no `Sunset` header and no sunset date. Response headers only; routes, bodies and status codes are unchanged.
  The endpoints that stay REST and why: `docs/rest-method-facades.md`, "Deprecation".
- AB#9127 Fix: sealed pipeline-execution values (`ExecutionEnvelope`, `PipelineExecution.SealedCaller`) are bound to
  purpose, tenant and execution through the associated data of the key ring (engine `ISecretAttributeProtector.Protect /
  Unprotect` with a `SecretPurpose`). A value produced through a Secret attribute no longer opens as a sealed execution
  value, and a sealed value does not open as a Secret attribute value. Values sealed in the former form (binding only
  in the content) are refused at once (`Unreadable`) and never re-sealed: executions queued, or leased and
  interrupted, at the time of the upgrade are failed at their grant and must be run again. Needs the engine package
  with `SecretPurpose`.

- AB#9050 New: System.Communication 4.19.0 declares the deployment operations as CK methods - `DeploymentSite.Deploy-1` /
  `Undeploy-1`, `DeployableWorkload.Deploy-1` / `Undeploy-1`, `AdapterPool.Scale-1` and the static
  `PipelineTrigger.DeployAll-1` / `UndeployAll-1` (role `CommunicationManagement`) - and the seven endpoints
  `DeploymentSite/deploy`, `undeploy`, `workloads/deploy`, `workloads/undeploy`, `workloads/adapter-pool/scale`,
  `PipelineTrigger/deploy` and `undeploy` are facades of them, like the 15 of AB#9048 (method path in process, guarded direct
  path with `Reason=role-missing` etc., one Method audit event per call). Routes, bodies and status codes are unchanged:
  409 while Communication is disabled (`COMMUNICATION_DISABLED` on the method), 400 with the service's text for a refusal,
  204 / 200 with the warning for a workload deploy, 200 with the effective count for a scale. Behaviour changes: a token
  whose `tenant_id` does not name the route tenant is answered 403 `tenant-not-allowed` on every path; a failing trigger
  deploy or undeploy answers the caller-safe text of the method (the controller's own exception text, otherwise a fixed
  text, with the invocation id on the method path) instead of any exception text, on both paths; an unexpected exception of a site, workload or scale operation
  answers 500 without its text as before, now as `METHOD_HANDLER_FAILED`; the method timeout bounds the call (504: deploys
  60/90 s, undeploys 120/60 s, scale 30 s, triggers 120 s); a started operation no longer depends on the HTTP request.
  Parity table: `docs/rest-method-facades.md`.

- AB#9048 / AB#9049 New: the adapter, adapter pool, pipeline, data-flow and workload operation endpoints (15, Feature F5.3
  AB#5701) are facades of the System.Communication CK methods: a caller with `CommunicationManagement` is served by the
  method in process (one Method audit event, transport `in-process`, detached from the request); every other caller that
  passes the REST policy keeps the previous REST code behind the caller-tenant check, with one audit event (transport
  `fallback`) and a WARN line `Reason=role-missing|scope-missing|switch-off|method-not-declared|input-not-routable`. Routes,
  bodies and status codes are unchanged; REST is not removed and gets no `Sunset` header. Behaviour changes: a token whose
  `tenant_id` does not name the route tenant (or has none) is answered 403 `tenant-not-allowed` on every path, also while
  the HTTP tenant gate only logs; failures of reconcile, rotate, deploy, debug, data flow and execute answer the method's
  text instead of the text of an unknown exception; `move-to-adapter` with `redeploy` redeploys a no-op move too and writes
  one audit event per pipeline; the execute caller handed to the pipeline carries subject, tenant and roles (no e-mail or
  name); a started operation no longer depends on the HTTP request (a client that disconnects does not stop it); the
  method timeout bounds the call (504). The deploy, debug and data-flow method errors carry the additive parameter
  `reason` (`adapter-rejected`, `adapter-service`, `unexpected`). Parity table: `docs/rest-method-facades.md`.
  Every System.Communication method handler now hands its validated caller and forwarded token to the services it calls
  (`CommunicationMethodCaller`): the elevation gate of a pipeline deploy (AB#5128) and the identity-client lookups (AB#5027)
  judge that caller instead of taking the system path. This keeps the REST rule on the method path and also fixes the method
  calls through GraphQL (since AB#8596): an elevated deploy, data-flow deploy, debug toggle or move with redeploy without
  `UserManagement` is refused there as over REST.

- AB#7247 Docs: step 9 of the secret-default verify README (Trace sweep) also sets `Logging__LogLevel__Default=Trace`
  and `Logging__LogLevel__Microsoft.AspNetCore=Trace` for the Mesh Adapter and removes them on restore. The adapter host
  keeps the `appsettings.json` filters (`Default` = `Information`) in front of NLog, so `OCTO_LOG_LEVEL` /
  `OCTO_LOG_LEVEL_ROOT` alone showed no Debug or Trace line (found on kind). The Communication Operator is not affected:
  its NLog provider drops those filters. The restore no longer relies on the next release deploy, which keeps variables
  the chart does not render. On kind the sweep waits for the rollout after `set env`, and a value the deployment set
  before the sweep is noted (read one variable at a time, so no other variable of the deployment is printed) and
  restored instead of removed. That check now comes before the first `set env`, counts the names per service (two for
  the Operator, four for the Mesh Adapter), and stops for a name the deployment takes from a ConfigMap or Secret
  (`valueFrom`), so the sweep never overwrites or deletes such a reference. Every `set env` of the sweep and the restore
  targets the service's container with `-c <container>` (a sidecar never gets the variables), the check reads that
  container only, and the restore waits for `rollout status --timeout=5m` as the raise does.

- AB#7245 Fix: the reconcile endpoint `POST {tenant}/v1/secretDefaults/reconcile` now stores the same Information event
  (`Secret defaults reconciled: n created, n updated, n removed, n kept.`) in every tenant where it wrote or removed a
  default, as the tenant load did. The event moved from the tenant-load hook into `ProvisionForTargetAsync`, so both
  paths use one implementation and a load stores it once; a failing event store no longer turns a successful reconcile
  into an Error event. The hand-over of a withdrawal stays without target events (the source's `withdrawn` event reports
  it). The removal pass of a target reconcile skips the keys its write pass wrote in the same run, so a default whose
  source fields a tenant edited is restored without a futile conditional delete and the misleading "was written again
  since it was read" log. The controller log line of the endpoint also names the updated and unchanged counts.

- AB#7247 Test: the secret-default sample proves that a tenant admin cannot read a projected default.
  `verify/prove-no-reveal.sh` tries the typed and the generic GraphQL root, `ExportRtByDeepGraph`, `ExportRtByQuery`,
  `RevealSecret@1` as caller and as service account, `GetPipelineConfigByCkTypeId@1` and `VerifyCaptcha@1` through
  `ExecutePipeline`, reads each probe's outcome from the persisted `PipelineExecution` entity (the debug cache has no
  status) and searches answers, exports, debug points and execution history for the sentinel; the new blueprint
  `SecretDefaultDemoProbe-1.0.0` seeds the probe query and pipelines (the CAPTCHA probe stores its verdict with
  `SetPipelineExecutionResult@1`). The verify README gains a
  shared-environment section (context prefix `OCTO_CONTEXT_PREFIX`, `DeployDeploymentSite`, the route through
  `ExecutePipeline`) and a Trace log sweep. Unit tests `RestoredSecretDefaultReconcileTests`: a SecretDefault restored
  into a tenant that no Application of its source reaches, or naming no existing Application, is removed by the next
  reconcile.

- AB#9121 Fix: the deployment-state writes of pipelines and pipeline triggers (`SetPipelineDeploymentStateAsync`,
  `SetPipelineTriggerDeploymentStateAsync`) repeat a transient MongoDB write conflict (code 112 or
  `TransientTransactionError`) up to two times with the AB#6435 `StateWriteRetry`, like the communication-state writes.
  On prod-2 (tenant sbeg, 2026-11-15) tenant setup failed because setting a trigger to `Pending` raced the adapter's
  re-registration. These writes have no timestamp guard, so a retried write is last-writer-wins and can land after the
  write that won the conflict (50-300 ms later), as an uncontended write would. Other errors are still not retried.

- AB#9030 Fix: the hub refusal and LogOnly inventory log lines of `/operatorHub`, `/{tenant}/adapterHub` and
  `/adapterPoolHub` now name where the connection came from: request path, remote address, the `X-Forwarded-For`
  chain, the user agent and, for a bearer token that was presented but not accepted, the unverified `client_id`
  inside it. Caller-controlled text is stripped of control characters and capped at 200 characters; the token is never
  logged. Runbook `hub-authorization-enforce-rollout.md` section 4 says to identify the client before any rollback.

- AB#7245 Fix: a SecretDefault a tenant deleted with the generic delete (which archives it) is restored by the next
  reconcile. The upsert found the archived entity under the key's RtId and updated it in place, so it stayed archived:
  the tenant lost the default for good, and every reconcile wrote it again and stored a new event. The tombstone is now
  erased and the default inserted again (`Created`); concurrent writers still end with exactly one entity. A conditional
  removal that meets an archived default erases it as well (`NotFound`) instead of keeping it as `Changed`.

- AB#8982 Fix: blueprint apply (install and update), tenant load and workload deploy now also reconcile every standalone
  `ServiceAccountConfiguration` that pipelines link via `Uses` (per-pipeline overrides such as `accounting-ai-prompt`):
  its identity client is created with the declared roles, so `DeployDataFlow` no longer needs a manual
  `POST {tenantId}/v1/serviceAccount/reconcile?configurationRtId=…` first. Adapter accounts are reconciled first (they are
  the `MayActAs` actors); each linked account is isolated, a failure becomes a tenant error event. Accounts with a foreign
  `IssuerUri`/`TenantId` are skipped, and the automatic paths never re-key an account that already declares a ClientId (also
  not on impersonation or when its actors could not be looked up): the identity client keeps its secret, so an
  impersonation switch still waiting for its redeploy is not cut short. Fresh secrets for such accounts come from
  the manual reconcile or the rotate endpoint. The adapter health `GET {tenantId}/v1/adapter/{adapterRtId}/serviceAccount/health` reports these accounts
  in the new `LinkedConfigurations` list (impersonation judged with that adapter as the actor) and rolls them up
  through the check `linkedConfigurations` (`linked-configuration-unhealthy`). Known limit: these accounts have no
  background retry (the AB#8145 retry is per adapter); after a transient identity failure the health shows it, and the next tenant load, blueprint apply or
  workload deploy, or the manual reconcile endpoint, heals it.

- AB#7245 New: secret defaults follow the tenants and the deploy state of their Application. A tenant loaded after the
  deploy (service start, Enable, tenant update) receives the defaults its own and its ancestors' Applications provide
  (`ProvisionForTargetAsync`, never fails the load), and a default no Application provides any more is removed;
  removals are conditional on what was read (incl. `RtVersion`), so a concurrent rewrite survives. A failed replacement
  keeps the old value only while its source still reaches the tenant; revocation wins otherwise (tenant left
  `AllowedTenantIds`, moved to another parent, key withdrawn, Application undeployed), and the key stays empty until the
  replacement can be written. **Undeploying an Application withdraws its defaults** from its tenant and subtree,
  where another deployed source takes the key over without a gap. An Application whose redeploy was refused or whose
  Helm rollout failed keeps the defaults its running release projected, as stored (declarations edited after that release
  are not projected until a deploy succeeds); one refused before it was ever deployed offers
  nothing. `LastDeploymentError` of a refused deploy keeps its text (`[tenant] Cannot deploy workload 'x': ...`), so the
  Studio's field marks still work. New endpoint `POST {tenantId}/v1/secretDefaults/reconcile`
  (`TenantCommunicationApiReadWritePolicy`) reconciles the tenant and its subtree and answers one result per tenant
  (status and counts, never a value); use it after deleting an Application. Events about a source's defaults are linked to
  the Application in its own tenant, and the counts of a withdrawal name only that Application's defaults. A value that
  cannot be revealed on the controller's host (no key ring, strict mode against clear text) fails only its own key, on the
  deploy and on the reconcile. Known limits: a first install whose rollout failed keeps its defaults until it is undeployed
  or deployed successfully; an Application in Error offers nothing to a tenant created meanwhile; and while an Application
  is in Error, a copy a tenant edited stays edited and a deleted copy is not restored until a deploy succeeds.
  An invalid entry (no value, duplicated key) is not projected, but its `AllowedTenantIds` still apply: a tenant it
  excludes loses the default it holds, and of duplicates a tenant keeps it only while every duplicate allows it. The
  Error events of a deploy are best effort: an event store that fails stops neither the other keys nor the sweep.

- AB#7244 New: deploying an Application projects its `SecretDefaults` (System.Communication 4.15.0) into the
  platform-owned `System.Communication/SecretDefault` of its own tenant and its whole subtree, narrowed by
  `AllowedTenantIds`, never siblings. The value is revealed once in the source and encrypted by the engine in each target;
  it never becomes a Helm value, a log line or an event. The source closer to the root wins; a tenant that is unavailable
  or lacks the model is skipped with a Warning event. The deploy guard refuses an invalid declaration (empty or malformed
  key, duplicate key, missing `SecretValue`) before anything reaches Helm.

- AB#8716 Fix: every System.Communication method error declared with a `message` parameter carries it.
  `Pipeline.Execute` answered `PIPELINE_EXECUTION_START_FAILED` without `message`, because `TriggerManagementServiceException`
  was not on the caller-safe list; it is now (redacted of input and token). For an exception of unknown origin the handlers
  answer a fixed text with the invocation id instead of dropping the parameter (Deploy, Execute, SetDebugging, DataFlow
  Deploy/Undeploy). An execute command without answer now fails with "Adapter '<name>' did not answer ... in time: it is probably
  offline or has not deployed the pipeline. The outcome of the execution is unknown." - also in the REST answer and the error
  event (before: "Failed to execute data flow ...").
- AB#8596 New: System.Communication 4.18.0 (Minor) declares the Pipeline, DataFlow and workload chart-version operations of
  the REST API as CK methods handled by the controller: `Pipeline.Deploy`, `Pipeline.Execute`, `Pipeline.SetDebugging`,
  `Pipeline.MoveToAdapter` (one pipeline per call), `DataFlow.Deploy`, `DataFlow.Undeploy` and
  `DeployableWorkload.SetChartVersion`, with three result records shaped like the REST answers. Roles
  `[CommunicationManagement]`; `pipelineDefinition` and `input` are `sensitive` parameters and are also masked in failure
  messages; `minEngineVersion` stays 3.5.1. The tenant-level endpoints (enable/disable, lifecycle, validate-expression,
  encrypt-value) stay REST. REST endpoints unchanged; their audit texts moved into shared helpers
  (`PipelineController.BuildMoveAuditMessage` / `BuildDebugAuditMessage`, `WorkloadController.BuildChartVersionAuditMessage`),
  pinned by tests. A definition that does not parse is reported with a fixed text plus line/column instead of the parser's
  text (it could quote a credential; also changes that REST error text). Details: CLAUDE.md "CK method service handlers".

- AB#8595 New: System.Communication 4.17.0 (Minor) declares the adapter, workload and adapter pool operations of the REST
  API as CK methods, and the controller handles them (`handler: service`, typed handler SDK of octo-common-services):
  `Adapter.DeployUpdate`, `Adapter.ReconcileServiceAccount`, `Adapter.RotateServiceAccountSecret`, `DeployableWorkload.Wake`,
  `AdapterPool.RefreshMirrors` / `PublishMirrors` (static), `AdapterPool.GrantLease` and `AdapterPool.CancelQueuedExecution`,
  with four result records shaped like the REST answers. Every method declares `roles: [CommunicationManagement]`, an
  explicit timeout and idempotency, no sensitive marker (the rotation result carries no secret, like REST) and the default
  `dataAccess`, so `minEngineVersion` stays 3.5.1. The REST endpoints are unchanged. The `SecretDefault.Value`
  acknowledgement is removed: 4.16.0 is published and already carries it, so CI's compile gate (diff against the
  published 4.16.0) failed with `OCTO-CK204` on main. Switch:
  `Methods:Communication:Enabled` (default true). Details: CLAUDE.md "CK method service handlers".

- AB#8594 New: System.Communication 4.16.0 is the first `ckLanguage: 2` release of the model, a Minor against 4.15.0.
  Every type and record declares `derivable: Any` (dependents keep deriving), `DataFlow`, `LentAdapterPool`,
  `DeployableEntity`, `PipelineTrigger` and `DataPointMapping` implement the System interfaces `Named-1`, `Describable-1`
  and `Enableable-1` they already satisfied (System floor 2.5 → 2.7), and `SecretDefault.Value` is `access: Hidden`
  (acknowledged first-release exception, row T7a): no GraphQL, REST, MCP, import or export path reads or writes it, the
  controller keeps writing it through its repository. `minEngineVersion` 3.5.1, `ck-models/v3/` only. A merge does not
  publish the model (`publishSystemCkModels`). Details: model `CHANGELOG.md`, CLAUDE.md "System.Communication on
  ckLanguage 2". The integration test `SystemCommunication411DependentsTests` now also maps the System.Bot closure pin of
  the published fixtures to the embedded System.Bot (3.6.0 since AB#8593).

- AB#8582 Fix: the service-account health check no longer reports every adapter account as Unhealthy because of
  `FileManagement`. The identity service grants that role by design to every `octo-pipeline-sa-*` client (AB#6467) and
  the controller's reconcile never removes it, so it is now expected: the new named list
  `PipelineServiceAccountProvisioningService.IdentityGrantedRoleNames` (next to `BaselineRoleNames`) holds the roles
  identity grants. They are tolerated, not required - an account without `FileManagement` (System.Files not installed)
  is not drift either - and only for clients with the `octo-pipeline-sa-` prefix; on a custom client id the role stays
  unexpected. Any other role that was not declared is still reported as superfluous. The rights analysis gives the same
  answer: a declared `FileManagement` is a baseline role, not superfluous, and a type that `FileManagement` grants is
  covered.

- AB#8563 Fix: pipeline service accounts hold `StreamDataReader` in addition to their declared roles, so pipelines that
  read stream data (EC allocation, billing, simulation) keep working when the asset repository enforces the stream-data
  read role (AB#8559, `OCTO_STREAMDATAREADAUTHORIZATION__ROLEENFORCEMENT=Enforce`, error `StreamDataReadRoleRequired`).
  The role is a baseline (`PipelineServiceAccountProvisioningService.BaselineRoleNames`) added when a declarative account
  (`AssignedRoleNames` set; every account created since CK 3.32.0) is reconciled; it is not written into
  `AssignedRoleNames` and does not replace declared roles. Existing accounts get it on the next system-initiated
  reconcile (tenant start or `clearCache`, workload deploy), without a manual step. The service-account health check and
  the rights analysis treat it as expected. **Operator note:** legacy accounts without `AssignedRoleNames` (provisioned
  before CK 3.32.0) are not touched - grant `StreamDataReader` to them by hand
  (`octo-cli AddClientToRole --clientId octo-pipeline-sa-<adapterRtId> --roleName StreamDataReader`) before switching
  the asset repository to `Enforce`.
