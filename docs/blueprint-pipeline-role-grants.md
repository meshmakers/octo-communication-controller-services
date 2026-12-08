---
description: "Blueprint role grants (PipelineRoleGrant): which of a blueprint's own roles the adapters' pipeline service accounts receive, the rules, the reconcile, revoke, uninstall, roleGrants endpoint, health"
applies_to: "**/Services/PipelineRoleGrants/**, **/Consumers/BlueprintAppliedConsumer.cs"
---

## Blueprint role grants for pipeline service accounts (AB#6550)

A pipeline runs as the own service account of its adapter (`octo-pipeline-sa-<adapterRtId>`). An app blueprint that
protects its data with data policies needs that account to hold one of its own roles, otherwise the pipeline reads
0 rows under `Enforce` and reports success. A blueprint declares this in its seed with a
`System.Communication/PipelineRoleGrant` (CK **4.27.0**, additive minor); the controller materialises it. No
`AddClientToRole` step is needed. On declarative accounts the old manual step does not even survive: the identity
sync removes every role edge outside the declaration on the next system reconcile (Thor, 2026-10-30).

### The element

| Attribute | Ownership | Meaning |
|-----------|-----------|---------|
| `GrantedRoleNames` | SeedOwned | Role names to hand out - only roles the same blueprint seeds. |
| `GrantScope` | SeedOwned | `ListedAdapters` (0, default) or `AllAdapters` (1). |
| `AdapterReferences` | SeedOwned | Adapter rtIds or well-known names of the tenant, for `ListedAdapters`. |
| `Enabled` | TenantOwned | `false` revokes the grant without uninstalling; kept by updates and re-applies. |
| `ServiceAccountConfiguration.BlueprintGrantedRoleNames` | RuntimeState | Written by the controller only: the roles the last reconcile materialised because of a grant (provenance for events, health and rights analysis). |

A blueprint that declares a grant needs `System.Communication-[4.27,5.0)` in its dependencies. An `AllAdapters`
grant is installed, re-applied or updated only by a caller of the target tenant with `UserManagement` (asset
repository seed guard `BlueprintPipelineRoleGrantSeedGuard`, engine message 57; octo-asset-repo-services
`docs/blueprint-seed-guard.md`).

Example seed entity:

```yaml
- rtId: 6a0e00000000000000000b01
  rtWellKnownName: shop-pipeline-reader-grant
  ckTypeId: System.Communication/PipelineRoleGrant
  attributes:
    - id: System.Communication/GrantedRoleNames
      value: [ShopReader]
    - id: System.Communication/GrantScope
      value: ListedAdapters
    - id: System.Communication/AdapterReferences
      value: [mesh-adapter]
```

### Invariant (checked on every pass, not only at install)

`PipelineRoleGrantEvaluator` (pure, no I/O) decides; `PipelineRoleGrantResolver` reads its inputs.

1. **Trusted grant:** enabled, carries `RtBlueprintSource`, its blueprint is installed and is not `System`/`System.*`,
   and the entity equals what the **installed** blueprint's seed declares (`IBlueprintService.ReadSeedEntitiesAsync`,
   compared by rtId, else well-known name: same roles, scope and adapter list; `Enabled` is not compared). A hand-made
   grant, a grant of an uninstalled blueprint or a tenant-side edit of a seed-owned attribute is `Ignored`
   (`NoBlueprintSource`, `PlatformBlueprint`, `BlueprintNotInstalled`, `NotInInstalledSeed`, `DiffersFromSeed`). The
   seed's type and attribute ids are read with the engine's `BlueprintSeedElementIds` - the same definition the asset
   repository's seed guard uses - and a seed entity that sets one of its attributes twice (qualified and unqualified,
   or under two versions) is never trusted (`AmbiguousSeed`).
