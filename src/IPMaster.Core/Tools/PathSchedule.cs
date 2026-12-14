namespace IPMaster.Core.Tools;

/// <summary>
/// When the Network Path Monitor's rounds start (D-144). One round at a time per target, never overlapping: the next round is
/// due one interval after the previous one was due, so the average rate holds despite timer resolution; a round that took
/// longer than the interval (probes waiting for their timeout) is followed by the next one at once, with no burst of missed
/// rounds. A route trace (every hop) is due when <see cref="PathMonitorSettings.TraceEvery"/> has passed since the last one;
/// the rounds in between probe only the destination.
/// </summary>
public static class PathSchedule
{
    /// <summary>When the round after the one due at <paramref name="due"/> starts, seen at <paramref name="now"/>.</summary>
    public static DateTimeOffset Next(DateTimeOffset due, DateTimeOffset now, TimeSpan interval)
    {
        var next = due + interval;
        return next < now ? now : next;
    }

    /// <summary>Whether this round traces the route. Half an interval of slack: a round due a few milliseconds early still traces.</summary>
    public static bool TraceDue(DateTimeOffset? lastTrace, DateTimeOffset now, TimeSpan traceEvery, TimeSpan interval) =>
        lastTrace is not { } last || now - last >= traceEvery - interval / 2;

    /// <summary>
    /// Why the measured interval is longer than the requested one (more than a fifth longer), or null when it keeps up: a round
    /// cannot start before the previous one ends, and a probe without a reply waits for its timeout.
    /// </summary>
    public static string? Limited(double? measuredMs, int requestedMs, int timeoutMs) =>
        measuredMs is { } m && m > requestedMs * 1.2
            ? $"one round every {PathReports.Interval(m)} instead of {PathReports.Interval(requestedMs)}: "
              + (timeoutMs >= requestedMs ? $"probes without a reply wait for the {PathReports.Interval(timeoutMs)} timeout" : "each round takes longer than the interval")
            : null;
}
