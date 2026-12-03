
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Services.Infrastructure.Services;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices;

internal static class Constants
{
    private const string TenantId = "tenantId";
    private const string DeploymentSiteName = "deploymentSite-name";
    private const string AdapterRtId = "adapter-rtId";
    private const string AdapterCkTypeId = "adapter-ckTypeId";

    /// <summary>
    /// Tenant configuration key of the Communication enabled flag. The literal is owned by
    /// octo-common-services so the asset repository's delete/detach guard reads the same key (AB#4255).
    /// </summary>
    public const string CommunicationControllerServiceEnabledKey = TenantCapabilityConfigurationKeys.Communication;

    /// <summary>
    /// Tenant configuration key of the on-demand lifecycle configuration (AB#4914). Same
    /// key-value store as the enabled flag; carries <c>CommunicationLifecycleConfiguration</c>
    /// (currently just the per-tenant ScaleToZeroEnabled gate, default off).
    /// </summary>
    public const string CommunicationLifecycleConfigurationKey = "communicationLifecycle";

    public const string CommunicationControllerServiceIdentityDataVersionKey = "CommunicationControllerServicesIdentityData";
    public const int CommunicationControllerServiceIdentityDataVersionValue = 3;

    /// <summary>
    /// The OctoMesh delegation ("on-behalf-of") grant type (AB#5026), put on every provisioned
    /// pipeline service account by <see cref="Services.PipelineServiceAccountProvisioningService"/>.
    /// <para>
    /// Duende gates its extension-grant validators on the client's own <c>AllowedGrantTypes</c>, so a
    /// service account without this URN has its delegation request rejected before
    /// <c>OnBehalfOfGrantValidator</c> runs — which is why it is seeded now (AB#5027) rather than
    /// when AB#5031 lands, when adding it would mean touching every already-provisioned tenant.
    /// </para>
    /// <para>
    /// The literal is duplicated on purpose: the canonical definition is
    /// <c>DelegationConstants.OnBehalfOfGrantType</c> in the <c>IdentityServices</c> web assembly,
    /// which is not referenceable from here (nor from <c>octo-sdk</c>); the mesh adapter's
    /// <c>ServiceAccountTokenService.OnBehalfOfGrantType</c> carries the same copy. Promoting it into
    /// a shared package is worth doing when one of these repos next needs a contract change anyway.
    /// </para>
    /// </summary>
    public const string OnBehalfOfGrantType = "urn:meshmakers:params:oauth:grant-type:on-behalf-of";

    /// <summary>
    ///     AB#5114: the impersonation grant — a client with a <c>System.Identity/MayActAs</c> edge
    ///     obtains a client-credentials-shaped token for the target it may act for. Every
    ///     reconciled pipeline service account carries it, because adapter-default accounts are
    ///     the ACTORS for standalone/override accounts (the edge, not this grant permission, is
    ///     what actually authorizes a concrete pairing).
    /// </summary>
    public const string ImpersonationGrantType = "urn:meshmakers:params:oauth:grant-type:impersonate";

    /// <summary>
    ///     API scope of the AI service's central-key LLM gateway. Every pipeline service account is allowed it,
    ///     so the mesh adapter can call the gateway with the account's token (the gateway takes the tenant from the
    ///     token). Registered by the identity service (System.Identity.Bootstrap 1.10.0); the literal is duplicated from
    ///     the AI service's <c>LlmGatewayConstants.InvokeScope</c>. The scope alone opens nothing: the gateway also needs
    ///     the tenant's <c>KeySource=CentralKey</c>, a monthly cap and the central key.
    /// </summary>
    public const string LlmGatewayInvokeScope = "ai.llm.invoke";
    
    /// <summary>
    ///     Policy for system api authorization
    /// </summary>
    public const string SystemCommunicationApiPolicy = "SystemCommunicationApiPolicy";

    /// <summary>
    ///     Policy of the system diagnostics routes (AB#10133): scope <c>octo_api</c>, a token of the system tenant and
    ///     <c>TenantManagement</c> there; the tenant and role half staged by <c>OperatorHubIdentity:Mode</c>.
    /// </summary>
    public const string SystemDiagnosticsPolicy = "SystemDiagnosticsPolicy";
    
    /// <summary>
    ///     Policy for tenant api read only authorization
    /// </summary>
    public const string TenantCommunicationApiReadOnlyPolicy = "TenantCommunicationApiReadOnlyPolicy";
    
    /// <summary>
    ///     Policy for tenant api read write authorization
    /// </summary>
    public const string TenantCommunicationApiReadWritePolicy = "SystemCommunicationApiReadWritePolicy";

    /// <summary>
    ///     Policy of the two CD endpoints (<c>PATCH Workload/{id}/chart-version</c>, <c>POST DeploymentSite/workloads/deploy</c>):
    ///     like <see cref="TenantCommunicationApiReadWritePolicy" />, and the narrow CD role <c>WorkloadDeployment</c> passes too
    ///     (AB#9894).
    /// </summary>
    public const string TenantCommunicationWorkloadDeployPolicy = "TenantCommunicationWorkloadDeployPolicy";

    /// <summary>
    ///     Policy for enabling and disabling the communication capability of a tenant: full-access scope plus the tenant role
    ///     <c>TenantManagement</c> (AB#7319)
    /// </summary>
    public const string TenantCommunicationCapabilityTogglePolicy = "TenantCommunicationCapabilityTogglePolicy";

    public static string? GetTenantId(this HttpContext httpContext)
    {
        return (string?)httpContext.GetRouteValue(TenantId);
    }
    
    public static string? GetPoolName(this HttpContext httpContext)
    {
        return httpContext.Request.Headers[DeploymentSiteName];
    }
    
    public static RtEntityId? GetAdapterRtEntityId(this HttpContext httpContext)
    {
        var rtId = (string?) httpContext.Request.Headers[AdapterRtId];
        var ckTypeId = (string?) httpContext.Request.Headers[AdapterCkTypeId];
        if (!string.IsNullOrWhiteSpace(rtId) && !string.IsNullOrWhiteSpace(ckTypeId))
        {
            return new RtEntityId(new RtCkId<CkTypeId>(ckTypeId), new OctoObjectId(rtId));
        }

        return null;
    }
}