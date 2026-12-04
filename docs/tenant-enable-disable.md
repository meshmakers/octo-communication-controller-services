---
description: Disable refusal while pools or workloads are deployed, enable and disable authorization, retry of failed tenant setup
applies_to: "**/Consumers/TenantManagementConsumer.cs, **/Consumers/BlueprintAppliedConsumer.cs, **/Services/StarterDeploymentService.cs, **/Services/AdapterService.cs, **/Methods/Service/DeploymentMethodHandlers.cs, **/Services/SerializedCommunicationConfigurationService.cs"
---

## Disable Refuses While Pools or Workloads Are Deployed — or AI Services Is Enabled

`POST {tenantId}/v1/communication/disable` answers **409** with an `OperationFailedErrorDto` while any
Pool, Adapter or Application of the tenant has a `DeploymentState` other than `Undeployed` /
`Disabled` (`ActiveDeployment.IsActive`: Deployed, Pending and Error all own operator resources —
see the recompute comment in `DeploymentSiteService.RecomputeAllDeploymentStatesAsync`). The body names every
resource as `Kind 'Name' (State)` plus the undeploy verbs (`UndeployWorkload`, `UndeployPool`,
Studio). Every other `ConfigurationException` stays a 400. The tenant delete/detach guard in the
asset repository (step 1 of the enable/disable design) only reads the enabled flag, so this is the check that keeps a
deleted tenant from leaving `DeploymentSite` CRs and helm releases behind.

**The AI Services flag blocks too.** `EnableAi` refuses while Communication is disabled
(the AI service depends on System.Communication), so the reverse holds as well: the blocker hook
additionally reads the tenant's `TenantCapabilityConfigurationKeys.AiServices` flag (from the
tenant's own configuration store, exactly as the delete/detach guard does — missing key or `false`
= disabled) and refuses with a `BuildAiDisableBlockedMessage` naming `DisableAi` and the Studio
Tenant Features panel. Without it, disabling Communication under a still-enabled AI Services left
the tenant in a state `EnableAi` could never have produced, which only the delete/detach guard
surfaced later. Both blockers can be present; their messages are joined. A flag read failure
propagates — an unreadable state must never look torn down.

Mechanics:

- `DefaultConfigurationCreatorService.GetDisableBlockerAsync` overrides the octo-common-services hook
  (consulted after the already-disabled check, before the flag is removed; a refusal keeps the flag and
  skips `StopTenantAsync`) and builds the message with `BuildDisableBlockedMessage` (pinned by
  `GetDisableBlockerAsyncTests.BuildDisableBlockedMessage_IsTheOperatorContract`).
- `IDeploymentSiteService.GetActiveDeploymentsAsync` reads the **repository** (`GetDeploymentSitesAsync` +
  `GetWorkloadsAsync`, the latter a polymorphic `GetRtEntitiesByTypeAsync<RtDeployableWorkload>`),
  NOT the `OperatorConnectionManager` tracking maps: this is a user request on a live tenant (no race
  with the PreDeleteTenant cache unload), and the persisted state is what the operator mirrors back
  through the reverse-sync, survives controller restarts and shows Cloud→Edge leftovers. A read
  failure propagates — an unreadable tenant must never look torn down.
- **Deliberately not in the guard:** pipelines (no cluster resource — their registration lives in the
  adapter's memory; disconnect/helm-uninstall leaves them `Pending`, and `UndeployDataFlowAsync` throws
  `AdapterNotLoaded` once the adapter is gone, so a pipeline-aware guard could not be remediated) and
  triggers (`StopTenantAsync` removes their schedule itself; `Pending` is their normal post-disable
  state, `Paused` for a tenant an operator paused, see `TriggerManagementService.StopScheduleAsync`).
- This is a **verified precondition, not a teardown**: `UndeployAllCloudPoolsAsync` stays wired to
  `PreDeleteTenant` only. Reasons: it reads the process-local tracking map, is Cloud-only, cannot stop
  self-hosted Edge adapters, and a flag flip that helm-uninstalls a production tenant's workloads would
  be a dangerous side effect of a harmless-looking verb.

