# Changelog

## 4.30.0 - 2026-12-21

_Required bump level: minor._

### Added

- Record 'WorkloadConfigFile-1' and record 'WorkloadSecretProjection-1' added _(minor — purely additive element)_
- Enum 'ConfigFileType-1' and enum 'SecretProjectionTarget-1' added _(minor — purely additive element)_
- Attribute 'ConfigFile' (Record, ownership TenantOwned) added to type 'DeployableWorkload-1' _(minor — optional attribute added)_

AB#10378: a workload's config file is rendered by the communication controller at deploy time from the attributes of one
runtime entity of the same tenant (explicit rtId, or the one entity of the declared type associated with the workload's
deployment site). SECRET attributes never go into the rendered file; `SecretProjections` hand them to the pod only as
entries of the release's Kubernetes Secret. Service-managed: no catalog import, no migration, no FixAll; dependents in
`[4.x,5.0)` keep their ranges.

## 4.29.0 - 2026-12-16

_Required bump level: minor._

### Added

- Type 'AgentHostWorkload-1' added _(minor — purely additive element)_
- Attribute 'HostClientId-1' added _(minor — purely additive element)_

### Changed

- Dependency 'System.Bot': version changed '3.9.0' → '3.10.0' _(none — resolved dependency System.Bot moved 3.9.0 -> 3.10.0 inside its declared range [3.4,4.0) of a range-retaining model; the closure is compiler-set metadata and the model itself is unchanged, no bump needed (row D8))_

AB#11118 (Feature AB#11020): `AgentHostWorkload` (final, derived from `DeployableWorkload`) is a pod that hosts AI
agent sessions, deployed by the Communication Operator like an adapter or application. Its optional runtime-state
attribute `HostClientId` (access MethodOnly) holds only the client id of the per-workload host client the controller
provisions at deploy; the secret is never stored. `ReceivesClusterSecrets` is ignored for this type. Service-managed:
no catalog import, no migration, no FixAll; dependents in `[4.x,5.0)` keep their ranges.

## 4.28.0 - 2026-12-07

_Required bump level: minor._

### Added

- Attribute 'BaseUrl' (String, ownership TenantOwned) added to type 'AiConfiguration-1' _(minor — optional attribute added)_
- Type 'McpConfiguration-1' (derived from 'System/Configuration-1', no writeAccess block) added
  with the attributes 'ServerUrl', 'ServiceAccountConfigurationName', 'AllowCallerDelegation', 'AllowAllTools' and
  'AllowedToolNames' (ownership TenantOwned) and the optional 'AccessToken' (Secret, ownership Secret,
  securitySensitive from its first version, like 'ProviderEndpoint') _(minor — type added)_

### Changed

- Description of 'AiConfiguration-1' attribute 'Temperature' names the range (0 = deterministic; Anthropic accepts
  0–1, OpenAI-compatible endpoints 0–2) _(patch — description only)_
- Description of 'AiConfiguration-1' attribute 'ProviderEndpoint' starts with "Legacy, kept for compatibility; prefer
  BaseUrl + ApiKey" _(patch — description only)_

AB#10626 (Feature AB#8585): an AiConfiguration points at Microsoft Foundry, OpenRouter, Azure OpenAI or a local
Ollama/vLLM with the optional plain `BaseUrl` next to the write-only `ApiKey`, like WeClappConfiguration,
FinApiConfiguration, GrafanaConfiguration and HelmRepositoryConfiguration. Empty = the provider's default endpoint;
https only, http for loopback addresses only. `ProviderEndpoint` (4.20.0) stays readable as legacy and wins when it is
set and readable. Service-managed: no catalog import, no migration, no FixAll; dependents in `[4.x,5.0)` keep their
ranges.

AB#10627 (Feature AB#8585): `McpConfiguration` is the tenant admin's ceiling for MCP tool use of AI query nodes: the
full MCP endpoint URL (used as is, so public servers such as DeepWiki or Context7 work too), the identity (a
ServiceAccountConfiguration reference or a bearer `AccessToken`, never both; neither = no Authorization header; and
whether caller delegation is allowed) and the
allowed tools (`AllowAllTools`, or the list `AllowedToolNames`; false with an empty list = no tools). LlmQuery@1
references it with `mcpConfigurationNames` and can only narrow its tools. Like every other configuration type it has
no writeAccess block: the default writers apply.

## 4.27.0 - 2026-12-07

_Required bump level: minor._

### Added

