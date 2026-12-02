using System.Collections.Concurrent;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Methods;

/// <summary>
///     Delegates to an inner clock and records the due time of every timer created on it, so a test can prove which
///     clock a timer runs on.
/// </summary>
internal sealed class TimerRecordingTimeProvider(TimeProvider innerClock) : TimeProvider
{
    private readonly ConcurrentQueue<TimeSpan> _createdTimerDueTimes = new();

    public IReadOnlyCollection<TimeSpan> CreatedTimerDueTimes => _createdTimerDueTimes.ToArray();

    public override TimeZoneInfo LocalTimeZone => innerClock.LocalTimeZone;

    public override long TimestampFrequency => innerClock.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => innerClock.GetUtcNow();

    public override long GetTimestamp() => innerClock.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        _createdTimerDueTimes.Enqueue(dueTime);
        return innerClock.CreateTimer(callback, state, dueTime, period);
    }
}
