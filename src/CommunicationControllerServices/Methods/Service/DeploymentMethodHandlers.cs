using static Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service.PipelineTriggerSelectionSupport;
using System.Text.Json;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Meshmakers.Octo.Services.Methods;
using static Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service.CommunicationMethodSupport;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;

/// <summary>
///     The Communication-enabled gate of the resource-creating deployment operations (AB#4255), shared by the REST endpoints of
///     <c>DeploymentSiteController</c> and the methods of AB#9050: deploying creates operator-managed cluster resources, which
///     must not happen on a tenant whose Communication is disabled (the tenant delete guard only sees the flag, and a site or
///     workload deployed afterwards would be orphaned). Undeploy stays open so remediation always works.
/// </summary>
internal static class CommunicationEnabledGate
{
    /// <summary>The text of the refusal (REST 409 <c>OperationFailedErrorDto</c>, method <c>COMMUNICATION_DISABLED</c>).</summary>
    public static string DisabledMessage(string tenantId) =>
        $"Communication is disabled for tenant '{tenantId}'. Enable it first (EnableCommunication) before deploying deploymentSites or workloads.";

    /// <summary>
    ///     <c>null</c> when Communication is enabled for the tenant; otherwise the refusal text, after one WARN line naming the
    ///     operation and the tenant (as REST logged it).
    /// </summary>
    public static async Task<string?> RefusalAsync(IConfigurationService configurationService, ILogger logger,
        string tenantId, string operation)
    {
        if (await configurationService.IsEnabledAsync(tenantId).ConfigureAwait(false))
        {
            return null;
        }

        logger.LogWarning("Rejected {Operation} for tenant '{TenantId}': Communication is disabled", operation, tenantId);
        return DisabledMessage(tenantId);
    }
}

/// <summary>
///     Handler of <c>System.Communication/DeploymentSite.Deploy-1</c> (AB#9050). REST parity: <c>POST DeploymentSite/deploy</c>
///     (<c>DeploymentSiteController.DeployDeploymentSiteAsync</c>): the Communication-enabled gate, then
///     <see cref="IDeploymentSiteService.DeployDeploymentSiteAsync" />.
/// </summary>
/// <remarks>
///     A refusal of the service (<see cref="DeploymentSiteServiceException" />: the site does not exist, it is an Edge site) is
///     <c>DEPLOYMENT_SITE_DEPLOY_FAILED</c> with the text REST answered (400); any other exception surfaces as
///     <c>METHOD_HANDLER_FAILED</c> (REST: 500), its text stays in the log.
/// </remarks>
internal sealed class DeploymentSiteDeployHandler(
    IDeploymentSiteService deploymentSiteService,
    IConfigurationService configurationService,
    ILogger<DeploymentSiteDeployHandler> logger) : ICkMethodHandler<DeploymentSiteDeployParameters>
{
    public async Task<CkMethodOutcome> HandleAsync(CkMethodContext<DeploymentSiteDeployParameters> context,
        CancellationToken cancellationToken)
    {
        // AB#9048: the services below judge this caller, not "no caller" (CommunicationMethodCaller)
        using var methodCaller = CommunicationMethodCaller.Begin(context);
        if (!TryGetTarget(context, out var deploymentSiteRtId))
        {
            return CkMethodOutcome.TargetNotFound();
        }

        if (await CommunicationEnabledGate.RefusalAsync(configurationService, logger, context.TenantId,
                "deploymentSite deploy").ConfigureAwait(false) is { } refusal)
        {
            return CkMethodOutcome.Fail(CommunicationMethodErrors.CommunicationDisabled, MessageParameters(refusal));
        }

        try
        {
            await deploymentSiteService.DeployDeploymentSiteAsync(context.TenantId, deploymentSiteRtId)
                .ConfigureAwait(false);
            return CkMethodOutcome.Ok();
        }
        catch (DeploymentSiteServiceException e)
        {
            logger.LogError(e, "Error deploying deploymentSite (CK method, invocation {InvocationId})",
                context.InvocationId);
            return CkMethodOutcome.Fail(CommunicationMethodErrors.DeploymentSiteDeployFailed,
                MessageParameters(e.Message));
        }
    }
}

