---
description: Blueprint update against live adapter routes, Communication enablement and pushing blueprint-seeded pipelines
applies_to: "**/Consumers/BlueprintAppliedConsumer.cs, **/Consumers/ComControllerAdapterUpdateConsumer.cs"
---

### Blueprint update vs. the routes a live adapter serves

A blueprint update (`UpdateBlueprint`) or a force re-apply replaces `Pipeline` entities **in place**; `DeploymentState`
stays `Deployed`. The adapter builds the route of a `FromHttpRequest@2` trigger — path, `allowAnonymous`,
`requiredRoles` — when the controller pushes the pipeline, and keeps it until the next push. Nothing pushed after an
update, so the live route kept the authorization of the OLD definition: `EnergyCommunity.Base` 2.11.4 -> 2.12.0 left
`/manualMeteringEntry` open to any valid token of the tenant although the pipeline said
`requiredRoles: [EnergyCommunityManagement]`. An undeploy and deploy of the data flow fixed it by hand.

`BlueprintAppliedConsumer` (broadcast consumer, registered for `BlueprintApplied`, `BlueprintUpdated` and, since AB#6550,
`BlueprintUninstalled`; every event that changed an entity, delete-only ones included, runs the service-account sweep
so a removed blueprint role grant is revoked, see `docs/blueprint-pipeline-role-grants.md`) therefore
calls `IAdapterService.RefreshDeployedPipelinesAsync(tenantId)` after the service-account sweep (own `try`, a failed
sweep does not hold it back). For every adapter with a live connection it rebuilds the configuration of the pipelines
the adapter **already runs** from the repository and, if any differs from what was last pushed, pushes the result
through `UpdateAdapterConfigurationAsync` (same path as `DeployDataFlow`; the adapter's selective update re-registers
only the pipelines whose definition changed). Deliberate limits:

- a changed definition replaces the running one; what the repository holds as Deployed/Pending but the
  adapter does not run yet is added (see below);
- the adapter's own configuration string is kept: an update resets it to the seed (EDA credentials) and the operator
  restores it afterwards, a push in between would hand the live adapter the reset values;
- a pipeline the adapter runs that the repository no longer lists for it (deleted, disabled, no definition, moved to
  another adapter) is dropped from the pushed configuration, so its route stops answering; a pipeline that is only
  no longer Deployed/Pending (Undeployed, Error) is left to the deploy/undeploy paths;
- adapters without a connection (offline, leased) are skipped; they get the persisted state on registration or lease.
- afterwards the tenant's cron triggers are rescheduled with `ITriggerManagementService.UpdateScheduleAsync`, the
  full reschedule of `DeployTriggers` (see `tenant-enable-disable.md`) apart from paused triggers, whether or not
  anything was pushed. A trigger changed alone (new cron, a trigger added to an unchanged pipeline) therefore gets its
  job, a removed trigger loses it, and a pipeline on an adapter without a connection is scheduled too: a hibernated
  OnDemand adapter with its co-wake, a Leased adapter through the lease queue. Jobs are rewritten under the same ids
  and crons, so an update that changes nothing ends with the same jobs as before; a tick that falls due while the
  schedule is rebuilt is skipped.
- A pause set with `PipelineTrigger.UndeployAll` holds: the reschedule reads the `Paused` triggers before it
  rebuilds and leaves them unscheduled, also when the update changed them; when they cannot be read, the schedule is
  left as it was and the tenant gets an error event that names `DeployTriggers`. Unlike `DeployTriggers`, this
  rebuild does not set the triggers `Pending` first, so pods that rebuild at the same time see the same paused
  triggers. `Pending` is not a pause: it means a rebuild (`DeployTriggers`, a tenant start) is running or died
  midway, or that the tenant is stopped, so the reschedule schedules `Pending` triggers. A rebuild that removed the schedule group and then
  failed (pod crash, MongoDB election) therefore leaves no trigger without jobs after the next blueprint update, and a
  `DeployTriggers` running on another pod at the same moment cannot make this rebuild take its triggers as paused.
  Only `DeployTriggers` and the deploy of the trigger's data flow end the pause; a tenant start (also the controller
  restart of a release) and a tenant stop keep it (`tenant-enable-disable.md`).
- On a stopped tenant a blueprint update schedules nothing: the tenant is not loaded on the controller, so
  `RefreshDeployedPipelinesAsync` returns before the reschedule, whatever the trigger states are.
