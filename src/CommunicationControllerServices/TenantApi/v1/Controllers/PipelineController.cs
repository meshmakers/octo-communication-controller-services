using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using Asp.Versioning;
using Duende.IdentityModel;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Models;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Microsoft.AspNetCore.Authorization;
using static Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service.CommunicationRestFacade;
using Microsoft.AspNetCore.Mvc;
using Meshmakers.Octo.Services.RestDeprecation;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;

/// <summary>
/// Manages edge and mesh pipelines
/// </summary>
[Authorize(AuthenticationSchemes = OidcConstants.AuthenticationSchemes.AuthorizationHeaderBearer)]
[ApiController]
[Route("{tenantId:tenantId}/v{version:apiVersion}/[controller]")]
[ApiVersion("1.0")]
public class PipelineController : ControllerBase
{
    private readonly ILogger<PipelineController> _logger;
    private readonly ITriggerManagementService _triggerManagementService;
    private readonly IAdapterService _adapterService;
    private readonly ICommunicationRepository _communicationRepository;
    private readonly ICommunicationEventService _eventService;

    /// <summary>
    /// Constructor
    /// </summary>
    public PipelineController(ILogger<PipelineController> logger,
        ITriggerManagementService triggerManagementService,
        IAdapterService adapterService,
        ICommunicationRepository communicationRepository,
        ICommunicationEventService eventService)
    {
        _logger = logger;
        _triggerManagementService = triggerManagementService;
        _adapterService = adapterService;
        _communicationRepository = communicationRepository;
        _eventService = eventService;
    }

    /// <summary>
    /// Retrieves the deployment state of a pipeline
    /// </summary>
    /// <param name="pipelineRtEntityId">The id of the pipeline.</param>
    /// <returns></returns>
    /// <remarks>A read: on the read-only policy, so the writer role of the write policy does not apply to it.</remarks>
    [HttpGet("status")]
    [Authorize(Constants.TenantCommunicationApiReadOnlyPolicy)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetDeploymentState([Required][FromQuery] RtEntityId pipelineRtEntityId)
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return NotFound(new ErrorResponse { ErrorMessage = "TenantId is null or empty"});
        }