/// <summary>
///     Handler of <c>System.Communication/DeploymentSite.Undeploy-1</c> (AB#9050). REST parity:
///     <c>POST DeploymentSite/undeploy</c> (<c>DeploymentSiteController.UndeployDeploymentSiteAsync</c>):
///     <see cref="IDeploymentSiteService.UndeployDeploymentSiteAsync" />, also while Communication is disabled.
/// </summary>
internal sealed class DeploymentSiteUndeployHandler(
    IDeploymentSiteService deploymentSiteService,
    ILogger<DeploymentSiteUndeployHandler> logger) : ICkMethodHandler<DeploymentSiteUndeployParameters>
{
    public async Task<CkMethodOutcome> HandleAsync(CkMethodContext<DeploymentSiteUndeployParameters> context,
        CancellationToken cancellationToken)
    {
        // AB#9048: the services below judge this caller, not "no caller" (CommunicationMethodCaller)
        using var methodCaller = CommunicationMethodCaller.Begin(context);
        if (!TryGetTarget(context, out var deploymentSiteRtId))
        {
            return CkMethodOutcome.TargetNotFound();
        }

        try
        {
            await deploymentSiteService.UndeployDeploymentSiteAsync(context.TenantId, deploymentSiteRtId)
                .ConfigureAwait(false);
            return CkMethodOutcome.Ok();
        }
        catch (DeploymentSiteServiceException e)
        {
            logger.LogError(e, "Error undeploying deploymentSite (CK method, invocation {InvocationId})",
                context.InvocationId);
            return CkMethodOutcome.Fail(CommunicationMethodErrors.DeploymentSiteUndeployFailed,
                MessageParameters(e.Message));
        }
    }
}

/// <summary>
///     Handler of <c>System.Communication/DeployableWorkload.Deploy-1</c> (AB#9050). REST parity:
///     <c>POST DeploymentSite/workloads/deploy</c> (<c>DeploymentSiteController.DeployWorkloadAsync</c>): the
///     Communication-enabled gate, then <see cref="IDeploymentSiteService.DeployWorkloadAsync" />; the warning of AB#7428 is the
///     result (<c>warning</c>, absent when the deploy had none - REST answers 204 then, 200 with the warning otherwise).
/// </summary>
internal sealed class DeployableWorkloadDeployHandler(
    IDeploymentSiteService deploymentSiteService,
    IConfigurationService configurationService,
    ILogger<DeployableWorkloadDeployHandler> logger)
    : ICkMethodHandler<DeployableWorkloadDeployParameters, DeployableWorkloadDeployResult>
{
    public async Task<CkMethodOutcome<DeployableWorkloadDeployResult>> HandleAsync(
        CkMethodContext<DeployableWorkloadDeployParameters> context, CancellationToken cancellationToken)
    {
        // AB#9048: the services below judge this caller, not "no caller" (CommunicationMethodCaller)
        using var methodCaller = CommunicationMethodCaller.Begin(context);
        if (!TryGetTarget(context, out var workloadRtId))
        {
            return CkMethodOutcome<DeployableWorkloadDeployResult>.TargetNotFound();
        }

        if (await CommunicationEnabledGate.RefusalAsync(configurationService, logger, context.TenantId,
                "workload deploy").ConfigureAwait(false) is { } refusal)
        {
            return CkMethodOutcome<DeployableWorkloadDeployResult>.Fail(CommunicationMethodErrors.CommunicationDisabled,
                MessageParameters(refusal));
        }

        try
        {
            var warning = await deploymentSiteService.DeployWorkloadAsync(context.TenantId, workloadRtId)
                .ConfigureAwait(false);
            return new DeployableWorkloadDeployResult
            {
                Value = new RtWorkloadDeployResultRecord { Warning = string.IsNullOrEmpty(warning) ? null : warning }
            };
        }
        catch (DeploymentSiteServiceException e)
        {
            logger.LogError(e, "Error deploying workload (CK method, invocation {InvocationId})", context.InvocationId);
            return CkMethodOutcome<DeployableWorkloadDeployResult>.Fail(CommunicationMethodErrors.WorkloadDeployFailed,
                MessageParameters(e.Message));
        }
    }
}

