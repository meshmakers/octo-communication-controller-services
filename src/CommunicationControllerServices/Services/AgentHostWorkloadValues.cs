using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     AB#11118: the Helm value paths the controller sets on every deploy of an <c>AgentHostWorkload</c>. The agent
///     host chart (AB#11119) reads exactly these; the two <c>secrets.*</c> paths go secret-flagged, so the operator puts
///     them into <c>{release}-octo-secrets</c> and the chart mounts them as a file (never an environment variable).
/// </summary>
internal static class AgentHostWorkloadValues
{
    /// <summary>The host client's id (Secret tier).</summary>
    internal const string HostClientIdPath = "secrets.hostClientId";

    /// <summary>The host client's secret (Secret tier).</summary>
    internal const string HostClientSecretPath = "secrets.hostClientSecret";

    /// <summary>The tenant the host enrols in.</summary>
    internal const string TenantIdPath = "agentHost.tenantId";

    /// <summary>The host id: the workload's rtId, the id the AI service checks at enrolment.</summary>
    internal const string HostIdPath = "agentHost.hostId";

    /// <summary>The host kind, always <see cref="ContainerKind" />.</summary>
    internal const string KindPath = "agentHost.kind";

    internal const string ContainerKind = "Container";

    private static readonly string[] ReservedPaths = [HostClientIdPath, HostClientSecretPath, TenantIdPath, HostIdPath, KindPath];

    /// <summary>Whether <paramref name="path" /> is one of the controller's paths (case-insensitive, trimmed).</summary>
    internal static bool IsReserved(string? path)
    {
        var trimmed = path?.Trim();
        return !string.IsNullOrEmpty(trimmed) &&
               ReservedPaths.Contains(trimmed, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The five values of one deploy.</summary>
    internal static IReadOnlyList<ValueOverrideDto> Build(string tenantId, OctoObjectId workloadRtId,
        AgentHostClientCredentials credentials)
    {
        return
        [
            new ValueOverrideDto { Path = HostClientIdPath, Value = credentials.ClientId, IsSecret = true },
            new ValueOverrideDto { Path = HostClientSecretPath, Value = credentials.ClientSecret, IsSecret = true },
            new ValueOverrideDto { Path = TenantIdPath, Value = tenantId, IsSecret = false },
            new ValueOverrideDto { Path = HostIdPath, Value = workloadRtId.ToString(), IsSecret = false },
            new ValueOverrideDto { Path = KindPath, Value = ContainerKind, IsSecret = false },
        ];
    }
}
