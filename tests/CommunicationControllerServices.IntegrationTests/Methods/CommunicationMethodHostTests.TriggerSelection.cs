using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects.ApiErrors;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Methods;

/// <summary>
///     AB#9387: the trigger selection of <c>PipelineTrigger.DeployAll-1</c> / <c>UndeployAll-1</c> (System.Communication 4.24.0)
///     and of REST <c>POST PipelineTrigger/deploy|undeploy</c> (optional body). Both paths hand the service the same selection,
///     a refused selection is the declared error with <c>reason</c> on the method and 400 with the same text on REST, and the
///     rights are those of the tenant-wide call.
/// </summary>
public sealed partial class CommunicationMethodHostTests
{
    public static TheoryData<string, string, string> SelectionKinds() => new()
    {
        // method id, parameter name, value kind
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, "triggerRtIds", "list" },
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, "pipelineRtId", "id" },
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, "dataFlowRtId", "id" },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, "triggerRtIds", "list" },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, "pipelineRtId", "id" },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, "dataFlowRtId", "id" }
    };

    [Theory]
    [MemberData(nameof(SelectionKinds))]
    public async Task ASelection_ReachesTheServiceTheSameWay_OnTheMethodAndOnRest(string methodId, string parameter,
        string kind)
    {
        var id = OctoObjectId.GenerateNewId().ToString();
        var expected = parameter switch
        {
            "triggerRtIds" => new PipelineTriggerSelection(TriggerRtIds: [id]),
            "pipelineRtId" => new PipelineTriggerSelection(PipelineRtId: id),
            _ => new PipelineTriggerSelection(DataFlowRtId: id)
        };
        var body = new PipelineTriggerSelectionDto(expected.TriggerRtIds, expected.PipelineRtId, expected.DataFlowRtId);
        object parameters = kind == "list"
            ? new Dictionary<string, object> { [parameter] = new[] { id } }
            : new Dictionary<string, object> { [parameter] = id };
        var deploy = methodId == SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId;

        var rest = deploy
            ? await PipelineTriggerController().DeployTrigger(body)
            : await PipelineTriggerController().UndeployTrigger(body);
        var method = await InvokeAsync(methodId, targetRtId: null, parameters);

        rest.Should().BeOfType<NoContentResult>();
        method.Success.Should().BeTrue();
        if (deploy)
        {
            await _trigger.Received(2).UpdateScheduleAsync(TenantId, Arg.Is<PipelineTriggerSelection>(s => Same(s, expected)));
            await _trigger.DidNotReceive().UpdateScheduleAsync(TenantId);
        }
        else
        {
            await _trigger.Received(2).RemoveScheduleAsync(TenantId, Arg.Is<PipelineTriggerSelection>(s => Same(s, expected)));
            await _trigger.DidNotReceive().RemoveScheduleAsync(TenantId);
        }
    }

    [Fact]
    public async Task NoSelection_IsTheTenantWideSelection_OnBothPaths()
    {
        var rest = await PipelineTriggerController().DeployTrigger();
        var method = await InvokeAsync(SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, targetRtId: null);

        rest.Should().BeOfType<NoContentResult>();
        method.Success.Should().BeTrue();
        await _trigger.Received(2).UpdateScheduleAsync(TenantId);
        await _trigger.DidNotReceive().UpdateScheduleAsync(Arg.Any<string>(), Arg.Any<PipelineTriggerSelection>());
    }

    public static TheoryData<string, string, string> MethodParameterAbuse() => new()
    {
        // method id, raw parameters JSON, expected refusal
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, """{"triggerIds":["65a1f0c2e4b0a1b2c3d4e5f6"]}""", PipelineTriggerSelectionSupport.UnknownParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, """{"triggerIds":["65a1f0c2e4b0a1b2c3d4e5f6"]}""", PipelineTriggerSelectionSupport.UnknownParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, """{"pipelineRtId":"65a1f0c2e4b0a1b2c3d4e5f6","dataFlowId":"65a1f0c2e4b0a1b2c3d4e5f7"}""", PipelineTriggerSelectionSupport.UnknownParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, """{"pipelineRtId":"65a1f0c2e4b0a1b2c3d4e5f6","dataFlowId":"65a1f0c2e4b0a1b2c3d4e5f7"}""", PipelineTriggerSelectionSupport.UnknownParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, """{"triggerRtIds":null,"pipelineRtId":null,"dataFlowRtId":null}""", PipelineTriggerSelectionSupport.NoParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, """{"triggerRtIds":null,"pipelineRtId":null,"dataFlowRtId":null}""", PipelineTriggerSelectionSupport.NoParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, """{"dataFlowRtId":null}""", PipelineTriggerSelectionSupport.NoParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, """{"PIPELINERTID":null}""", PipelineTriggerSelectionSupport.NoParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, """{"pipelineRtId":"65a1f0c2e4b0a1b2c3d4e5f6","pipelineRtId":null}""", PipelineTriggerSelectionSupport.DuplicateParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, """{"triggerRtIds":["65a1f0c2e4b0a1b2c3d4e5f6"],"TRIGGERRTIDS":null}""", PipelineTriggerSelectionSupport.DuplicateParameterMessage },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, """{"dataFlowRtId":"65a1f0c2e4b0a1b2c3d4e5f6","dataFlowRtId":"65a1f0c2e4b0a1b2c3d4e5f7"}""", PipelineTriggerSelectionSupport.DuplicateParameterMessage }
    };

    [Theory]
    [MemberData(nameof(MethodParameterAbuse))]
    public async Task AMethodCall_WithAnUnknownParameterOrOnlyNullParameters_IsRefused_AndNoServiceIsCalled(string methodId,
        string parametersJson, string refusal)
    {
        // AB#5701: the parameter record ignores unknown members, so without the raw check a misspelled parameter or an
        // all-null call would read as "no selection" and act on every trigger of the tenant (the REST guard's abuse cases on
        // the method path; GraphQL refuses an unknown field, the bus, in-process and pipeline transports do not).
        var response = await InvokeRawAsync(methodId, parametersJson);

        response.Success.Should().BeFalse();
        response.Error!.Code.Should().Be(methodId == SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId
            ? "PIPELINE_TRIGGERS_DEPLOY_FAILED"
            : "PIPELINE_TRIGGERS_UNDEPLOY_FAILED");
        response.Error.Parameters[CommunicationRestFacade.ReasonParameter].Should()
            .Be(PipelineTriggerSelectionSupport.SelectionInvalid);
        response.Error.Parameters["message"].Should().Be(refusal);
        _trigger.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("PipelineTrigger.DeployAll-1", "{}")]
    [InlineData("PipelineTrigger.UndeployAll-1", "{}")]
    [InlineData("PipelineTrigger.DeployAll-1", "")]
    [InlineData("PipelineTrigger.UndeployAll-1", "   ")]
    public async Task AMethodCall_WithoutAnyParameter_StillActsOnEveryTrigger(string method, string parametersJson)
    {
        // The 4.19 document and the generated clients (omitted optional parameters are not sent) send no member.
        var response = await InvokeRawAsync("System.Communication/" + method, parametersJson);

        response.Success.Should().BeTrue();
        if (method.StartsWith("PipelineTrigger.DeployAll", StringComparison.Ordinal))
        {
            await _trigger.Received(1).UpdateScheduleAsync(TenantId);
        }
        else
        {
            await _trigger.Received(1).RemoveScheduleAsync(TenantId);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARestCallWithoutABody_SendsTheMethodParametersWithoutAnyMember(bool deploy)
    {
        // The REST facade's method parameters for "no body" must be {} (an all-null record is refused on the method path).
        var json = System.Text.Json.JsonSerializer.Serialize(PipelineTriggerSelectionSupport.NoSelectionParameters,
            PipelineTriggerSelectionSupport.NoSelectionParameters.GetType(), Meshmakers.Octo.Services.Methods.CkMethodJson.Options);

        json.Should().Be("{}");
        PipelineTriggerSelectionSupport.RawSelectionRefusal(json).Should().BeNull();
        var rest = deploy
            ? await PipelineTriggerController().DeployTrigger()
            : await PipelineTriggerController().UndeployTrigger();
        rest.Should().BeOfType<NoContentResult>();
    }

    private Task<CkMethodResponse> InvokeRawAsync(string methodId, string parametersJson) =>
        Invoker.InvokeAsync(new CkMethodRequest(TenantId)
        {
            InvocationId = Guid.NewGuid(),
            MethodId = methodId,
            CkTypeId = methodId[..methodId.LastIndexOf('.')],
            TargetRtId = null,
            ParametersJson = parametersJson,
            CallerAccessToken = Token(),
            DeadlineUtc = DateTime.UtcNow.AddSeconds(30)
        }, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARestSelectionWithoutAnyMember_Is400_AndNoServiceIsCalled(bool deploy)
    {
        // AB#5701: a body that bound to a selection without members (an empty object, all members null) is never "every
        // trigger"; only a request without a body is.
        var body = new PipelineTriggerSelectionDto();

        var rest = deploy
            ? await PipelineTriggerController().DeployTrigger(body)
            : await PipelineTriggerController().UndeployTrigger(body);

        var badRequest = rest.Should().BeOfType<BadRequestObjectResult>().Subject;
        ((ErrorResponse)badRequest.Value!).ErrorMessage.Should()
            .Be(PipelineTriggerSelectionBodyGuardAttribute.NoMemberMessage);
        _trigger.ReceivedCalls().Should().BeEmpty();
    }

    public static TheoryData<string, bool, string> Refusals() => new()
    {
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, false, "PIPELINE_TRIGGERS_DEPLOY_FAILED" },
        { SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId, true, "PIPELINE_TRIGGERS_DEPLOY_FAILED" },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, false, "PIPELINE_TRIGGERS_UNDEPLOY_FAILED" },
        { SystemCommunicationCkIds.PipelineTriggerUndeployAllMethodId, true, "PIPELINE_TRIGGERS_UNDEPLOY_FAILED" }
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedSelection_IsTheDeclaredErrorWithReason_AndRestAnswers400WithTheSameText(string methodId,
        bool empty, string code)
    {
        var refusal = empty
            ? TestSelectionException.Empty("Data flow 65a1f0c2e4b0a1b2c3d4e5f6 has no triggers. Nothing was changed.")
            : TestSelectionException.Invalid("Give at most one of triggerRtIds, pipelineRtId and dataFlowRtId.");
        _trigger.UpdateScheduleAsync(TenantId, Arg.Any<PipelineTriggerSelection>()).Throws(refusal);
        _trigger.RemoveScheduleAsync(TenantId, Arg.Any<PipelineTriggerSelection>()).Throws(refusal);
        var deploy = methodId == SystemCommunicationCkIds.PipelineTriggerDeployAllMethodId;
        var body = new PipelineTriggerSelectionDto(PipelineRtId: "x", DataFlowRtId: "y");

        var rest = deploy
            ? await PipelineTriggerController().DeployTrigger(body)
            : await PipelineTriggerController().UndeployTrigger(body);
        var method = await InvokeAsync(methodId, targetRtId: null,
            new Dictionary<string, object> { ["pipelineRtId"] = "x", ["dataFlowRtId"] = "y" });

        method.Error!.Code.Should().Be(code);
        method.Error.Parameters[CommunicationRestFacade.ReasonParameter].Should()
            .Be(empty ? PipelineTriggerSelectionSupport.SelectionEmpty : PipelineTriggerSelectionSupport.SelectionInvalid);
        method.Error.Parameters["message"].Should().Be(refusal.Message);
        var badRequest = rest.Should().BeOfType<BadRequestObjectResult>().Subject;
        ((ErrorResponse)badRequest.Value!).ErrorMessage.Should().Be(refusal.Message);
    }

    [Theory]
    [InlineData("PipelineTrigger.DeployAll-1")]
    [InlineData("PipelineTrigger.UndeployAll-1")]
    public async Task ALimitedCall_WithoutCommunicationManagement_IsRefused_AndNoServiceIsCalled(string method)
    {
        var response = await InvokeAsync("System.Communication/" + method, targetRtId: null,
            new Dictionary<string, object> { ["triggerRtIds"] = new[] { OctoObjectId.GenerateNewId().ToString() } },
            Token(roles: ["Development", UserManagement]));

        response.Error!.Code.Should().Be(CkMethodErrorCodes.MethodForbidden);
        _trigger.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("PipelineTrigger.DeployAll-1")]
    [InlineData("PipelineTrigger.UndeployAll-1")]
    public async Task ALimitedCall_WithATokenOfAnotherTenant_IsRefused_AndNoServiceIsCalled(string method)
    {
        var response = await InvokeAsync("System.Communication/" + method, targetRtId: null,
            new Dictionary<string, object> { ["dataFlowRtId"] = OctoObjectId.GenerateNewId().ToString() },
            Token(tenant: "another-tenant"));

        response.Error!.Code.Should().Be(CkMethodErrorCodes.MethodForbidden);
        response.Error.Parameters[CkMethodErrorParameters.Reason].Should().Be("tenant-not-allowed");
        _trigger.ReceivedCalls().Should().BeEmpty();
    }

    private static bool Same(PipelineTriggerSelection actual, PipelineTriggerSelection expected) =>
        actual.PipelineRtId == expected.PipelineRtId && actual.DataFlowRtId == expected.DataFlowRtId &&
        (actual.TriggerRtIds is null
            ? expected.TriggerRtIds is null
            : expected.TriggerRtIds is not null && actual.TriggerRtIds.SequenceEqual(expected.TriggerRtIds));

    /// <summary>The service's refusals, built through its internal factories (InternalsVisibleTo the tests).</summary>
    private static class TestSelectionException
    {
        public static PipelineTriggerSelectionException Invalid(string message) =>
            PipelineTriggerSelectionException.Invalid(message);

        public static PipelineTriggerSelectionException Empty(string message) =>
            PipelineTriggerSelectionException.Empty(message);
    }
}