/// <summary>
///     Handler of <c>System.Communication/DeployableWorkload.Undeploy-1</c> (AB#9050). REST parity:
///     <c>POST DeploymentSite/workloads/undeploy</c> (<c>DeploymentSiteController.UndeployWorkloadAsync</c>):
///     <see cref="IDeploymentSiteService.UndeployWorkloadAsync" />, also while Communication is disabled.
/// </summary>
internal sealed class DeployableWorkloadUndeployHandler(
    IDeploymentSiteService deploymentSiteService,
    ILogger<DeployableWorkloadUndeployHandler> logger) : ICkMethodHandler<DeployableWorkloadUndeployParameters>
{
    public async Task<CkMethodOutcome> HandleAsync(CkMethodContext<DeployableWorkloadUndeployParameters> context,
        CancellationToken cancellationToken)
    {
        // AB#9048: the services below judge this caller, not "no caller" (CommunicationMethodCaller)
        using var methodCaller = CommunicationMethodCaller.Begin(context);
        if (!TryGetTarget(context, out var workloadRtId))
        {
            return CkMethodOutcome.TargetNotFound();
        }

        try
        {
            await deploymentSiteService.UndeployWorkloadAsync(context.TenantId, workloadRtId).ConfigureAwait(false);
            return CkMethodOutcome.Ok();
        }
        catch (DeploymentSiteServiceException e)
        {
            logger.LogError(e, "Error undeploying workload (CK method, invocation {InvocationId})", context.InvocationId);
            return CkMethodOutcome.Fail(CommunicationMethodErrors.WorkloadUndeployFailed, MessageParameters(e.Message));
        }
    }
}

/// <summary>
///     Handler of <c>System.Communication/AdapterPool.Scale-1</c> (AB#9050). REST parity:
///     <c>POST DeploymentSite/workloads/adapter-pool/scale</c> (<c>DeploymentSiteController.ScaleAdapterPoolAsync</c>): a
///     negative count is refused first (<c>METHOD_VALIDATION_FAILED</c>, field <c>replicas</c>; REST 400), then the
///     Communication-enabled gate, then <see cref="IDeploymentSiteService.ScaleAdapterPoolAsync" />; the result is the count the
///     operator was asked for.
/// </summary>
internal sealed class AdapterPoolScaleHandler(
    IDeploymentSiteService deploymentSiteService,
    IConfigurationService configurationService,
    ILogger<AdapterPoolScaleHandler> logger) : ICkMethodHandler<AdapterPoolScaleParameters, AdapterPoolScaleResult>
{
    /// <summary>The reason of the validation failure of a negative count.</summary>
    internal const string NegativeReplicas = "negative";

    public async Task<CkMethodOutcome<AdapterPoolScaleResult>> HandleAsync(
        CkMethodContext<AdapterPoolScaleParameters> context, CancellationToken cancellationToken)
    {
        // AB#9048: the services below judge this caller, not "no caller" (CommunicationMethodCaller)
        using var methodCaller = CommunicationMethodCaller.Begin(context);
        if (!TryGetTarget(context, out var poolWorkloadRtId))
        {
            return CkMethodOutcome<AdapterPoolScaleResult>.TargetNotFound();
        }

        var replicas = context.Parameters.Replicas;
        if (replicas < 0)
        {
            return CkMethodOutcome<AdapterPoolScaleResult>.ValidationFailed("replicas", NegativeReplicas);
        }

        if (await CommunicationEnabledGate.RefusalAsync(configurationService, logger, context.TenantId,
                "adapter deploymentSite scale").ConfigureAwait(false) is { } refusal)
        {
            return CkMethodOutcome<AdapterPoolScaleResult>.Fail(CommunicationMethodErrors.CommunicationDisabled,
                MessageParameters(refusal));
        }

        try
        {
            var effective = await deploymentSiteService.ScaleAdapterPoolAsync(context.TenantId, poolWorkloadRtId,
                replicas).ConfigureAwait(false);
            return new AdapterPoolScaleResult { Value = new RtAdapterPoolScaleResultRecord { Replicas = effective } };
        }
        catch (DeploymentSiteServiceException e)
        {
            logger.LogError(e, "Error scaling adapter deploymentSite (CK method, invocation {InvocationId})",
                context.InvocationId);
            return CkMethodOutcome<AdapterPoolScaleResult>.Fail(CommunicationMethodErrors.AdapterPoolScaleFailed,
                MessageParameters(e.Message));
        }
    }
}