**Deploy gate.** This service does not register the platform's `UseOctoTenants()` enabled-gate
middleware (it would 403 the `adapterHub` negotiate and every Studio Communication page of a disabled
tenant — the Studio derives navigation from CK-model presence, which Disable does not remove). After
a Disable the tenant API therefore stays callable. `DeploymentSiteController.DeployPoolAsync` and
`DeployWorkloadAsync` — the two endpoints that create operator-managed cluster resources — check
`IConfigurationService.IsEnabledAsync` themselves and answer 409 on a disabled tenant; undeploy stays
open so remediation always works. `DeployDataFlow` / `DeployTrigger` already fail on a disabled tenant
because the adapter cache is flushed (`AdapterServiceException.TenantNotEnabled`). Adding the
middleware gate is a follow-up decision, not part of the enable/disable gate.

**Operator release must not resurrect a resting pool.** `UndeployPoolAsync` writes the resting state
(`Undeployed` / Edge `Disabled`) *before* it notifies the operator; the operator then removes the CR and
calls `UnregisterPoolAsync`, and `DeploymentSiteService.UnregisterPoolOperatorAsync` used to overwrite the resting
state with `Pending` ("no operator until one re-registers"). Every gracefully undeployed Cloud pool
therefore sat at `Pending` forever — invisible before, fatal for the guard (found in the local E2E with
the kind operator connected). The release now leaves a pool that already rests alone; only a
still-deployed pool that loses its operator flips to `Pending`
(`UnregisterPoolOperatorAsyncTests.UnregisterPoolOperatorAsync_RestingPool_KeepsItsDeploymentState`).

Tests: `Services/PoolServiceTests/GetActiveDeploymentsAsyncTests`,
`Services/DefaultConfigurationCreatorServiceTests/GetDisableBlockerAsyncTests`,
`Controllers/CommunicationControllerDisableTests`, `Controllers/PoolControllerDeployGateTests`,
`Services/PoolServiceTests/UnregisterPoolOperatorAsyncTests`, integration `Repository/GetWorkloadsAsyncTests`.


## Failed tenant setup is retried without MongoDB

Staging, 2026-10-21: during a MongoDB primary election the setup of two tenants failed, the log
said "this tenant will be retried in the background", but this service wired no retry store, so nothing was ever
retried and the tenants' adapters stayed offline ("Tenant not enabled") until a manual pod restart. The shared
`TenantSetupRetryTracker` (octo-common-services, in-memory, process-wide) now queues every failed `SetupAsync` and
the 30 s `FailedTenantRetryBackgroundService` re-runs it with exponential backoff (30 s doubling to 5 min, never
giving up). `DefaultConfigurationCreatorService` takes the DI instance (`tenantSetupRetryTracker`) and passes it as
`setupRetryTracker:` to `DefaultConfigurationCreatorServiceStandardized`. Health check `TenantSetup` on `/health` turns
`Degraded` when a tenant fails longer than `TenantSetupRetry:DegradedAfter` (default 10 min); metrics
`octo.tenant_setup.failed` / `octo.tenant_setup.pending_seconds` (tag `octo.tenant.id`) feed the Dash0 alert. Details,
options and tests: `octo-common-services/docs/tenant-setup.md`, section "Tenant Setup — Failure Handling". Test here:
`tests/CommunicationControllerService.Tests/Services/DefaultConfigurationCreatorServiceTests/TenantSetupRetryWiringTests.cs`. Tests use one isolated `TenantSetupRetryTracker` per test and share it across the creator instances of that test when exercising a retry.

## Enable and disable need TenantManagement

`POST {tenantId}/v1/communication/enable|disable` carry `Constants.TenantCommunicationCapabilityTogglePolicy`
(`CommunicationCapabilityToggleAuthorization`): scope `octo_api` plus the tenant role `TenantManagement`, defined by the
central `AddTenantRolePolicy` of octo-common-services (`AddOctoTenantRoleAuthorization()` in `Program.cs` registers the
handler). A token without the role gets 403 with a `{"message"}` body naming the role. All other endpoints keep
their scope-only policies. Callers that need the role: octo-cli `EnableCommunication` / `DisableCommunication`, the MCP tools,
Studio's Tenant Features panel (tenant administrators). Test: `CommunicationControllerToggleAuthorizationTests`.

## Enable and disable run one at a time per tenant; a duplicated flag does not break the disable