2. **Own role, decided by entity:** each name resolves to exactly one `System.Identity/Role` (name or normalized
   name, case-insensitive). Identity resolves the name the controller sends by `NormalizedName` only, so the entity's
   `NormalizedName` must be the upper-case form of its own `Name` (a role named `UserManagement` with the normalized
   name `SHOPREADER` would otherwise be granted as `UserManagement`). The role is not a platform role
   (`PlatformRoleNames`: TenantAdmin, UserManagement, BlueprintManagement, CommunicationManagement, ... - by the
   grant's name, the entity's name and its well-known name), and its `RtBlueprintSource` names the grant's blueprint.
   Refusals: `PlatformRole`, `RoleNotFound` (retried by the next pass), `AmbiguousRole`, `InconsistentRole`,
   `ForeignRole`.
3. **Data reach stays in the blueprint:** every data policy bound to a permission the role grants comes from the same
   blueprint, names at least one target, targets no `System`/`System.*` type, and no policy of another source targets
   the same type, one of its base types or one of its derived types (a policy on a base type protects every derived
   row). The resolver expands each target through the tenant's CK cache (`PipelineRoleGrantResolver.RelatedTypes`:
   self, base types, derived types; ids compared without model version, element version 1 elided); a target the CK
   cache does not know is refused. Refusals: `ForeignPolicy`, `PolicyWithoutTargets`, `PlatformData`,
   `UnknownDataType`, `ForeignData`.
4. **Inside the tenant:** only adapters of the tenant (all, or the listed ones; an unmatched reference is reported);
   only the adapter's **own, declarative** account with its own issuer and tenant. Standalone (`Uses`-linked) accounts,
   legacy accounts (no `AssignedRoleNames`) and accounts naming another installation or tenant never take a grant.
5. **Fail closed - an unreadable input never grants, and never blocks a revoke:**
   - If grants, roles, policies or installations cannot be read, the plan is `Unreadable` and the pass sends
     `AssignedRoleNames = null` - identity adds nothing and removes nothing - plus one warning event.
   - The seed of an installed blueprint is read only for **enabled** grants. A disabled grant (`Enabled = false`), a
     deleted grant and a grant of an uninstalled blueprint are revoked from the provenance on the account
     (`BlueprintGrantedRoleNames`) without any seed read, so a catalog outage never delays a revoke.
   - An enabled grant whose seed cannot be read is `Ignored` (`SeedUnreadable`) and grants nothing. Its role names that
     pass every role rule of rule 2 and 3 (own role of **this grant's** blueprint, no platform role, data reach - no
     seed needed) are *held* (`PipelineRoleGrantPlan.HeldRolesFor`): the reconcile keeps such a role only where the
     account already holds it from a blueprint grant (provenance), so the outage neither adds nor takes away a role.
     A role of another blueprint named by an unreadable grant is never held, so it cannot keep that blueprint's role
     alive after its own grant was disabled or uninstalled. Declared and baseline roles are unaffected, every other
     grant of the tenant is judged as usual, and a warning event names the grant on every pass while its seed stays
     unreadable.
6. **Never more than identity allows:** the bus path still passes identity's `DeclaredRolePolicy`.

### Reconcile

`PipelineServiceAccountProvisioningService.ReconcileCoreAsync` sends, for a declarative adapter account in a pass that
may materialise roles (system context, or a user with `UserManagement`):
`declaration ∪ baseline (StreamDataReader) ∪ granted roles`. Identity's declarative sync removes every role no source
names any more, so revoke, update and uninstall need no extra bus field: a role the declaration also names stays.
The tenant sweep resolves the plan once (`EnsureTenantProvisionedAsync`); a single-adapter pass (workload deploy,
manual reconcile, retry) resolves it itself. A user-initiated pass without `UserManagement` changes no role (AB#5111
gate, unchanged).

After the identity command the reconcile compares the granted set with `BlueprintGrantedRoleNames` and the blueprint
of every role with `BlueprintGrantSources` (entries `<role>=<blueprint id and version>`, `PipelineRoleGrantProvenance`);
only on a change it writes both attributes (`SetBlueprintGrantedRoleNamesAsync`, partial update, the secret is
untouched) and stores one `Information` event per role granted ("source: blueprint grant", blueprint id and version,
grant, client id, adapter) or revoked (the same, with the blueprint read from `BlueprintGrantSources`, so an uninstall
whose grant is already erased still names it; "blueprint not recorded" for a provenance written before the sources
existed). An update that keeps a role but changes the blueprint version rewrites the sources without an event. An unchanged pass writes nothing and stores no event, so install, re-apply and a second reconcile are
idempotent. The identity side audits the role edge itself (`IClientRoleStore`). A sweep stores one warning per
refused role and per unmatched adapter reference.