- Type 'PipelineRoleGrant-1' added _(minor)_
- Enum 'PipelineRoleGrantScope-1' added (ListedAdapters = 0, AllAdapters = 1) _(minor)_
- Attributes 'GrantedRoleNames-1', 'GrantScope-1', 'AdapterReferences-1' (SeedOwned) added _(minor)_
- Attribute 'BlueprintGrantedRoleNames-1' (RuntimeState) added, optional on 'ServiceAccountConfiguration-1' _(minor)_
- Attribute 'BlueprintGrantSources-1' (RuntimeState) added, optional on 'ServiceAccountConfiguration-1' _(minor)_

AB#6550 (Feature AB#5701): a blueprint declares with a `PipelineRoleGrant` which of its own roles the pipeline service
accounts of adapters need. The communication controller materialises them on declarative adapter accounts after it
checked the grant against the installed blueprint's seed, the own-roles rule and the data reach of every role; an
`AllAdapters` grant is installed only by a caller of the tenant with `UserManagement` (asset repository seed guard).
`Enabled` is tenant-owned (revoke without uninstall). Service-managed: embedded in the controller and imported by the
downgrade guard; a blueprint that declares a grant needs `System.Communication-[4.27,5.0)`. The acknowledgements of
4.26.0 are dropped (valid for one release only).

## 4.26.0 - 2026-12-03

_Required bump level: minor (acknowledged)._

### Changed

- Method 'DeployableWorkload-1/SetChartVersion-1': role 'WorkloadDeployment' added _(minor — requires acknowledge, row M12, looser)_
- Method 'DeployableWorkload-1/Deploy-1': role 'WorkloadDeployment' added _(minor — requires acknowledge, row M12, looser)_

### Behavioural changes

- security: method access widened — `DeployableWorkload.SetChartVersion-1` and `Deploy-1` (inherited by Adapter,
  Application and AdapterPool) accept the new built-in role `WorkloadDeployment` in addition to `CommunicationManagement`.

AB#9894 (Feature AB#5701 F5.3): the CD clients (`ci-deploy-<cluster>`) hold only `WorkloadDeployment`, so on the method path a leaked CD
secret can set a workload's chart version and deploy it (a deploy also reconciles the adapter's service accounts
from the tenant's declarations, as every deploy does), and no other method (on REST the same only once
`CommunicationWriteAuthorization:Mode` is `Enforce`; in `LogOnly`, the default, the role-less fallback serves every REST
write until AB#9354; the read actions, including `POST Pipeline/execute`, check only the scope, see
`docs/hub-authorization-gates.md`): rotating or reconciling service accounts, executing or moving
pipelines, pool leases, undeploy, wake and the deployment-site, data-flow and trigger methods keep `[ CommunicationManagement ]`.
Roles are any-of, so `CommunicationManagement` holders (Studio users, pipeline service accounts) are unchanged. The role may set any
version of the configured repository, a lower one included, as `CommunicationManagement` can (decision of 2026-11-28). The role is
seed data of `System.Identity.Bootstrap` 1.14.0 (octo-identity-services), held by the group `TenantOwners`. A tenant still on
4.25.0 or older refuses a token that carries only the new role (`METHOD_FORBIDDEN`) on the method path. Service-managed: embedded in the
communication controller and imported by the downgrade guard, so no catalog import, no migration and no FixAll; dependents in
`[4.x,5.0)` keep their ranges. The acknowledgements are valid for this release only.

## 4.25.0 - 2026-12-03

_Required bump level: minor._

### Added

- Enum 'DeploymentState-1': value 'Paused' (key 5) added _(minor — enum value added, row E1)_

### Changed

- Enum 'DeploymentState-1': description changed (Paused and Pending of a trigger explained) _(patch — purely documentational change)_
- Method 'PipelineTrigger-1/UndeployAll-1': description changed (sets the triggers Paused instead of Pending) _(patch — purely documentational change)_

