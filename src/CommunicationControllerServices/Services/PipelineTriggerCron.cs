using Cronos;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     The cron rules of Hangfire in bot-services: Cronos, five fields or six with seconds first, or a macro such as
///     <c>@daily</c>, which Hangfire passes to Cronos without counting fields. The schedule is sent asynchronously, so the
///     scheduler's refusal never reaches the controller.
/// </summary>
internal static class PipelineTriggerCron
{
    private const int FieldCountWithoutSeconds = 5;
    private const int FieldCountWithSeconds = 6;
    private const char MacroPrefix = '@';
    private static readonly char[] FieldSeparators = [' ', '\t'];

    public static bool IsValid(string? cronExpression, out string? problem)
    {
        if (string.IsNullOrWhiteSpace(cronExpression))
        {
            problem = "the cron expression is empty";
            return false;
        }

        var fieldCount = cronExpression.Split(FieldSeparators, StringSplitOptions.RemoveEmptyEntries).Length;
        var isMacro = cronExpression.StartsWith(MacroPrefix);
        if (!isMacro && fieldCount is not (FieldCountWithoutSeconds or FieldCountWithSeconds))
        {
            problem = $"the cron expression has {fieldCount} fields; the scheduler takes 5, or 6 with seconds first";
            return false;
        }

        var cronFormat = fieldCount == FieldCountWithSeconds ? CronFormat.IncludeSeconds : CronFormat.Standard;
        try
        {
            CronExpression.Parse(cronExpression, cronFormat);
        }
        catch (CronFormatException formatError)
        {
            problem = formatError.Message;
            return false;
        }

        problem = null;
        return true;
    }
}