**Removed adapter.** Removing an adapter leaves its own pipeline service account and identity client behind. The tenant
sweep (`RevokeGrantsOfRemovedAdaptersAsync`) finds every declarative account with blueprint-granted roles whose
deterministic name (`pipeline-service-account-<adapterRtId>`) names no adapter of the tenant and that no adapter links:
the derived client `octo-pipeline-sa-<adapterRtId>` - never another one: a configuration whose stored `ClientId` differs
is skipped with a warning event, so a planted or hand-edited configuration cannot reset another client's roles -
receives the account's declaration alone (no secret on the wire, so the client keeps its secret and nothing is
re-keyed), the provenance is cleared and every role gets a revoke event ("of removed adapter '<rtId>'", blueprint from
`BlueprintGrantSources`). No grant and no seed is read. Deleting the orphaned account and client stays an operator step
(pre-existing adapter lifecycle).

**Install time (asset repository).** The asset repository's seed guard (`BlueprintPipelineRoleGrantSeedGuard`) refuses
a grant that names a platform role (the engine's shared `BlueprintPlatformRoleNames`, the list this evaluator uses too),
a role the same seed does not declare (`ForeignRole`: another blueprint's role, a role of the tenant) or a name the seed
declares twice, with an error naming the role; nothing is installed. An adapter reference that matches no adapter of
the tenant is a warning of the install and update result. The rules below are checked again on every pass.

### Triggers

- `BlueprintApplied` / `BlueprintUpdated` (`BlueprintAppliedConsumer`): the sweep runs for every event that changed an
  entity, **delete-only updates included** (a removed grant must be revoked; before AB#6550 delete-only events skipped
  the sweep).
- `BlueprintUninstalled` (new, same consumer): the uninstall erased the grant and its role; the sweep takes the role
  away, deployed pipelines are refreshed.
- Tenant load, workload deploy (`EnsureAdapterProvisionedAsync`), the manual reconcile endpoints.
- A revoke by `Enabled = false` (an entity update through the asset repository) has no event of its own: it takes
  effect on the next of the triggers above, e.g. the manual reconcile of the adapter by a `UserManagement` holder.

### `GET {tenantId}/v1/serviceAccount/roleGrants`

Read-only (`TenantCommunicationApiReadOnlyPolicy`), `PipelineRoleGrantReportDto`: `IsReadable`/`Failure`, every grant
(`State` Active/Disabled/Ignored, `IgnoredReason`, granted and refused roles with reason, reached adapters, unmatched
references) and per adapter its account (`Mode` Declarative/Legacy/ForeignIdentity/NotProvisioned, the roles the
grants give it now, the roles the last reconcile materialised, roles skipped because of the mode, and the pipelines
that run as the account - everyone who gets a granted role through the shared account).

### Health and rights analysis

- Health `roles` check: expected = declaration ∪ baseline ∪ `BlueprintGrantedRoleNames`; a granted role is never
  superfluous, its absence on the client is drift. `ServiceAccountHealthCheckDto.BlueprintGrantedRoles` and the
  message name the origin. The legacy message says grants are not applied.
- Rights analysis: `BlueprintGrantedRoles` (declarative accounts only) count as covering roles, never superfluous.

### Known limitations

- An `AllAdapters` grant cannot be installed at tenant creation or by a parent-tenant administrator (no caller of the
  target tenant with `UserManagement`): install the blueprint in the tenant itself, or use `ListedAdapters`.
- The install preview does not yet list the grants and the accounts they would reach, and the deploy-time warning for
  a pipeline that cannot read a protected type is not part of this change (follow-up stories); the roleGrants endpoint
  and the rights analysis show both after install.
- The seed check reads the installed blueprint from the controller's own blueprint catalogs. The controller binds the
  same configuration sections as the asset repository (`LocalFileSystemBlueprintCatalog` with its cache under the
  root, `PrivateOctoGitHubBlueprints`, `PublicOctoGitHubBlueprints`; `BlueprintCatalogConfigurationExtensions`), and
  the octo-mesh chart renders the blueprint catalog variables for both services from the same values
  (`services.assetRepository.blueprintCatalog`, octo-helm-core AB#6550). A seed the controller cannot read makes its
  enabled grants `SeedUnreadable` (nothing granted, roles already granted held, one warning event); a disabled grant is
  still revoked.
- **A running adapter sees a grant or a revoke at its next token refresh.** The Mesh Adapter caches the identity
  (roles) of its pipeline service account until the token expires minus 60 s (`ServiceAccountTokenService`), so a
  role the controller grants or revokes reaches pipeline reads at the latest after the token lifetime minus 60 s, at
  once after an adapter restart (operator step to apply it immediately). The same holds for every other role change
  of a service account today. Measured on the lane stack (2026-12-07): identity held the role 10 s after install, and
  the route read 0 of 3 rows until the adapter restarted, because the adapter had cached the account's roles before
  the install. A follow-up story lets the controller tell the adapter to drop its cached identity.
- A revoke (`Enabled = false`) waits for the next reconcile trigger, then for the adapter token refresh above.
- The adapter list and role list of a grant are writable through GraphQL like any attribute; a tenant-side edit makes
  the grant `Ignored` (`DiffersFromSeed`) and revokes its roles while its seed is readable. **While the seed is
  unreadable** the edit is not detected: an enabled grant then holds the own roles of its blueprint it names, so an
  edit can keep (never add) such a role on an account that already holds it from a grant, until the seed is readable.
- `BlueprintGrantedRoleNames` (provenance) is normally only what health, rights analysis and the endpoint call
  "materialised", and the next pass that changes the granted set rewrites it. **While a seed is unreadable** the
  reconcile re-sends the provenance roles that an enabled grant of that seed holds: a tenant-side write to the
  provenance can then keep such a role on the account. This is bounded by the writers of `ServiceAccountConfiguration`
  (CommunicationManagement, TenantManagement), who can already declare any non-platform role in `AssignedRoleNames`.
- An unreadable seed writes its warning event on every reconcile pass and sweep until the seed is readable again.
- **Another blueprint can revoke a grant (availability, fail closed).** A blueprint that seeds a role with the same name
  (`AmbiguousRole`) or a data policy on the same, a base or a derived type of the role's data reach (`ForeignData`) makes
  the grant refuse that role on the next pass, and the accounts lose it until that blueprint is uninstalled. Installing a
  blueprint needs `DataModelManagement`; no role is ever granted by this lever, only taken away.
- Refused-grant warnings (refused role, unmatched adapter reference) repeat on every sweep while the grant stays as it is.
- Identity accepts a seeded role whose `NormalizedName` duplicates a platform role (AB#10699, Core). The grant refuses
  such a role at install (asset repository) and on every pass (`InconsistentRole` / `PlatformRole`); the identity-side
  fix is that Bug's.
- The `pipeline-service-account-<rtId>` account and client of a removed adapter stay (only the granted roles go); see
  "Removed adapter".

### Tests

`Services/PipelineRoleGrants/PipelineRoleGrantEvaluatorTests` (A1-A8, A13 rules incl. normalized-name look-alikes and
A6 on base and derived types, scope, disable, determinism), `PipelineRoleGrantResolverTests` (seed match A13 incl.
duplicate attributes, A6 through the CK cache in both directions and unknown types, unreadable seed or reads A10,
scope values),
`PipelineRoleGrantReconcileTests` (union, provenance and events, idempotence, revoke, sweep resolves once, A9-A12,
standalone accounts, revoke events with the blueprint from the sources, removed adapters),
integration `Services/PipelineRoleGrantEndToEndTests` (real MongoDB with the published System.Identity model: install
the seed entities, reconcile, the roles sent to identity, second reconcile unchanged, uninstall, removal and revoke
event), `Consumers/BlueprintAppliedConsumerTests` (delete-only and uninstall sweep),
`Services/ServiceAccountHealthTests` (granted roles expected / missing).
