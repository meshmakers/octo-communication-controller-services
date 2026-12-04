---
description: "Startup of the communication controller - background tenant initialization, liveness and readiness, which hosted services wait for the initialization pass."
applies_to: "src/CommunicationControllerServices/Program.cs, src/CommunicationControllerServices/Methods/PipelineMethodHostServices.cs, src/CommunicationControllerServices/BackgroundServices/**"
---

# Startup and readiness

The controller runs its **startup initialization pass** in the background
(`AddOctoServiceInfrastructure(...).RunTenantInitializationInBackground()` in `Program.cs`; mechanism and options in
octo-common-services `docs/tenant-setup.md`, "Startup initialization and readiness"). The pass sets up every tenant
(System.Communication blueprint with its CK model, CK model data migrations), starts the distribution event hub, starts
the tenants (`StartTenantAsync`: service-managed blueprint roll-forward, pipeline service accounts, lent pool mirrors,
secret defaults, adapter configuration cache) and runs the CK method host initializers.

**Why.** With System.Communication 4.20.0 -> 4.21.0 every tenant was upgraded on the first start; on a test cluster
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

Hosted services registered after the initializer (`AddPipelineMethodHandler` registers it first) start at once now,
while the pass runs. Before the change they started only after the pass, so every startup delay and grace counted from
its end. The services that touch tenants or the bus, or that judge adapters and operators by their reconnects, wait for
the pass with `ITenantInitializationGate` (`BackgroundServices/TenantInitializationGate.cs`, a seam over
`TenantInitializationState.WhenCompleted`): `WaitForTenantInitializationAsync` returns `false` when the host stops or
the pass fails or is canceled, and the service ends without touching a tenant. Checked on 2026-12-01:

| Hosted service | Needs tenants / bus at start? | Handling |
|---|---|---|
| `PipelineMethodHeartbeatService` | yes: reconciles every 15 s, may publish on the bus | waits for the pass before its first tick; a failed or canceled pass ends the loop |
| `ExecutionCleanupBackgroundService` | yes: reaps stuck executions after a 5 min delay | waits for the pass, then the 5 min delay |
| `AdapterOfflineReconciliation`, `DeploymentSiteOfflineReconciliation` | yes: write Offline for adapters and sites that did not reconnect within the grace | wait for the pass; the grace (`ReconciliationGrace`, at most three intervals) counts from its end, because nothing can reconnect while `/healthz/ready` is 503 |
| `WorkloadLifecycleWatchdog` | yes: idle judgement after one interval | waits for the pass, then the grace |
| `WorkloadStateMetrics` | yes: opt-in verdicts per tenant, then a grace for the reconnects | waits for the pass, then reads the opt-ins and starts its grace |
| `PipelineServiceAccountProvisioningRetry` | no: only retries pending work | none |
| `LeaseSchedulerBackgroundService` | yes: a round re-queues lost leases and, with work queued and no member connected here, asks the pool to scale to `MinReplicas + 1` or writes the "at its ceiling" error event | waits for the pass, then its grace |
| `WorkloadHostnameIndex` | yes: its first build and the 2 min warmup polling only find the tenants started by then | waits for the pass (only with the activator enabled), then builds the index and starts the warmup window; a failed or canceled pass ends it. Every tenant start asks for a refresh at once (requests coalesce), so a tenant started later (start retry, setup retry, Enable, attach) does not wait for the regular interval |
| `PipelineExecutionReportProcessor`, hub authorization metrics baseline | no: fed by hub traffic / metrics only | none |
| `CkMethodHandlerHeartbeatService`, `CkMethodHandlerSnapshotFlushService` (`AddCommunicationCkMethodHost`) | no: wait for `instance.Started` / write only changed rows | none |
| `AuditEventAggregationFlushService` (`AddOctoNotification`), `HealthCheckPublisherHostedService` | no: act at stop / publish health only | none |

`ApplicationStarted` callbacks fire at the Kestrel bind as well, during the pass. The system event "Communication
Controller Services started." is therefore written after the pass (`ServiceStartedEvent`), and not at all when the
pass fails or the host stops first.

A shutdown during the pass stops the heartbeat first (reverse registration order); its withdrawal marks the method
handler instance withdrawn, so the startup reconcile of `PipelineMethodHostInitializer` (Order 40, still inside the
pass) connects and announces nothing afterwards.

A new hosted service that touches tenants, the CK cache or the bus, or judges anything by reconnects, injects
`ITenantInitializationGate` and calls `WaitForTenantInitializationAsync` before its first work; so does a new
`ApplicationStarted` callback. Tests: `TenantInitializationGateTests`, the `Startup_*` tests of
`AdapterOfflineReconciliationTests` and `DeploymentSiteOfflineReconciliationTests`, `PipelineMethodHostTests`
(`TheHeartbeat*`, `AFailedStartupInitializationPass*`, `AStartupReconcileAfterTheShutdownWithdrawal*`),
`PipelineMethodWiringTests.Program_RunsTheTenantInitializationInTheBackground`.

## Monitoring

One line per tenant and step: `Tenant initialization step {Step} for tenant '{TenantId}' {Outcome} in {DurationMs} ms`
(`Step` = `setup` | `start`), the end of the pass: `Tenant initialization pass completed in {DurationMs} ms`, and while
it runs every 60 s `Tenant initialization pass still running after N s`.
