namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Options;

/// <summary>
///     How <see cref="Constants.TenantCommunicationApiReadOnlyPolicy" /> treats a caller that carries one of the two API
///     scopes but none of the roles in <see cref="CommunicationReadAuthorization.ReaderRoles" />.
/// </summary>
internal enum CommunicationReadAuthorizationMode
{
    /// <summary>
    ///     The call passes as before (a scope alone suffices), and the call that <see cref="Enforce" /> would refuse is
    ///     logged as a warning naming the caller, its roles and the endpoint. <b>The default</b> (the enum's zero value):
    ///     the warning lines are the survey of role-less readers a cluster is armed from.
    /// </summary>
    AuditOnly = 0,

    /// <summary>
    ///     A caller without one of the reader roles is refused with <c>403</c> and the reason body.
    /// </summary>
    Enforce = 1,

    /// <summary>
    ///     The role half is not checked and nothing is logged: the scope-only behaviour before the reader roles existed.
    ///     Only a way back for a cluster whose survey lines are too noisy; never the target state.
    /// </summary>
    Off = 2
}

/// <summary>
///     Staged role check of the tenant read surface of the service (every action under
///     <see cref="Constants.TenantCommunicationApiReadOnlyPolicy" />). Bound from <see cref="SectionName" />, i.e.
///     <c>OCTO_COMMUNICATIONREADAUTHORIZATION__MODE</c>.
/// </summary>
/// <remarks>
///     Staged like the write check (<see cref="CommunicationWriteAuthorizationOptions" />): the code default is
///     <see cref="CommunicationReadAuthorizationMode.AuditOnly" />, a cluster is switched to
///     <see cref="CommunicationReadAuthorizationMode.Enforce" /> by configuration once its survey shows no legitimate
///     reader without a reader role.
/// </remarks>
internal class CommunicationReadAuthorizationOptions
{
    /// <summary>
    ///     Configuration section.
    /// </summary>
    public const string SectionName = "CommunicationReadAuthorization";

    /// <summary>
    ///     Enforcement mode; <see cref="CommunicationReadAuthorizationMode.AuditOnly" /> is the enum's zero value, so an
    ///     unbound section keeps every reader passing and logs the would-be refusals.
    /// </summary>
    public CommunicationReadAuthorizationMode Mode { get; set; } = CommunicationReadAuthorizationMode.AuditOnly;
}