/// <summary>
///     AB#9387: the trigger selection of <c>PipelineTrigger.DeployAll-1</c> / <c>UndeployAll-1</c> and its refusal. Shared by
///     both handlers and the REST facade's direct path, so a selection means the same on every path.
/// </summary>
internal static class PipelineTriggerSelectionSupport
{
    /// <summary>The selection of a DeployAll call; none of the parameters given is every trigger of the tenant.</summary>
    public static PipelineTriggerSelection SelectionOf(PipelineTriggerDeployAllParameters? parameters) =>
        parameters is null
            ? PipelineTriggerSelection.All
            : new PipelineTriggerSelection(parameters.TriggerRtIds?.ToList(), parameters.PipelineRtId,
                parameters.DataFlowRtId);

    /// <summary>The selection of an UndeployAll call; none of the parameters given is every trigger of the tenant.</summary>
    public static PipelineTriggerSelection SelectionOf(PipelineTriggerUndeployAllParameters? parameters) =>
        parameters is null
            ? PipelineTriggerSelection.All
            : new PipelineTriggerSelection(parameters.TriggerRtIds?.ToList(), parameters.PipelineRtId,
                parameters.DataFlowRtId);

    /// <summary>
    ///     Deploys the selection; no selection calls the tenant-wide <see cref="ITriggerManagementService.UpdateScheduleAsync(string)" />
    ///     exactly as before AB#9387.
    /// </summary>
    public static Task DeployAsync(ITriggerManagementService service, string tenantId, PipelineTriggerSelection selection) =>
        selection.IsAll ? service.UpdateScheduleAsync(tenantId) : service.UpdateScheduleAsync(tenantId, selection);

    /// <summary>
    ///     Undeploys the selection; no selection calls the tenant-wide <see cref="ITriggerManagementService.RemoveScheduleAsync(string)" />
    ///     exactly as before AB#9387.
    /// </summary>
    public static Task UndeployAsync(ITriggerManagementService service, string tenantId, PipelineTriggerSelection selection) =>
        selection.IsAll ? service.RemoveScheduleAsync(tenantId) : service.RemoveScheduleAsync(tenantId, selection);

    /// <summary>The parameter names of the selection (case-insensitive, as <c>CkMethodJson</c> reads them).</summary>
    internal static readonly IReadOnlySet<string> SelectionParameters =
        new HashSet<string>(["triggerRtIds", "pipelineRtId", "dataFlowRtId"], StringComparer.OrdinalIgnoreCase);

    internal const string UnknownParameterMessage =
        "The call has a parameter other than triggerRtIds, pipelineRtId and dataFlowRtId; nothing was changed. To act on " +
        "every trigger of the tenant, call the method without parameters.";

    internal const string DuplicateParameterMessage =
        "The call names a parameter more than once (names compare case-insensitively); nothing was changed.";

    internal const string NoParameterMessage =
        "The call sets none of triggerRtIds, pipelineRtId and dataFlowRtId to a value; nothing was changed. To act on every " +
        "trigger of the tenant, call the method without parameters.";

