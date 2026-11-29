using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace IPMaster.Core.Notifications;

/// <summary>What the rule engine decided for one rule and profile: deliver, or suppressed with the reason (recorded, never silent).</summary>
public sealed record NotificationDecision(NotificationRule Rule, NotificationProfile Profile, NotificationEvent Event, string DedupKey, string? Suppressed)
{
    public bool Deliver => Suppressed is null;
}

/// <summary>
/// Rule engine and noise reduction (D-122): matching (type, severity, target filter), occurrence thresholds, transition-based
/// alerts with recovery, cooldown per dedup key (rule, target, event type, profile), flapping, per-rule rate limit, maintenance
/// windows and quiet hours. State is in memory and bounded; after a restart the first observation of a monitored host is a
/// baseline (no event), so no alert storm follows. Thread-safe.
/// </summary>
public sealed class NotificationRuleEngine(TimeProvider? time = null)
{
    private const int MaxKeys = 10_000;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _lastSent = [];
    private readonly Dictionary<string, List<DateTimeOffset>> _occurrences = [];
    private readonly Dictionary<string, List<DateTimeOffset>> _transitions = [];
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> _ruleSends = [];
    private readonly HashSet<string> _openAlerts = [];

    /// <summary>Decisions for every enabled rule that matches the event (none when notifications are off).</summary>
    public IReadOnlyList<NotificationDecision> Evaluate(NotificationEvent e, NotificationSettings s)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(s);
        if (!s.Enabled) return [];
        var now = _time.GetUtcNow();
        var kind = NotificationCatalog.Get(e.Type);
        var decisions = new List<NotificationDecision>();
        lock (_lock)
        {
            var flapping = kind is not null && (kind.IsProblem || kind.Resolves is not null) && CountTransition(e, now, s);
            foreach (var rule in s.Rules.Where(r => r.Enabled && Matches(r, e)))
            {
                var problem = kind?.Resolves;
                if (problem is not null && !rule.NotifyRecovery) continue;
                string? why = null;
                if (problem is null)
                {
                    var occ = Occurrences(rule, e, now);
                    if (occ < Math.Max(1, rule.MinOccurrences)) why = $"occurrence {occ} of {rule.MinOccurrences} needed";
                }

                why ??= s.Paused ? "notifications paused" : null;
                why ??= flapping ? $"flapping: more than {s.FlapThreshold} state changes in {s.FlapWindowMinutes} min" : null;
                why ??= InMaintenance(s, e, now) is { } m ? $"maintenance window '{m}'" : null;
                why ??= InQuietHours(s.QuietHours, e, now) ? "quiet hours" : null;
                var pending = new List<(NotificationProfile Profile, string Key, string? Reason)>();
                foreach (var id in rule.ProfileIds)
                {
                    if (s.Profile(id) is not { Enabled: true } profile) continue;
                    // a recovery goes only to the profiles that got the problem alert (per profile, review of D-122)
                    if (problem is not null && !_openAlerts.Contains(AlertKey(rule, e.Target, problem, profile))) continue;
                    var key = $"{rule.Id:N}|{e.Target}|{e.Type}|{profile.Id:N}";
                    var reason = why;
                    if (reason is null && _lastSent.TryGetValue(key, out var last) && now - last < TimeSpan.FromMinutes(Math.Max(0, rule.CooldownMinutes)))
                    {
                        reason = $"cooldown ({rule.CooldownMinutes} min)";
                    }

                    pending.Add((profile, key, reason));
                }

                // the per-rule limit counts events, not profiles: one event to three profiles uses one slot
                if (pending.Any(x => x.Reason is null) && !TakeRate(rule, now))
                {
                    pending = [.. pending.Select(x => x.Reason is null ? x with { Reason = $"rate limit ({rule.MaxPerHour} per hour)" } : x)];
                }

                foreach (var (profile, key, reason) in pending)
                {
                    if (reason is null)
                    {
                        Remember(_lastSent, key, now, v => v);
                        if (problem is not null) _openAlerts.Remove(AlertKey(rule, e.Target, problem, profile)); // closed only when delivered
                        else if (kind?.IsProblem == true) _openAlerts.Add(AlertKey(rule, e.Target, e.Type, profile));
                    }

                    decisions.Add(new NotificationDecision(rule, profile, e, key, reason));
                }
            }
        }