A pipeline trigger has a state of its own for a pause (AB#10362): `PipelineTrigger.UndeployAll` sets the triggers
`Paused`; blueprint installs and updates, tenant stops and starts (controller restarts) leave `Paused` triggers
unscheduled, and only `DeployAll` and a data-flow deploy end the pause. A tenant stop no longer pauses. `Pending` on a trigger now means only that its schedule is being
rebuilt, so a rebuild that died midway leaves `Pending` triggers that the next blueprint update schedules. Other
entities never take the value. No stored value changes and no migration: a trigger stored `Pending` before the upgrade
reads as not paused and is scheduled by the controller restart of the release (a tenant start) or the next blueprint
update; pause such a tenant again with `UndeployAll` after the rollout. No access changes, no acknowledgement.

## 4.24.0 - 2026-12-02

_Required bump level: minor._

### Added

- Methods 'PipelineTrigger.DeployAll-1' and 'PipelineTrigger.UndeployAll-1': optional parameters 'triggerRtIds'
  (StringArray), 'pipelineRtId' (String) and 'dataFlowRtId' (String) _(minor — optional method parameters)_

AB#9387: deploy and undeploy only the named triggers, or those of one pipeline or one data flow (at most one selection kind
per call). The other triggers of the tenant keep their schedule, deployment state and rtVersion. A refused selection, or a
pipeline or data flow without triggers, answers the declared `PIPELINE_TRIGGERS_DEPLOY_FAILED` /
`PIPELINE_TRIGGERS_UNDEPLOY_FAILED` with parameter `reason` = `selection-invalid` / `selection-empty` before anything
changes (no new error code: that would be a Major, row M8). Without a selection both
methods act on every trigger of the tenant exactly as in 4.23.0. No access changes, no acknowledgement, no migration.

## 4.23.0 - 2026-12-01

_Required bump level: minor._

### Added

- Attribute 'DeployedChartVersion-1' added _(minor — purely additive element)_
- Type 'DeployableWorkload-1': optional attribute 'DeployedChartVersion' added _(minor — optional attribute)_

