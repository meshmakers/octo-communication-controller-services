namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Models;

/// <summary>
///     Answer of <c>GET {tenantId}/v1/serviceAccount/roleGrants</c> (AB#6550): every blueprint role grant
///     (<c>PipelineRoleGrant</c>) of the tenant with its verdict, and every adapter's own pipeline service account with the
///     roles the grants give it.
/// </summary>
/// <param name="IsReadable">
///     <c>false</c> when the grants could not be judged (a read failed, or the seed of an installed blueprint could not be
///     read). The reconcile then changes no role of any adapter account; <paramref name="Failure" /> says why.
/// </param>
/// <param name="Failure">Why the grants could not be judged; <c>null</c> when readable. Never holds a secret.</param>
/// <param name="Grants">Every grant entity of the tenant with its verdict.</param>
/// <param name="Accounts">Every adapter of the tenant: its own pipeline service account and what the grants give it.</param>
public sealed record PipelineRoleGrantReportDto(
    bool IsReadable,
    string? Failure,
    IReadOnlyList<PipelineRoleGrantDto> Grants,
    IReadOnlyList<PipelineRoleGrantAccountDto> Accounts);

/// <summary>One <c>PipelineRoleGrant</c> entity with its verdict.</summary>
/// <param name="RtId">Runtime id of the grant entity.</param>
/// <param name="WellKnownName">Its well-known name, if any.</param>
/// <param name="Blueprint">The <c>rtBlueprintSource</c> of the grant (<c>Name-1.2.3</c>), <c>null</c> for a hand-made one.</param>
/// <param name="Scope"><c>AllAdapters</c> or <c>ListedAdapters</c>.</param>
/// <param name="Enabled"><c>false</c> when a tenant administrator revoked the grant (tenant-owned <c>Enabled</c>).</param>
/// <param name="State">
///     <c>Active</c> (its accepted roles are materialised), <c>Disabled</c> (revoked by the tenant) or <c>Ignored</c>
///     (not trusted, see <paramref name="IgnoredReason" />).
/// </param>
/// <param name="IgnoredReason">
///     <c>NoBlueprintSource</c>, <c>PlatformBlueprint</c>, <c>BlueprintNotInstalled</c>, <c>NotInInstalledSeed</c>,
///     <c>DiffersFromSeed</c> (a tenant-side edit), <c>AmbiguousSeed</c> (the seed sets an attribute twice),
///     <c>SeedUnreadable</c> (an enabled grant whose installed seed cannot be read: grants nothing, keeps the roles the
///     accounts already hold from it); <c>null</c> otherwise.
/// </param>
/// <param name="GrantedRoles">Roles of the grant that are handed out.</param>
/// <param name="RefusedRoles">Roles of the grant that are not handed out, with the reason code and message.</param>
/// <param name="ReachedAdapterRtIds">Adapters whose own account the grant reaches.</param>
/// <param name="UnmatchedAdapterReferences">Adapter references of a listed grant that match no adapter of the tenant.</param>
public sealed record PipelineRoleGrantDto(
    string RtId,
    string? WellKnownName,
    string? Blueprint,
    string Scope,
    bool Enabled,
    string State,
    string? IgnoredReason,
    IReadOnlyList<string> GrantedRoles,
    IReadOnlyList<PipelineRoleGrantRefusalDto> RefusedRoles,
    IReadOnlyList<string> ReachedAdapterRtIds,
    IReadOnlyList<string> UnmatchedAdapterReferences);

/// <summary>A role a grant does not hand out.</summary>
/// <param name="RoleName">The role name as the grant declares it.</param>
/// <param name="Reason">
///     <c>EmptyName</c>, <c>PlatformRole</c>, <c>RoleNotFound</c> (retried on the next pass), <c>AmbiguousRole</c>,
///     <c>InconsistentRole</c> (normalized name is not the upper-case name), <c>ForeignRole</c>, <c>ForeignPolicy</c>,
///     <c>PolicyWithoutTargets</c>, <c>PlatformData</c>, <c>UnknownDataType</c>, <c>ForeignData</c> (also on a base or
///     derived type).
/// </param>
/// <param name="Message">Human-readable explanation.</param>
public sealed record PipelineRoleGrantRefusalDto(string RoleName, string Reason, string Message);

/// <summary>An adapter's own pipeline service account and what the grants give it.</summary>
/// <param name="AdapterRtId">The adapter.</param>
/// <param name="AdapterName">Its name.</param>
/// <param name="ClientId">The identity client id of the account, <c>null</c> when none is provisioned yet.</param>
/// <param name="Mode">
///     <c>Declarative</c> (grants apply), <c>Legacy</c> (no <c>AssignedRoleNames</c>: roles unmanaged, grants are not
///     applied), <c>ForeignIdentity</c> (the account names another installation or tenant: never a target) or
///     <c>NotProvisioned</c> (no account yet; the next reconcile creates a declarative one and applies the grants).
/// </param>
/// <param name="GrantedRoles">Roles the active grants give this account now (empty unless <c>Declarative</c>).</param>
/// <param name="MaterializedGrantedRoles">
///     Roles the last reconcile materialised because of a grant (<c>BlueprintGrantedRoleNames</c>). A difference to
///     <paramref name="GrantedRoles" /> is applied by the next system-initiated reconcile.
/// </param>
/// <param name="SkippedGrantedRoles">
///     Roles active grants name for this adapter that are not applied because of <paramref name="Mode" />.
/// </param>
/// <param name="PipelineNames">
///     The pipelines that run as this account (the adapter's pipelines without an own <c>Uses</c> override): every one
///     of them holds the granted roles.
/// </param>
public sealed record PipelineRoleGrantAccountDto(
    string AdapterRtId,
    string? AdapterName,
    string? ClientId,
    string Mode,
    IReadOnlyList<string> GrantedRoles,
    IReadOnlyList<string> MaterializedGrantedRoles,
    IReadOnlyList<string> SkippedGrantedRoles,
    IReadOnlyList<string> PipelineNames);