        return decisions;
    }

    /// <summary>A target left monitoring: its open alerts are dropped (no recovery will come), so state cannot pile up.</summary>
    public void Forget(string target)
    {
        lock (_lock)
        {
            _openAlerts.RemoveWhere(k => k.Split('|') is [_, var t, ..] && t == target);
            _transitions.Remove(target);
        }
    }
    private static string AlertKey(NotificationRule rule, string target, string problem, NotificationProfile profile) => $"{rule.Id:N}|{target}|{problem}|{profile.Id:N}";

    public static bool Matches(NotificationRule rule, NotificationEvent e)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(e);
        var kind = NotificationCatalog.Get(e.Type);
        if (!rule.EventTypes.Contains(e.Type, StringComparer.Ordinal)) return false;
        // a recovery matches the rule of its problem whatever its own (lower) severity
        if (kind?.Resolves is null && e.Severity < rule.MinSeverity) return false;
        return TargetMatches(rule.TargetFilter, e);
    }

    /// <summary>Comma-separated IP addresses, CIDR blocks or host-name wildcards; empty matches everything.</summary>
    public static bool TargetMatches(string filter, NotificationEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (string.IsNullOrWhiteSpace(filter)) return true;
        foreach (var raw in filter.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (e.Address is { } a)
            {
                static IPAddress Plain(IPAddress x) => x.IsIPv4MappedToIPv6 ? x.MapToIPv4() : x;
                var plain = Plain(a);
                if (IPAddress.TryParse(raw, out var single) && Plain(single).Equals(plain)) return true;
                if (raw.Contains('/', StringComparison.Ordinal) && IPNetwork.TryParse(raw, out var net) && net.Contains(plain)) return true;
            }

            var name = e.HostName.Length > 0 ? e.HostName : e.Target;
            if (Wildcard(raw).IsMatch(name)) return true;
        }

        return false;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> s_wildcards = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Host-name wildcard (* and ?). Linear-time matching (NonBacktracking): the name comes from the device (PTR, NetBIOS), so a
    /// crafted name must not be able to stall rule matching (security review of D-122, F-2). Compiled once, cache bounded.
    /// </summary>
    private static Regex Wildcard(string pattern)
    {
        if (s_wildcards.TryGetValue(pattern, out var cached)) return cached;
        var rx = new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (s_wildcards.Count < 256) s_wildcards[pattern] = rx;
        return rx;
    }

    private int Occurrences(NotificationRule rule, NotificationEvent e, DateTimeOffset now)
    {
        var key = $"{rule.Id:N}|{e.Target}|{e.Type}";
        if (!_occurrences.TryGetValue(key, out var list)) Remember(_occurrences, key, list = [], l => l.Count > 0 ? l[^1] : DateTimeOffset.MinValue);
        list.RemoveAll(t => now - t > TimeSpan.FromHours(1));
        list.Add(now);
        if (list.Count > 100) list.RemoveRange(0, list.Count - 100);
        return list.Count;
    }

    /// <summary>Records a problem or recovery of the target; true when it changes state too often (flapping).</summary>
    private bool CountTransition(NotificationEvent e, DateTimeOffset now, NotificationSettings s)
    {
        if (!_transitions.TryGetValue(e.Target, out var list)) Remember(_transitions, e.Target, list = [], l => l.Count > 0 ? l[^1] : DateTimeOffset.MinValue);
        var window = TimeSpan.FromMinutes(Math.Max(1, s.FlapWindowMinutes));
        list.RemoveAll(t => now - t > window);
        list.Add(now);
        if (list.Count > 200) list.RemoveRange(0, list.Count - 200);
        return s.FlapThreshold > 0 && list.Count > s.FlapThreshold;
    }

    private bool TakeRate(NotificationRule rule, DateTimeOffset now)
    {
        if (rule.MaxPerHour <= 0) return true; // 0 = no limit: nothing to count
        if (!_ruleSends.TryGetValue(rule.Id, out var q)) _ruleSends[rule.Id] = q = new Queue<DateTimeOffset>();
        while (q.Count > 0 && now - q.Peek() > TimeSpan.FromHours(1)) q.Dequeue();
        if (q.Count >= rule.MaxPerHour) return false;
        q.Enqueue(now);
        return true;
    }

    /// <summary>
    /// Bounded maps: beyond <see cref="MaxKeys"/> the least recently used tenth is dropped, by timestamp (dictionary order is not
    /// insertion order once keys were removed, review of D-122), so a recent cooldown is never the one evicted.
    /// </summary>
    private static void Remember<T>(Dictionary<string, T> map, string key, T value, Func<T, DateTimeOffset> stamp)
    {
        if (!map.ContainsKey(key) && map.Count >= MaxKeys)
        {
            foreach (var old in map.OrderBy(kv => stamp(kv.Value)).Take(MaxKeys / 10).Select(kv => kv.Key).ToList()) map.Remove(old);
        }

        map[key] = value;
    }

    private static string? InMaintenance(NotificationSettings s, NotificationEvent e, DateTimeOffset now) =>
        s.Maintenance.FirstOrDefault(m => now >= m.Start && now < m.End && TargetMatches(m.TargetFilter, e))?.Name;

    /// <summary>Quiet hours in local time; a window may cross midnight. Critical events pass only when allowed.</summary>
    public bool InQuietHours(QuietHours q, NotificationEvent e, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(q);
        ArgumentNullException.ThrowIfNull(e);
        if (!q.Enabled || (q.AllowCritical && e.Severity == NotificationSeverity.Critical)) return false;
        if (!TimeOnly.TryParse(q.Start, CultureInfo.InvariantCulture, out var start) || !TimeOnly.TryParse(q.End, CultureInfo.InvariantCulture, out var end)) return false;
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _time.LocalTimeZone).DateTime);
        return start <= end ? local >= start && local < end : local >= start || local < end;
    }
}