- **Upgrade to System.Communication 4.25.0** (AB#10362): before it, `UndeployAll` and a tenant stop set the triggers
  `Pending`. A trigger still `Pending` at the upgrade reads as not paused, so the first tenant start or blueprint
  update after the upgrade schedules it; a tenant paused before the upgrade is paused again with `UndeployAll`.
- **The rebuild runs on every controller pod and can leave the crons without jobs.** The blueprint-applied message is
  a broadcast, so each pod removes the tenant's schedule group and registers it again. A failed reschedule is retried
  once; when the retry fails too, it is logged as an error and the tenant gets an error event that names
  `DeployTriggers`, and the triggers it would have scheduled (enabled, not paused, with a deployed pipeline) are set
  `Error`. Until `DeployTriggers` runs (or the controller restarts), the tenant's crons may have no jobs. The refresh
  result (the push count) is not changed by it. When the rebuild ran and only some triggers could not be
  scheduled (an invalid cron, for example), there is no retry and no such event: those triggers read `Error` with
  their own error events, the others have their jobs. The controller checks a trigger's cron with the rules of the
  scheduler in bot-services (Hangfire's parser Cronos: five fields, or six with seconds first, or a macro such as
  `@daily`) before it schedules it, because the scheduler refuses an invalid cron only after the controller sent it;
  such a trigger is not sent and does not count as a scheduling attempt. Its earlier jobs are removed: the rebuild
  removes them with the schedule group, and `DeployDataFlow` cancels them for every pipeline the trigger triggers and
  every pipeline of its data flow before the trigger reads `Error`. They stop only when that removal succeeds; when a
  cancel fails, the trigger reads `Error` with that failure in its error event and a job may still run. A `Paused`
  trigger with an invalid cron stays `Paused` through a blueprint update and a tenant start, because neither checks a
  paused trigger; `DeployTriggers` or the deploy of its data flow ends the pause, and then it reads `Error`. When every
  trigger that tried to schedule fails, it counts as
  a failed rebuild and is retried. The tenant events written around the rebuild (the refresh's information event, the schedule's success and
  summary events) are best effort: when the event store refuses one, it is logged and neither skips the reschedule
  nor counts as a failed rebuild.
- A tenant without triggers gets the information event "Trigger schedule updated with 0 trigger(s)" on every apply
  that adds, updates or deletes entities, as from `DeployTriggers`; the reschedule is not skipped for it, because the
  trigger the update removed last still has to lose its job.

Tests: `Services/AdapterServiceTests/RefreshDeployedPipelinesAsyncTests`, `Consumers/BlueprintAppliedConsumerTests`.

### A blueprint that needs Communication enables it

`BlueprintAppliedConsumer` first asks `IBlueprintCapabilityReconciler` (octo-common-services,
`octo-common-services/docs/blueprint-capabilities.md`, registered in `Program.cs` with `AddBlueprintCapabilityReconciler`) for
`BlueprintCapability.Communication`, then runs the sweep and the refresh above. The reconciler enables Communication
(`IConfigurationService.EnableAsync`, the same path as `POST communication/enable`) only when the event reports CK model
dependencies that contain `System.Communication` or `System.Ai`, the tenant resolves (never the system tenant) and the
named blueprint is installed there in exactly that version; an event of an older asset repository (no dependencies)
enables nothing. It retries the tenant lookup because a tenant created with a blueprint publishes the event before the
registry commits, never disables, never throws, and logs every automatic enable at Information (only a failure to
enable is a warning or error). The step runs also for an event that
changed no entity, so a re-apply of a blueprint that still needs Communication enables it again after a manual disable
(decided). Enabling first means a tenant created with a starter blueprint gets its Mesh Adapter registered after the
seed, so registration hands it the seeded Deployed pipelines. The AI service enables AI from the same event after
Communication is on. Tests: `Consumers/BlueprintAppliedConsumerTests` (`Applied_AsksTheReconciler…`,
`EventThatChangedNoEntity_…`, `ReconcilerFailure_…`); the guard: `BlueprintCapabilityReconcilerTests` in octo-common-services.

### Blueprint-seeded pipelines are pushed

A blueprint seeds `Pipeline` entities with `DeploymentState: Deployed` (the install path writes entities, it never
deploys). `RegisterAdapterAsync` hands an adapter the pipelines persisted as Deployed/Pending *at registration*; the
Mesh Adapter registers when the tenant's communication is enabled, i.e. BEFORE the blueprint installs. The seeded
pipelines were therefore Deployed on paper and unknown to the adapter: their `FromHttpRequest` routes answered 404
until `DeployDataFlow` was run by hand (a customer blueprint: `register-metering-point`, `meter-readings`,
`community-balance`, ...). The same refresh as for a changed definition closes it: after `BlueprintApplied`/`BlueprintUpdated`
`RefreshDeployedPipelinesAsync` makes each connected adapter converge to the persisted Deployed/Pending set (add,
replace, drop). An adapter that (re)connects later still gets that set from registration. Pipelines in other states
(Undeployed, Error) are never added.
