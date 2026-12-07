using Meshmakers.Octo.Backend.CommunicationControllerServices.Models;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;

/// <summary>
///     AB#6550: builds the read-only answer of <c>GET {tenantId}/v1/serviceAccount/roleGrants</c> - the grants of the
///     tenant with their verdicts, and per adapter the roles its own account receives, the roles the last reconcile
///     materialised, and the pipelines that run as it (everyone who gets a granted role through the shared account).
/// </summary>
public interface IPipelineRoleGrantReportService
{
    /// <summary>Builds the report; repository failures propagate.</summary>
    Task<PipelineRoleGrantReportDto> BuildAsync(string tenantId);
}

/// <inheritdoc />
internal sealed class PipelineRoleGrantReportService(
    IPipelineRoleGrantResolver resolver,
    ICommunicationRepository communicationRepository,
    IPipelineServiceAccountResolver serviceAccountResolver,
    IOptions<CommunicationControllerOptions> options,
    IWorkloadTemplateResolver? templateResolver = null) : IPipelineRoleGrantReportService
{
    /// <summary>Mode of an account whose roles follow its declaration; the grants apply.</summary>
    internal const string DeclarativeMode = "Declarative";

    /// <summary>Mode of an account without <c>AssignedRoleNames</c>; roles unmanaged, grants not applied.</summary>
    internal const string LegacyMode = "Legacy";

    /// <summary>Mode of an account that names another installation or tenant; never a grant target.</summary>
    internal const string ForeignIdentityMode = "ForeignIdentity";

    /// <summary>Mode of an adapter without an account yet.</summary>
    internal const string NotProvisionedMode = "NotProvisioned";

    /// <inheritdoc />
    public async Task<PipelineRoleGrantReportDto> BuildAsync(string tenantId)
    {
        var plan = await resolver.ResolveAsync(tenantId);
        var grants = plan.Grants.Select(g => new PipelineRoleGrantDto(
            g.RtId, g.WellKnownName, g.Blueprint, g.AllAdapters ? "AllAdapters" : "ListedAdapters", g.Enabled, g.State,
            g.IgnoredReason, g.GrantedRoles,
            g.RefusedRoles.Select(r => new PipelineRoleGrantRefusalDto(r.RoleName, r.Reason, r.Message)).ToList(),
            g.ReachedAdapterRtIds, g.UnmatchedAdapterReferences)).ToList();

        var ownNames = ServiceAccountOwnIssuer.OwnNames(options.Value.AuthorityUrl, templateResolver, tenantId)
            .ToList();
        var accounts = new List<PipelineRoleGrantAccountDto>();
        var adapters = await communicationRepository.GetAdaptersAsync(tenantId);
        foreach (var adapter in adapters.OrderBy(a => a.Name ?? a.RtId.ToString(), StringComparer.Ordinal))
        {
            var configuration = await serviceAccountResolver.GetAdapterDefaultAsync(tenantId, adapter.RtId);
            var granted = plan.IsReadable ? plan.RolesFor(adapter.RtId.ToString()) : [];
            var mode = configuration == null
                ? NotProvisionedMode
                : ForeignIdentity(configuration, tenantId, ownNames)
                    ? ForeignIdentityMode
                    : configuration.AssignedRoleNames == null
                        ? LegacyMode
                        : DeclarativeMode;
            var applies = mode is DeclarativeMode or NotProvisionedMode;

            var pipelineNames = new List<string>();
            var pipelines = await communicationRepository.GetPipelinesAsync(tenantId,
                new RtEntityId(adapter.CkTypeId!, adapter.RtId));
            foreach (var pipeline in pipelines)
            {
                var resolution = await serviceAccountResolver.ResolveAsync(tenantId, pipeline.RtId, adapter.RtId);
                if (resolution.Source != PipelineServiceAccountSource.PipelineOverride)
                {
                    pipelineNames.Add(pipeline.Name ?? pipeline.RtId.ToString());
                }
            }

            accounts.Add(new PipelineRoleGrantAccountDto(
                adapter.RtId.ToString(),
                adapter.Name,
                configuration?.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.ClientId)) as string,
                mode,
                applies ? granted : [],
                PipelineRoleGrantResolver.Strings(configuration?.GetAttributeValueOrDefault(
                    nameof(RtServiceAccountConfiguration.BlueprintGrantedRoleNames))),
                applies ? [] : granted,
                pipelineNames.Order(StringComparer.Ordinal).ToList()));
        }

        return new PipelineRoleGrantReportDto(plan.IsReadable, plan.Failure, grants, accounts);
    }

    private static bool ForeignIdentity(RtServiceAccountConfiguration configuration, string tenantId,
        IEnumerable<string?> ownNames)
    {
        var issuerUri = configuration.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.IssuerUri)) as string;
        var targetTenant = configuration.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.TenantId)) as string;
        return PipelineServiceAccountProvisioningService.ConvergeIssuerUri(issuerUri, ownNames) != null ||
               PipelineServiceAccountProvisioningService.ConvergeTenantId(targetTenant, tenantId) != null;
    }
}
