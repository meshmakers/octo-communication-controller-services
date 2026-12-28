---
description: "Helm workload deploy: chart versions, cloud pool deploy tracking, pending-workload reconcile, operator reverse-sync, chart management"
applies_to: "**/Services/Workload*.cs, **/Hubs/OperatorHub*.cs, **/Controllers/WorkloadController.cs, **/DeploymentSite*.cs"
---

### Empty ChartVersion ("use latest")

`WorkloadController.UpdateChartVersion` accepts a blank value as the explicit
opt-in for "deploy the newest chart in the configured Helm repository"; non-empty
values must still parse as SemVer. The audit-event message renders `(latest)` for
the empty sentinel so CI/CD inspection stays readable.

`DeploymentSiteService.EnsureWorkloadIsHelmDeployableAsync` /
`BuildWorkloadDeployedDtoAsync` / `IsWorkloadHelmDeployableAsync` only require
`ChartName` and a linked `HelmRepositoryConfiguration` with a non-empty
`RepositoryUrl` — `ChartVersion` is optional. The `WorkloadDeployedDto` sent to
the operator coalesces a null `ChartVersion` to `""`; the operator's `HelmRunner`
then omits the `--version` argument when blank and helm picks the newest tag in
the repo.

This is the rollout contract for `System.Communication.MainLatest` — dev/test
tenants ship with empty `ChartVersion` and the CD pipeline overwrites it on every
main-CI run. The same path works for any workload whose operator wants to track a
channel instead of pinning a specific version.


### Cloud Pool Deploy Tracking (for the PreDeleteTenant cascade)

The `OperatorConnectionManager` keeps an in-memory map
`tenantId → Set<poolName>` of Cloud pools that have been notified to operators
as deployed but not yet undeployed. `NotifyPoolDeployedAsync` adds an entry,
`NotifyPoolUndeployedAsync` removes one.

`DeploymentSiteService.UndeployAllCloudPoolsAsync` reads from this map (via
`GetDeployedPoolsForTenant`) rather than the tenant repository. Reason:
`TenantManagementConsumer.ConsumeAsync(PreDeleteTenant)` fires in parallel
with `PreUpdatePreDeleteTenantConsumer` (in `octo-common-services`), which
unloads the CK-cache for the tenant. A repository-based lookup races with
that unload and throws `CommunicationRepositoryException: Failed to get
pools` — and the operator is never told to clean up, leaving the
`DeploymentSite` CR and broker secret orphaned in the cluster.

Caveat: the map is process-local, so it survives only as long as the
controller pod. If the controller restarts between deploy and tenant delete,
the cascade has nothing to undeploy. Restart-survival is closed by the
operator-side reverse-sync (see "Operator Reverse-Sync" below) — a Cloud
operator reconnecting after either pod's restart calls
`ReportDeployedStateAsync` with the set of pools / workloads it currently
manages, and the controller rebuilds the tracking through
`TrackDeployedPool` / `TrackDeployedWorkload`.

Tests:
- `Hubs/OperatorConnectionManagerTests` — tracking add/remove, tenant
  isolation, bucket cleanup when empty.
- `Services/PoolServiceTests/UndeployAllCloudPoolsAsyncTests` — including a
  regression test that pins `ICommunicationRepository.GetDeploymentSitesAsync` is
  never called from this path.

### Helm Workload Deploy (Phase 2)

The Communication Operator no longer deploys Adapter pods directly — it
runs `helm upgrade --install` for every Adapter and Application managed
by a Cloud pool. CK model (3.15.0) provides the type hierarchy:
`DeployableEntity → DeployableWorkload → Adapter | Application`.

**`IWorkloadEncryptionService`** (`Services/WorkloadEncryptionService.cs`)
provides AES-256-GCM encryption with a single instance-wide
`InstanceSecretKey` configured via
`OCTO_COMMUNICATIONCONTROLLER__INSTANCESECRETKEY` (Base64-encoded
32-byte key). Ciphertext is `enc:v1:<base64(nonce||tag||ciphertext)>` —
`Decrypt` is a no-op when no sentinel is present, so a single CK
attribute can carry either a plaintext or an encrypted value. This same
service is also used for `HelmRepositoryConfiguration.Password` and any
future at-rest-encrypted attribute. This is the legacy `enc:v1` form: current `Secret` attributes are stored as
key-ring envelopes (`enc:v2`) and need the key-ring configuration; without a key ring such a value is shipped as
`null` (`docs/concepts/secret-attributes.md`).

**`DeploymentSiteService.DeployPoolAsync`** (Cloud pools) now:
1. Sets `DeploymentState = Deployed` on the pool.
2. Notifies the operator via `IOperatorConnectionManager.NotifyPoolDeployedAsync`.
3. Enumerates the pool's managed workloads through
   `ICommunicationRepository.GetWorkloadsForPoolAsync` (polymorphic load of
   `RtDeployableWorkload` via the `Manages` inbound association).
4. For each workload: resolves its `HelmRepositoryConfiguration` via
   `GetHelmRepositoryForWorkloadAsync`, decrypts secret-flagged
   `ValueOverride.Value` entries and the repository password, then fires
   `NotifyWorkloadDeployedAsync` with the assembled `WorkloadDeployedDto`.
   The workload's `ReceivesClusterSecrets` attribute (inherited from
   `RtDeployableWorkload`, so both Adapters and Applications carry it)
   is copied onto the DTO so the operator can decide whether to inject
   cluster credentials (MongoDB, CrateDB passwords) as secret-flagged
   value overrides at deploy time. The attribute defaults to false; the
   operator's secret-injection path runs only when set explicitly. The
   RabbitMQ broker password is NOT gated by this flag — it is injected
   unconditionally because every workload needs the controller-to-workload
   command bus.
   A workload with a `ConfigFile` (System.Communication 4.30.0) additionally
   gets its config file rendered from its config entity, as the non-secret
   overrides `configFile.name` / `configFile.content`, and the projected
   SECRET attributes as secret overrides `secretEnv.<Name>` /
   `secretFiles.<Name>`; a file that cannot be rendered refuses the deploy
   before the operator is told and sets the workload to `Error`. See
   *Workload config file rendered from a mesh entity* in
   `docs/workload-template-resolution.md`.

**`DeploymentSiteService.UndeployPoolAsync`** mirrors deploy but in reverse order:
workloads first (so the operator can `helm uninstall` while the pool
namespace still exists), then the pool itself.

**Tenant-delete cascade** (`UndeployAllCloudPoolsAsync`) reads tracked
workloads from `OperatorConnectionManager.GetDeployedWorkloadsForTenant`
and fires `NotifyWorkloadUndeployedAsync` for each, then notifies the
pool undeploys — same in-memory-tracking pattern as for pools, same
rationale (avoids racing with `PreUpdatePreDeleteTenantConsumer`'s
cache unload).

**`OperatorConnectionManager`** carries the workload tracking table:
`tenantId → Map<{poolName}|{workloadName}, WorkloadUndeployedDto>`.
`NotifyWorkloadDeployedAsync` adds, `NotifyWorkloadUndeployedAsync`
removes. Restart-survival is closed by the operator-side reverse-sync
(see "Operator Reverse-Sync" below) — a Cloud operator reconnecting
after either pod's restart calls `ReportDeployedStateAsync`, which
restores both `DeploymentState=Deployed` and the per-tenant tracking
maps so the `PreDeleteTenant` cascade still has the entries it needs.

