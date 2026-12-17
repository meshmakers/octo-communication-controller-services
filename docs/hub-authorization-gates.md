---
description: "Authentication and authorization: tenant gate, the staged SignalR hub gates and the adapter hub gate"
applies_to: "**/Hubs/**, **/Options/*HubAuthorizationOptions.cs, **/Options/OperatorHubIdentityOptions.cs, **/OperatorHubIdentityAuthorization.cs, **/CommunicationWriteAuthorization.cs, **/Options/CommunicationWriteAuthorizationOptions.cs, **/CommunicationReadAuthorization.cs, **/Options/CommunicationReadAuthorizationOptions.cs"
---

### Authentication & Authorization

- JWT Bearer authentication with scope- and role-based authorization
- The policies, all registered by `CommunicationWriteAuthorization.AddCommunicationAuthorizationPolicies()`:
  - `SystemCommunicationApiPolicy` - full system access (scope `octo_api`); the scope gate of `/operatorHub`, which
    adds the operator identity check and the site binding (AB#10133, below)
  - `SystemDiagnosticsPolicy` - the `system/v1/diagnostics` routes: scope `octo_api`, a system-tenant token and
    `TenantManagement` (staged by `OperatorHubIdentity:Mode`, AB#10133)
  - `TenantCommunicationApiReadWritePolicy` - tenant writes: scope `octo_api` **and** the tenant role
    `CommunicationManagement` or `TenantManagement` (staged, see below)
  - `TenantCommunicationWorkloadDeployPolicy` - the two CD endpoints `PATCH Workload/{id}/chart-version` and
    `POST DeploymentSite/workloads/deploy` only: like the write policy, and the narrow CD role `WorkloadDeployment` passes
    too (same staging, below)
  - `TenantCommunicationApiReadOnlyPolicy` - tenant reads: scope `octo_api` or `octo_api.read_only` **and** a reader role
    (staged, see "The reader role of the read policy" below)
  - `TenantCommunicationCapabilityTogglePolicy` - enable/disable: scope plus `TenantManagement`
- Scopes and role names defined in `CommonConstants` from the Contracts library

#### The writer role of the write policy

Invariant: a principal without `CommunicationManagement` or `TenantManagement` in the tenant cannot call a write
endpoint of the tenant API, and cannot connect to `/{tenantId}/adapterHub` or `/adapterPoolHub` once both the hub's
own gate and `CommunicationWriteAuthorization:Mode` enforce (both hubs evaluate the write policy; with only the hub
gate on `Enforce`, a role-less `octo_api` token still connects). "In the tenant" relies on the tenant gate
(`UseOctoTenantAuthorization()`, user-token enforcement switched per environment) binding the token tenant to the
route tenant: the role check reads the token's roles only, like the central tenant role policy.
`CommunicationWriteRoleHandler` evaluates it:

| Token | `CommunicationWriteAuthorization:Mode` = `LogOnly` (default) | `Enforce` |
|---|---|---|
| no `octo_api` scope | refused (`403`, reason names the scope) | refused |
| scope, no writer role | **allowed**, warning `Communication write call without a writer role would be refused …` with caller kind, `client_id`, token tenant, roles and route (never the `sub` or the token) (REST method and path, or the hub path) | refused: `403` `{"message": …, "code": "CommunicationManagementRequired"}`; on the hubs reason `missing_role`; warning `Refused a communication write call without a writer role: …` with the same caller fields |
| scope and a writer role | allowed | allowed |

The mode is set per environment by configuration (`OCTO_COMMUNICATIONWRITEAUTHORIZATION__MODE`), never in code. Arm
`Enforce` only after the `LogOnly` warnings show no legitimate caller without a writer role, or the missing roles were
granted. The role half needs an any-of set, which the central `AddTenantRolePolicy` (one role) cannot express; the
refusal reuses its `403` body by attributing the reason to a `TenantRoleAuthorizationHandler`. Read actions stay on the
read-only policy (`GET pipeline/status` included); `CommunicationWriteEndpointInventoryTests` fails when a write action
leaves the write policy or a read action joins it. Tests: `CommunicationWriteAuthorizationHttpTests` (one per abuse
case), `CommunicationWriteRoleHubTests`.

#### The reader role of the read policy

Invariant: once `CommunicationReadAuthorization:Mode` is `Enforce`, a principal without one of the reader roles in the
tenant reads nothing through a read endpoint of the tenant API (every action under
`TenantCommunicationApiReadOnlyPolicy`, e.g. `GET DeploymentSite` - the deployment site list). The reader roles
(`CommunicationReadAuthorization.ReaderRoles`, any one suffices): `CommunicationManagement`, `TenantManagement`,
`Development`, `WorkloadDeployment` (the CD clients read the sites and workloads they deploy to) and `TenantReader`, the
read-only role seeded in every tenant by System.Identity.Bootstrap, which grants no write right. "In the tenant"
relies on the tenant gate as for the write policy. `CommunicationReadRoleHandler` evaluates it:

| Token | `CommunicationReadAuthorization:Mode` = `Off` | `AuditOnly` (default) | `Enforce` |
|---|---|---|---|
| neither API scope | refused (`403`, reason names both scopes) | refused | refused |
| scope, no reader role | allowed, no log line | **allowed**, warning `Communication read call without a reader role would be refused ...` with caller kind, `client_id`, token tenant, roles and route (never the `sub` or the token) | refused: `403` `{"message": ..., "code": "CommunicationReaderRoleRequired"}`, warning `Refused a communication read call without a reader role: ...` |
| scope and a reader role | allowed | allowed | allowed |

The mode is set per environment by configuration (`OCTO_COMMUNICATIONREADAUTHORIZATION__MODE`; the octo-mesh chart
value next to `communicationWriteAuthorization.mode` follows in octo-helm-core), never in code. `AuditOnly` is the enum's zero value, so an unbound (or blank) value surveys. Only the names
`AuditOnly`, `Enforce` and `Off` (any case) are accepted: any other value - a typo such as `Enforced`, the write check's
`LogOnly`, a number - stops the service at start with `CommunicationReadAuthorization:Mode ... must be AuditOnly,
Enforce or Off`, so a typo never leaves the gate silently open; a value outside the enum refuses like `Enforce` (fail
closed). Arm read `Enforce` only on a cluster whose write check (`CommunicationWriteAuthorization:Mode`) is already
`Enforce`: under the write check's `LogOnly` a role-less `octo_api` token still reaches the write actions, and some of
them return tenant data (reconcile and lease results), so read `Enforce` alone does not close "no reader role, no data".
Arm it only after the `AuditOnly` warnings show no legitimate reader without a reader role, or the missing roles (usually
`TenantReader`) were granted. `Off` is only a way back when the survey lines are too noisy. The handler is registered by
`AddCommunicationReadAuthorization`; without it every read is refused (fail closed). Tests:
`CommunicationReadAuthorizationHttpTests` (one per mode and abuse case).

#### The CD role on the two deploy endpoints

Invariant: a token whose only role is `WorkloadDeployment` passes exactly two REST **write** actions,
`WorkloadController.UpdateChartVersion` (`PATCH Workload/{id}/chart-version`) and
`DeploymentSiteController.DeployWorkloadAsync` (`POST DeploymentSite/workloads/deploy`), the facades of
`DeployableWorkload.SetChartVersion-1` / `Deploy-1`, which accept the role since System.Communication 4.26.0. Every other
write action and both hubs keep the write policy and refuse it under `Enforce`. The actions behind
`TenantCommunicationApiReadOnlyPolicy` admit `WorkloadDeployment` as a reader role, so such a token still reaches
every read.
`POST Pipeline/execute` (`PipelineController.ExecutePipeline`) is no read: since AB#10479 it carries the write policy
(see "Pipeline execute is a write" below), so the CD role is refused there under `Enforce` too. The two actions carry
`TenantCommunicationWorkloadDeployPolicy`: the same `CommunicationWriteRoleHandler`, the same `Mode`, the role set
`CommunicationManagement`, `TenantManagement` or `WorkloadDeployment`; the `403` keeps the code
`CommunicationManagementRequired` and names the three roles. Why REST and not only the methods: the CD clients of the
clusters may still run the pinned REST CLI until the REST-closing story; the current CLI uses the methods.
`CommunicationWriteEndpointInventoryTests.OnlyTheTwoCdActions_AreBehindTheWorkloadDeployPolicy` fails when a third action
picks the policy. Under `LogOnly` the role-less fallback of the facades still serves any write (`Reason=role-missing`),
so the narrow role protects the REST surface only once `Enforce` is armed.

#### Pipeline execute is a write (AB#10479)

Invariant: `POST Pipeline/execute` starts a pipeline under the pipeline's service account (its writes, archive writes,
outbound calls), so only a caller with scope `octo_api` and `CommunicationManagement` or `TenantManagement` starts one once
`CommunicationWriteAuthorization:Mode` is `Enforce`. Before AB#10479 the action carried
`TenantCommunicationApiReadOnlyPolicy` (scope only), so every token of the tenant with either scope executed pipelines,
whatever its roles, also under `Enforce` (a confused deputy). Now it carries `TenantCommunicationApiReadWritePolicy`,
dry runs included (that a dry run has no side effect is not proven). Abuse cases, each a test in
`CommunicationWriteAuthorizationHttpTests` (`Execute_*`, against the policy read from the real action's attribute):

| Caller | `LogOnly` | `Enforce` |
|---|---|---|
| `WorkloadDeployment` only (CD client) | passes, logged as would-be refusal | `403`, code `CommunicationManagementRequired` |
| `octo_api`, no role (service or person) | passes, logged as would-be refusal | `403`, code `CommunicationManagementRequired` |
| `octo_api.read_only` (with or without a role) | `403` (the scope half is not staged) | `403` |
| `CommunicationManagement` or `TenantManagement` | passes | passes |

The read-only-scope refusal is a change in every mode: in the seed data only the identity Swagger client holds that
scope. Under `LogOnly` the warning "Communication write call without a writer role would be refused ..." of
`CommunicationWriteRoleHandler` lists the role-less execute callers; read that inventory on a cluster before `Enforce`
is switched on there (AB#9354, AB#10048). `CommunicationWriteEndpointInventoryTests` fails when a POST, PUT, PATCH or
DELETE carries the read-only policy and is not one of the two allow-listed reads (`PipelineDefinitionController.ParseNode`,
`ParseAllNodes`), and when execute leaves the write policy.

#### The SignalR hubs are not covered by any of that

`app.MapHub<AdapterHub>` / `app.MapHub<OperatorHub>` carry **no** `RequireAuthorization()`, neither hub
class has an `[Authorize]` attribute, and the service registers no `FallbackPolicy`. The policies above
apply to the controller routes only. Both gaps are now closed by **staged** `IHubFilter` gates —
`/operatorHub` (the tenant-crossing control plane where an operator claims pools and acknowledges
workload deploy / scale outcomes) as the operator-hub gate, `/{tenantId}/adapterHub` (the adapter data plane)
as the adapter-hub gate. Same shape, one mode switch each, both defaulting to `LogOnly`.

`Hubs/OperatorHubAuthorizationFilter` is an `IHubFilter` registered per hub via
`AddSignalR().AddHubOptions<OperatorHub>(o => o.AddFilter<OperatorHubAuthorizationFilter>())`. On every
connection it evaluates **`Constants.SystemCommunicationApiPolicy`** — deliberately the policy the
service's own `system/v{version}` routes already use, not a new one: the hub is not tenant-scoped and
everything it does is a system-level write.

| `OperatorHubAuthorization:Mode` | Behaviour |
|---|---|
| `LogOnly` (**default**, and the enum's zero value) | Connection outcomes identical to no gate at all, but every connection an enforcing run would refuse is logged as a warning naming connection id, token kind, `client_id`, token tenant, roles and scopes (never the `sub`). That log **is** the consumer inventory. Every refusal/inventory line (all three hubs) also carries the request path, remote address, `X-Forwarded-For`, user agent and, for a rejected bearer token, its unverified `client_id` (`HubConnectionPrincipal.DescribeOrigin`; control characters stripped, 200-char cap, never the token). |
| `Enforce` | A connection that does not satisfy the policy is refused with a `HubException`. |

🔴 **It shipped on `LogOnly` because the operator had no credential — a precondition outside this
repo, not a knob to flip.** When the operator-hub gate was written, the connection was built by
`SignalRClient.CreateHubConnection` in **octo-sdk** (`src/Sdk.ServiceClient/SignalRClient.cs`), which
contained a literal `options.Headers["Authorization"] = "Bearer your-access-token"` under a
`// TODO: Handle authentication`, and **octo-communication-operator**'s `OperatorHubClientFactory`
handed the client a freshly constructed, never-populated `ServiceClientAccessToken`. Arming `Enforce`
then would have 401'd **every** operator in the estate, central and edge alike.

**That has since changed (octo-sdk `1197b9a`).** The placeholder header is gone; the SDK now
sets `options.AccessTokenProvider = () => ClientAccessToken.AccessToken` (returning `null` for a blank
token, i.e. sending *no* credential rather than a malformed one), and the operator got an
`OperatorAccessTokenService` that performs a client-credentials login and fills the holder. Whether
`/operatorHub` can now be armed is the enforce-rollout question — read an environment's `LogOnly` inventory
before answering it. Bind it per environment with `OCTO_OPERATORHUBAUTHORIZATION__MODE=Enforce`; no
release needed. The staging shape is the same one `TenantAuthorizationOptions` uses on purpose.

`ConfigureJwtBearerOptions` also gained `OnMessageReceived`, which accepts the token from
`?access_token=` **on the hub paths only** (`/operatorHub`, `/{tenantId}/adapterHub`, and their
`/negotiate` sub-paths). SignalR cannot send an `Authorization` header on the WebSocket / SSE
transports, so this is the documented server-side counterpart; without it the gate would read every
standards-compliant client as anonymous and produce a clean-looking but worthless inventory. It is
narrowed to the hub paths so a token can never be smuggled into a REST route as a query parameter,
where it would land in access and proxy logs.

Tests: `tests/CommunicationControllerService.Tests/Hubs/OperatorHubAuthorizationFilterTests.cs`
(scoped operator connects in both modes; unauthenticated and read-only-scoped connections pass in
`LogOnly` and are refused in `Enforce`; the default is `LogOnly`) and
`Configuration/OperatorHubAuthorizationWiringTests.cs` (query token accepted on hub paths, ignored on
REST paths, filter registration pinned at the `Program.cs` source, mode operator-settable).

#### One log line per refused connection (AB#10133 follow-up)

A gate refuses a connection by throwing a `HubException` from its `OnConnectedAsync` filter; SignalR sends the
client a close message with the refusal text and ends the connection. SignalR's `HubConnectionHandler` also logs
every exception out of `OnConnectedAsync` at **Error** ("Error when dispatching 'OnConnectedAsync' on hub."). For a
refusal that only doubled the gate's own sanitized Warning line: an unlisted operator client retrying 40-50 times a
minute on staging-1 (`Enforce`) produced about 0.8 Error lines per second and fired the Dash0 rule
`ApplicationErrorLogRateHigh`.

Every gate refusal in `OnConnectedAsync` (operator, adapter and adapter-pool gates, and the agent-token refusal of
`HubConnectionPrincipal.RefuseAgentToken`) is therefore created by `HubConnectionRefusal.Create`: the same
`HubException` type and text (the client sees what it saw before), marked in `Exception.Data`.
`HubConnectionRefusal.InstallLogFilter`, called in `Program.cs` right after `nlog.config` is loaded, adds an NLog
filter to every rule that drops a log event of a `Microsoft.AspNetCore.SignalR.*` logger whose exception carries the
marker. Everything else passes unchanged:

- a refused connection logs **exactly one Warning** (the gate's line) and still counts on
  `octo.communication.hub.authorization.decisions` (the Dash0 rule `OctoMeshHubAuthorizationRefused` is unchanged);
- any other exception out of `OnConnectedAsync`, including an unmarked `HubException`, still logs SignalR's Error.

Code, not `nlog.config`, because that file is a copy of the canonical one in octo-common-services. A logging rule
that `system/v1/diagnostics/reconfigureLogLevel` inserts at runtime does not carry the filter; a level override for a
`Microsoft.AspNetCore.SignalR*` logger brings the Error line back until the next restart.

With `OperatorHubAuthorization:Mode=LogOnly` and `OperatorHubIdentity:Mode=Enforce` a caller without the scope is
refused by the identity step: it logs only the refusal line (not also the "would be refused" inventory line) and is
counted as `refused`.

Tests: `Hubs/HubConnectionRefusalLogTests.cs` (a real SignalR server with the operator gate: one Warning, no Error,
one `refused` measurement, also in the mixed mode above; a failure and an unmarked `HubException` still log Error;
the filter predicate; the `Program.cs` call) and the marker assertions in the three gates' filter tests.

#### The operator identity and the site binding (AB#10133)

Scope `octo_api` alone admitted **every tenant client** to `/operatorHub`. A connected client could read the
cross-tenant site list, claim another tenant's deployment site, receive its `WorkloadDeployedDto` (Helm repository
password, secret value overrides and the pipeline service account secret, all in clear text) and forge status
reports (CVSS 9.9). The scope gate stays as it is. A second step checks the **operator identity**, and the hub
**binds** each connection to the sites that identity may own.

**Invariant.** A connection is an operator identity only when its token carries scope `octo_api`, no `sub` (a
client-credentials token), `tenant_id` = the system tenant (`System:SystemTenantId`), and a `client_id` listed in
`OperatorHubIdentity`. The tenant check is essential: client ids are unique only per tenant, so any tenant can
create a client named like the operator. What each identity may do:

| Identity | Register | Cross-tenant site list (`RegisterOperatorAsync`) | `ReportDeployedStateAsync` | Site and tenant broadcasts |
|---|---|---|---|---|
| Central (`CentralClientIds`) | Cloud sites of any tenant | yes | yes | all |
| Edge (`EdgeOperators[].ClientId`) | only its listed `(TenantId, DeploymentSiteRtId)` pairs, never a Cloud site | no | no | only the tenant pre-update of a tenant with one of its listed sites |
| none | nothing | no | no | none |

- The declared `AutoManageDeploymentSites` flag is the caller's own claim. It is still checked against the site's
  environment, but the identity decides. A legacy operator (no declared mode) no longer skips the existence and
  environment check.
- `ReportWorkloadDeploymentStatusAsync`, `…ProgressAsync`, `…ScaleStatusAsync` and `UnregisterDeploymentSiteAsync`
  act only on a site **this connection registered**. For a report, that is the site of the workload
  (`GetDeploymentSiteForWorkloadAsync`). Anything else is ignored with a warning, and no state is written.
- A refused registration writes nothing and flushes or re-dispatches nothing, so deploy commands with secrets reach
  only the bound connection.
- The broadcasts `DeploymentSiteDeployedAsync`, `DeploymentSiteUndeployedAsync` and `PreUpdateTenantAsync` carry
  tenant ids and site RtIds (no secrets). `RegisterOperatorAsync` records the connection's identity in the
  `OperatorConnectionManager` (before `AddOperator`, so no broadcast finds it without one). Site deployed / undeployed
  are commands to the central operator, sent only for Cloud sites, so they go to the central identity alone; the
  tenant pre-update goes also to an edge identity when one of its listed sites is in that tenant. Before, every
  registered connection received all of them (Kassandra finding on the AB#10133 PR). The manager takes the guard of
  `AddOperatorHubIdentity` as a required dependency: without it the manager cannot be resolved, never a silent
  `LogOnly`. The identity kind is fixed at connect: a client removed from `CentralClientIds` keeps receiving until it
  reconnects (the edge binding list is read on every broadcast).
- A client listed as both central and edge is a configuration error and is neither. Without a known system tenant
  nobody is an operator identity, so the check fails closed.

| `OperatorHubIdentity:Mode` | Behaviour |
|---|---|
| `LogOnly` (**default**, zero value) | No outcome changes. Every connection, registration, report, unregister and diagnostics call an enforcing run would refuse is logged as a warning with connection id, `client_id` and reason (never a token). Admitted operators are logged at Info with their identity kind and client id (inventory and forensics). |
| `Enforce` | A connection without an operator identity is refused (`HubException`), and the decision counter shows reason `not_operator_identity`. Registrations outside the binding are refused, unowned reports and unregister calls are ignored, the site list goes only to the central identity, and the site and tenant broadcasts follow the table above (a withheld broadcast is logged at Debug). |

Configuration per cluster (environment variables of the controller):

```text
OCTO_OPERATORHUBIDENTITY__MODE=LogOnly|Enforce
OCTO_OPERATORHUBIDENTITY__CENTRALCLIENTIDS__0=<central operator client id in the system tenant>
OCTO_OPERATORHUBIDENTITY__EDGEOPERATORS__0__CLIENTID=<edge device client id in the system tenant>
OCTO_OPERATORHUBIDENTITY__EDGEOPERATORS__0__SITES__0__TENANTID=<tenant>
OCTO_OPERATORHUBIDENTITY__EDGEOPERATORS__0__SITES__0__DEPLOYMENTSITERTID=<site rtId>
```

The switch is separate from `OperatorHubAuthorization:Mode` (the scope gate, already `Enforce` on every cluster)
because Enforce needs the per-cluster list first. `LogOnly` still leaks, so keep it short: list the clients, read
the inventory, then arm `Enforce`. The chart value and the per-cluster lists (octo-helm-core, octo-mesh-deployment)
follow in their own repositories. Phase 2 (references instead of secrets in the DTO) and phase 3 (an
`OperatorClientId` attribute on the site, a dedicated role) are not part of this change.

**Diagnostics route.** `system/v1/diagnostics/reconfigureLogLevel` (process-wide log level) used the same scope-only
policy. It now uses `SystemDiagnosticsPolicy`: scope `octo_api`, a token of the system tenant **and**
`TenantManagement` there. That is the rule the identity service applies to its own log level (AB#5859). The tenant
and role half is staged by the same `OperatorHubIdentity:Mode`. octo-cli `ReconfigureLogLevel` as the system
administrator keeps working. An operator identity is not an administrator.

Tests: `Hubs/OperatorHubIdentityFilterTests.cs` (connection abuse cases 1, 2, 3, 8, the regression 7, and the
fail-closed defaults), `Hubs/OperatorHubTests/OperatorHubSiteBindingTests.cs` (binding abuse cases 4, 5, 6, 9, 10,
11, 12, the regression, the LogOnly contract and the identity hand-over to the connection manager),
`Hubs/OperatorBroadcastScopeTests.cs` (broadcasts: Cloud site, foreign site of the bound tenant, own site, no
identity, LogOnly, the manager resolved from the services with bound options, no manager without the guard), `Hubs/SystemDiagnosticsPolicyTests.cs` (abuse case 13, including
a roleless system-tenant client) and `Hubs/HubAuthorizationMetricsTests.cs` (`not_operator_identity`, baseline 36
series).

#### The adapter hub, and why its gate has a second half

`Hubs/AdapterHubAuthorizationFilter`, registered via
`AddHubOptions<AdapterHub>(o => o.AddFilter<AdapterHubAuthorizationFilter>())`, checks **two** things
on every connection, both governed by the single `AdapterHubAuthorization:Mode` switch
(`OCTO_ADAPTERHUBAUTHORIZATION__MODE`, `LogOnly` default / `Enforce`, same table as above):

1. **Authentication** — `Constants.TenantCommunicationApiReadWritePolicy`, the policy this service's
   own tenant-scoped *write* routes use. The hub is a write surface (an adapter registers itself,
   receives the tenant's pipeline configuration — credentials included — and writes execution results,
   debug points and metrics), so the read-only policy would be the wrong bar.
2. **Tenant binding** — the connected adapter must belong to the tenant whose hub path it uses.

🔴 **The second half exists because nothing else can do it.** `/{tenantId}/adapterHub` is
tenant-addressed, but `TenantAuthorizationMiddleware` (`UseOctoTenantAuthorization()`) never sees a hub
connection: it returns early on any request without an `Authorization: Bearer` header, and a SignalR
client on the WebSocket / SSE transports sends its token as `?access_token=` instead. So the tenant
check happens in the filter and nowhere else. Its **rules are the middleware's**, not new ones — exact
`tenant_id` match against the route tenant (case-insensitive), fail closed when the claim is absent,
and a cross-tenant exemption read from the *same* `TenantAuthorizationOptions.CrossTenantServiceClientIds`
list the HTTP gate uses, so one allow-list governs the whole service. The **parent-tenant
administration rule deliberately does not apply**: it is scoped to *user* tokens on endpoints
marked `IAllowParentTenantAdministration`, a hub is not such an endpoint, and a service token's
`tenant_id` proves much less (mirrored clients share the parent's secret; a token minted without
`acr_values` falls back to the system tenant, the root of the hierarchy).

🔴 **`Enforce` is blocked, and the blocker is not the transport any more — it is that the adapter
never logs in.** The enforce rollout replaced the SDK's placeholder header with an `AccessTokenProvider` reading
the injected `IServiceClientAccessToken`, so the plumbing is in place and is re-read on every
reconnect. But `AdapterBuilder` / `WebAdapterBuilder` (octo-communication-sdk) register a bare mutable
`ServiceClientAccessToken` holder, `AdapterOptions` carries no client id / secret / authority to log in
with, and the **only** writer is the mesh adapter's `ServiceAccountTokenService`, whose only
callers are two *pipeline nodes at execution time* (`DeployPipeline@1`, `AnthropicAiQuery@1`). At
connect time the holder is empty and the provider returns `null` — no header, no query parameter. An
adapter therefore identifies itself with the unauthenticated `adapter-rtId` / `adapter-ckTypeId`
headers and nothing else. **The precondition work item is an adapter-side counterpart of the
operator's `OperatorAccessTokenService`**: a startup client-credentials login with
`acr_values=tenant:{tenantId}` writing into the singleton holder *before* `AdapterExecutionService`
starts the hub client, plus proactive refresh. That is octo-sdk / octo-mesh-adapter work, not this
repo's.

**Consumer inventory** (what to expect in the `LogOnly` log):

| Consumer | How it connects today | Verdict of an enforcing run |
|---|---|---|
| Mesh-adapter fleet (`AdapterHubClient`, octo-sdk, used by octo-communication-sdk's `AdapterExecutionService`) | anonymous — see above | refused (unauthenticated) |
| …the same adapter *after* one of its pipelines ran `DeployPipeline@1` / `AnthropicAiQuery@1` | the holder now carries a real, tenant-bound `octo_api` service-account token, re-read on the next reconnect | **passes both checks** |
| Studio's pipeline debugger | **not a hub client at all.** The adapter *pushes* debug points up the hub (`AdapterHub.SendDebugDataAsync`); Studio *pulls* them over REST from `PipelineDebugController` with the ordinary user bearer token. Its only SignalR connection is to the AI adapter's `/{tenantId}/aiHub`, with a proper `accessTokenFactory`. | n/a |
| octo-cli | connects to no SignalR hub | n/a |

Two consequences of the second row worth remembering: an adapter's credential state is
**non-deterministic** (it depends on which pipelines have run in that process), and **absence from the
inventory is not evidence that an adapter authenticates** — it may simply not have reconnected.

`ConfigureJwtBearerOptions`' `OnMessageReceived` already covers `/{tenantId}/adapterHub` and its
`/negotiate` sub-path (written for both hubs), which is what makes the inventory meaningful
once a client does send a token — verified by the parameterised cases in
`OperatorHubAuthorizationWiringTests`.

Shared with the operator gate: `Hubs/HubConnectionPrincipal` (principal resolution including the
explicit bearer-scheme fallback, the caller description, and the service-vs-user-token test). One
implementation on purpose — a drifted copy would not fail loudly, it would quietly log "anonymous".

Tests: `Hubs/AdapterHubAuthorizationFilterTests.cs` (route-tenant adapter connects in both modes;
case-insensitive tenant match; anonymous and read-only-scoped connections pass in `LogOnly` and are
refused in `Enforce`; **fully-scoped credential of a foreign tenant refused** — the new half; service
token without `tenant_id` refused; allow-listed cross-tenant client connects; parent-tenant credential
refused on a child's hub path for both token kinds; user token of the route tenant connects; a
connection without a route tenant refused; default is `LogOnly`) and
`Configuration/AdapterHubAuthorizationWiringTests.cs` (filter registration pinned at the `Program.cs`
source, mode operator-settable, default when the section is absent, and that the two hub gates keep
distinct configuration sections).