    /// <summary>
    ///     AB#5701: fail-closed check of the raw parameters of <c>DeployAll-1</c> / <c>UndeployAll-1</c>, before the selection is
    ///     read. The parameter record ignores unknown members, so a misspelled parameter (<c>{"triggerIds":[...]}</c>) would
    ///     read as no selection and act on every trigger of the tenant; the GraphQL schema refuses it, other transports (bus,
    ///     in-process, pipeline) do not. Refused: a member that is no selection parameter, a parameter named more than once
    ///     (case-insensitive; the host binds the last value), and an object whose members are all <c>null</c>. Only parameters without any member (<c>{}</c>, empty, as the generated clients and the 4.19 document
    ///     send them) act on every trigger, as before. A payload that is no JSON object never gets here (the host answers
    ///     <c>METHOD_VALIDATION_FAILED</c> when it cannot read the parameter record).
    /// </summary>
    /// <returns>The refusal text, or <c>null</c> when the parameters may be read as a selection.</returns>
    internal static string? RawSelectionRefusal(string? parametersJson)
    {
        if (string.IsNullOrWhiteSpace(parametersJson))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(parametersJson);
        }
        catch (JsonException)
        {
            return null; // the host refused it already; nothing is read from it
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var setsAMember = false;
            foreach (var member in document.RootElement.EnumerateObject())
            {
                if (!SelectionParameters.Contains(member.Name))
                {
                    return UnknownParameterMessage;
                }

                // The host binds the last of repeated names; {"pipelineRtId":"..","pipelineRtId":null} would read as no
                // selection, so a repeated name is refused, whatever its values.
                if (!seen.Add(member.Name))
                {
                    return DuplicateParameterMessage;
                }

                setsAMember |= member.Value.ValueKind != JsonValueKind.Null;
            }

            return seen.Count == 0 || setsAMember ? null : NoParameterMessage;
        }
    }

    /// <summary>
    ///     The method parameters of a REST call without a body: an object without any member (<c>{}</c>), which
    ///     <see cref="RawSelectionRefusal" /> lets through as every trigger. The generated parameter records serialize every
    ///     member, also <c>null</c> ones, and an object whose members are all <c>null</c> is refused.
    /// </summary>
    internal static readonly object NoSelectionParameters = new Dictionary<string, object?>();

    /// <summary>The declared error for <see cref="RawSelectionRefusal" />'s refusal (<c>reason</c> selection-invalid).</summary>
    public static CkMethodOutcome RawSelectionFailure(string code, string refusal) =>
        SelectionFailure(code, PipelineTriggerSelectionException.Invalid(refusal));

    /// <summary>Parameter <c>reason</c> of a refused selection.</summary>
    public const string SelectionInvalid = "selection-invalid";

    /// <summary>Parameter <c>reason</c> of a pipeline or data flow without triggers.</summary>
    public const string SelectionEmpty = "selection-empty";

    /// <summary>
    ///     The declared error of the method (<paramref name="code" />: <c>PIPELINE_TRIGGERS_DEPLOY_FAILED</c> or
    ///     <c>_UNDEPLOY_FAILED</c>) for a refused selection: parameter <c>message</c> with the text (it names only the cause and
    ///     the given ids) and parameter <c>reason</c> (<see cref="SelectionInvalid" /> / <see cref="SelectionEmpty" />). No code
    ///     of its own: a new error code is a Major of System.Communication (row M8).
    /// </summary>
    public static CkMethodOutcome SelectionFailure(string code, PipelineTriggerSelectionException e) =>
        CkMethodOutcome.Fail(code,
            (CommunicationMethodErrors.MessageParameter, e.Message),
            (CommunicationRestFacade.ReasonParameter, e.IsEmpty ? SelectionEmpty : SelectionInvalid));
}

