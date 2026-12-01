---
description: "Startup of the communication controller - background tenant initialization, liveness and readiness, which hosted services wait for the initialization pass."
applies_to: "src/CommunicationControllerServices/Program.cs, src/CommunicationControllerServices/Methods/PipelineMethodHostServices.cs"
---

# Startup and readiness (AB#10297)

The controller runs its **startup initialization pass** in the background
(`AddOctoServiceInfrastructure(...).RunTenantInitializationInBackground()` in `Program.cs`; mechanism and options in
octo-common-services `docs/tenant-setup.md`, "Startup initialization and readiness"). The pass sets up every tenant
(System.Communication blueprint with its CK model, CK model data migrations), starts the distribution event hub, starts
the tenants (`StartTenantAsync`: service-managed blueprint roll-forward, pipeline service accounts, lent pool mirrors,
secret defaults, adapter configuration cache) and runs the CK method host initializers.

**Why.** On r3.5.90 (System.Communication 4.20.0 -> 4.21.0) every tenant was upgraded on the first start; on test-2
(34 tenants) the pass took about 10 minutes. Kestrel binds only after the hosted services started, so the startup probe
(`/healthz/live`, 10 min budget) was refused 23 times, kubelet killed the pod mid-upgrade and the helm release failed
with `Progress deadline exceeded`.

| Probe | During the pass | After the pass |
|---|---|---|
| `/healthz/live` (startup and liveness probe) | 200 at once | 200 |
| `/healthz/ready` (readiness probe; check `TenantInitialization`) | 503 | 200 |

- No request routed by the Kubernetes Service reaches the pod before every tenant finished its upgrade; adapters and
  the operator connect through the Service as well.
- A tenant whose setup or start fails does not keep the pod unready: it is logged
  (`Tenant initialization step ... failed in N ms`), retried in the background and shown by the `TenantSetup` check.
- A failure of the pass as a whole (system tenant, bus start, `PipelineMethods:FailStartupOnInvalidMethod`) logs
  Critical and stops the process with exit code 1 - the container restarts, as when the host start failed before.
- With the `Recreate` strategy the old pod is gone during the pass. A pass longer than the Deployment's
  `progressDeadlineSeconds` (600 s) still marks the helm release failed, but the pod is not killed any more: it
  finishes the pass and becomes ready.

## Hosted services and the pass

Hosted services registered after the initializer start at once now, while the pass runs. Checked on 2026-12-01:

| Hosted service | Needs tenants / bus at start? | Handling |
|---|---|---|
| `PipelineMethodHeartbeatService` | yes: reconciles every 15 s, may publish on the bus | awaits `TenantInitializationState.WhenCompleted` before its first tick; a failed or canceled pass ends the loop |
| `ExecutionCleanupBackgroundService` | no: 5 min delay, enabled tenants only | none |
| `AdapterOfflineReconciliation`, `DeploymentSiteOfflineReconciliation`, `WorkloadLifecycleWatchdog` | no: wait one interval, then `adapterCache.GetEnabledTenantIds()` (empty until tenants started) | none |
| `PipelineServiceAccountProvisioningRetry` | no: only retries pending work | none |
| `LeaseSchedulerBackgroundService` | no: grace period, tenant-free pool hub | none |
| `WorkloadStateMetrics`, `WorkloadHostnameIndex` | tolerant: catch "tenant cache not up", per-tenant errors handled | none |
| `PipelineExecutionReportProcessor`, hub authorization metrics baseline | no: fed by hub traffic / metrics only | none |
| `CkMethodHandlerHeartbeatService`, `CkMethodHandlerSnapshotFlushService` (`AddCommunicationCkMethodHost`) | no: wait for `instance.Started` / write only changed rows | none |
| `AuditEventAggregationFlushService` (`AddOctoNotification`), `HealthCheckPublisherHostedService` | no: act at stop / publish health only | none |

A new hosted service that touches tenants, the CK cache or the bus awaits `TenantInitializationState.WhenCompleted`
(inject `TenantInitializationState`). Tests: `PipelineMethodHostTests.TheHeartbeatDoesNotReconcileWhileTheStartupInitializationPassRuns`,
`PipelineMethodWiringTests.Program_RunsTheTenantInitializationInTheBackground`.

## Monitoring

One line per tenant and step: `Tenant initialization step {Step} for tenant '{TenantId}' {Outcome} in {DurationMs} ms`
(`Step` = `setup` | `start`), the end of the pass: `Tenant initialization pass completed in {DurationMs} ms`, and while
it runs every 60 s `Tenant initialization pass still running after N s`.