**Public ingress per workload.** `RtDeployableWorkload` carries two
typed attributes on the base type so Adapter and Application share them:
`IngressEnabled` (bool, default false) and `Hostname` (optional string).
`BuildWorkloadDeployedDtoAsync` copies them onto `WorkloadDeployedDto`
(normalising blank Hostname to null). `EnsureWorkloadIsHelmDeployableAsync`
rejects `IngressEnabled=true` + empty Hostname at Deploy time
(`DeploymentSiteServiceException.WorkloadIngressEnabledButHostnameEmpty`) — the chart
templates build host rules from `publicUri`, and an empty host would fail
k8s admission mid-helm-rollout. The operator's
`WorkloadContextValuesBuilder` then projects `ingress.enabled=true` plus
top-level `publicUri=https://<Hostname>` only when both conditions hold,
layering on top of the cluster-wide `ingress.*` defaults (className,
cert-manager cluster-issuer, TLS) from operator config; those defaults
are not overridable per workload by design. The chart's
`templates/ingress.yaml` builds the tenant-scoped path (`/{tenantId}`) for
adapter charts itself, so the operator only needs to supply hostname +
enabled — no chart change required.

**A public hostname belongs to one tenant.** `WorkloadHostnameClaimGuard` runs in
`EnsureWorkloadIsHelmDeployableAsync`, so at every deploy, explicit or reconciliation, before anything reaches the
operator. It reads every public host the workload's release can serve: `Hostname` (with `IngressEnabled`), and the
hosts its values set, `publicUri` and every key under `ingress` whose name contains "host", in `ValuesYaml` and in
`Values` overrides (both rank above the operator's context values), **at any depth** (AB#11834): `ai.publicUri`,
`mcp.ingress.tlsExtra[].hosts`, `services.<key>.publicUri` count as well as the top-level keys. `publicUri` must be exactly `https://<host>`
(optionally a trailing slash), because the charts derive the Ingress host with `replace "https://" "" | trimSuffix "/"`.
A bare host without a scheme (`accounting.example.com`: at least two labels, no path, port, userinfo, query or other
scheme) is read as `https://<host>` for the check only - the charts render it as the same Ingress host - and goes
through exactly the same rules below; once the deploy is allowed the guard logs a warning naming tenant and workload,
and the value handed to Helm stays as written (an app blueprint seeds such a value). Any other scheme, `http://`
included, is refused.
Hostnames are compared normalised (trimmed, no trailing dot, IDN as punycode, lower case). The deploy is refused
(`DeploymentSiteServiceException.WorkloadHostnameNotOwned`) when:
- a host is `data-<t>.<platform domain>` (a domain configured under `Domains`) and the tenant is not `<t>`: the
  System.Ai.Starter OIDC client `octo-data-app` of tenant `<t>` trusts that host, served or not. Other domains (a
  customer's own) are not reserved, and another tenant's claim on a host reserved for the deploying tenant counts for
  nothing;
- a workload of another tenant that is not Undeployed or Disabled (`ActiveDeployment.IsActive`: Deployed, Pending, Error
  - a failed upgrade may still serve its release) serves the host. The only exemptions are the shared adapter
  hosts, reserved for Adapters (not pools, not applications) that several tenants share, one `/<tenantId>` path
  each: the platform adapter host `adapter.<platform domain>` and the per-adapter-type hosts
  `adapter-<type>.<platform domain>` (`adapter-finapi`, `adapter-eda`; exactly one label after `adapter-`, directly
  under a configured domain - not a customer's domain, not a sub-domain). Another tenant's non-adapter claim there
  counts for nothing, so a written state cannot take such a host from the adapters of every tenant. No creation time decides (a tenant can write it): an Undeployed claim holds
  nothing, and the first tenant to deploy a free host keeps it;
- a host does not normalise, `publicUri` is neither `https://<host>` nor a bare host, a host-bearing override is secret, or the
  `ValuesYaml` cannot be read or uses anchors, aliases or merge keys (Helm resolves them, this reader would not), or
  any explicit YAML tag (`!!binary`, `!!str`, `!`, a custom or `%TAG` handle: Helm decodes a `!!binary` key or host,
  this reader would read the base64 text; AB#10485, AB#11833), or its `ingress` section is nested deeper than the
  reader follows;
- an ingress annotation would add hosts or server configuration (`server-alias`, any `*-snippet`), in `Values` or
  `ValuesYaml`;
- a Traefik router annotation (`traefik.ingress.kubernetes.io/router.*`) is not one of `router.entrypoints`,
  `router.tls`, `router.tls.certresolver` or `router.tls.options` (AB#10485): `router.priority` would lift the
  workload's router above the platform's routers, `router.rule`, `router.tls.domains.*` and `router.middlewares` would
  add hosts or rewrite them. `ValuesYaml` is read for such keys as a whole, not only its `ingress` section, because a
  chart may take Ingress annotations from any key. (A `Values` override path cannot produce such a key, because the
  operator splits it on every `.`; it is refused there all the same.);
- a `publicUri` or ingress host override, or a `publicUri` or ingress host in `ValuesYaml`, is empty, whitespace or a
  YAML null spelling (`null` in any case, `~`, quoted or not), or an `ingress` `hosts` item is a mapping without a
  host key (AB#10485): each would render a host-less Ingress rule, which Traefik serves for every host. This holds
  whether or not `IngressEnabled` is set, because the values may switch the Ingress on. The scan for Traefik router
  keys fails closed past 32 levels of nesting;
- another tenant's workloads cannot be read right now;
- the host is a shared adapter host (`adapter.<platform domain>` or `adapter-<type>.<platform domain>`) and the
  workload is no Adapter (also while no adapter serves it yet), or an Adapter there sets its own ingress path or
  `tenantId` in its values (the `/<tenantId>` path is what tells the
  tenants on that host apart);
- a host value has a placeholder that does not resolve, a host override holds a value that is not text, or the
  `ValuesYaml` is longer than 64 KiB or nested deeper than 32 levels (the guard reads every tenant's stored values at
  each deploy, so their size is bounded before parsing; another tenant's unreadable values never abort the check).
A `Values` override counts as a host when the last segment of its path, split on every `.` as the operator does,
contains "host" (`ingress.hostname`, `ingress.hosts[0]`), not a path or pathType below it. An unreadable `ValuesYaml`
of another tenant's workload keeps that workload's `Hostname` and `Values` claims. A refused Traefik router key, a
refused ingress annotation, an empty or null host, a hosts item without a host or a routing key outside the ingress
section in another tenant's readable `ValuesYaml` refuses only that tenant's own
deploy: every other host its `ValuesYaml` sets still counts as its claim.

Also refused (AB#10485, fail closed):
- a `hosts` item under `ingress` without a key that is exactly `host` (ordinal, lower case, no blanks) set to a
  hostname: `{hostname: x}`, `{Host: x}`, `{" host": x}`, `{host: {}}`, `{host: []}` and `{host: [x]}` are refused,
  because a chart that reads `.host` or guards with `if .host` renders a host-less rule for them; `ingress.hosts` (and
  `tls[].hosts`) in mapping form (`hosts: {shop.example.test: {paths: [/]}}`, override
  `ingress.hosts.<host>.paths[0]`) is refused for the same reason, its keys still count as the workload's claims;
- a key the check reads spelt another way than Helm reads it (Helm keys are case-sensitive; AB#11834, review app on
  fbcdb0fb): `publicUri`, `ingress`, `redirectHosts`, `tenants`, `previewIngress` anywhere, `host`, `hosts`, `tls`,
  `enabled` inside an ingress section and `id` inside a `tenants` entry, in another case or with blanks around it
  (`Host`, `PublicUri`, `Id`, `"id "`), in `ValuesYaml` and in `Values` paths; two keys of one mapping that differ
  only in case or blanks (`{Id: own, id: acme}`: the check reads one, the chart the other); and a merge key segment
  `<<` in a `Values` path. The check still reads such keys case-insensitively, so their hosts keep counting as
  claims;
- values that switch an Ingress on while that section has no host of its own: `<section>.ingress.enabled`
  (`ingress.enabled`, `ai.ingress.enabled`, ...) in `ValuesYaml` with anything but a plain false exactly as Helm's
  YAML parser (go-yaml v2) spells it (`false`, `False`, `FALSE`, `no`, `No`, `NO`, `off`, `Off`, `OFF`, `n`, `N`),
  `0` or null (`~`, `null`, `Null`, `NULL`, empty) - a case variant such as `fAlse` is a non-empty string, which a
  chart takes as true - or a `Values` override `<section>.ingress.enabled` with any value but a stored boolean false
  (the operator writes text overrides quoted), while neither `<section>.publicUri` nor a host under
  `<section>.ingress` is set (for the top level also `Hostname` with `IngressEnabled`). A top-level host does not
  count for `ai.ingress`: the chart renders `ai.publicUri`. The chart would render its default host or a host-less
  rule;
- a `redirectHosts` entry that is no bare host (meshmakers-website renders one Ingress rule per entry, AB#8193): the
  bare hosts of a `redirectHosts` list, in `ValuesYaml` at any depth and as a non-secret `Values` override, are read
  as the workload's claims and go through the rules above (another tenant's host or a host reserved for another
  tenant is refused, the owner's own hosts pass); a scalar, a mapping, a URL, a port, a path, a wildcard, a
  single-label name or a secret override is refused, and under a Tailscale section the key stays refused (AB#11834,
  re-scan comment 6803028);
- host sources the check does not read (AB#11834), in `ValuesYaml` at any depth and in `Values` paths:
  `previewIngress` (octo-mesh-ai renders `<worker.tenants[].id>.<worker.previewIngress.domain>`), any host key in a
  Tailscale section or named after it (`tailscale.hostname`, `tailscale.hostnamePattern`, `tailscaleHostname`), and
  any other key whose name contains "host" or "domain" (`customHost`, `serviceDefaults.domain`, `domains`) holding a
  value that may be a served host. Not refused: bools, numbers and nulls (`hostNetwork: false`, `hostPort: 8080`),
  `hostAliases`, and cluster-internal names (a single label, an IP address, a name under `.svc`, `.cluster.local`,
  `.local` or `.internal`, also as a URL or with a port), such as `database.host: mongo.octo.svc`;
- any other value, at any depth below a key the check does not read as a host (`fqdn`, `app.publicUrl`, `routes[0]`),
  that names a public host or URL (value detection, AB#11834): a `<scheme>://[user@]<host>[:port][/...]` or a bare
  `<host>[:port][/...]` whose host is a DNS name of two or more labels with an alphabetic top-level label. Allowed are
  the hosts the workload claims itself (`Hostname`, `publicUri`, ingress hosts), its own `data-<tenant>` and
  `<tenant>-adapter` hosts, the hosts of the configured service URLs (`ServiceUrls`, `{{service.*}}`), the shared
  hosts of the cluster scans under a configured platform domain: `adapter`, `adapter-<type>`, `assets`, `connect`,
  `bots`, `communication`, `reporting`, `platform`, `studio`, `ai`, `mcp`, `energy` and `energy-*`; and
  `www.meshmakers.io`. An `energy`/`energy-*` host passes by value only while no workload of another tenant serves
  it. `{{domain.*}}`/`{{context.*}}` placeholders are resolved first, a chart-side `{tenant}` is read as the
  deploying tenant. Secret overrides are read too; their refusal and its log line name the override path only, never the value or any part of it, its host included (also for an `energy-*` host another tenant serves, T38). Not read: the subtrees
  of `image`, `images`, `repository`, `registry`, `tag`, `digest`, `version`, `appVersion`, `pullPolicy`,
  `imagePullSecrets` and keys containing `email` or ending in `path`, `file` or `files`, and the keys of an ingress
  section that contain no "host" (`ingress.domain`); not hosts: text with blanks, e-mail addresses, absolute paths, IP
  addresses, bare file names (`settings.json`) and cluster-internal names. A protocol-relative `//<host>[/...]`
  (also `\\<host>` and `/\<host>`) is read as that host. A value is split on `,` and `;` (blanks trimmed) and every
  part is read; a list part without blanks that may be a served host but is no readable host fails closed. A mapping
  key that is a host or URL (`sites: {shop.example.test: ...}`, `"https://shop.example.test": x`, also with escaped
  dots in an override path, `config.shop\.example\.test`) is read like a value at every depth; under an `ingress`
  section such a key (`ingress.hosts: {shop.example.test: {paths: [/]}}`) is a host the workload claims (and the
  mapping form is refused, see above). Keys with
  another slash (annotation and label names such as `cert-manager.io/cluster-issuer`) are no hosts;
- a `tenants` list (`worker.tenants[]`) or map (`worker.tenants: {x: {id: acme}}`, which a chart's `range` reads like
  a list) with an entry whose `id` is not the deploying tenant (under `worker` also an entry without an `id`), and a
  `Values` override naming another tenant in any form the operator writes: `...tenants[n].id`, `...tenants.<key>.id`
  (the operator splits the path on every dot and builds the map) and `...tenants.id`;
- ingress-nginx `server-alias` and `*-snippet` keys at any depth (also under `worker.previewIngress.extraAnnotations`
  or `podAnnotations`), and refused Traefik router keys in any `<section>.ingress` override path;
- routes outside the ingress section, whose hosts the check does not read: a top-level `ValuesYaml` key or the first
  segment of a `Values` path among `extraObjects`, `extraManifests`, `extraDeploy`, `extraResources`,
  `extraTemplates`, `extraList`, `httpRoute(s)`, `grpcRoute(s)`, `tlsRoute(s)`, `tcpRoute(s)`, `gateway(s)`,
  `ingressRoute(s)`, `route(s)`, `virtualService(s)` (any case); a `hostnames` key or path segment anywhere (except
  below `hostAliases`, which are pod `/etc/hosts` entries); a mapping whose `kind` is a routing kind (`Ingress`,
  `IngressRoute`, `IngressRouteTCP`, `IngressRouteUDP`, `HTTPRoute`, `GRPCRoute`, `TLSRoute`, `TCPRoute`, `UDPRoute`,
  `Gateway`, `ListenerSet`, `VirtualService`, `Route`, any case); and a text value or override value that embeds such
  a `kind:` line (a chart may render it with `tpl`);
- every explicit YAML tag in `ValuesYaml`, `!!str` included (stricter than the allow-list rules below, which accept a
  string tag).

Which chart an
Adapter on a shared adapter host (`adapter.<platform domain>` or `adapter-<type>.<platform domain>`) uses. A platform chart that renders `path: /` (e.g. `octo-mesh-demo-app`,
`octo-mesh-schema-provider`) on an `RtAdapter` would answer for the whole host; the chart choice belongs to the
workload allow-list below.
A refusal never changes the workload's state: an Error written there would make the refused claim active and let a
refused squatter block the real owner. Messages never name the other tenant. The activator's `WorkloadHostnameIndex`
applies the same rules to routing (`Hostname` only): normalised keys, no route for a reserved host of another tenant,
and on a host several tenants claim only active claims count: on a shared adapter host only active adapters count
(another tenant's application there cannot stop them, and a non-adapter is not routed there), otherwise
the one tenant with an active workload is routed, nobody while several are.

Limits: entity writes (create and update of `Hostname` and values) go through the asset repository, which the
controller does not see; deploy, reconcile and routing are where a host takes effect. A conflicting release that was
deployed before this check existed keeps its Ingress until it is undeployed (reconcile re-dispatches only Pending
workloads); AB#10305 lists such hosts on every cluster. `DeploymentState` is a tenant-writable attribute: a tenant that
marks its own entity active on another tenant's host can block that tenant's next deploy and its activator route
(denial of service, not a takeover; reserved data hosts and shared adapter hosts are not affected). An application or
pool deployed on an `adapter-<type>.<platform domain>` host before these hosts were reserved keeps its Ingress, but
it is no longer routed by the activator and its next deploy is refused; move it to another host. **Not covered at all:** a chart that builds
an Ingress host from parts none of which is a public host on its own (a single label plus a domain from its own
defaults), from a value under a skipped key (`image`, `*path`, ...), from a non-host key of an ingress section
(`ingress.domain`) or from a blank-separated list, or from a secret override that is no text, in particular a chart
from a Helm repository the tenant registered itself (`RepositoryUrl` comes from the tenant's own entity, no allow list). Such a chart can serve
any host; this guard does not see it. The workload allow-list below keeps such a repository out once it runs
in `Enforce`; the read-only list of shared hosts only finds such conflicts afterwards.
The reservation of `data-<t>` covers only the domains configured under `Domains`; a cluster without them reserves
nothing. The guard reads the tenants the adapter cache has loaded, and the check and the Pending write are not atomic:
two tenants racing for one free, non-reserved host can both pass.

**Workload allow-list.** A tenant that may write a workload chooses its chart repository
(its own `HelmRepositoryConfiguration`), its values and `ReceivesClusterSecrets`. Without a server-side limit it could
make the shared operator deploy any image or chart and hand it the broker password and, with the flag, the cluster's
shared data-store credentials. So `DeployWorkloadAsync` checks the final deploy event, exactly as the operator would
receive it, right before `NotifyWorkloadDeployedAsync` - on every dispatch: Deploy-1, the REST deploy, the starter and
the pending re-dispatch on site registration. The lists are controller configuration (section `WorkloadAllowList`,
helm values `services.communication.workloadAllowList` of the `octo-mesh` chart), never tenant data, so a tenant's own
repository entity cannot widen them:

- `HelmRepositories`: the resolved repository URL (explicit `HelmRepository` association or purpose fallback) must be
  listed. Compared normalised: scheme and host lower case, default port and trailing slashes dropped, dot segments
  resolved. A URL with user info, a query or a fragment never matches; messages never echo user info.
- `ImageRegistries`: every image identity in the tenant layers (`ValuesYaml`, then `Values[]` set at their dotted paths
  the way the operator sets them) must lie under an entry (a registry, or a registry/namespace prefix, on segment
  boundaries; `docker.io/meshmakers` admits `docker.io/meshmakers/x`, not `docker.io/meshmakers-evil/x`). Read as an
  image: a text under a key `image`, `images` or ending in `Image` (a full reference); a mapping under such a key, whose
  `repository` / `repo` is judged alone and composed with every `*registry` key (the chart decides which key it
  reads, so a registry key can be a decoy); a map or list of such mappings, or a map of image texts under `images`;
  a text under `registry`, `privateRegistry` or `*imageRegistry` anywhere else (it must be a whole allowed
  registry). A reference without a registry counts as Docker Hub (`docker.io/...`), whatever registry the operator
  projects. A YAML null (`~`, `null`) counts as `""`, as Helm deletes such a key. A tag or digest alone changes no
  identity; only `pullSecrets`, `imagePullSecrets`, `pullPolicy` and `imagePullPolicy` keys are skipped. Refused as
  unreadable (fail closed): a secret override on an image path, an empty registry key without a repository (it clears
  the cluster's registry), a registry value that is no registry host or a boolean or number for Helm (`false`, `0e0`; a chart would skip it), a `ValuesYaml` above 64 KiB, deeper than 32 levels, with more than one document, duplicate
  keys, anchors, aliases, merge keys or explicit tags other than a string tag (Helm decodes `!!binary` keys), or one
  that cannot be parsed.
- `ClusterSecretCharts`: `ReceivesClusterSecrets = true` only for a listed (repository URL, chart name) pair; adapter
  pools and agent hosts stay forced to `false`, whatever the entity says, so their deploys follow the mode.

**A deploy with `ReceivesClusterSecrets` is held to all three rules in every mode, `Audit` included.** The flag hands
the workload the cluster's shared MongoDB and CrateDB credentials and its secret key ring. A tenant writer
(`TenantManagement`, `CommunicationManagement`, `WorkloadDeployment`) sets the flag, the chart and the values through
the API, so only the platform administrator's lists decide which repository, chart and images the flag hands them to: a
listed chart with an image from an unlisted registry is refused as well. A deploy without the flag follows the mode; the
rule covers the flag only, see **Not covered** below. The
cluster-secret refusal names the rule, the chart and the Helm value to list it under:
  `WorkloadAllowList:ClusterSecretCharts: 'ReceivesClusterSecrets' is set, but the chart '<chart>' of '<repository>'
  may not receive the cluster's shared data-store credentials; list the pair under
  services.communication.workloadAllowList.clusterSecretCharts`.

**Before a controller with this rule reaches a cluster**, list every workload that legitimately receives the
credentials in all three lists of that cluster: its repository URL in `helmRepositories`, the registries of its images
in `imageRegistries` and its (repository URL, chart name) pair in `clusterSecretCharts`, at least the platform's own
adapters, `octo-mesh-adapter` (the Mesh Adapter
every tenant gets from System.Communication) and `octo-eda-adapter` (the EDA integration adapter), each
with the repository URL its workloads resolve to: `https://meshmakers.github.io/charts` on a cluster with the release
blueprints, `https://meshmakers.github.io/helm-chart-build` on a cluster with the main-latest blueprints (the URL of
the tenants' `HelmRepositoryConfiguration` with purpose `Adapters`, or of an explicitly linked one). Without the entry their next
deploy, also the reconciliation after a controller restart, is refused; the release that runs keeps running.

**After the upgrade**, a release that received the credentials without being listed keeps running and keeps them, and a
release that is never deployed again is never checked. A platform administrator finds them in these steps:

1. **Releases that hold the credentials now**, in every cluster an operator deploys to. The operator's Secret of a
   release has one of these keys only when the release received them (or sets a value of that name itself). The command
   prints tenant, workload rtId, namespace, Secret and key names, never values:

   ```bash
   kubectl get secrets --all-namespaces -l octo-mesh.meshmakers.io/managed-by=communication-operator \
     -o go-template='{{range .items}}{{$meta := .metadata}}{{range $key, $ignored := .data}}{{index $meta.labels "octo-mesh.meshmakers.io/tenant"}} {{index $meta.labels "octo-mesh.meshmakers.io/workload-rt-id"}} {{$meta.namespace}} {{$meta.name}} {{$key}}{{"\n"}}{{end}}{{end}}' \
     | grep -E ' secrets\.(databaseUser|databaseAdmin|streamDataPassword|secretEncryption\..+)$'
   ```

   This also finds a release whose flag was switched off, or whose workload was changed or deleted, after its deploy. It
   covers present releases only: one that was removed, or deployed again without the flag, has no such key any more.
2. **Every tenant**: the union of `octo-cli -c GetTenants --all` (returns at most 100 tenants, without a notice) and
   `octo-cli -c GetTenants -r`, both in the context of the system tenant, plus the system tenant itself.
3. **Workloads with the flag**: this query against the GraphQL endpoint of each tenant, also for workloads that are
   undeployed or archived; page on while `hasNextPage` is true. A tenant that cannot be read stays open on the list.

   ```graphql
   query ClusterSecretWorkloads($after: String) {
     runtime {
       systemCommunicationDeployableWorkload(
         first: 100
         after: $after
         options: { includeArchivedEntities: true }
         fieldFilter: [{ attributePath: "receivesClusterSecrets", operator: EQUALS, comparisonValue: true }]
       ) {
         pageInfo { hasNextPage endCursor }
         items { rtId ckTypeId name deploymentState chartName valuesYaml values { path isSecret } }
       }
     }
   }
   ```

   Adapter pools and agent hosts never received the credentials, whatever their flag says.
4. **Compare** every release and workload found with the three lists. For a running release `helm list` shows the chart
   and `helm get manifest <release> -n <namespace> | grep 'image:'` the images (print only these lines, a manifest can
   hold secret values). Neither shows the repository: take it from the workload's `HelmRepositoryConfiguration`, and
   count a release whose repository is unclear as outside the lists.
5. **The platform's own release that was only missing in the lists** (its repository, chart and images are the
   platform's): add it to the lists. Nothing to undeploy or to rotate.
6. **Every other release outside the lists**: undeploy it, or correct it to a listed chart and image and deploy it again.
   Use `helm uninstall` when its workload is gone or the controller refuses the undeploy, and confirm with `helm list`
   that the release is gone. Then rotate the cluster's MongoDB and CrateDB credentials and the secret key ring, also
   when the release was already undeployed: it could read them while it ran.

The controller log is only a second source: warnings
`Workload allow-list (<mode>): workload '<name>' (<rtId>) refused - WorkloadAllowList:...` of workloads with the flag
(and, from before the upgrade, `would be refused in Enforce`) name releases to check, but a release that was not
deployed since the allow-list exists, or whose log has rotated, has none.

`Mode` is `Audit` only while it is unset; any other value than `Audit` or `Enforce` (a typo, `""`, `0`, `false`)
stops the controller at start with a configuration error, and the guard enforces any mode other than `Audit`. In
`Audit` a deploy without `ReceivesClusterSecrets` is not refused, every such deploy an enforcing controller would
refuse is logged as a warning
`Workload allow-list (Audit): workload '<name>' (<rtId>) would be refused in Enforce - <rule>: <detail>`. That log is
the inventory a cluster's lists are built from. The setting that turns them into refusals is
`services.communication.workloadAllowList.mode: Enforce` (environment variable `OCTO_WORKLOADALLOWLIST__MODE=Enforce`).
`Enforce` refuses with an error naming the rule
(`WorkloadAllowList:HelmRepositories`, `:ImageRegistries`, `:ClusterSecretCharts`); nothing reaches the operator and,
as with the hostname guard, the workload's state is not changed (the release that runs keeps running). An empty list
in `Enforce` refuses everything of its kind; the chart refuses `Enforce` without a Helm repository. Environment
variables: `OCTO_WORKLOADALLOWLIST__MODE`, `__HELMREPOSITORIES__<i>`, `__IMAGEREGISTRIES__<i>`,
`__CLUSTERSECRETCHARTS__<i>__REPOSITORYURL` / `__CHARTNAME`.

Switch per cluster, in `octo-mesh-deployment/clusters/<cluster>/values-octo-mesh.yaml`, then the cluster's CD run:

```yaml
services:
  communication:
    workloadAllowList:
      mode: Audit            # Enforce once a week of audit logs is clean; roll back = Audit + CD run
      helmRepositories:
        - https://meshmakers.github.io/charts
        - https://meshmakers.github.io/apps
      imageRegistries:
        - docker.io/meshmakers
      clusterSecretCharts:   # enforced in every mode
        - repositoryUrl: https://meshmakers.github.io/charts
          chartName: octo-mesh-adapter
        - repositoryUrl: https://meshmakers.github.io/charts
          chartName: octo-eda-adapter
        - repositoryUrl: https://meshmakers.github.io/apps
          chartName: some-app
```

**Not covered:** images a chart renders from its own defaults or templates, image keys under other names, and objects a
chart renders into another namespace or at cluster scope. Those need the operator's second gate (it checks the manifest
of a dry run before `helm upgrade`), which refuses only in `Enforce` and only logs in `Audit`, also for a deploy with
`ReceivesClusterSecrets`. Nor does the controller check, in any mode, which Kubernetes Secrets a workload's pod references;
closing that takes an operator whose Secret-reference check covers every workload kind, not only agent hosts. Applying
the list also to edge deployment sites is deliberate (one rule set per
controller); an edge cluster's repositories go on the list of the controller that serves it.

**Workload event routing.** `NotifyWorkloadDeployedAsync` and
`NotifyWorkloadUndeployedAsync` route only to the SignalR connection(s)
that have registered the target `(tenantId, poolName)` via
`RegisterPoolForConnection` — looked up through the
`GetConnectionsForPool` helper. Pool-level events (`DeploymentSiteDeployedAsync`,
`PreUpdateTenantAsync`) still broadcast to every connected operator,
because the central operator with `AutoManagePools=true` decides
whether to create CRs based on the broadcast; edge operators just
ignore it. Workload events used to broadcast too — that meant a
central operator and an edge operator connected to the same controller
both received every workload-deploy event. The central operator would
happily helm-install the chart into its own namespace and report
success, overwriting the edge operator's `success=false` on the runtime
entity, leaving a stray release on the wrong cluster while the Studio
showed `DeploymentState=Deployed`. The routing fix scopes workload
events to the one operator that actually owns the target pool.

**Pending workload notifications.** When `GetConnectionsForPool`
returns no owner, the workload deploy/undeploy notification is **queued**,
not dropped. Dropping it caused the production incident where an undeploy fired
while the pool was transiently orphaned (the operator's `RegisterDeploymentSiteAsync`
had been rejected during a parallel-startup CkCache race and the operator
never retried — fixed operator-side by its registration retry loop): the
helm release kept running forever while the entity said Undeployed.
`OperatorConnectionManager` keeps a per-`(tenant, poolRtId)` map, last-wins
per workload rtId — an undeploy queued after a deploy of the same workload
supersedes it (and vice versa), so a stale deploy can never resurrect a
release. `OperatorHub.RegisterDeploymentSiteAsync` calls
`FlushPendingWorkloadNotificationsAsync` right after the pool's state write
succeeds; a replay whose send fails is re-queued for the pool's next
registration. The queue is in-memory like the rest of the tracking maps —
a controller restart clears it, and the operator reverse-sync plus the next
user-triggered deploy/undeploy re-establish state. Note the tracking maps
(`_deployedWorkloadsByTenant` etc.) are updated before routing, so the
tenant-delete cascade sees consistent state whether or not the notification
was queued. Tests: `Hubs/OperatorConnectionManagerTests` (pending-queue
section).

**Workload kinds per operator.** Every `DeployableWorkload` subtype maps to its own wire kind in
`WorkloadWireMapping` (Adapter, Application, AdapterPool, AgentHost); a subtype without one is refused, never sent as an
Adapter. An operator declares the kinds it deploys with `IOperatorHub.DeclareSupportedWorkloadTypesAsync` right after
`RegisterOperatorAsync`; `OperatorConnectionManager` keeps the list per connection, and a connection that never declared
counts as Adapter, Application and AdapterPool only (an older operator would deploy a later kind under a default, an
agent host as an adapter). `DeployWorkloadAsync` asks `GetWorkloadTypeRefusal` after it has read the workload and its
site and checked the Helm fields (`EnsureWorkloadIsHelmDeployableAsync`), and before any provisioning, allow-list check,
client rotation or send: when an operator owns the site and none of its owners declared the kind, the deploy is refused
with a message
(`WorkloadKindNotSupportedBySite`); an explicit deploy leaves the state alone, a reconciliation writes Error with the
message. A site without an operator queues the deploy as before; `FlushPendingWorkloadNotificationsAsync` does not
replay a queued deploy of an undeclared kind, and the pending-workload reconcile of the same registration then refuses
it with the message. `NotifyWorkloadDeployedAsync` skips undeclared owners as a second gate. An agent host never
receives `ReceivesClusterSecrets` (forced off like for an adapter pool; the operator gives it only the trust anchor).
Tests: `Hubs/OperatorConnectionManagerTests` (workload kinds section), `Services/WorkloadWireMappingTests`.

**Agent host host client (AB#11118).** An `AgentHostWorkload` runs only with its own host client
`octo-agent-host-workload-<rtId>` (client_credentials, scope `octo_agent_host` only, role `AgentSessionReporter`, nobody
may act as it), written over the identity bus by `AgentHostClientProvisioningService`. The scope `octo_agent_host`
(AB#11225, System.Identity.Bootstrap 1.17.0, on the octoAPI resource only) opens nothing but the host channel of the AI
service (heartbeat, session reports, commands and inbox); the asset repository, MCP, this controller (read and write
endpoints, in every mode of both gates) and every other AI service route refuse it. Before AB#11225 the client got
`octo_api`; its secret lives on customer or edge machines, so that opened every scope-only API of the tenant. The plaintext secret crosses two hops: the
identity command bus (`CreateIdentityDataCommandRequest` over RabbitMQ to the identity service, which stores only its
hash) and the deploy event to the operator (below), which keeps it only in the release's Kubernetes Secret.

- *Deploy* (explicit and reconciliation): the client gets a new secret on every dispatch, but only after every
  controller-side check that can refuse it (Helm fields, workload kind, allow-list, the role prerequisite below). A
  controller-side refusal keeps the running secret. An operator-side refusal after the rotation (its own allow-list,
  the Helm repository, the dry-run, a failed `helm upgrade`) breaks the running pod until the next successful deploy:
  the controller has already replaced the secret the pod holds. The same holds when the identity service writes the
  client but cannot assign the role (`SuccessIdentityDataSeedPending`, the deploy is refused and the new secret is
  dropped) and when the client id cannot be written on the entity after the rotation (refused like the others).
  Keeping the old secret valid until the operator reports success needs a second secret slot in identity and is out of
  scope (known limitation below).
- *One operation per workload*: deploy, undeploy and the chart version write (`DeployableWorkload.SetChartVersion`,
  REST and CK method) of one workload never run at the same time in the controller process (`WorkloadOperationLock`);
  a second one waits. Two deploys can therefore not rotate twice and reach the operator in the opposite order. Other
  workloads are not held up.
- *Not delivered*: when the deploy event that carries the new secret reaches no operator - the operator that owns the
  site changed after the kind check and does not run agent hosts, or every send failed - the deploy does not report
  success or Pending: the workload goes to Error with the message "... got a new secret, but no operator received the
  deploy ...", an Error event is written, and an explicit deploy gets the error. A queued deploy (no operator owns the
  site) stays Pending, see below.
- *Delivered*: the deploy event then carries `secrets.hostClientId` and `secrets.hostClientSecret` secret-flagged (operator
  Secret tier, `{release}-octo-secrets`; the chart mounts them as a file, never as an environment variable) and
  `agentHost.tenantId`, `agentHost.hostId` (= rtId) and `agentHost.kind` (`Container`) as plain values. A value of the
  entity on one of these five paths is dropped; the warning names the dropped paths (never a value), is logged, stored
  as `LastDeploymentWarning` and returned to the caller (REST `200 {"warning"}`), joined to a typed sizing warning
  when there is one (AB#7428); the next deploy without such a value clears it. The client id (never the secret) is stored in the
  MethodOnly attribute `HostClientId`; the AI service checks it at the host's enrolment. When the identity service
  does not answer or refuses, nothing is sent: an explicit deploy gets the error, a reconciliation writes Error.
- *Prerequisite, fail closed*: before it writes the client the controller checks that the tenant has the role
  `AgentSessionReporter` (the AI service creates it when AI services are enabled, `EnableAi`). The identity service
  would create the client without a missing role and still answer `Success`. Without the role, or when the roles
  cannot be read, no client is created or rotated and nothing is sent; the message says "Enable AI services in the
  tenant first". Explicit deploy and reconciliation handle it like the other refusals. The same holds for the scope
  (AB#11225): without an enabled API scope `octo_agent_host` in the tenant, or when the scopes cannot be read, the
  deploy is refused before any client is written ("Update the tenant's identity blueprint (System.Identity.Bootstrap
  1.17.0 or later)"); the identity service would store the unknown scope, answer `Success`, and the pod would get no
  token.
- *Scope migration* (AB#11225): the sweep below (every tenant load and every pending-workload reconcile) also re-scopes
  the host client of every **live** agent host that still carries another scope than `octo_agent_host` (before:
  `octo_api`) to exactly `octo_agent_host`, with the role `AgentSessionReporter` and **without a new secret**: the
  request carries no secret, and the identity service keeps the stored one, so the running pod keeps working (its next
  token carries only the new scope). Idempotent: a client with exactly `octo_agent_host` is not touched. Agent clients
  (scope `octo_agent`) and revoked clients (no grant type) are left alone. While the tenant has no enabled scope
  `octo_agent_host` (or its scopes cannot be read) nothing is re-scoped and one warning per sweep says so. Each re-scope
  is logged with the client id and the old scopes; a failed one is logged and retried on the next sweep. A redeploy
  rotates as before.
- *Queued deploy*: when no operator owns the site, the deploy event (with the secret) waits in
  `OperatorConnectionManager`'s in-memory queue until an operator registers the site. It lives only in the controller's
  process memory, never in MongoDB, RabbitMQ or another store (SignalR has no backplane); a controller restart drops it,
  and the re-dispatch of the still-Pending workload rotates a new secret.
- *Undeploy*: the client is revoked before the release is removed (a new secret nobody knows, no grant type, no scope,
  `HostClientId` cleared). Fail closed: when the revoke fails, nothing is undeployed and the caller retries. A site
  undeploy revokes the client of every agent host it takes down; a failed revoke there does not stop the site undeploy
  but never stays silent: `HostClientId` is kept, the workload gets the `LastDeploymentWarning`
  `Host client not revoked: …`, a warning is logged and an Error event names the client. The retry: the next undeploy
  of the workload (also when it already rests as Undeployed/Disabled with a client id) and the next pending-workload
  reconcile of its site revoke the client and clear the warning; a deploy rotates the client and clears it as well.
  The site undeploy reads the site's agent hosts from the repository as well, not only the in-memory tracking: an
  agent host deployed by an earlier controller process (before a restart) is revoked the same way when it still holds
  a `HostClientId`. When the repository cannot be read (tenant delete), only the tracked workloads are handled.
- *Entity deleted*: deleting an `AgentHostWorkload` goes through the asset repository, and the controller has no delete
  hook or validation that could refuse it. The controller revokes the client afterwards instead: on every tenant load
  and every pending-workload reconcile (site registration) it lists the `octo-agent-host-workload-` clients that still
  have a grant type and revokes those whose workload no longer exists or is archived; a warning event names each. The
  default delete of GraphQL, Studio and MCP is ARCHIVE, a soft delete that keeps the document (`rtState` Archived,
  `rtArchivedDateTime` set) and is still returned by rtId, so an archived agent host counts as deleted. A workload read
  that fails is never taken for a deleted workload. A client under the prefix that carries scope `octo_agent` is no
  host client and is left alone (neither revoked nor re-scoped). Until the next of these points the client stays valid.
- *Agent client under the id*: before a rotation the controller reads the tenant's clients and refuses when a client
  with the host client's id carries scope `octo_agent`. The identity service would treat such a request as edges-only,
  change nothing and still answer `Success`, so the pod would get a secret identity never stored. A client list that
  cannot be read refuses too; nothing is sent.
- *Scale* (0 or 1, the lifecycle verb) does not touch the client.

Known limitations: the client is revoked, not deleted (the identity bus has no delete command); roles sync additively
outside the `octo-pipeline-sa-` prefix, so a role an administrator added to the client by hand stays until removed by
hand. `MayActAs` edges behave the same: the identity consumer only adds edges (a null and an empty list both change
nothing), so an edge added to the client by hand is not removed by the controller. The old secret is replaced at the
rotation, before the operator has deployed the new one (see *Deploy*); keeping both valid until success needs identity
changes. The lock is per controller process (one replica). The secret never reaches a log line, an event, the state
message or an exception text.
Tests: `Services/AgentHostClientProvisioningServiceTests`, `Services/DeploymentSiteServiceTests/AgentHostWorkloadDeploymentTests`,
`Services/WorkloadOperationLockTests`, `Hubs/OperatorConnectionManagerTests` (deploy outcome),
`Methods/CommunicationMethodHostTests.Pipeline` (chart version waits for the lock).

**Operator-mode enforcement at registration.** `IOperatorHub.RegisterOperatorAsync(bool? autoManageDeploymentSites)`
carries the calling operator's mode (true = central / Cloud-only,
false = edge / Edge-only, null = legacy build pre-dating the
parameter). `OperatorConnectionManager` stores it per connection via
`SetOperatorMode` / `GetOperatorMode`. `OperatorHub.RegisterDeploymentSiteAsync`
then looks up `RtPool.Environment` and rejects with a typed
`HubException` + writes an Error event via `ICommunicationEventService`
when an edge operator tries to claim a Cloud pool (or vice versa). A
legacy operator without a declared mode is allowed through but logged
+ audit-recorded as an Information event so the trail still shows the
registration. This is the controller-side complement to the
operator's `AutoManagePools` gate (which prevents the edge operator
from materializing CRs in the first place); together they keep
workload-deploy events from routing to the wrong cluster even if a
stale CR materialises on the wrong side. Tests in
`Hubs/OperatorHubTests/RegisterPoolAsyncTests` cover the four matrix
cells (central+Cloud, edge+Edge, central+Edge, edge+Cloud), legacy
fall-through, and the pool-not-found path.

**Edge vs. Cloud at the workload layer.** `DeployPoolAsync` rejects Edge
pools (the central operator does not create the CR / broker secret on the
edge cluster), but `DeployWorkloadAsync` and `UndeployWorkloadAsync` are
Environment-agnostic. The edge operator runs `OperatorHubService.WorkloadDeployedAsync`
through the same `WorkloadReconciler.DeployAsync` helm path as central —
only the pool-level CR/secret side effect is central-only (`AutoManagePools`
on the operator). The Recompute / Undeploy resting-state rules therefore
consider only missing Helm fields when deciding Disabled vs. Undeployed
for a workload, never the parent pool's Environment.

Phase-3 plan in `octo-communication-operator/docs/DEPLOYMENT-MANAGEMENT-CONCEPT.md`
covers the operator-side helm CLI integration.

Tests:
- `Services/WorkloadEncryptionServiceTests` — round-trip, sentinel-skip,
  tamper detection, key-mismatch, missing/invalid key handling.
- `Hubs/OperatorConnectionManagerTests` — workload tracking add/remove,
  tenant isolation, bucket cleanup when empty.
- `Services/PoolServiceTests/DeployPoolAsyncTests` — Cloud/Edge branches,
  workload fan-out, undeploy ordering, scoping workloads to the right pool.
- `Services/PoolServiceTests/UndeployAllCloudPoolsAsyncTests` — extended
  with workload-cascade tests.

### Pending-Workload Reconcile on Pool Registration

A workload deploy notification is fire-and-forget SignalR; one sent while the operator pod was
being replaced (e.g. an operator CD mid-rollout) lands on the dying connection and is lost —
the entity stays `Pending` forever, and neither the pending queue (the pool HAD a
registered owner at send time) nor the reverse-sync (restores state, never re-dispatches)
covers it. `OperatorHub.RegisterDeploymentSiteAsync` therefore calls
`DeploymentSiteService.ReconcilePendingWorkloadsAsync` after the flush: every workload of the
pool still in `DeploymentState=Pending` gets its deploy re-dispatched through the normal
`DeployWorkloadAsync` path. Best effort — lookup or per-workload failures are logged and never
fail the registration. Tests: `Services/PoolServiceTests/ReconcilePendingWorkloadsAsyncTests`.

**The re-dispatch is idempotent on the operator side.** The controller cannot tell a lost dispatch
from one the operator is still running or has finished with the report lost into a dead connection, so the
re-dispatch of a *genuinely in-flight* deploy is NOT safe by itself: the operator's SignalR queue is serial only
per connection, and a deploy started on the old connection keeps running across the reconnect. On the test environment (CD run
52427, 2026-10-10) that produced a second Helm revision per workload (tenant A v39/v40, tenant B v38/v39, tenant C v104/v105, tenant D v52/v53) and `Error` reports for releases Helm had deployed. The fix lives in the
operator (`WorkloadReconciler`: single-flight per release, desired-state fingerprint stamped as helm
`--description`, a reconciliation whose release already runs that state does no helm run and reports success — see
the operator's CLAUDE.md "Idempotent Dispatch After a Controller Restart"). No hub-contract change; an operator
that pre-dates it keeps the old behaviour (duplicate revision, possible `Error`), so edge operators should be rolled
before relying on this on a pool that is re-registered often.

**A reconcile is not a release decision.** The re-dispatch above fires on events that
have nothing to do with releasing software — an operator restart, a blueprint re-apply, a CK-model
update, `EnableCommunication` — because all of them re-register the tenant's pools via
`PreUpdateTenantAsync`. A workload with an empty `ChartVersion` means "newest in the repository",
resolved by the operator at `helm upgrade` time, so those events silently moved six production
accounting workloads from chart 1.0.71 to 1.0.72 with nobody deploying them. Two things close it:

- `DeployWorkloadAsync(tenantId, workloadRtId, isReconciliation)` puts
  `WorkloadDeployedDto.IsReconciliation` on the wire; only `ReconcilePendingWorkloadsAsync` passes
  `true`. The operator then keeps the chart version it already has installed instead of resolving
  the newest one again (see the operator's CLAUDE.md → "Reconciliation Keeps the Installed Chart
  Version"). A user-triggered Deploy stays `false`, so an empty `ChartVersion` keeps meaning
  "newest" — the contract `System.Communication.MainLatest` depends on.
- The re-dispatch of an **unpinned** workload additionally writes a Warning event. The flag is
  additive, so an operator that pre-dates it still resolves anew; the warning is what makes that
  visible until the whole fleet is current. A pinned workload gets an Information event instead —
  it comes back on exactly the version it was running.

### Operator Reverse-Sync

Closes the restart-survival gap on the controller-side in-memory tracking
maps and on `DeploymentState` drift. The flow:

1. Operator pod restarts (or controller pod restarts).
2. Operator reconnects and calls `RegisterOperatorAsync(autoManageDeploymentSites=true)`
   — controller returns the currently-tracked Cloud pools (forward sync).
3. Operator follows up with `ReportDeployedStateAsync(pools)` — for every
   pool / workload it currently has a healthy helm release for, it sends an
   `OperatorDeployedPoolReportDto` carrying `{TenantId, PoolRtId, PoolName,
   WorkloadRtIds[]}`.
4. Controller's `OperatorHub.ReportDeployedStateAsync` rejects the call with
   a typed `HubException` when the operator's declared mode is anything
   other than Cloud (edge or legacy/unknown) and writes an error audit event
   before throwing — defense in depth, prevents an edge cluster from
   reviving central-cluster state.
5. `DeploymentSiteService.RestoreDeployedStateAsync` runs the per-pool work:
   - Loads `RtPool` by rtId; skips when missing.
   - Per-pool `Environment != Cloud` guard skips Edge pools silently —
     a second line of defense against a Cloud operator reporting cross-mode
     entities.
   - Writes `DeploymentState=Deployed` **only when the current state would
     change** (avoids no-op audit events).
   - Calls `OperatorConnectionManager.TrackDeployedPool` + `RegisterPoolForConnection`
     so undeploy fan-out + `OnDisconnected` offline-write keep working on the
     new connection.
   - Same restore-only-when-changed rule for each `WorkloadRtId` in the
     report; uses `SetWorkloadDeploymentStateAsync` (polymorphic over Adapter /
     Application) + `TrackDeployedWorkload`.
6. Empty report is a valid no-op (operator owns nothing yet).

**Why not extend `RegisterOperatorAsync` to take the list?** Keeping the
two contracts separate lets the operator stage the calls — fast register +
synchronous deploy-pool list first, then the larger workload-aware reverse-sync
catches up. It also keeps the SDK contract additive: existing operator builds
that don't know about `ReportDeployedStateAsync` keep working (they just won't
self-heal the tracking, which is the prior behaviour).

Tests:
- `Hubs/OperatorHubTests/ReportDeployedStateAsyncTests` — Cloud delegates,
  edge / legacy reject with HubException + audit, empty list still delegates.
- `Services/PoolServiceTests/RestoreDeployedStateAsyncTests` — Pending →
  Deployed restore, already-Deployed write-skip but track, Edge silently
  skipped, unknown pool silently skipped, workload restore + tracking,
  malformed rtId silently skipped.

A reported site or workload that was deleted meanwhile is skipped with a warning that names its rtId; the other reports
are still restored. An **archived** workload (deleted without an undeploy, its release still runs) gets no state write,
but stays in the tracking, so the undeploy of the tenant reaches its release.

## Workload Chart Management (Phase 2)

`TenantApi/v1/Controllers/WorkloadController.cs` exposes two endpoints used
by the CI/CD rollout flow described in
`docs/concepts/cicd-workload-deployment.md`:

| Method | Path | Purpose |
|---|---|---|
| `GET`   | `{tenantId}/v1/workload?chartName=…` | Returns `WorkloadSummaryDto[]` — every `RtDeployableWorkload` (Adapter or Application) whose `ChartName` matches. Empty array means "this tenant has no exposure to the chart", which CI scripts use as the silent-skip signal. |
| `PATCH` | `{tenantId}/v1/workload/{workloadRtId}/chart-version` body `{ "chartVersion": "1.2.3" }` | Validates the version is a non-empty SemVer (`MAJOR.MINOR.PATCH[-prerelease][+build]`), updates the entity through `ICommunicationRepository.UpdateWorkloadChartVersionAsync`, and writes an `Information` event via `ICommunicationEventService` with the source tag `(source: CI/CD)`. |

Auth: read-only / read-write tenant communication policies (same as
`DeploymentSiteController`).

**Deploy is intentionally a separate call.** `WorkloadController` writes the
chart version into MongoDB but never triggers a Helm rollout. The CI pipeline
calls `POST /pool/workloads/deploy?workloadRtId=…` (existing) after the PATCH
when it wants the operator to pick up the change. Splitting the two lets
operators stage version writes across many tenants before flipping the deploy
switch.

**Repository surface** (`ICommunicationRepository`):
- `GetWorkloadsByChartNameAsync(tenantId, chartName)` — polymorphic
  `RtDeployableWorkload` lookup by `ChartName` field filter.
- `UpdateWorkloadChartVersionAsync(tenantId, workloadRtId, newChartVersion)`
  — load-mutate-replace; returns the previous version so the audit event
  can include the before/after.