/// <summary>
///     Handler of the static <c>System.Communication/PipelineTrigger.DeployAll-1</c> (AB#9050). REST parity:
///     <c>POST PipelineTrigger/deploy</c> (<c>PipelineTriggerController.DeployTrigger</c>):
///     <see cref="ITriggerManagementService.UpdateScheduleAsync(string, PipelineTriggerSelection)" /> for the call's tenant.
/// </summary>
/// <remarks>
///     REST answers every failure 400 with the exception text; the method answers <c>PIPELINE_TRIGGERS_DEPLOY_FAILED</c> with
///     the caller-safe text (<see cref="CommunicationMethodSupport.FailureMessage" />: the text of the controller's own
///     exceptions, otherwise a fixed text with the invocation id), which the REST facade answers with 400.
/// </remarks>
internal sealed class PipelineTriggerDeployAllHandler(
    ITriggerManagementService triggerManagementService,
    ILogger<PipelineTriggerDeployAllHandler> logger) : ICkMethodHandler<PipelineTriggerDeployAllParameters>
{
    public async Task<CkMethodOutcome> HandleAsync(CkMethodContext<PipelineTriggerDeployAllParameters> context,
        CancellationToken cancellationToken)
    {
        // AB#9048: the services below judge this caller, not "no caller" (CommunicationMethodCaller)
        using var methodCaller = CommunicationMethodCaller.Begin(context);
        try
        {
            if (RawSelectionRefusal(context.Request.ParametersJson) is { } refusal)
            {
                return RawSelectionFailure(CommunicationMethodErrors.PipelineTriggersDeployFailed, refusal);
            }

            await DeployAsync(triggerManagementService, context.TenantId, SelectionOf(context.Parameters))
                .ConfigureAwait(false);
            return CkMethodOutcome.Ok();
        }
        catch (PipelineTriggerSelectionException e)
        {
            return SelectionFailure(CommunicationMethodErrors.PipelineTriggersDeployFailed, e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Failed to deploy triggers for tenant (CK method, invocation {InvocationId})",
                context.InvocationId);
            return CkMethodOutcome.Fail(CommunicationMethodErrors.PipelineTriggersDeployFailed,
                MessageParameters(FailureMessage(e, "The pipeline triggers could not be deployed", context,
                    context.CallerAccessToken)));
        }
    }
}

/// <summary>
///     Handler of the static <c>System.Communication/PipelineTrigger.UndeployAll-1</c> (AB#9050). REST parity:
///     <c>POST PipelineTrigger/undeploy</c> (<c>PipelineTriggerController.UndeployTrigger</c>):
///     <see cref="ITriggerManagementService.RemoveScheduleAsync(string, PipelineTriggerSelection)" /> for the call's tenant. Failures as
///     <see cref="PipelineTriggerDeployAllHandler" />.
/// </summary>
internal sealed class PipelineTriggerUndeployAllHandler(
    ITriggerManagementService triggerManagementService,
    ILogger<PipelineTriggerUndeployAllHandler> logger) : ICkMethodHandler<PipelineTriggerUndeployAllParameters>
{
    public async Task<CkMethodOutcome> HandleAsync(CkMethodContext<PipelineTriggerUndeployAllParameters> context,
        CancellationToken cancellationToken)
    {
        // AB#9048: the services below judge this caller, not "no caller" (CommunicationMethodCaller)
        using var methodCaller = CommunicationMethodCaller.Begin(context);
        try
        {
            if (RawSelectionRefusal(context.Request.ParametersJson) is { } refusal)
            {
                return RawSelectionFailure(CommunicationMethodErrors.PipelineTriggersUndeployFailed, refusal);
            }

            await UndeployAsync(triggerManagementService, context.TenantId, SelectionOf(context.Parameters))
                .ConfigureAwait(false);
            return CkMethodOutcome.Ok();
        }
        catch (PipelineTriggerSelectionException e)
        {
            return SelectionFailure(CommunicationMethodErrors.PipelineTriggersUndeployFailed, e);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Failed to undeploy triggers for tenant (CK method, invocation {InvocationId})",
                context.InvocationId);
            return CkMethodOutcome.Fail(CommunicationMethodErrors.PipelineTriggersUndeployFailed,
                MessageParameters(FailureMessage(e, "The pipeline triggers could not be undeployed", context,
                    context.CallerAccessToken)));
        }
    }
}
