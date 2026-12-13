---
description: "Runbook: Enforce on the adapter, operator and adapter-pool hubs"
applies_to: "**/Hubs/*Authorization*.cs"
---

# Rollout: `Enforce` on the adapter, operator and adapter-pool hubs

The controller gates both SignalR hubs with a staged check ([hub authorization gates](../hub-authorization-gates.md), "The SignalR hubs are not
covered by any of that"). Decision D2: **`Enforce` on every cluster before the communication SECRET
switch.** `LogOnly` is the review stage and the emergency exit.

| Hub | `Enforce` refuses | Who connects | Credential they need |
|---|---|---|---|
| `/operatorHub` (`operatorMode`) | no token, or a token without scope `octo_api` | one central operator per installation (+ the test-environment dev lane), the edge-device operators (they dial into the test environment) | operator client (`operator.authentication.*`) |
| `/{tenantId}/adapterHub` (`adapterMode`) | no token, no `octo_api`, no route tenant, no `tenant_id` claim, `tenant_id` ≠ route tenant (unless the client is in `TenantAuthorization:CrossTenantServiceClientIds`) | every adapter pod — central and edge, mesh adapter and the separately built ones (finAPI, EDA, Loxone, SAP, MQTT, …) | the adapter's own pipeline service account, projected at workload deploy and used by `AdapterAccessTokenService` (octo-communication-sdk r3.4.113+) |
| `/adapterPoolHub` (`AdapterPoolHubAuthorization:Mode`, counter `octo_hub_name="adapterPoolHub"`) | no token, no `octo_api`, no `tenant_id` claim at connect; at pool-member registration a token tenant ≠ the declared pool tenant | adapter pool members (shared-adapter leasing) | the pool's own service account of the lending tenant |

Schedule: Mon 12.10. release train (chart + operator credentials, everything still `LogOnly`) →
12.–15.10. log review → 15.–19.10. `Enforce` per cluster, one hub at a time.
Cluster order: **test environment (incl. edge) → staging → production (each production cluster in turn)**. Per cluster: **operator hub
first** (few, known consumers), **adapter hub a day later**.

The operator and adapter hubs run `Enforce` on every cluster since 2026-10-12. `/adapterPoolHub` stayed `LogOnly`
because the chart had no value for it; its switch has its own plan with gate, smoke test and rollback:
[adapter-pool-hub-enforce-plan.md](adapter-pool-hub-enforce-plan.md).

## Schedule for `/adapterPoolHub`

Chart value `services.communication.hubAuthorization.adapterPoolMode` (`LogOnly` | `Enforce`, default `LogOnly`), rendered
as `OCTO_ADAPTERPOOLHUBAUTHORIZATION__MODE` on the controller only. The dates are the earliest possible ones; Gerald
decides them, and each step waits for the one before it.

| Step | Earliest | Condition |
|---|---|---|
| Chart release with the value deployed on the cluster | first release train after 2026-11-18 | octo-mesh chart 3.5.80 or later in the cluster's last octo-mesh CD run |
| Gate check per cluster (`LogOnly` evidence from a controller restart, at least 72 hours, up to 7 days; coverage, positive control, every known pool member seen or decided) | 72 hours after the chart is deployed (the deploy restarts the controller) | plan, section "Gate"; the hub rules cover `adapterPoolHub` (plan, P3) |
| `Enforce` test environment | 2026-11-23 | gate check clean, go recorded |
| `Enforce` staging | 2026-11-24 | the test environment ran 1 day without a legitimate refusal; Gerald's go |
| `Enforce` production (cluster 1) | 2026-11-25 | staging ran 1 day clean; Gerald's go |
| `Enforce` production (cluster 2) | 2026-11-26 | production cluster 1 ran 1 day clean; Gerald's go |

Gate query (Dash0, dataset = cluster, last 7 days; `would_refuse` must be 0 apart from the positive control):

```promql
sum by (octo_hub_authorization_mode, octo_hub_authorization_outcome, octo_hub_authorization_reason) (
  increase({otel_metric_name="octo.communication.hub.authorization.decisions", octo_hub_name="adapterPoolHub"}[7d]))
```

The log query, the coverage check and the per-cluster checklist are in the plan.

## 1. Preconditions (per cluster)

1. **Controller** with the decision counter (this repo, `octo.communication.hub.authorization.decisions`)
   and the `octo-mesh` chart with `services.communication.hubAuthorization.*` deployed. The deployment
   pins both modes in `octo-mesh-deployment/clusters/<cluster>/values-octo-mesh.yaml`:
   `kubectl -n octo get deploy <controller> -o yaml | grep -A1 HUBAUTHORIZATION` shows `LogOnly` twice.
2. **Operator client provisioned** (Gerald, per cluster — see the provisioning list in the work
   item): confidential `client_credentials` client, scope `octo_api`, in the system tenant, secret in
   Vault `meshmakers/<cluster>/octomesh` as `operator_client_id` / `operator_client_secret`; operator
   (chart 0.12.0+, image r3.4.149+) redeployed. Operator log after start:
   `Operator access token acquired for client … in tenant 'octosystem'` — and **not**
   `No Operator:Authentication:ClientId / IssuerUri configured` or `Could not acquire an access token`.
3. **Adapters authenticate**: every adapter image is built against octo-communication-sdk r3.4.113+
   (externally built adapters must be re-released after each SDK/System bump anyway), every adapter
   has a provisioned service account (Studio → adapter → service account health = Healthy), and its
   workload was **deployed after** the account existed (credentials are projected only at deploy
   time). Adapter log: `Adapter access token acquired for client octo-pipeline-sa-…`; a
   `No Adapter:ClientId / Adapter:IssuerUri configured` line means the pod still connects anonymously
   — redeploy the workload (`DeployWorkload`).
4. **Edge (test environment only)**: `edge_operator_client_*` in `<org>/<env>/octomesh`, each
   `deploy-communication-operator-edge-mm-octo-mesh-edge-000N` pipeline run once after that. A device
   that is offline during the switch cannot be fixed remotely and will be refused once it comes back —
   list the devices that were seen in the inventory and decide explicitly about the rest.

## 2. Read the LogOnly evidence

**Make the inventory complete first.** A connection is only evaluated when it is made; an adapter
that has not reconnected since its credentials changed is simply absent (absence is not evidence).
After the last fix on a cluster, roll the controller once (`deploy-octo-mesh-core-services*` or
`kubectl rollout restart` via Breakglass/Semaphore) — every operator and adapter reconnects and is
evaluated within minutes. Count the review window from that restart.

**Metric (Dash0, dataset = cluster)** — the go / no-go signal. The counter is cumulative and restarts
at 0 with every controller pod; the controller writes a 0 for every series right after startup (30 series;
fixed in a later build — controllers older than that build export no zero series and show `adapterPoolHub` only after
its first real decision), so both the raw value (count since the last restart) and `increase()` work. Use the raw value since the restart from
the step above, it covers the whole review window:

**Proof that the baseline arrived** (do this first after every controller rollout, before reading any
zero as "clean"): all three hubs must be present, `adapterPoolHub` included, with the full series set —

```promql
# Expected: adapter 16, operator 8, adapterPoolHub 12 (per cluster, regardless of the number of pods)
count by (octo_hub_name) (
  max by (octo_hub_name, octo_hub_authorization_mode, octo_hub_authorization_outcome, octo_hub_authorization_reason) (
    {otel_metric_name="octo.communication.hub.authorization.decisions"}))
```

On a freshly restarted pod the sum of all series is 0 until the first connection decision. If `adapterPoolHub`
is missing, the cluster still runs a controller without the fix and its `adapterPoolHub` numbers cannot
be used for the Enforce decision.

```promql
# Must be 0 (or empty) on every series for the whole review window (>= 72 h after the restart), per hub
sum by (octo_hub_name, octo_hub_authorization_reason) (
  {otel_metric_name="octo.communication.hub.authorization.decisions",
   octo_hub_authorization_outcome="would_refuse"})

# The gate is alive (allowed > 0 since the restart) and shows the mode in effect. Operator hub (AB#10133): once the
# scope gate passed, the decision (allowed or not_operator_identity) carries the mode of OperatorHubIdentity:Mode,
# so on a cluster with the scope gate in Enforce the operator's allowed series reads log_only until the identity
# check is armed
sum by (octo_hub_name, octo_hub_authorization_mode, octo_hub_authorization_outcome) (
  {otel_metric_name="octo.communication.hub.authorization.decisions"})

# Trend over the window (e.g. a dashboard panel); a controller restart inside the window is handled by increase()
sum by (octo_hub_name, octo_hub_authorization_reason) (
  increase({otel_metric_name="octo.communication.hub.authorization.decisions",
            octo_hub_authorization_outcome="would_refuse"}[72h]))
```

On `octo_hub_name="adapterPoolHub"` `allowed` means "passed the connect gate"; a registration into
another tenant's pool is counted as an additional `tenant_mismatch` decision of the same connection.

Note that long-lived connections are counted once, when they connect: a quiet `increase(allowed[24h])`
on day three is normal, the raw value is the liveness check.

`reason` tells you what kind of work is left: `unauthenticated` (no token — client not configured,
image too old, or not redeployed), `missing_scope` (token without `octo_api` — wrong client setup),
`tenant_mismatch` / `no_tenant_claim` (adapter token of another tenant / minted without
`acr_values`; on `adapterPoolHub` `tenant_mismatch` is a pool member registering into another tenant's pool), `no_route_tenant` (malformed connection). `allowed` with `cross_tenant_client` means
the allow-list was used — every entry there must be intentional.

**Logs — whom to fix.** Every `would_refuse` decision has a warning line on the controller:

```
Adapter connection to /<tenant>/adapterHub <reason> and would be refused when AdapterHubAuthorization:Mode is Enforce: connection '…', service token, client_id '…', token tenant '…', roles '…', scopes '…', route tenant '…', path '…', remote address '…', … (reason code tenant_mismatch)
Operator connection to /operatorHub does not satisfy 'SystemCommunicationApiPolicy' and would be refused when OperatorHubAuthorization:Mode is Enforce: connection '…', unauthenticated (reason code unauthenticated)
```

The caller part names the token kind (`service` without a subject, else `user`), `client_id`, token tenant and
roles, never the `sub`: a person is named by the application client they signed in with. All three go through the
engine's shared rule `RtLoggableCaller` (ASCII letters, digits and `. _ - : @ /`). The client id is strict: only the
claim named exactly `client_id`, exactly one value, nothing outside the allow-list and at most 128 characters - otherwise
the line says `client_id 'none'` (search for `none`, not for a mangled id). In tenant and role names every other
character becomes `_` (at most 128 characters, at most 20 role names, then `+n more`). The operator hub
lines name the identity the same way: `central operator identity (service token, client_id '…', token tenant '…',
roles '…', route '/operatorHub')`.

Dash0 logs: body contains `would be refused when` (structured attribute `HubAuthorizationReason`).
Loki (`/octo-logs`): `{namespace="octo"} |= "would be refused when"`; group by route tenant to get
the list of adapters per tenant. An anonymous line carries no client id — match it to a pod via the
route tenant and the time of the connect (adapter pod start / reconnect), or via the adapter's own
`No Adapter:ClientId` warning.

**Go criteria per hub:** `would_refuse` = 0 over the window, `allowed` > 0, every known consumer
(central operator, dev operator on a test environment, each edge device; each deployed adapter) has an `allowed`
connection or a token-acquired log line in the window.

## 3. Switch one hub on one cluster

1. In `octo-mesh-deployment/clusters/<cluster>/values-octo-mesh.yaml`:

   ```yaml
   services:
     communication:
       hubAuthorization:
         operatorMode: Enforce   # adapterMode stays LogOnly until its own switch
   ```

2. Deploy the core services through the regular CD (`deploy-octo-mesh-core-services-<env>.yml`, or
   `deploy-octo-mesh-core-services.yml` for staging/prod). The controller restarts, so every
   connection is re-evaluated immediately.
3. Verify within 15 minutes:
   - the raw `octo_hub_authorization_outcome="refused"` value stays 0 since the restart (first query above
     with `refused`), and the series for the switched hub now carry `octo_hub_authorization_mode="enforce"`;
   - operator hub: every pool `CommunicationState=Online` (`octo-cli -c GetPools` per tenant, or Studio);
     the test environment: the edge pools too;
   - adapter hub: adapters `Online` + `Configured`, a manual pipeline execution on one adapter per
     tenant succeeds, one `DeployWorkload` round trip works;
   - controller log has no `Refused an operator connection` / `Refused an adapter connection` lines.
4. Note the switch (date, cluster, hub) in the rollout log before moving to the next one.

## 4. Refusals and rollback

**First: who is refused.** Do not switch to `LogOnly` as the first step. A refusal in Enforce is either a probing
or stale client (expected, no action) or a legitimate operator/adapter that is locked out (fix that client). The
refusal log line (`Refused an operator|adapter|pool-member connection ...`) names what can be named
without secrets: the connection id, the reason code, the request path (hub), the remote address (behind the
ingress this is the ingress pod), the whole `X-Forwarded-For` chain (client-controlled; only the right-most
entries were added by your own proxies), the user agent and — for a token that was presented but not accepted
(expired, wrong audience, bad signature) — the **unverified** `client_id` read from the token without validation.
The token itself is never logged. Values the caller controls are quoted with `'` replaced by `"`, control characters removed and capped at 200 characters. Remote addresses are personal data: they live in Dash0 with its 30-day retention; do not copy them into work items. Read it in Dash0 (`getLogRecords`, body contains `Refused`, dataset of the
cluster) and decide:

- `no token presented` from unknown addresses and a browser/scanner user agent: probing, nothing to do. The alert
  rule `OctoMeshHubAuthorizationRefused` only fires for refusals that continue for 10 minutes (at least 4 per 3
  minutes), so a burst does not page.
- `client_id 'octo-communication-operator'` (or an adapter client) or a known pod address: a legitimate client is
  locked out. Fix the cause (credentials in Vault, expired secret, image too old, wrong tenant) and check that the
  client reconnects. Controller versions before the refusal-log change log, for an unauthenticated caller, only the connection id (authenticated callers carry `client_id`, `sub` and scopes): compare the refusal time with the
  operator/adapter logs instead.
- Only when a legitimate fleet is locked out and the cause is not found quickly: roll back, as below.

### Expected noise: refusal bursts right after a controller pod start (AB#9030)

On a controller start the in-cluster operators and adapters reconnect before they hold a token again, and the
hub refuses them in `Enforce` for a short time. This is expected on every rollout and needs no action. The
`OctoMeshHubAuthorizationRefused` alert does not fire on it: the rule is `increase(...[3m]) > 3` held `for: 10m`
(`meshmakers-infrastructure`, `src/infrastructure/ansible/roles/k8s-infrastructure/templates/dash0/octomesh-communication-hub-rules.yaml.j2`,
lines 142-144), and a startup burst is over in under 2 minutes.

| | Startup burst (noise) | Real refusal (act) |
| --- | --- | --- |
| Hub | `/operatorHub` (up to ~66 lines), `/{tenant}/adapterHub` (a dozen or so) | any hub |
| Reason code | `unauthenticated`, mostly `no token presented`; a token of the edge client that is not accepted yet can be part of it (2026-11-29, see below) | `client_not_listed` in the log line (alert label `not_operator_identity`): a token that is not a listed operator client; or a token presented and not accepted |
| Source | `remote address` is an in-cluster pod IP (`10.224.x.x` on staging-1), `x-forwarded-for '<none>'` (lines of the edge client can also arrive via the ingress, see below) | via the ingress: `x-forwarded-for` is set (on staging-1 it still carries only node IPs, so the client IP is lost) |
| `client_id` | none for the no-token lines; the edge client's id can appear (2026-11-29, see below) | named in the line, e.g. `octo-communication-operator-edge`; it counts as real only together with the timing row |
| Timing | the deciding criterion: within the first ~2 minutes after a controller pod start, then gone, never repeats at a steady rate | continues past that window; observed 2026-11-30: lines every 1-5 s for as long as the clients were locked out (the rule itself assumes about 30 s for a single operator) |

A real example: on 2026-11-30 the staging-1 allow list went to `Enforce` listing only the central client; the two
edge devices share the client `octo-communication-operator-edge`, were refused with reason `client_not_listed` for
about 136 minutes (6559 lines, one controller pod) and were let in after the edge client was added to the allow
list (AB#10133). That one fires the alert, rightly.

Describe a startup burst by its timing, not by "no token presented" alone: in the first ~2 minutes after a
controller pod start it is not always unauthenticated. On 2026-11-29 16:56 a burst of 66 lines held 27 in-cluster
lines without a token and 39 lines that came through the ingress with the unverified `client_id`
`octo-communication-operator-edge` (cause not verified). Read such lines as noise only when they stop within
those 2 minutes; if they continue, they are a real refusal.

Tell them apart in Dash0 (dataset = cluster, time range around the alert or the controller start; D0QL on `logs`):

```sql
SELECT time_bucket(timestamp) AS minute,
       regexpExtract(body, 'Refused (an? (?:[a-z-]+ )?connection to /[A-Za-z/{}]*)') AS refusal,
       regexpExtract(body, 'reason (?:code )?([a-z_]+)') AS reason,
       regexpExtract(body, 'client_id ''([^'']*)''') AS client_id,
       if(body LIKE '%x-forwarded-for ''<none>''%', 'no', 'yes') AS via_ingress,
       count() AS lines
FROM logs
WHERE body LIKE '%Refused a%' AND body LIKE '%/operatorHub%'
GROUP BY minute, refusal, reason, client_id, via_ingress
ORDER BY minute DESC LIMIT 20
```

(`/adapterHub`: replace the second filter with `body LIKE '%adapterHub%'`.) The pattern over time decides, not
one column: noise is a few buckets within about 2 minutes of the controller pod start, whatever `client_id` and
`via_ingress` show; a real refusal is the same row in the buckets after that window, up to 10 minutes and more.
The user agent and the full address list are in
the log line itself (`getLogRecords`); remote addresses are personal data, keep them out of work items.

Rollback: set the mode back to `LogOnly` in the same values file and run the same CD pipeline. Refused clients
retry on their own (operator and adapter hub clients reconnect in a loop) and are let in on the next
attempt; a pool or adapter still offline after ~5 minutes: restart that operator / adapter pod.

Faster stop-gap (Breakglass / Semaphore, never by asking for RBAC):
`kubectl -n octo set env deploy/<controller> OCTO_OPERATORHUBAUTHORIZATION__MODE=LogOnly`
(or `OCTO_ADAPTERHUBAUTHORIZATION__MODE`). Always follow up with the values change, or the next
deploy sets `Enforce` again.

## 5. Operator credential rotation

Rotate by client, not by secret: octo-cli has client secret verbs (`CreateApiSecretClient` /
`UpdateApiSecretClient`), but whether a client can hold two valid secrets at once after the OpenIddict
migration is not verified, and a second client works regardless. Create a second client
(`AddClientCredentialsClient -id octo-communication-operator-<n>`, same shape), put its id and secret
into Vault (`: "${SECRET:?SECRET is not set}" && printf '%s' "$SECRET" | vault kv patch secret/meshmakers/<cluster>/octomesh operator_client_id=<id> operator_client_secret=-`
— `-` makes Vault read the secret from standard input, so it stays out of the shell history and the
process list; the `:` check runs before the pipe starts, so an unset or empty `SECRET` never reaches Vault as an empty secret — or `setup-vault-octomesh-secrets.yml`, which preserves the other keys), redeploy the operator (the
chart's checksum annotation restarts the pod), check `Operator access token acquired for client
octo-communication-operator-<n>`, then `DeleteClient` the old one. Deleting the old client before the
new pod is up refuses the operator at its next reconnect once the hub enforces.