        try
        {
            var deploymentState = await _adapterService.GetPipelineDeploymentStateAsync(tenantId, pipelineRtEntityId);
            return Ok(deploymentState);
        }
        catch (AdapterServiceException e)
        {
            _logger.LogError(e, "Pipeline deployment state retrieval failed (NotFound)");
            return NotFound(new ErrorResponse { ErrorMessage = e.Message});
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error during retrieval of pipeline deployment state");
            return BadRequest(new ErrorResponse { ErrorMessage = e.Message});
        }
    }


    /// <summary>
    /// Deploys the pipeline definition at the corresponding adapter
    /// </summary>
    /// <param name="adapterRtEntityId">The id of the adapter where the pipeline should be executed.</param>
    /// <param name="pipelineRtEntityId">The id of the pipeline.</param>
    /// <returns></returns>
    [HttpPost("deploy")]
    [Authorize(Constants.TenantCommunicationApiReadWritePolicy)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status400BadRequest)]
    [OctoRestDeprecated(Wave = CommunicationRestDeprecation.Wave3, Link = CommunicationRestDeprecation.MethodsLink)]
    public async Task<IActionResult> DeployPipeline([Required][FromQuery] string adapterRtEntityId, [Required][FromQuery] string pipelineRtEntityId)
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return NotFound(new ErrorResponse { ErrorMessage = "TenantId is null or empty"});
        }

        string pipelineDefinition;
        try
        {
            using var reader = new StreamReader(Request.Body, Encoding.UTF8);
            pipelineDefinition = await reader.ReadToEndAsync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error during deployment of pipeline");
            return BadRequest(new ErrorResponse { ErrorMessage = e.Message });
        }

        // AB#9049: facade of Pipeline.Deploy-1 (target = the pipeline, adapter and definition as parameters). Ids that are no
        // RtEntityId keep the direct path (it answered 400). The definition is sensitive: the method never logs or echoes it.
        var adapter = AdapterController.TryParseRtEntityId(adapterRtEntityId);
        var pipeline = AdapterController.TryParseRtEntityId(pipelineRtEntityId);
        return await HttpContext.CommunicationFacade().ServeAsync<IActionResult>(tenantId,
            new CommunicationMethodCall(PipelineCkTypeId, SystemCommunicationCkIds.PipelineDeployMethodId,
                nameof(DeployPipeline))
            {
                TargetRtId = pipeline?.RtId.ToString(),
                Parameters = adapter != null && pipeline != null
                    ? new PipelineDeployParameters
                    {
                        AdapterRtId = adapter.Value.RtId.ToString(),
                        PipelineDefinition = string.IsNullOrEmpty(pipelineDefinition) ? null : pipelineDefinition
                    }
                    : null
            }, User, BearerOf(HttpContext),
            response => response.Success
                ? NoContent()
                : response.Error is { Code: CkMethodErrorCodes.MethodValidationFailed } invalid &&
                  invalid.Parameters.GetValueOrDefault(CkMethodErrorParameters.Field) == "adapterRtId" &&
                  invalid.Parameters.GetValueOrDefault(CkMethodErrorParameters.Reason) == "not-found"
                    // the adapter of the query names no adapter of the tenant: REST answered 404 (AdapterServiceException)
                    ? Error(StatusCodes.Status404NotFound, $"Adapter '{adapterRtEntityId}' was not found in tenant '{tenantId}'.")
                    : Failure(response, error => ByReason(error, "The pipeline could not be deployed."),
                        $"Pipeline '{pipelineRtEntityId}' was not found in tenant '{tenantId}'."),
            async () =>
            {
                try
                {
                    await _adapterService.DeployPipelineAsync(tenantId, adapterRtEntityId, pipelineRtEntityId,
                        pipelineDefinition);
                    return NoContent();
                }
                catch (AdapterHubCallbackException e)
                {
                    _logger.LogError(e, "Pipeline deployment failed (UnprocessableEntity)");
                    return UnprocessableEntity(new ErrorResponse { ErrorMessage = e.Message });
                }
                catch (AdapterServiceException e)
                {
                    _logger.LogError(e, "Pipeline deployment failed (NotFound)");
                    return NotFound(new ErrorResponse { ErrorMessage = e.Message });
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Error during deployment of pipeline");
                    return BadRequest(new ErrorResponse { ErrorMessage = e.Message });
                }
            }, FailureOf);
    }

    /// <summary>
    /// Deploys the pipeline definition at the corresponding adapter
    /// </summary>
    /// <param name="pipelineRtId">The runtime id of the pipeline to execute.</param>
    /// <param name="isDryRun">When true (M4-B.2), the adapter executes the pipeline with every
    /// dry-run-honouring Load node suppressing its real side effect; would-be payloads land on
    /// the debug stream instead. Useful for verifying a freshly-authored pipeline against a real
    /// adapter without committing any writes. Default false preserves classic behaviour.</param>
    /// <returns>The pipeline execution id</returns>
    /// <remarks>
    ///     AB#10479: behind the write policy (scope <c>octo_api</c> and <c>CommunicationManagement</c> or
    ///     <c>TenantManagement</c>, the role half staged by <c>CommunicationWriteAuthorization:Mode</c>). An execution runs
    ///     the pipeline under its service account, so a caller who may only read must not start one. A dry run is gated
    ///     the same way: it still starts an execution, and that it has no side effect is not proven.
    /// </remarks>
    [HttpPost("execute")]
    [Authorize(Constants.TenantCommunicationApiReadWritePolicy)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(PipelineStartRefusedResponse), StatusCodes.Status409Conflict)]
    [OctoRestDeprecated(Wave = CommunicationRestDeprecation.Wave3, Link = CommunicationRestDeprecation.MethodsLink)]
    public async Task<IActionResult> ExecutePipeline([Required][FromQuery] OctoObjectId pipelineRtId,
        [FromQuery] bool isDryRun = false)
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return NotFound(new ErrorResponse { ErrorMessage = "TenantId is null or empty"});
        }

        string pipelineInput;
        try
        {
            using var reader = new StreamReader(Request.Body, Encoding.UTF8);
            pipelineInput = await reader.ReadToEndAsync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error during execution of pipeline");
            return BadRequest(new ErrorResponse { ErrorMessage = e.Message });
        }
        var callerAccessToken = ExtractBearerToken();

        // AB#9049: facade of Pipeline.Execute-1. The method starts the execution and answers its id at once; the facade runs it
        // under the host's lifetime, so a client that disconnects never stops the run. The input is sensitive.
        return await HttpContext.CommunicationFacade().ServeAsync<IActionResult>(tenantId,
            new CommunicationMethodCall(PipelineCkTypeId, SystemCommunicationCkIds.PipelineExecuteMethodId,
                nameof(ExecutePipeline))
            {
                TargetRtId = pipelineRtId.ToString(),
                Parameters = new PipelineExecuteParameters { Input = pipelineInput, IsDryRun = isDryRun }
            }, User, callerAccessToken,
            response => ValueOf<RtPipelineExecutionStartResultRecord>(response) is { } started &&
                        Guid.TryParse(started.ExecutionId, out var executionId)
                ? Ok(new PipelineExecutionDataDto { Id = executionId, DateTime = started.StartedAt })
                : Failure(response, error => StartRefused(error) ?? Error(StatusCodes.Status400BadRequest,
                        MessageOf(error) ?? "The execution could not be started."),
                    $"Pipeline '{pipelineRtId}' was not found in tenant '{tenantId}'.", StatusCodes.Status400BadRequest),
            async () =>
            {
                try
                {
                    // AB#5126: this endpoint is invoked by an authenticated user, so carry them through as
                    // the caller of the FromExecutePipelineCommand pipeline. The route requires a bearer
                    // (see [Authorize] above), so a resolved invoker is strongly authenticated (trust=2).
                    var caller = BuildExecutePipelineCaller();

                    var pipelineExecutionId = await _triggerManagementService.StartExecutePipelineAsync(tenantId,
                        pipelineRtId, pipelineInput, isDryRun, caller, callerAccessToken);
                    return Ok(pipelineExecutionId);
                }
                catch (TriggerManagementServiceException e) when (e.StartRefusalCode != null)
                {
                    return StartRefused(e.StartRefusalCode, e.Message, e.ActiveExecutionId?.ToString());
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Error during execution of pipeline");
                    return BadRequest(new ErrorResponse { ErrorMessage = e.Message });
                }
            }, FailureOf);
    }

    /// <summary>
    ///     Projects the authenticated invoker into a token-free <see cref="ExecutePipelineCaller" />
    ///     (AB#5126). Mirrors the claim mapping the HTTP trigger uses for its verified principal
    ///     (AB#4975). Returns null when the request is unauthenticated (never expected here — the
    ///     route requires a bearer — but kept defensive).
    /// </summary>
    /// <remarks>
    ///     🔴 AB#5328: every read goes through <see cref="PrincipalClaimExtensions" /> rather than
    ///     naming a raw JWT claim type. The bearer pipeline maps inbound claims, so asking for
    ///     <c>sub</c> or <c>role</c> directly returns nothing — and each read here has a fallback,
    ///     so the miss produced a plausible wrong answer instead of an error: the subject arrived as
    ///     the OAuth <c>client_id</c> and the roles arrived empty.
    /// </remarks>
    private ExecutePipelineCaller? BuildExecutePipelineCaller()
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        return new ExecutePipelineCaller
        {
            SubjectId = User.SubjectId(),
            TenantId = User.FindFirstValue(HubConnectionPrincipal.TenantIdClaimType),
            Email = User.Email(),
            Name = User.DisplayName(),
            Roles = User.RoleValues(),
            // Bearer-authenticated invocation → strongly trusted (mirrors CallerTrustLevel.Strong=2).
            TrustLevel = 2
        };
    }

    /// <summary>
    ///     The raw bearer token of the current request, for delegation on the adapter side (AB#5031),
    ///     or null when the Authorization header is absent or not a Bearer credential. Never logged.
    /// </summary>
    private string? ExtractBearerToken()
    {
        var header = Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        return header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? header[prefix.Length..].Trim()
            : null;
    }

    /// <summary>
    ///     Reassigns one or more pipelines from their current adapter to a new
    ///     target adapter (bulk). Each pipeline is moved atomically in its own
    ///     repository call; failures on one pipeline do not abort the rest of
    ///     the batch. When <c>Redeploy</c> is set, the controller re-deploys
    ///     every successfully moved pipeline onto the target adapter — that
    ///     deploy may still fail (target adapter offline, definition rejected,
    ///     …), in which case the move stays committed and the failure is
    ///     reported via <c>ErrorMessage</c> as a warning. Audit events are
    ///     written per pipeline regardless of redeploy outcome.
    /// </summary>
    [HttpPatch("move-to-adapter")]
    [Authorize(Constants.TenantCommunicationApiReadWritePolicy)]
    [ProducesResponseType(typeof(MovePipelinesToAdapterResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    [OctoRestDeprecated(Wave = CommunicationRestDeprecation.Wave3, Link = CommunicationRestDeprecation.MethodsLink)]
    public async Task<IActionResult> MovePipelinesToAdapter(
        [Required] [FromBody] MovePipelinesToAdapterRequestDto body)
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return NotFound(new ErrorResponse { ErrorMessage = "TenantId is null or empty" });
        }

        if (body.PipelineRtIds == null || body.PipelineRtIds.Count == 0)
        {
            return BadRequest(new ErrorResponse
                { ErrorMessage = "PipelineRtIds must contain at least one entry" });
        }

        if (!OctoObjectId.TryParse(body.TargetAdapterRtId, out var targetAdapterRtId))
        {
            return BadRequest(new ErrorResponse
                { ErrorMessage = $"TargetAdapterRtId '{body.TargetAdapterRtId}' is not a valid id" });
        }

        // AB#9049: Pipeline.MoveToAdapter-1 is an instance method on one pipeline, so the list is one method call per pipeline
        // (each one audited); the answer is the per-item list as before. A refusal of the caller (another tenant) answers 403
        // for the whole call before anything moved: it is decided by the caller, so the first item already gets it.
        var facade = HttpContext.CommunicationFacade();
        var results = new List<MovePipelineResultDto>(body.PipelineRtIds.Count);
        foreach (var pipelineRtIdStr in body.PipelineRtIds)
        {
            var valid = OctoObjectId.TryParse(pipelineRtIdStr, out var pipelineRtId);
            var (item, refusal) = await facade.ServeAsync<(MovePipelineResultDto? Item, IActionResult? Refusal)>(tenantId,
                new CommunicationMethodCall(PipelineCkTypeId, SystemCommunicationCkIds.PipelineMoveToAdapterMethodId,
                    nameof(MovePipelinesToAdapter))
                {
                    TargetRtId = valid ? pipelineRtId.ToString() : null,
                    Parameters = valid
                        ? new PipelineMoveToAdapterParameters
                            { TargetAdapterRtId = body.TargetAdapterRtId, Redeploy = body.Redeploy }
                        : null
                }, User, BearerOf(HttpContext),
                response => MoveItemOf(pipelineRtIdStr, response),
                async () => (await MoveOneDirectAsync(tenantId, pipelineRtIdStr, targetAdapterRtId, body.Redeploy), null),
                answer => answer.Refusal != null ? "REST_403" : answer.Item is { Success: false } ? "REST_ITEM_FAILED" : null);
            if (refusal != null)
            {
                return refusal;
            }

            results.Add(item!);
        }

        return Ok(new MovePipelinesToAdapterResponseDto(results));
    }

    /// <summary>The answer of one pipeline of a move through the method (AB#9049); a caller refusal ends the whole call.</summary>
    private static (MovePipelineResultDto? Item, IActionResult? Refusal) MoveItemOf(string pipelineRtIdStr,
        CkMethodResponse response)
    {
        if (ValueOf<RtPipelineMoveResultRecord>(response) is { } moved)
        {
            return (new MovePipelineResultDto(pipelineRtIdStr, true, moved.OldAdapterRtId, moved.NewAdapterRtId,
                moved.Warning), null);
        }

        var error = response.Error ?? CkMethodError.Create(CkMethodErrorCodes.MethodHandlerFailed);
        if (error.Code == CkMethodErrorCodes.MethodForbidden)
        {
            return (null, PlatformError(error));
        }

        return (new MovePipelineResultDto(pipelineRtIdStr, false, null, null,
            MessageOf(error) ?? (error.Code == CkMethodErrorCodes.MethodTargetNotFound
                ? $"Pipeline '{pipelineRtIdStr}' was not found"
                : $"The pipeline could not be moved ({error.Code})")), null);
    }

    /// <summary>The move of one pipeline on the guarded direct path: the REST behaviour before AB#9049, unchanged.</summary>
    private async Task<MovePipelineResultDto> MoveOneDirectAsync(string tenantId, string pipelineRtIdStr,
        OctoObjectId targetAdapterRtId, bool redeploy)
    {
        if (!OctoObjectId.TryParse(pipelineRtIdStr, out var pipelineRtId))
        {
            return new MovePipelineResultDto(pipelineRtIdStr, false, null, null,
                $"PipelineRtId '{pipelineRtIdStr}' is not a valid id");
        }

        try
        {
            var moveResult = await _communicationRepository.MovePipelineToAdapterAsync(
                tenantId, pipelineRtId, targetAdapterRtId);

            // Redeploy is best-effort: a failure here does NOT roll the
            // move back. The pipeline already points at the new adapter
            // — the operator can hit "Deploy" manually once the adapter
            // is reachable again.
            string? warnMessage = null;
            var movedToDifferentAdapter =
                !moveResult.OldAdapterRtEntityId.Equals(moveResult.NewAdapterRtEntityId);
            if (redeploy && movedToDifferentAdapter)
            {
                try
                {
                    var pipelineRtEntityId =
                        new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipelineRtId);
                    await _adapterService.DeployPipelineAsync(tenantId,
                        moveResult.NewAdapterRtEntityId, pipelineRtEntityId);
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e,
                        "Pipeline {PipelineRtId} moved to {Adapter} but redeploy failed",
                        pipelineRtId, moveResult.NewAdapterRtEntityId);
                    warnMessage = $"Move OK; redeploy on new adapter failed: {e.Message}";
                }
            }

            var auditMessage = BuildMoveAuditMessage(pipelineRtId, moveResult, "source: User");
            await _eventService.StoreInformationEventAsync(tenantId, auditMessage);

            return new MovePipelineResultDto(
                pipelineRtIdStr,
                true,
                moveResult.OldAdapterRtEntityId.RtId.ToString(),
                moveResult.NewAdapterRtEntityId.RtId.ToString(),
                warnMessage);
        }
        catch (CommunicationRepositoryException e)
        {
            _logger.LogWarning(e,
                "Failed to move pipeline {PipelineRtId} to adapter {TargetAdapterRtId} in tenant {TenantId}",
                pipelineRtId, targetAdapterRtId, tenantId);
            return new MovePipelineResultDto(pipelineRtIdStr, false, null, null, e.Message);
        }
    }

    /// <summary>
    /// Enables or disables debug capture for a pipeline. Persists the flag and, when the owning
    /// adapter is online, re-pushes its configuration so the change is effective immediately.
    /// </summary>
    /// <param name="pipelineRtId">The runtime id of the pipeline.</param>
    /// <param name="body">The desired debug state.</param>
    [HttpPatch("{pipelineRtId}/debug")]
    [Authorize(Constants.TenantCommunicationApiReadWritePolicy)]
    [ProducesResponseType(typeof(SetPipelineDebugResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [OctoRestDeprecated(Wave = CommunicationRestDeprecation.Wave3, Link = CommunicationRestDeprecation.MethodsLink)]
    public async Task<IActionResult> SetPipelineDebugging(
        [Required] OctoObjectId pipelineRtId,
        [Required] [FromBody] SetPipelineDebugRequestDto body)
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return NotFound(new ErrorResponse { ErrorMessage = "TenantId is null or empty" });
        }

        var pipelineRtEntityId = new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipelineRtId);

        // AB#9049: facade of Pipeline.SetDebugging-1; 422 / 404 / 400 as before (the reason parameter of the failure).
        return await HttpContext.CommunicationFacade().ServeAsync<IActionResult>(tenantId,
            new CommunicationMethodCall(PipelineCkTypeId, SystemCommunicationCkIds.PipelineSetDebuggingMethodId,
                nameof(SetPipelineDebugging))
            {
                TargetRtId = pipelineRtId.ToString(),
                Parameters = new PipelineSetDebuggingParameters { Enabled = body.Enabled }
            }, User, BearerOf(HttpContext),
            response => ValueOf<RtPipelineDebugResultRecord>(response) is { } debug
                ? Ok(new SetPipelineDebugResultDto(debug.Enabled, debug.AppliedToRunningAdapter))
                : Failure(response, error => ByReason(error, "The debug state could not be changed."),
                    $"Pipeline '{pipelineRtId}' not found"),
            () => SetPipelineDebuggingDirectAsync(tenantId, pipelineRtId, pipelineRtEntityId, body.Enabled), FailureOf);
    }

    /// <summary>The debug toggle on the guarded direct path: the REST behaviour before AB#9049, unchanged.</summary>
    private async Task<IActionResult> SetPipelineDebuggingDirectAsync(string tenantId, OctoObjectId pipelineRtId,
        RtEntityId pipelineRtEntityId, bool enabled)
    {
        var body = new SetPipelineDebugRequestDto(enabled);
        try
        {
            var appliedToRunningAdapter =
                await _adapterService.SetPipelineDebuggingAsync(tenantId, pipelineRtEntityId, body.Enabled);

            var auditMessage = BuildDebugAuditMessage(pipelineRtId, body.Enabled, appliedToRunningAdapter,
                "source: User");
            await _eventService.StoreInformationEventAsync(tenantId, auditMessage);

            return Ok(new SetPipelineDebugResultDto(body.Enabled, appliedToRunningAdapter));
        }
        catch (AdapterHubCallbackException e)
        {
            _logger.LogError(e, "Pipeline debug toggle failed (UnprocessableEntity) for pipeline {PipelineRtId} in tenant {TenantId}",
                pipelineRtId, tenantId);
            return UnprocessableEntity(new ErrorResponse { ErrorMessage = e.Message });
        }
        catch (AdapterServiceException e)
        {
            _logger.LogError(e, "Failed to set debugging for pipeline {PipelineRtId} in tenant {TenantId}",
                pipelineRtId, tenantId);
            return NotFound(new ErrorResponse { ErrorMessage = e.Message });
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error setting debugging for pipeline {PipelineRtId} in tenant {TenantId}",
                pipelineRtId, tenantId);
            return BadRequest(new ErrorResponse { ErrorMessage = e.Message });
        }
    }

    /// <summary>
    /// The audit text of a pipeline move (shared with the CK method <c>Pipeline.MoveToAdapter</c>, AB#8596).
    /// </summary>
    /// <param name="pipelineRtId">The moved pipeline.</param>
    /// <param name="moveResult">The adapters before and after the move.</param>
    /// <param name="source">The source tag, e.g. <c>source: User</c>.</param>
    internal static string BuildMoveAuditMessage(OctoObjectId pipelineRtId, PipelineMoveResult moveResult, string source) =>
        !moveResult.OldAdapterRtEntityId.Equals(moveResult.NewAdapterRtEntityId)
            ? $"Pipeline {pipelineRtId} moved from adapter {moveResult.OldAdapterRtEntityId.RtId} to {moveResult.NewAdapterRtEntityId.RtId} ({source})."
            : $"Pipeline {pipelineRtId} move requested but already pointed at adapter {moveResult.NewAdapterRtEntityId.RtId} ({source}, no-op).";

    /// <summary>
    /// The audit text of a debug toggle (shared with the CK method <c>Pipeline.SetDebugging</c>, AB#8596).
    /// </summary>
    /// <param name="pipelineRtId">The pipeline.</param>
    /// <param name="enabled">The new debug state.</param>
    /// <param name="appliedToRunningAdapter">Whether the running adapter received the change.</param>
    /// <param name="source">The source tag, e.g. <c>source: User</c>.</param>
    internal static string BuildDebugAuditMessage(OctoObjectId pipelineRtId, bool enabled, bool appliedToRunningAdapter,
        string source)
    {
        var state = enabled ? "enabled" : "disabled";
        return appliedToRunningAdapter
            ? $"Pipeline {pipelineRtId} debugging {state} and applied to the running adapter ({source})."
            : $"Pipeline {pipelineRtId} debugging {state}; adapter offline, will apply on next deploy ({source}).";
    }

    /// <summary>
    /// Gets the persisted debug state of a pipeline.
    /// </summary>
    /// <param name="pipelineRtId">The runtime id of the pipeline.</param>
    [HttpGet("{pipelineRtId}/debug")]
    [Authorize(Constants.TenantCommunicationApiReadOnlyPolicy)]
    [ProducesResponseType(typeof(PipelineDebugStateDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPipelineDebugging([Required] OctoObjectId pipelineRtId)
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return NotFound(new ErrorResponse { ErrorMessage = "TenantId is null or empty" });
        }

        var pipelineRtEntityId = new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipelineRtId);
        var pipeline = await _communicationRepository.GetPipelineAsync(tenantId, pipelineRtEntityId);
        if (pipeline == null)
        {
            return NotFound(new ErrorResponse { ErrorMessage = $"Pipeline '{pipelineRtId}' not found" });
        }

        return Ok(new PipelineDebugStateDto(pipeline.IsDebuggingEnabled ?? false));
    }
}