/// <summary>Replaces internal infrastructure details in text sent to providers (D-122).</summary>
public static partial class NotificationRedactor
{
    public const string Mask = "[redacted]";

    public static string Apply(string text, NotificationEvent e, NotificationSettings s)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(s);
        if (s.RedactHostNames)
        {
            // the event's host name and every other name it carries (a scan's named targets), longest first so a short name
            // inside a longer one cannot leave part of it visible
            foreach (var name in e.HostNames.Append(e.HostName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length))
            {
                text = text.Replace(name, Mask, StringComparison.OrdinalIgnoreCase);
            }
        }
        if (s.RedactAddresses)
        {
            text = Mac().Replace(text, Mask);
            text = Ipv4().Replace(text, Mask);
            text = Ipv6().Replace(text, m => IPAddress.TryParse(m.Value, out _) ? Mask : m.Value);
        }

        return text;
    }

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b|\b[0-9A-Fa-f]{12}\b")]
    private static partial Regex Mac();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4}(?:%\w+)?(?![0-9A-Fa-f:])")]
    private static partial Regex Ipv6();
}

/// <summary>Retry classification and back-off (D-122): permanent errors are never retried; Retry-After is respected.</summary>
public static class NotificationRetry
{
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);

    /// <summary>True for responses a later attempt can fix: 408, 425, 429 and 5xx. 4xx such as 400/401/403/404/413 are permanent.</summary>
    public static bool IsTransient(int status) => status is 408 or 425 or 429 or >= 500 and <= 599;

    /// <summary>Delay before attempt <paramref name="attempt"/> (2 = first retry): 2 s × 2^(n-2), up to 60 s, with up to 25 % jitter; Retry-After wins.</summary>
    public static TimeSpan Delay(int attempt, TimeSpan? retryAfter, Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        if (retryAfter is { } ra) return ra < TimeSpan.Zero ? TimeSpan.Zero : ra > MaxDelay ? MaxDelay : ra;
        var baseSeconds = Math.Min(60, 2 * Math.Pow(2, Math.Max(0, attempt - 2)));
        return TimeSpan.FromSeconds(baseSeconds * (1 + (random.NextDouble() * 0.25)));
    }
}

/// <summary>Provider priority scales (D-122).</summary>
public static class NotificationSeverityMap
{
    /// <summary>ntfy 1 (min) … 5 (max/urgent).</summary>
    public static int Ntfy(NotificationSeverity s) => s switch
    {
        NotificationSeverity.Trace => 1,
        NotificationSeverity.Information => 2,
        NotificationSeverity.Success => 3,
        NotificationSeverity.Warning or NotificationSeverity.Error => 4,
        _ => 5,
    };

    /// <summary>Gotify: higher is more important (its Android app groups 0, 1-3, 4-7, 8-10).</summary>
    public static int Gotify(NotificationSeverity s) => s switch
    {
        NotificationSeverity.Trace => 0,
        NotificationSeverity.Information => 2,
        NotificationSeverity.Success => 3,
        NotificationSeverity.Warning => 5,
        NotificationSeverity.Error => 7,
        _ => 10,
    };

    /// <summary>ntfy tag (emoji short code) that also shows the severity in text, not by colour alone.</summary>
    public static string Tag(NotificationSeverity s) => s switch
    {
        NotificationSeverity.Critical => "rotating_light",
        NotificationSeverity.Error => "x",
        NotificationSeverity.Warning => "warning",
        NotificationSeverity.Success => "white_check_mark",
        _ => "information_source",
    };
}
