using Microsoft.AspNetCore.SignalR;
using NLog;
using NLog.Config;
using NLog.Filters;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;

/// <summary>
///     AB#10133 follow-up: the <see cref="HubException" /> a hub gate throws to refuse a connection in
///     <c>OnConnectedAsync</c>, and the log filter that keeps SignalR from logging it a second time as an error.
/// </summary>
/// <remarks>
///     <para>
///         A gate refuses a connection by throwing a <see cref="HubException" /> from its <see cref="IHubFilter" />:
///         SignalR then sends the client a close message with the refusal text and ends the connection. SignalR's
///         <c>HubConnectionHandler</c> also logs every exception out of <c>OnConnectedAsync</c> at <c>Error</c>
///         ("Error when dispatching 'OnConnectedAsync' on hub."). For a refusal that is an expected outcome the gate
///         has already logged at <c>Warning</c> (sanitized) and counted on
///         <c>octo.communication.hub.authorization.decisions</c>, so the error line only doubles the record — and an
///         unlisted client retrying 40-50 times a minute (staging-1, Enforce) fired <c>ApplicationErrorLogRateHigh</c>.
///     </para>
///     <para>
///         The refusal keeps its type and text (the client sees exactly what it saw before); it only carries the
///         marker <see cref="DataKey" />. <see cref="InstallLogFilter(LogFactory)" /> drops SignalR's log events whose exception
///         carries the marker and nothing else, so a real dispatch error — any other exception — still logs
///         <c>Error</c>.
///     </para>
/// </remarks>
internal static class HubConnectionRefusal
{
    /// <summary>Key in <see cref="Exception.Data" /> that marks a gate's connection refusal.</summary>
    internal const string DataKey = "octo.hub.connection_refused";

    /// <summary>Logger name prefix of SignalR's server-side loggers, e.g. <c>HubConnectionHandler</c>.</summary>
    internal const string SignalRLoggerPrefix = "Microsoft.AspNetCore.SignalR.";

    /// <summary>
    ///     The exception a gate throws to refuse a connection: a <see cref="HubException" /> with
    ///     <paramref name="message" /> (sent to the client) and the refusal marker.
    /// </summary>
    public static HubException Create(string message)
    {
        var exception = new HubException(message);
        exception.Data[DataKey] = true;
        return exception;
    }

    /// <summary>Whether <paramref name="exception" /> is a gate's connection refusal.</summary>
    public static bool IsRefusal(Exception? exception)
    {
        return exception is HubException && exception.Data[DataKey] is true;
    }

    /// <summary>
    ///     Whether <paramref name="logEvent" /> is SignalR's own record of a gate's refusal — the duplicate the filter
    ///     drops.
    /// </summary>
    public static bool IsSignalRRecordOfRefusal(LogEventInfo logEvent)
    {
        return IsRefusal(logEvent.Exception) &&
               logEvent.LoggerName?.StartsWith(SignalRLoggerPrefix, StringComparison.Ordinal) == true;
    }

    /// <summary>
    ///     Adds the filter to every rule of <paramref name="logFactory" />'s configuration and applies it to the
    ///     loggers that already exist. Called once in <c>Program.cs</c> right after <c>nlog.config</c> is loaded.
    /// </summary>
    /// <remarks>
    ///     Code, not <c>nlog.config</c>: that file is a copy of the canonical one in octo-common-services, and the
    ///     filter belongs to this service's gates. A rule that had no filters gets <c>FilterDefaultAction = Log</c>:
    ///     NLog's default for a rule with filters is <c>Ignore</c>, which would silence everything the filter does
    ///     not match. A rule <c>DiagnosticsService.ReconfigureLogLevelAsync</c> adds later at runtime does not carry
    ///     the filter.
    /// </remarks>
    public static void InstallLogFilter(LogFactory logFactory)
    {
        var configuration = logFactory.Configuration;
        if (configuration == null)
        {
            return;
        }

        InstallLogFilter(configuration);
        logFactory.ReconfigExistingLoggers();
    }

    /// <summary>Adds the filter to every rule of <paramref name="configuration" />.</summary>
    internal static void InstallLogFilter(LoggingConfiguration configuration)
    {
        foreach (var rule in configuration.LoggingRules)
        {
            if (rule.Filters.Any(f => f is RefusalFilter))
            {
                continue;
            }

            if (rule.Filters.Count == 0)
            {
                rule.FilterDefaultAction = FilterResult.Log;
            }

            rule.Filters.Insert(0, new RefusalFilter());
        }
    }

    private sealed class RefusalFilter : Filter
    {
        protected override FilterResult Check(LogEventInfo logEvent)
        {
            return IsSignalRRecordOfRefusal(logEvent) ? FilterResult.IgnoreFinal : FilterResult.Neutral;
        }
    }
}
