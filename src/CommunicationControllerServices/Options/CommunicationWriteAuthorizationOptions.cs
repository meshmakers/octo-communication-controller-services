namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Options;

/// <summary>
///     How <see cref="Constants.TenantCommunicationApiReadWritePolicy" /> treats a caller that carries the full-access
///     scope but neither of the roles in <see cref="CommunicationWriteAuthorization.WriterRoles" />.
/// </summary>
internal enum CommunicationWriteAuthorizationMode
{
    /// <summary>
    ///     The call passes as before (the scope alone suffices), and the call that <see cref="Enforce" /> would refuse is
    ///     logged as a warning naming the caller and its roles. <b>The default</b>: the warning lines are the caller
    ///     inventory a cluster is armed from.
    /// </summary>
    LogOnly = 0,

    /// <summary>
    ///     A caller without one of the writer roles is refused: <c>403</c> with the reason body on REST, a refused
    ///     connection on the adapter hubs when their own gate enforces.
    /// </summary>
    Enforce = 1
}

/// <summary>
///     Staged role check of the tenant write surface of the service (every action under
///     <see cref="Constants.TenantCommunicationApiReadWritePolicy" /> and the two adapter hubs that evaluate the same
///     policy). Bound from <see cref="SectionName" />, i.e. <c>OCTO_COMMUNICATIONWRITEAUTHORIZATION__MODE</c>.
/// </summary>
/// <remarks>
///     Staged like the hub gates (<c>docs/hub-authorization-gates.md</c>): the code default is
///     <see cref="CommunicationWriteAuthorizationMode.LogOnly" />, a cluster is switched to
///     <see cref="CommunicationWriteAuthorizationMode.Enforce" /> by configuration once its inventory shows no legitimate
///     caller without a writer role.
/// </remarks>
internal class CommunicationWriteAuthorizationOptions
{
    /// <summary>
    ///     Configuration section.
    /// </summary>
    public const string SectionName = "CommunicationWriteAuthorization";

    /// <summary>
    ///     Enforcement mode; <see cref="CommunicationWriteAuthorizationMode.LogOnly" /> is the enum's zero value, so an
    ///     unbound section keeps the scope-only behaviour.
    /// </summary>
    public CommunicationWriteAuthorizationMode Mode { get; set; } = CommunicationWriteAuthorizationMode.LogOnly;
}
