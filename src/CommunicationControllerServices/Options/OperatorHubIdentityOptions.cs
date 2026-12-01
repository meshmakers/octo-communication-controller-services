namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Options;

/// <summary>
///     How the operator identity check of <c>/operatorHub</c> and the site binding treat a caller that is not an
///     operator identity, or a call outside the sites the connection is bound to (AB#10133).
/// </summary>
internal enum OperatorHubIdentityMode
{
    /// <summary>
    ///     No outcome changes; every connection, registration, report and diagnostics call an enforcing run would refuse
    ///     is logged as a warning (the inventory a cluster is armed from). <b>The default</b>, and the enum's zero value.
    /// </summary>
    LogOnly = 0,

    /// <summary>
    ///     A connection without an operator identity is refused with a <c>HubException</c>; a registration outside the
    ///     identity's binding is refused; a report or unregister for a site the connection has not registered is
    ///     ignored; the diagnostics route answers <c>403</c> without the system-tenant administrator.
    /// </summary>
    Enforce = 1
}

/// <summary>
///     The operator identities of one cluster and the switch of their check (AB#10133).
/// </summary>
/// <remarks>
///     <para>
///         Invariant: a connection to <c>/operatorHub</c> is an operator identity only when its token carries scope
///         <c>octo_api</c>, no <c>sub</c> (a client-credentials token), <c>tenant_id</c> = the system tenant, and a
///         <c>client_id</c> listed here. The tenant check is essential: client ids are unique only per tenant, so any
///         tenant can create a client with the operator's client id in its own tenant.
///     </para>
///     <para>
///         A central identity (<see cref="CentralClientIds" />) may register Cloud deployment sites of any tenant and is
///         the only identity that receives the cross-tenant site list. An edge identity (<see cref="EdgeOperators" />)
///         may register only its listed <c>(tenant, site)</c> pairs. Reports and unregister act only on sites the
///         connection registered, so deploy commands (with their secrets) reach only the bound connection.
///     </para>
///     <para>
///         Separate from <see cref="OperatorHubAuthorizationOptions.Mode" /> (the scope gate, already <c>Enforce</c> on
///         every cluster): arming the identity check needs the per-cluster list first, so it has its own switch,
///         <c>OCTO_OPERATORHUBIDENTITY__MODE</c>. Lists by environment variable:
///         <c>OCTO_OPERATORHUBIDENTITY__CENTRALCLIENTIDS__0</c>,
///         <c>OCTO_OPERATORHUBIDENTITY__EDGEOPERATORS__0__CLIENTID</c>,
///         <c>OCTO_OPERATORHUBIDENTITY__EDGEOPERATORS__0__SITES__0__TENANTID</c> and
///         <c>…__SITES__0__DEPLOYMENTSITERTID</c>.
///     </para>
/// </remarks>
internal class OperatorHubIdentityOptions
{
    /// <summary>
    ///     Configuration section.
    /// </summary>
    public const string SectionName = "OperatorHubIdentity";

    /// <summary>
    ///     Enforcement mode; <see cref="OperatorHubIdentityMode.LogOnly" /> by default.
    /// </summary>
    public OperatorHubIdentityMode Mode { get; set; } = OperatorHubIdentityMode.LogOnly;

    /// <summary>
    ///     Client ids (in the system tenant) of the central operator of this cluster.
    /// </summary>
    public List<string> CentralClientIds { get; set; } = [];

    /// <summary>
    ///     Edge operator clients (in the system tenant) with the deployment sites each may own.
    /// </summary>
    public List<EdgeOperatorBindingOptions> EdgeOperators { get; set; } = [];
}

/// <summary>
///     One edge operator client and the deployment sites it may register.
/// </summary>
internal class EdgeOperatorBindingOptions
{
    /// <summary>
    ///     Client id of the edge operator in the system tenant.
    /// </summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>
    ///     The deployment sites this edge operator may register.
    /// </summary>
    public List<EdgeOperatorSiteOptions> Sites { get; set; } = [];
}

/// <summary>
///     A deployment site an edge operator may register.
/// </summary>
internal class EdgeOperatorSiteOptions
{
    /// <summary>
    ///     Tenant of the deployment site.
    /// </summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>
    ///     Runtime id of the deployment site.
    /// </summary>
    public string DeploymentSiteRtId { get; set; } = string.Empty;
}
