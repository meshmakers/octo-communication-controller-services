using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     AB#11359: concurrency settings of a pipeline's triggers that are allowed but probably not meant.
/// </summary>
internal class PipelineConcurrencyInspectorTests
{
    private static IReadOnlyList<string> Warnings(string triggers)
    {
        if (!new PipelineDefinitionService().TryGetTriggerNodes(triggers, out var nodes))
        {
            throw new InvalidOperationException("The definition of the test cannot be read.");
        }

        return PipelineConcurrencyInspector.FindWarnings(nodes);
    }

    [Test]
    public async Task NoTriggerHasTheSetting_SaysNothing()
    {
        var warnings = Warnings(
            """
            triggers:
              - type: FromHttpRequest@2
              - type: FromPipelineTriggerEvent@1
              - type: FromPollingNode@1
                concurrency:
            """);

        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    public async Task EveryTriggerHasTheSameGroup_SaysNothing()
    {
        var warnings = Warnings(
            """
            triggers:
              - type: FromHttpRequest@2
                concurrency: { group: billing, whenBusy: Reject }
              - type: FromExecutePipelineCommand@1
                concurrency: { group: ' Billing ', whenBusy: Reject }
              - type: FromPipelineTriggerEvent@1
                concurrency: { group: billing, whenBusy: Coalesce }
            """);

        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    public async Task OnlySomeTriggersHaveTheSetting_NamesBothSides()
    {
        var warning = await Assert.That(Warnings(
            """
            triggers:
              - type: FromExecutePipelineCommand@1
              - type: FromPipelineTriggerEvent@1
                concurrency: { whenBusy: Coalesce }
            """)).HasSingleItem();

        await Assert.That(warning).Contains("FromExecutePipelineCommand@1[0] has none");
        await Assert.That(warning).Contains("the runs of FromPipelineTriggerEvent@1[0]");
    }

    [Test]
    [Arguments("{ group: sending, whenBusy: Wait }", "'sending'")]
    [Arguments("{ whenBusy: Wait }", "no group")]
    public async Task GroupsDiffer_NamesThem(string second, string expected)
    {
        var warning = await Assert.That(Warnings(
            $$"""
              triggers:
                - type: FromHttpRequest@2
                  concurrency: { group: billing, whenBusy: Wait }
                - type: FromPipelineDataEvent@1
                  concurrency: {{second}}
              """)).HasSingleItem();

        await Assert.That(warning).Contains("FromHttpRequest@2[0] 'billing'");
        await Assert.That(warning).Contains($"FromPipelineDataEvent@1[0] {expected}");
    }

    [Test]
    public async Task RejectWithoutAWaitingCaller_IsReported()
    {
        var warning = await Assert.That(Warnings(
            """
            triggers:
              - type: FromPipelineDataEvent@1
                concurrency: { whenBusy: reject }
            """)).HasSingleItem();

        await Assert.That(warning).Contains("FromPipelineDataEvent@1[0] uses 'whenBusy: Reject'");
    }

    [Test]
    public async Task SettingThatIsNoMapping_IsLeftToTheAdapter()
    {
        await Assert.That(Warnings("triggers:\n  - type: FromHttpRequest@2\n    concurrency: Reject")).IsEmpty();
    }
}
