using Meshmakers.Octo.Communication.Contracts;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices;

/// <summary>
///     The OAuth scopes the OpenAPI document names per authorization policy (<c>SwaggerOptions.PolicyScopeMapping</c>).
///     An action whose policy is missing here is described as needing no Bearer token and no scope, and Swagger UI sends
///     none ("Try it out" then gets a 401). <c>SwaggerPolicyScopesTests</c> checks that every policy of a controller
///     action has an entry.
/// </summary>
internal static class SwaggerPolicyScopes
{
    public static Dictionary<string, IEnumerable<string>> Create() => new()
    {
        { Constants.TenantCommunicationCapabilityTogglePolicy, [CommonConstants.OctoApiFullAccess] },
        { Constants.SystemCommunicationApiPolicy, [CommonConstants.OctoApiFullAccess] },
        { Constants.SystemDiagnosticsPolicy, [CommonConstants.OctoApiFullAccess] },
        { Constants.TenantCommunicationApiReadWritePolicy, [CommonConstants.OctoApiFullAccess] },
        // The two CD endpoints (chart version, workload deploy) need the full scope like every write.
        { Constants.TenantCommunicationWorkloadDeployPolicy, [CommonConstants.OctoApiFullAccess] },
        { Constants.TenantCommunicationApiReadOnlyPolicy, [CommonConstants.OctoApiReadOnly] }
    };
}
