using System.Reflection;
using System.Text;
using Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Controllers;

/// <summary>
///     AB#5701 / AB#9387: REST <c>POST PipelineTrigger/deploy|undeploy</c> fail closed on their optional selection body.
///     Invariant: the call acts on every trigger of the tenant only when the request has no body. Abuse cases, one test each:
///     a misspelled member, an unknown member next to a valid one, an empty object, an object whose members are all
///     <c>null</c>, a body that is no JSON, a JSON <c>null</c> / array / string. Each answers 400 and never reaches the action.
///     Both actions carry the guard (pin), so every case holds for deploy and undeploy.
/// </summary>
internal class PipelineTriggerSelectionBodyGuardTests
{
    private const string Id = "65a1f0c2e4b0a1b2c3d4e5f6";

    [Test]
    [Arguments(nameof(PipelineTriggerController.DeployTrigger))]
    [Arguments(nameof(PipelineTriggerController.UndeployTrigger))]
    public async Task BothTriggerActions_CarryTheBodyGuard(string action)
    {
        var method = typeof(PipelineTriggerController).GetMethod(action)!;

        await Assert.That(method.GetCustomAttribute<PipelineTriggerSelectionBodyGuardAttribute>()).IsNotNull();
    }

    [Test]
    public async Task AMisspelledMember_Is400_AndNeverActsOnAllTriggers()
    {
        var run = await RunAsync($$"""{"triggerIds":["{{Id}}"]}""");

        await run.IsRefusedWith(PipelineTriggerSelectionBodyGuardAttribute.UnknownMemberMessage);
    }

    [Test]
    public async Task AnUnknownMember_NextToAValidOne_Is400()
    {
        var run = await RunAsync($$"""{"pipelineRtId":"{{Id}}","dataFlowId":"{{Id}}"}""");

        await run.IsRefusedWith(PipelineTriggerSelectionBodyGuardAttribute.UnknownMemberMessage);
    }

    [Test]
    public async Task AnEmptyObject_Is400()
    {
        var run = await RunAsync("{}");

        await run.IsRefusedWith(PipelineTriggerSelectionBodyGuardAttribute.NoMemberMessage);
    }

    [Test]
    public async Task AnObjectWithEveryMemberNull_Is400()
    {
        var run = await RunAsync("""{"triggerRtIds":null,"pipelineRtId":null,"dataFlowRtId":null}""");

        await run.IsRefusedWith(PipelineTriggerSelectionBodyGuardAttribute.NoMemberMessage);
    }

    [Test]
    public async Task ABodyThatIsNoJson_Is400()
    {
        var run = await RunAsync("""{"triggerRtIds":[""");

        await run.IsRefusedWith(PipelineTriggerSelectionBodyGuardAttribute.NotAnObjectMessage);
    }

    [Test]
    [Arguments("null")]
    [Arguments("[]")]
    [Arguments("\"all\"")]
    [Arguments("   ")]
    public async Task ABodyThatIsNoJsonObject_Is400(string body)
    {
        var run = await RunAsync(body);

        await run.IsRefusedWith(PipelineTriggerSelectionBodyGuardAttribute.NotAnObjectMessage);
    }

    [Test]
    public async Task NoBody_ReachesTheAction_AsTheTenantWideCall()
    {
        var run = await RunAsync("");

        await Assert.That(run.NextCalled).IsTrue();
        await Assert.That(run.Context.Result).IsNull();
    }

    [Test]
    [Arguments($$"""{"triggerRtIds":["{{Id}}"]}""")]
    [Arguments($$"""{"pipelineRtId":"{{Id}}"}""")]
    [Arguments($$"""{"dataFlowRtId":"{{Id}}"}""")]
    [Arguments($$"""{"TriggerRtIds":["{{Id}}"],"pipelineRtId":null}""")]
    [Arguments("""{"pipelineRtId":"x","dataFlowRtId":"y"}""")]
    public async Task ASelection_ReachesModelBinding_WithTheWholeBodyRewound(string body)
    {
        var run = await RunAsync(body);

        await Assert.That(run.NextCalled).IsTrue();
        await Assert.That(run.Context.Result).IsNull();
        await Assert.That(run.BodySeenByNext).IsEqualTo(body);
    }

    [Test]
    public async Task TheKnownMembers_AreExactlyTheMembersOfTheSelectionDto()
    {
        await Assert.That(PipelineTriggerSelectionBodyGuardAttribute.KnownMembers.OrderBy(n => n))
            .IsEquivalentTo(new[]
            {
                nameof(PipelineTriggerSelectionDto.DataFlowRtId), nameof(PipelineTriggerSelectionDto.PipelineRtId),
                nameof(PipelineTriggerSelectionDto.TriggerRtIds)
            });
    }

    private static async Task<GuardRun> RunAsync(string body)
    {
        var httpContext = new DefaultHttpContext();
        var bytes = Encoding.UTF8.GetBytes(body);
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.ContentLength = bytes.Length;
        httpContext.Request.Body = new MemoryStream(bytes);
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var filters = new List<IFilterMetadata>();
        var context = new ResourceExecutingContext(actionContext, filters, new List<IValueProviderFactory>());
        var run = new GuardRun(context);

        await new PipelineTriggerSelectionBodyGuardAttribute().OnResourceExecutionAsync(context, async () =>
        {
            run.NextCalled = true;
            using var reader = new StreamReader(httpContext.Request.Body, Encoding.UTF8, leaveOpen: true);
            run.BodySeenByNext = await reader.ReadToEndAsync();
            return new ResourceExecutedContext(actionContext, filters);
        });
        return run;
    }

    private sealed class GuardRun(ResourceExecutingContext context)
    {
        public ResourceExecutingContext Context { get; } = context;
        public bool NextCalled { get; set; }
        public string? BodySeenByNext { get; set; }

        public async Task IsRefusedWith(string message)
        {
            await Assert.That(NextCalled).IsFalse();
            var badRequest = Context.Result as BadRequestObjectResult;
            await Assert.That(badRequest).IsNotNull();
            await Assert.That(((ErrorResponse)badRequest!.Value!).ErrorMessage).IsEqualTo(message);
        }
    }
}
