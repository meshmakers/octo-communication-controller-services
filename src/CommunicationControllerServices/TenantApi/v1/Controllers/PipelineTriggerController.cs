using System.ComponentModel.DataAnnotations;
using Asp.Versioning;
using Duende.IdentityModel;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using static Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service.CommunicationRestFacade;
using Meshmakers.Octo.Services.RestDeprecation;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;

/// <summary>
/// Manages pipeline trigger
/// </summary>
[Authorize(AuthenticationSchemes = OidcConstants.AuthenticationSchemes.AuthorizationHeaderBearer)]
[ApiController]
[Route("{tenantId:tenantId}/v{version:apiVersion}/[controller]")]
[ApiVersion("1.0")]
public class PipelineTriggerController : ControllerBase
{
    private readonly ILogger<PipelineTriggerController> _logger;
    private readonly ITriggerManagementService _triggerManagementService;

    /// <summary>
    /// Constructor
    /// </summary>
    /// <param name="logger">Logging object</param>
    /// <param name="triggerManagementService">Trigger management service</param>
    public PipelineTriggerController(ILogger<PipelineTriggerController> logger, ITriggerManagementService triggerManagementService)
    {
        _logger = logger;
        _triggerManagementService = triggerManagementService;
    }
    
    /// <summary>
    /// Deploy the triggers of the tenant, or only the selected ones (AB#9387)
    /// </summary>
    /// <param name="selection">Optional: only these triggers, the triggers of one pipeline or of one data flow (at most one
    /// kind). Without a body every trigger of the tenant, as before; a body with an unknown member, without any member or
    /// that is no JSON object answers 400 and changes nothing (<see cref="PipelineTriggerSelectionBodyGuardAttribute" />).</param>
    /// <returns></returns>
    [HttpPost("deploy")]
    [Authorize(Constants.TenantCommunicationApiReadWritePolicy)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status400BadRequest)]
    [OctoRestDeprecated(Wave = CommunicationRestDeprecation.Wave3, Link = CommunicationRestDeprecation.MethodsLink)]
    [PipelineTriggerSelectionBodyGuard]
    public async Task<IActionResult> DeployTrigger(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] PipelineTriggerSelectionDto? selection = null)
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return NotFound(new ErrorResponse { ErrorMessage = "TenantId is null or empty"});
        }

        if (SetsNoMember(selection))
        {
            return NoMemberSet();
        }

        // AB#9050: facade of the static PipelineTrigger.DeployAll-1 (docs/rest-method-facades.md). A failure answers 400 as
        // before, with the method's caller-safe text.
        return await HttpContext.CommunicationFacade().ServeAsync<IActionResult>(tenantId,
            new CommunicationMethodCall(PipelineTriggerCkTypeId, SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId,
                nameof(DeployTrigger))
            {
                // AB#5701: no body = parameters without any member ({}), the only form the method reads as every
                // trigger; a record with all members null is refused on the method path (fail closed)
                Parameters = selection is null
                    ? PipelineTriggerSelectionSupport.NoSelectionParameters
                    : new PipelineTriggerDeployAllParameters
                    {
                        TriggerRtIds = selection.TriggerRtIds?.ToList(), PipelineRtId = selection.PipelineRtId,
                        DataFlowRtId = selection.DataFlowRtId
                    }
            },
            User, BearerOf(HttpContext),
            response => response.Success
                ? NoContent()
                : Failure(response, error => BadRequest(new ErrorResponse
                {
                    ErrorMessage = MessageOf(error) ?? "The pipeline triggers could not be deployed."
                })),
            async () =>
            {
                try
                {
                    await PipelineTriggerSelectionSupport.DeployAsync(_triggerManagementService, tenantId,
                        SelectionOf(selection));
                    return NoContent();
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Failed to deploy triggers for tenant");
                    // AB#9050: the caller-safe text on this path too (the controller's own exception text, never the text
                    // of an unknown exception), as on the method path
                    return BadRequest(new ErrorResponse
                    {
                        ErrorMessage = CommunicationMethodSupport.CallerSafeMessage(e) ??
                                       "The pipeline triggers could not be deployed; see the communication controller log."
                    });
                }
            }, FailureOf);
    }

    /// <summary>
    /// Undeploy the triggers of the tenant, or only the selected ones (AB#9387)
    /// </summary>
    /// <param name="selection">Optional: only these triggers, the triggers of one pipeline or of one data flow (at most one
    /// kind). Without a body every trigger of the tenant, as before; a body with an unknown member, without any member or
    /// that is no JSON object answers 400 and changes nothing (<see cref="PipelineTriggerSelectionBodyGuardAttribute" />).</param>
    /// <returns></returns>
    [HttpPost("undeploy")]
    [Authorize(Constants.TenantCommunicationApiReadWritePolicy)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponse),StatusCodes.Status400BadRequest)]
    [OctoRestDeprecated(Wave = CommunicationRestDeprecation.Wave3, Link = CommunicationRestDeprecation.MethodsLink)]
    [PipelineTriggerSelectionBodyGuard]
    public async Task<IActionResult> UndeployTrigger(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] PipelineTriggerSelectionDto? selection = null)
    {
        var tenantId = HttpContext.GetTenantId();
        if (string.IsNullOrEmpty(tenantId))
        {
            return NotFound(new ErrorResponse { ErrorMessage = "TenantId is null or empty"});
        }

        if (SetsNoMember(selection))
        {
            return NoMemberSet();
        }

        // AB#9050: facade of the static PipelineTrigger.UndeployAll-1 (docs/rest-method-facades.md).
        return await HttpContext.CommunicationFacade().ServeAsync<IActionResult>(tenantId,
            new CommunicationMethodCall(PipelineTriggerCkTypeId,
                SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, nameof(UndeployTrigger))
            {
                // AB#5701: no body = parameters without any member ({}), the only form the method reads as every
                // trigger; a record with all members null is refused on the method path (fail closed)
                Parameters = selection is null
                    ? PipelineTriggerSelectionSupport.NoSelectionParameters
                    : new PipelineTriggerUndeployAllParameters
                    {
                        TriggerRtIds = selection.TriggerRtIds?.ToList(), PipelineRtId = selection.PipelineRtId,
                        DataFlowRtId = selection.DataFlowRtId
                    }
            },
            User, BearerOf(HttpContext),
            response => response.Success
                ? NoContent()
                : Failure(response, error => BadRequest(new ErrorResponse
                {
                    ErrorMessage = MessageOf(error) ?? "The pipeline triggers could not be undeployed."
                })),
            async () =>
            {
                try
                {
                    await PipelineTriggerSelectionSupport.UndeployAsync(_triggerManagementService, tenantId,
                        SelectionOf(selection));
                    return NoContent();
                }
                catch (Exception e)
                {
                    _logger.LogError(e, "Failed to undeploy triggers for tenant");
                    // AB#9050: the caller-safe text on this path too (the controller's own exception text, never the text
                    // of an unknown exception), as on the method path
                    return BadRequest(new ErrorResponse
                    {
                        ErrorMessage = CommunicationMethodSupport.CallerSafeMessage(e) ??
                                       "The pipeline triggers could not be undeployed; see the communication controller log."
                    });
                }
            }, FailureOf);
    }

    /// <summary>
    ///     AB#5701: a selection object without any member never means "every trigger" (fail closed; the body guard refuses it
    ///     before binding, this check holds for every other caller of the action too). Only a request without a body is.
    /// </summary>
    private static bool SetsNoMember(PipelineTriggerSelectionDto? selection) =>
        selection is { TriggerRtIds: null, PipelineRtId: null, DataFlowRtId: null };

    private BadRequestObjectResult NoMemberSet() =>
        BadRequest(new ErrorResponse { ErrorMessage = PipelineTriggerSelectionBodyGuardAttribute.NoMemberMessage });

    /// <summary>AB#9387: the body as the service's selection; no body is every trigger of the tenant.</summary>
    private static PipelineTriggerSelection SelectionOf(PipelineTriggerSelectionDto? selection) =>
        selection is null
            ? PipelineTriggerSelection.All
            : new PipelineTriggerSelection(selection.TriggerRtIds, selection.PipelineRtId, selection.DataFlowRtId);
}