The chart version helm actually installed with the last successful deploy of a workload (AB#10273, Tyr's condition 2): the
Communication Operator reports it after `helm upgrade --install` (`WorkloadDeploymentStatusDto.InstalledChartVersion`,
octo-sdk), and the controller stores it on the workload (today: Applications) in the same update as the Deployed
state; a successful report without a usable version and a Deployed state set without a report clear it. It differs from `ChartVersion` when that is empty (the newest
chart of the repository, the starter data app on main-latest tenants). MCP records it in the ActionRecord of a confirmed
agent deploy. Access `MethodOnly`: readable, but no generic GraphQL mutation, RT import, blueprint seed or migration can
write it; only the controller writes it through its repository, from an operator report. Limits: the operator hub
accepts a report for a tenant's workload only from that site's operator when `OperatorHubIdentity:Mode` is `Enforce`
(under `LogOnly` a tenant client could report a version); `DeploymentState` and `LastSuccessfulStatusAt` stay
generically writable, so a tenant writer can pair a stored version with a Deployed state it sets itself.
Runtime state (kept on a blueprint re-apply). Additive only. No access changes, no acknowledgement, no
migration. Built on the published 4.22.0 (AB#10274 A1); its writeAccess acknowledgements are not repeated (valid for one release
only).

## 4.22.0 - 2026-12-01

_Required bump level: minor (acknowledged)._

### Changed

- Type 'DeployableWorkload-1': `writeAccess` block added _(minor — requires acknowledge, row T8, restricted)_
- Type 'HelmRepositoryConfiguration-1': `writeAccess` block added _(minor — requires acknowledge, row T8, restricted)_

Security (AB#10274, piece A1): workloads (Adapter, Application, AdapterPool, inherited from `DeployableWorkload`) and Helm
repositories are written only by `Interactive` and `Client` principals. A pipeline session in the mesh adapter carries no
principal kind (`Unknown`) and is refused with message 144 on create, update, replace, delete and on an association change with
one of these entities at either end; the whole change set is rolled back. So a pipeline session, including one of a pipeline
deployed by the System Builder, cannot rewrite a workload's chart, values, image keys or `ReceivesClusterSecrets`, or point it at
another chart repository. System sessions are not restricted: a node on `identity: System`, `ApplyChanges@1` and
`ImportFromExcel@1` are gated at deploy time by the controller instead, and the controller's CK methods write on system
sessions. Unchanged: GraphQL, REST and the caller path of ImportRt for signed-in users and client-credentials services, blueprint
seeds (system import path) and the controller's own system sessions. The block raises the compiled `minEngineVersion` from 3.5.67
to 3.5.71. No data migration; dependents keep their ranges.

## 4.21.0 - 2026-11-30

_Required bump level: minor._

### Added

- Type 'PostgreSqlConfiguration-1' added _(minor — purely additive element)_
- Enum 'PostgreSqlTlsMode-1' added _(minor — purely additive element)_
- Attribute 'Database-1' added _(minor — purely additive element)_
- Attribute 'PostgreSqlTlsMode-1' added _(minor — purely additive element)_

Connection to an external PostgreSQL database (AB#10171, Feature AB#8674): `Host`, `Port`, `Database`, `Username`, `Password`
(Secret, optional - a Secret is never seeded) and `TlsMode`. A pipeline attaches it via `System.Communication/Uses`; the controller
ships it to the adapter with the password revealed, so the password does not sit in the pipeline YAML. `TlsMode` is mandatory:
`VerifyFull` (0), `Require` (1, encrypted, certificate not verified) or `Disable` (2). The adapter receives the number; key 0 is the
strictest mode, so a value that was never written fails closed. `Database` and `TlsMode` are ownership `TenantOwned` (kept on a
blueprint re-apply, carried by ExportRt); the shared `Host`, `Port` and `Username` stay runtime state (kept, not exported), as
for `SftpConfiguration`. Additive only. No access changes, no acknowledgement, no migration.

## 4.20.0 - 2026-11-20

_Required bump level: minor._

### Added

- Attribute 'ProviderEndpoint-1' added _(minor — purely additive element)_
- Type 'AiConfiguration-1': optional attribute 'ProviderEndpoint' added _(minor — optional attribute)_

Optional AI provider endpoint on `AiConfiguration` (for example Claude via Microsoft Foundry) together with the key issued for it,
as ONE Secret value (JSON `{"baseUrl": "...", "apiKey": "..."}`, `apiKey` optional for keyless endpoints such as a local Ollama or
vLLM). Because the URL and the key are one sealed value, the URL cannot be changed without supplying the key in the same write.
Set either `ApiKey` (the provider's default endpoint) or `ProviderEndpoint`, not both. A consumer that reads `ProviderEndpoint`
never sends `ApiKey` to its `baseUrl`. If only `ProviderEndpoint` is set and it cannot be read, `LlmQuery@1` fails because no key
is available; it never falls back to another endpoint. `AnthropicAiQuery@1` and older adapters read only `ApiKey`.
`ProviderEndpoint` is read by `LlmQuery@1` from the octo-mesh-adapter release that contains the matching adapter change on.
Ownership `Secret`: kept on a blueprint re-apply, left out
of ExportRt, shown as `{ isSet }`; seeds and blueprints must omit it. Consumers accept https only (http for loopback addresses
only). No access changes, no acknowledgement, no migration.

## 4.19.0 - 2026-11-19

_Required bump level: minor._

### Added

- Method 'DeploymentSite-1/Deploy-1' added _(minor — purely additive method)_
- Method 'DeploymentSite-1/Undeploy-1' added _(minor — purely additive method)_
- Method 'DeployableWorkload-1/Deploy-1' added _(minor — purely additive method)_
- Method 'DeployableWorkload-1/Undeploy-1' added _(minor — purely additive method)_
- Method 'AdapterPool-1/Scale-1' added _(minor — purely additive method)_
- Method 'PipelineTrigger-1/DeployAll-1' added _(minor — purely additive method)_
- Method 'PipelineTrigger-1/UndeployAll-1' added _(minor — purely additive method)_
- Attribute 'MethodResultReplicas-1' added _(minor — purely additive element)_
- Record 'WorkloadDeployResult-1' added _(minor — purely additive element)_
- Record 'AdapterPoolScaleResult-1' added _(minor — purely additive element)_

The deployment operations of the REST API as CK methods (AB#9050, Feature AB#5701 F5.3), handled by the communication
controller (`handler: service`); the REST endpoints become facades of them with unchanged routes, bodies and status codes.
Every method declares `roles: [CommunicationManagement]`. `PipelineTrigger.DeployAll` / `UndeployAll` are static (they act on
every trigger of the calling tenant); the names leave `Deploy-1` free for a later per-trigger method. `DeploymentSite.Deploy`,
`DeployableWorkload.Deploy` and `AdapterPool.Scale` refuse with `COMMUNICATION_DISABLED` while Communication is disabled for the
tenant (REST 409, AB#4255); the undeploys stay open. The undeploys are not idempotent (a repeated call answers "not deployed").
No parameter or result is sensitive and no method sets `execution.mode`, so `minEngineVersion` stays. The deploys return once
the operator was told; the rollout it reports in `DeploymentState` takes longer than the accept bound, so
`DeploymentSite.Deploy` / `Undeploy` and `DeployableWorkload.Deploy` are candidates for `execution.mode: async` once F3.6
(AB#5694) is available. No access changes and no acknowledgement.

## 4.18.0 - 2026-11-09

_Required bump level: minor._

### Added

- Method 'DataFlow-1/Deploy-1' added _(minor — purely additive method)_
- Method 'DataFlow-1/Undeploy-1' added _(minor — purely additive method)_
- Method 'DeployableWorkload-1/SetChartVersion-1' added _(minor — purely additive method)_
- Method 'Pipeline-1/Deploy-1' added _(minor — purely additive method)_
- Method 'Pipeline-1/Execute-1' added _(minor — purely additive method)_
- Method 'Pipeline-1/SetDebugging-1' added _(minor — purely additive method)_
- Method 'Pipeline-1/MoveToAdapter-1' added _(minor — purely additive method)_
- Attribute 'MethodResultAppliedToRunningAdapter-1' added _(minor — purely additive element)_
- Attribute 'MethodResultDebuggingEnabled-1' added _(minor — purely additive element)_
- Attribute 'MethodResultExecutionId-1' added _(minor — purely additive element)_
- Attribute 'MethodResultNewAdapterRtId-1' added _(minor — purely additive element)_
- Attribute 'MethodResultOldAdapterRtId-1' added _(minor — purely additive element)_
- Attribute 'MethodResultStartedAt-1' added _(minor — purely additive element)_
- Attribute 'MethodResultWarning-1' added _(minor — purely additive element)_
- Record 'PipelineDebugResult-1' added _(minor — purely additive element)_
- Record 'PipelineExecutionStartResult-1' added _(minor — purely additive element)_
- Record 'PipelineMoveResult-1' added _(minor — purely additive element)_

The Pipeline, DataFlow and workload chart-version operations of the REST API as CK methods (AB#8596, Feature AB#5697 F4.3),
handled by the communication controller (`handler: service`); the REST endpoints are unchanged. Every method declares
`roles: [CommunicationManagement]`. `Pipeline.Deploy.pipelineDefinition` and `Pipeline.Execute.input` are `sensitive`
parameters (never logged, audited or traced; the input of a non-dry-run execution on a Leased adapter is stored in the
tenant's `PipelineExecution` and stays there after the run, as with REST); no result is sensitive and no method sets `execution.mode` (omitted = sync),
so `minEngineVersion` stays 3.5.1. `DataFlow.Deploy`, `DataFlow.Undeploy` and `Pipeline.SetDebugging` use the maximum
timeout of 300 s and are candidates for `execution.mode: async` once F3.6 (AB#5694) is available. The tenant-level
operations of `CommunicationController` (enable/disable, lifecycle, validate-expression, encrypt-value) stay REST service
endpoints. No access changes and no acknowledgement.

## 4.17.0 - 2026-11-09

_Required bump level: minor._

### Added

- Method 'Adapter-1/DeployUpdate-1' added _(minor — purely additive method)_
- Method 'Adapter-1/ReconcileServiceAccount-1' added _(minor — purely additive method)_
- Method 'Adapter-1/RotateServiceAccountSecret-1' added _(minor — purely additive method)_
- Method 'AdapterPool-1/RefreshMirrors-1' added _(minor — purely additive method)_
- Method 'AdapterPool-1/PublishMirrors-1' added _(minor — purely additive method)_
- Method 'AdapterPool-1/GrantLease-1' added _(minor — purely additive method)_
- Method 'AdapterPool-1/CancelQueuedExecution-1' added _(minor — purely additive method)_
- Method 'DeployableWorkload-1/Wake-1' added _(minor — purely additive method)_
- Attribute 'MethodResultAdaptersRelinked-1' added _(minor — purely additive element)_
- Attribute 'MethodResultClientId-1' added _(minor — purely additive element)_
- Attribute 'MethodResultConfigurationWellKnownName-1' added _(minor — purely additive element)_
- Attribute 'MethodResultGranted-1' added _(minor — purely additive element)_
- Attribute 'MethodResultIsNoOp-1' added _(minor — purely additive element)_
- Attribute 'MethodResultLeaseId-1' added _(minor — purely additive element)_
- Attribute 'MethodResultLendersUnreadable-1' added _(minor — purely additive element)_
- Attribute 'MethodResultMemberId-1' added _(minor — purely additive element)_
- Attribute 'MethodResultMessage-1' added _(minor — purely additive element)_
- Attribute 'MethodResultMirrorsCreatedOrUpdated-1' added _(minor — purely additive element)_
- Attribute 'MethodResultMirrorsRemoved-1' added _(minor — purely additive element)_
- Attribute 'MethodResultOutcome-1' added _(minor — purely additive element)_
- Attribute 'MethodResultRequiresPipelineRedeploy-1' added _(minor — purely additive element)_
- Attribute 'MethodResultRoleChangesSkipped-1' added _(minor — purely additive element)_
- Attribute 'MethodResultStatusMessage-1' added _(minor — purely additive element)_
- Attribute 'MethodResultTenantsReconciled-1' added _(minor — purely additive element)_
- Attribute 'MethodResultWasCreated-1' added _(minor — purely additive element)_
- Record 'AdapterPoolLeaseResult-1' added _(minor — purely additive element)_
- Record 'AdapterPoolMirrorSyncResult-1' added _(minor — purely additive element)_
- Record 'ServiceAccountReconcileResult-1' added _(minor — purely additive element)_
- Record 'ServiceAccountSecretRotationResult-1' added _(minor — purely additive element)_

The adapter, workload and adapter pool operations of the REST API as CK methods (AB#8595, Feature AB#5697 F4.3), handled by
the communication controller (`handler: service`). The REST endpoints are unchanged. Every method declares
`roles: [CommunicationManagement]` (the REST policy asks only for the scope `octo_api`; a method without roles admits
administrators only). No result is `sensitive`: `RotateServiceAccountSecret` returns the client id and what to do next, never
the secret, like the REST endpoint. No access changes and no acknowledgement: the `SecretDefault.Value` tightening was
released (and acknowledged) in 4.16.0, so it is not part of this release's diff against the published 4.16.0.

## 4.16.0 - 2026-11-09

_Required bump level: minor._

### Added

- Implemented interface 'DataFlow-1/System@2/Named-1' added _(minor — type implements an additional interface)_
- Implemented interface 'DataFlow-1/System@2/Describable-1' added _(minor — type implements an additional interface)_
- Implemented interface 'DataPointMapping-1/System@2/Enableable-1' added _(minor — type implements an additional interface)_
- Implemented interface 'DeployableEntity-1/System@2/Describable-1' added _(minor — type implements an additional interface)_
- Implemented interface 'LentAdapterPool-1/System@2/Named-1' added _(minor — type implements an additional interface)_
- Implemented interface 'LentAdapterPool-1/System@2/Describable-1' added _(minor — type implements an additional interface)_
- Implemented interface 'PipelineTrigger-1/System@2/Enableable-1' added _(minor — type implements an additional interface)_

### Changed

- Model 'System.Communication': ckLanguage changed '1' → '2' _(minor — CK language version raised; older engines reject the model with a clear error)_
- Dependency range 'System': range changed '[2.5,3.0)' → '[2.7,3.0)' _(minor — dependency range changed within the same major (row D2/D3))_
- Dependency range 'System': floor changed '2.5.0' → '2.7.0' _(minor — dependency floor raised — tenants need the newer dependency version (row D1))_
- Attribute 'SecretDefaultValue-1': securitySensitive changed 'false' → 'true' _(minor — security-sensitivity marker set or cleared, no data or API change (row A3))_

### Behavioural changes

- Type attribute 'SecretDefault-1/Value': access changed 'ReadWrite' → 'Hidden' _(minor — access/security: access tightened on an attribute marked securitySensitive in the first ckLanguage 2 release of this classic model — accepted security exception (once per model), requires acknowledge (row T7a) — requires acknowledge)_

### Acknowledged changes

- Type attribute 'SecretDefault-1/Value': access changed 'ReadWrite' → 'Hidden' _(minor — acknowledged: AB#8594: SecretDefault.Value is platform-only (AB#7243); only the controller writes it through its repository, no client reads or writes it through GraphQL, REST, MCP, import or export, so Hidden closes the generic API path without breaking a caller)_

First ckLanguage 2 release of System.Communication (AB#8594, Feature AB#5697 F4.3, Epic AB#5584). Every type and record
declares `derivable: Any` explicitly: ckLanguage 2 changes the default to `Model`, and without the explicit value every type
and record would be a MAJOR change (row T6, `OCTO-CK200`) and the adapter and AI models deriving from them would stop compiling
(message 113). `visibility` stays `Public`, attribute `access` stays `ReadWrite` except `SecretDefault.Value`.

### Compatibility

- The compiled model equals the published 4.15.0 after the version, `ckLanguage`, `minEngineVersion`, `derivable`, `implements`,
  `securitySensitive`, `access`, `compatibility` and the dependency closure/ranges are removed (same normalised SHA-256). Ids,
  attributes, defaults, ownership, indexes and association roles are unchanged.
- `minEngineVersion` 3.5.1 (the CK v2 minimum), published under `ck-models/v3/` only.
- System floor 2.5 → 2.7 (the System interfaces exist from 2.7): Minor, because 4.15.0 already resolved System 2.8.0 (row D1).
- Interfaces only where the type already carried the members with the required multiplicity. Left out: `Pipeline` for
  `Enableable-1` (`Enabled` is optional), `DeployableEntity`, `EnergyCommunityConfiguration` and `DataPointMapping` for `Named-1`
  (`Name` is optional), `SecretDefault` (platform-only entity, kept out of cross-type interface queries), `Hierarchical-1`
  (`DataFlow`, the parent of pipelines and triggers, has no `ParentChild` role of its own).
- Access: only `SecretDefault.Value` is tightened (Hidden, row T7a, the once-per-model exception). The configuration credentials
  (`Password`, `ClientSecret`, `PrivateKey`, `PrivateKeyPassphrase`, `BotToken`, `ApiKey`, `AdminPassword`, `SecretValue`,
  `SecretDefaultProjection.SecretValue`) stay `ReadWrite`: Refinery Studio writes them through the generic GraphQL update. The
  service-written state (`CommunicationState`, `DeploymentState`, last-error and statistics attributes) stays `ReadWrite`: these
  attributes are not `securitySensitive`, so `ReadOnly` would be a MAJOR (row T7). No archive-stored attribute is Hidden (AB#6247).
- Dependents: `Loxone-5.4.0` and `System.Ai-4.7.0` are Compatible (range retention, no rebuild or bump); the exact-pinned
  legacy majors (`Loxone-4.11.0`, `System.Ai-3.13.0`) stay on System.Communication 3.x (NotInRange).

## 4.15.0 - 2026-11-03

_Required bump level: minor._

### Added

- Type 'SecretDefault-1' added _(minor — purely additive element)_
- Type attribute 'Application-1/SecretDefaults' added (System.Communication/SecretDefaults-1) _(minor — purely additive optional attribute)_
- Attribute 'SecretDefaultAllowedTenantIds-1' added _(minor — purely additive element)_
- Attribute 'SecretDefaultDescription-1' added _(minor — purely additive element)_
- Attribute 'SecretDefaultKey-1' added _(minor — purely additive element)_
- Attribute 'SecretDefaultLastProjectedAt-1' added _(minor — purely additive element)_
- Attribute 'SecretDefaultSourceTenantId-1' added _(minor — purely additive element)_
- Attribute 'SecretDefaultSourceWorkloadRtId-1' added _(minor — purely additive element)_
- Attribute 'SecretDefaultValue-1' added _(minor — purely additive element)_
- Attribute 'SecretDefaults-1' added _(minor — purely additive element)_
- Record 'SecretDefaultProjection-1' added _(minor — purely additive element)_

Platform secret defaults (AB#7243): an `Application` can declare `SecretDefaults` (record `SecretDefaultProjection`: `Key`,
`SecretValue` (Secret), optional narrowing-only `AllowedTenantIds`, optional `Description`; no scope field, the target set is
always the Application's own tenant plus its whole subtree). The new final type `SecretDefault` (derived from
`${System}/Entity`, deliberately not from a Configuration type) is the platform-owned place in a served tenant: provisioned by
the controller, never author-set, `Value` platform-only (no tenant pipeline, user or role may reveal it); every attribute
except `Value` is runtime state. `Value`, `SourceTenantId` and `SourceWorkloadRtId` are optional although the controller
always sets them: export drops Secret and runtime-state values, so a required one would make an exported entity unimportable. `SecretDefaults` is not a ValueOverride and never reaches Helm values or the pod. This
version defines the model contract (record, attribute, type); the projection into tenants is the controller's job (AB#7244, AB#7245) and is not part of this model version.

Compatibility: additive only (new record, new type, new optional attribute on `Application`), a minor bump over 4.14.0.
Dependents with a range `System.Communication-[4.x,5.0)` are unaffected, an Application without `SecretDefaults` imports
unchanged, and no migration file is needed. Exact-pinned (v1) models and externally built adapters may need a rebuild after
the catalog publish; the maintainer who releases checks this. No CK engine change.

### Changed

- Dependency 'System': version changed '2.7.0' → '2.8.0' _(none — resolved dependency System moved 2.7.0 -> 2.8.0 inside its declared range [2.5,3.0) of a range-retaining model; the closure is compiler-set metadata and the model itself is unchanged, no bump needed (row D8))_
- Type 'Application-1': description changed 'A tenant-specific web application deployed by the Communication Operator via Helm. Examples: energy-community, voest-app, maco-app. Most configuration (URIs, env vars, secrets) lives in ValuesYaml / Values inherited from DeployableWorkload; only operator-relevant fields are exposed as typed attributes. Ingress (IngressEnabled + Hostname) is inherited from DeployableWorkload.' → 'A tenant-specific web application deployed by the Communication Operator via Helm. Examples: energy-community, voest-app, maco-app. Most configuration (URIs, env vars, secrets) lives in ValuesYaml / Values inherited from DeployableWorkload; only operator-relevant fields are exposed as typed attributes. Ingress (IngressEnabled + Hostname) is inherited from DeployableWorkload. Optional SecretDefaults (AB#7243) declare secrets the platform provides to every tenant the application serves, never through Helm values.' _(patch — purely documentational change)_

## 4.14.0 - 2026-11-01

_Required bump level: minor._

### Added

- Enum 'PipelineExecutionFailureKind' (`Failed` = 0, `OutcomeUnknown` = 1) _(minor — additive new enum)_
- Attribute 'FailureKind' (Enum, optional, isRuntimeState) on 'PipelineExecution' _(minor — additive optional attribute)_

A failed pipeline execution says what it means for its writes (AB#8037, rule R3): the adapter reports
`OutcomeUnknown` when a write was not acknowledged (MongoDB write-concern error, `UnknownTransactionCommitResult`)
and may have taken effect, and a pipeline method then answers `METHOD_OUTCOME_UNKNOWN` + `correlationId` instead of
`METHOD_HANDLER_FAILED`, like a service method. Compatibility: additive only; existing executions and executions
reported by older adapters have no value (treated as `Failed`). Dependents with range-retained dependencies keep
resolving; no migration (schema-only bridge).

## 4.13.0 - 2026-10-26

_Required bump level: minor._

### Added

- Type 'MqttConfiguration' (final, derived from `${System}/Configuration`) _(minor — additive new type)_

Connection to an MQTT broker (AB#7506): `Host`, `Port`, `Username`, `Password` (Secret, optional - a Secret is never
seeded) and `IsSslEnabled`, reusing the shared attribute definitions, exactly like `LoxoneConfiguration`. A pipeline
attaches it via `System.Communication/Uses`, and the controller ships it with the password revealed to the adapter, so
the broker password no longer sits in the pipeline YAML. Compatibility: additive only, no existing type or attribute
changes; adapters and blueprints that do not use the type are unaffected. After the rollout run ClearCache per tenant;
externally built adapters are re-released if their pinned range moves.

## 4.12.0 - 2026-10-25

_Required bump level: minor._

### Added

- Attribute 'SealedCaller' (String, optional, isRuntimeState) on 'PipelineExecution' _(minor — additive optional attribute)_

The invoker of a queued work item (principal, trust level, delegation token) is carried as one sealed envelope bound to
the tenant and the execution (AB#7472). The seven plain `Caller*` attributes of `PipelineExecution` stay in the model
but are deprecated: the controller no longer writes or reads them. Existing dependents keep resolving. The same
envelope is the provenance of the work item (AB#7473): the controller seals every execution it queues, also without a
caller, and an execution queued before the upgrade (or written through a generic surface) is failed at lease grant
instead of leased.

## 4.11.0 - 2026-10-24

_Required bump level: minor._

### Changed

- Attribute 'ExternalId-1': isRuntimeState changed 'true' → 'false' _(minor — blueprint re-apply behavior changes)_
- Attribute 'ExternalId-1': ownership changed 'RuntimeState' → 'SeedOwned' _(minor — blueprint re-apply and export behavior change)_

`DataPoint.ExternalId` is exported again (AB#7446): the data point identity of seed-owned RecordArrays such as
`Loxone/Control.States` was dropped by `ExportRtByDeepGraph` / `ExportRtByQuery`. `CurrentValue`, `LastUpdate` and
`SourceIdentifier` stay runtime state. Dependents with range-retained dependencies keep resolving; no migration.
