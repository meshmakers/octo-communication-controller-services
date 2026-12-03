using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

internal class PipelineTriggerCronTests
{
    [Test]
    [Arguments("0 * * * *")]
    [Arguments("*/15 * * * *")]
    [Arguments("0 0 20 * * *")]
    [Arguments("0 0 4 * * *")]
    [Arguments("0 0 5 * * *")]
    [Arguments("0 30 5 * * *")]
    [Arguments("0 30 4 * * *")]
    [Arguments("0 0 6 * * *")]
    [Arguments("0 0 7 * * *")]
    [Arguments("0 * * * * ?")]
    [Arguments("* * * * * ?")]
    [Arguments("0 */5 * * * ?")]
    [Arguments("0 */15 * * * ?")]
    [Arguments("0 0 * * * ?")]
    [Arguments("0 30 0/6 * * ?")]
    [Arguments("11,26,41,56 * * * *")]
    [Arguments("7,22,37,52 * * * *")]
    [Arguments("20 * * * *")]
    [Arguments("30 5 * * *")]
    [Arguments("0 30 2 * * *")]
    [Arguments("0 15 2 * * *")]
    [Arguments("30 0 8 ? * MON-FRI")]
    [Arguments("@daily")]
    [Arguments("@hourly")]
    [Arguments("@weekly")]
    public async Task ShippedOrStandardExpression_IsValid(string cronExpression)
    {
        await Assert.That(PipelineTriggerCron.IsValid(cronExpression, out _)).IsTrue();
    }

    [Test]
    [Arguments("not a cron")]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("* * * *")]
    [Arguments("0 0 12 * * ? 2026")]
    [Arguments("@foo")]
    [Arguments("61 * * * *")]
    [Arguments("0 0 25 * * *")]
    [Arguments("* * 32 * *")]
    public async Task ExpressionTheSchedulerRefuses_IsInvalidWithAProblem(string cronExpression)
    {
        var isValid = PipelineTriggerCron.IsValid(cronExpression, out var problem);

        using var _ = Assert.Multiple();
        await Assert.That(isValid).IsFalse();
        await Assert.That(problem).IsNotNull().And.IsNotEmpty();
    }

    [Test]
    public async Task MissingExpression_IsInvalid()
    {
        await Assert.That(PipelineTriggerCron.IsValid(null, out _)).IsFalse();
    }
}
