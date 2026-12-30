using System.Text;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Models;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Controllers;

/// <summary>
///     AB#7460 (Feature AB#6884, decision note AB#7120): the REST execute endpoint can never put a method-invocation
///     marker on the execution. It binds only the query <c>pipelineRtId</c> and <c>isDryRun</c> plus the raw body as the
///     pipeline input, so even a body that looks like a marker is just input data.
/// </summary>
internal class PipelineControllerExecuteTests
{
    private const string TenantId = "acme";

    [Test]
    public async Task ExecutePipeline_BodyWithMethodInvocationMember_PassesNoMarkerAndKeepsTheBodyAsInput()
    {
        var triggers = Substitute.For<ITriggerManagementService>();
        triggers.StartExecutePipelineAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<ExecutePipelineCaller?>(), Arg.Any<string?>(),
                Arg.Any<RtPipelineTriggerTypeEnum>(), Arg.Any<ExecutePipelineMethodInvocation?>())
            .Returns(new PipelineExecutionDataDto { Id = Guid.NewGuid(), DateTime = DateTime.UtcNow });
        var sut = new PipelineController(NullLogger<PipelineController>.Instance, triggers,
            Substitute.For<IAdapterService>(), Substitute.For<ICommunicationRepository>(),
            Substitute.For<ICommunicationEventService>());
        var httpContext = new DefaultHttpContext();
        httpContext.Request.RouteValues["tenantId"] = TenantId;
        const string body =
            "{\"methodInvocation\":{\"methodId\":\"Acme.Assets/Device.Create-1\",\"invocationId\":\"b0b0b0b0-0000-0000-0000-000000000001\"," +
            "\"ckTypeId\":\"Acme.Assets/Device\",\"pipelineRtId\":\"000000000000000000000001\"}}";
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        sut.ControllerContext = new ControllerContext { HttpContext = httpContext };
        DirectRestFacade.Attach(httpContext, TenantId);
        var pipelineRtId = OctoObjectId.GenerateNewId();

        var result = await sut.ExecutePipeline(pipelineRtId);

        await Assert.That(result is OkObjectResult).IsTrue();
        var call = triggers.ReceivedCalls().Single();
        var args = call.GetArguments();
        await Assert.That(args[2]).IsEqualTo(body);
        // methodInvocation is the last parameter of StartExecutePipelineAsync
        await Assert.That(args[^1]).IsNull();
    }

    /// <summary>
    ///     AB#11359: a start the concurrency setting refused is a conflict that names the reason and the active run, both
    ///     when the endpoint calls the service itself and when it goes through the method.
    /// </summary>
    [Test]
    public async Task ExecutePipeline_StartIsRefused_AnswersConflictWithCodeAndActiveExecution()
    {
        var active = Guid.NewGuid();
        var refusal = TriggerManagementServiceException.ExecutePipelineRefused(OctoObjectId.GenerateNewId(),
            "PIPELINE_RUN_ACTIVE", $"PIPELINE_RUN_ACTIVE: run '{active}' is active", active);
        var triggers = Substitute.For<ITriggerManagementService>();
        triggers.StartExecutePipelineAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<ExecutePipelineCaller?>(), Arg.Any<string?>(),
                Arg.Any<RtPipelineTriggerTypeEnum>(), Arg.Any<ExecutePipelineMethodInvocation?>())
            .ThrowsAsync(refusal);
        var sut = new PipelineController(NullLogger<PipelineController>.Instance, triggers,
            Substitute.For<IAdapterService>(), Substitute.For<ICommunicationRepository>(),
            Substitute.For<ICommunicationEventService>());
        var httpContext = new DefaultHttpContext();
        httpContext.Request.RouteValues["tenantId"] = TenantId;
        sut.ControllerContext = new ControllerContext { HttpContext = httpContext };
        DirectRestFacade.Attach(httpContext, TenantId);

        var direct = await sut.ExecutePipeline(OctoObjectId.GenerateNewId()) as ObjectResult;
        var method = CommunicationRestFacade.StartRefused(CkMethodError.Create("PIPELINE_EXECUTION_START_FAILED",
        [
            .. CommunicationMethodSupport.MessageParameters(refusal.Message),
            .. CommunicationMethodSupport.RefusalParameters(refusal)
        ]));

        foreach (var result in new[] { direct, method })
        {
            await Assert.That(result?.StatusCode).IsEqualTo(StatusCodes.Status409Conflict);
            var body = result!.Value as PipelineStartRefusedResponse;
            await Assert.That(body?.ErrorCode).IsEqualTo("PIPELINE_RUN_ACTIVE");
            await Assert.That(body?.ActiveExecutionId).IsEqualTo(active.ToString());
            await Assert.That(body?.ErrorMessage).IsEqualTo(refusal.Message);
        }
    }

    /// <summary>AB#11359: every other failure to start keeps its answer.</summary>
    [Test]
    public async Task StartFailsForAnotherReason_IsNoConflict()
    {
        await Assert.That(CommunicationMethodSupport.RefusalParameters(new InvalidOperationException("offline")))
            .IsEmpty();
        await Assert.That(CommunicationRestFacade.StartRefused(CkMethodError.Create("PIPELINE_EXECUTION_START_FAILED")))
            .IsNull();
    }
}