`IConfigurationService` is `SerializedCommunicationConfigurationService` over the scoped `DefaultConfigurationCreatorService`
(`AddCommunicationConfigurationService()` in `Program.cs`; the integration fixture uses the same registration). The base
enable of octo-common-services reads the flag `CommunicationControllerServiceEnabled` and inserts it when it reads none;
the configuration has no unique key. On a starter tenant two enables run at nearly the same moment: the blueprint
capability reconciler (`BlueprintAppliedConsumer`, a broadcast consumer, so on every replica) and an explicit enable
(REST, MCP). Both read "not enabled", both insert a flag, and the base disable's delete-one then fails with "Entity filter
returns not exactly one entity" (HTTP 500), so the tenant cannot be deleted with its features disabled.

- **Invariant:** at most one enable or disable of a tenant runs at a time in this process, and a disable succeeds on a
  tenant whose flag is stored more than once.
- An enable that waited for another enable or disable of the same tenant and then finds Communication enabled returns
  without enabling again; an enable that did not wait keeps the base contract ("already enabled" is refused, 400).
- A disable first keeps one flag document (the lowest RtId) and erases the others (logged as a warning), then runs the
  base disable unchanged: the pre-disable blocker still answers 409 and "already disabled" still answers 400.
- The gate is per process. With several replicas, concurrent enables on different replicas can still store the flag
  twice; the disable tolerates it. The same pattern exists in the AI service (fixed there the same way) and in the
  reporting service (open).

Tests: `SerializedCommunicationConfigurationServiceTests` (integration, MongoDB: the race, the repair, the real disable on
a duplicated flag, the 409 and 400 answers, two concurrent enables, the registration) and the unit tests of the same name
(the gate).

## A starter tenant gets its default site and adapter deployed (AB#8452)

When a blueprint install makes the platform enable Communication for a tenant (AB#9578, `BlueprintAppliedConsumer`) and
the blueprint needs System.Ai (its CK model dependencies contain `System.Ai`, e.g. `System.Ai.Starter`), the consumer
asks `StarterDeploymentService` to deploy the tenant's default Cloud deployment site and then its Mesh Adapter, so a
new tenant can validate and run pipelines without a manual `DeployDeploymentSite` / `DeployWorkload`.

Invariant (one test per case in `BlueprintAppliedConsumerTests` and `StarterDeploymentServiceTests`):

- only on `BlueprintApplied` (an install), never on `BlueprintUpdated`;
- only when the reconciler's outcome is `Enabled` (Communication was off, so the tenant had no deployed site); a tenant
  that already had Communication (outcome `AlreadyEnabled`) is never touched, whatever its sites look like;
- only for the shape of a fresh tenant: exactly one Cloud deployment site hosting exactly one adapter and, since AB#10273,
  otherwise only Applications that are `Undeployed` and seeded by a platform blueprint (`RtBlueprintSource` starting with
  `System.`, e.g. the data app of System.Ai.Starter 1.3.0; they stay `Undeployed`); anything else is logged and left alone;
- only what is `Undeployed` is deployed (a `Disabled`, `Pending`, `Error` or `Deployed` site or adapter is left as it
  is), nothing is ever undeployed, and a failure never fails or rolls back the blueprint install;
- every auto-deploy is written to the tenant's event log and the service log (Information).

The adapter deploy may run before the operator registered the site; the controller queues the notification until it
does (`OperatorConnectionManager`). A re-enable after a manual disable through a new install looks like a fresh tenant
(Communication was off) and deploys the defaults again. Cost: one adapter pod per starter tenant on the central cluster.

## A data flow deploy schedules its cron triggers

`AdapterService.DeployDataFlowAsync` ends with `ITriggerManagementService.SchedulePipelinesAsync` for the pipelines it
deployed (live and leased), and `UndeployDataFlowAsync` with `UnschedulePipelinesAsync` for the pipelines of the flow.
Before, only the tenant-wide `UpdateScheduleAsync` (tenant start and enable, `DeployTriggers`) registered the recurring
jobs, so a cron trigger that came with a blueprint read `Deployed` but never ran until `DeployTriggers` or a restart.

- Scheduling registers the jobs of the (trigger, pipeline) pairs of those pipelines only, under the same schedule ids as
  `UpdateScheduleAsync` (`{trigger}-pipeline|lease|wake-{pipeline}`), so a repeat is an upsert. It removes no schedule
  group; the jobs of other data flows are untouched. The routes the adapter's current lifecycle mode does not use are
  cancelled, so a mode change does not leave the old route running next to the new one. A trigger is set `Deployed` only after its jobs are registered,
  `Error` when the registration fails (the deploy then fails too).
- Unscheduling cancels exactly those ids. A trigger becomes `Undeployed` when no pipeline it starts is still deployed
  (every other pipeline of it is `Undeployed`); a trigger that also starts a deployed pipeline of another flow keeps
  its state and its other jobs. A `Paused` trigger stays `Paused`: an undeploy cancels its jobs but does not end the
  pause.
- `UpdateScheduleAsync` schedules a trigger only for its pipelines that are not `Undeployed`, so a tenant start, an
  enable or `DeployTriggers` does not bring back the jobs of an undeployed flow. A trigger whose pipelines are all
  `Undeployed` is set `Undeployed` there.
- A pipeline on a Leased adapter has no process to push to: undeploy sets it `Undeployed` in the repository, as deploy
  only persists it, and its lease jobs are cancelled like the others.
- Only enabled triggers are touched, as in `UpdateScheduleAsync`.
- A trigger that fails to schedule does not stop the others, in `SchedulePipelinesAsync` and `UpdateScheduleAsync`
  alike: it is set `Error` first, then an error event naming it is stored, the loop goes on, and the call throws once
  at the end. A failure to write that state or event is logged and does not stop the loop either. At a tenant start
  (`StartTenantAsync`), when every trigger that could not be scheduled has an invalid cron, it is logged as a warning
  and the start goes on to the notification schedule: the tenant setup does not count as failed and is not retried,
  because a retry would not change those triggers until their cron is corrected. Any other failure still fails the
  start, and the tenant setup retry schedules the triggers again: a trigger that failed for another reason (a
  scheduler error, for example, also next to invalid crons), or a rebuild that failed as a whole (the schedule group
  could not be removed, or every trigger that tried to schedule failed).
- The operator's entry points and the tenant lifecycle are separate (AB#10362). `UndeployAll` (`RemoveScheduleAsync`)
  sets every trigger `Paused` before it removes the jobs. `DeployTriggers` (`UpdateScheduleAsync`) sets the triggers
  `Pending`, which only means that the rebuild is running, and schedules every enabled trigger: it ends a pause. A
  tenant start (enable, controller restart: `StartScheduleAsync`) runs the same rebuild but leaves `Paused` triggers
  as they are and unscheduled. A tenant stop (disable: `StopScheduleAsync`) removes the jobs and sets the triggers
  `Pending` without pausing them; `Paused` triggers stay `Paused`. When a removal fails, the triggers are set back to
  the states they had. A disabled trigger (`Enabled = false`) that is not `Paused` is set `Undeployed` by `DeployTriggers`, a tenant start
  and a tenant stop, because the rebuild does not schedule it; `UndeployAll` sets it `Paused` with the others, so a
  trigger enabled while the tenant is paused stays paused. A trigger left `Pending` by a rebuild that died midway is
  scheduled by the next blueprint update or tenant start.
- So a disable and enable without a pause registers the crons again, while a pause set with `UndeployAll` survives
  disable and enable, controller restarts (a release restarts the controller) and blueprint updates. A blueprint
  update while the tenant is stopped schedules nothing, because the tenant is not loaded on the controller
  (`RefreshDeployedPipelinesAsync` returns before the reschedule), not because of the trigger states.
- `SetPipelineDebugging` re-pushes the data flow's configuration without scheduling: a debug toggle never touches the
  trigger schedule.
- `PipelineTrigger.UndeployAll` pauses cron triggers until `DeployTriggers` or the deploy of the trigger's data flow;
  nothing else ends the pause. Only `Enabled = false` on the trigger stops it for good.

Tests: `Services/TriggerManagementServiceTests/PipelineScheduleTests`, `Services/AdapterServiceTests/DeployDataFlowAsyncTests`,
`Services/AdapterServiceTests/UndeployDataFlowAsyncTests`, `Services/AdapterServiceTests/SetPipelineDebuggingAsyncTests`.
