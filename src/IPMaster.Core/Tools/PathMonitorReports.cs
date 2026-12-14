using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPMaster.Core.Tools;

/// <summary>Saved Network Path Monitor settings (D-140). Persisted model: set accessors (D-016).</summary>
public sealed record PathMonitorSettings
{
    public const int MaxTargets = 10;

    public IReadOnlyList<string> Targets { get; set; } = [];

    public PathProbeProtocol Protocol { get; set; } = PathProbeProtocol.Icmp;

    public int TcpPort { get; set; } = 443;

    public const int MinIntervalMs = 100;
    public const int MaxIntervalMs = 3_600_000;

    /// <summary>The intervals offered in the toolbar; any other value from <see cref="MinIntervalMs"/> to <see cref="MaxIntervalMs"/> is a custom interval.</summary>
    public static IReadOnlyList<int> IntervalPresetsMs { get; } = [100, 250, 500, 1000, 2000, 5000];

    /// <summary>Time between the starts of two rounds (end-to-end probes), in milliseconds.</summary>
    public int IntervalMs { get; set; } = 1000;

    /// <summary>
    /// The interval of 0.11 and earlier settings and session files, in whole seconds: read into <see cref="IntervalMs"/>, never
    /// written (it is always 0 on reading back).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int IntervalSeconds
    {
        get => 0;
        set
        {
            if (value > 0) IntervalMs = (int)Math.Min((long)value * 1000, MaxIntervalMs);
        }
    }

    /// <summary>
    /// The full route (every hop) is traced at most this often; rounds in between probe only the destination (D-144). A short
    /// interval then measures the end-to-end path finely without sending a probe to every router each time.
    /// </summary>
    public int RouteIntervalMs { get; set; } = 1000;


    public int MaxHops { get; set; } = 30;

    /// <summary>The largest IPv4 packet the path MTU discovery tries (1,500 Ethernet; up to 9,216 for jumbo frames).</summary>
    public int MtuMaxSize { get; set; } = 1500;

    public const int MaxMtuSize = 9216;

    public int TimeoutMs { get; set; } = 1000;

    /// <summary>Probes in flight per round (TTLs probed in parallel).</summary>
    public int Parallelism { get; set; } = 8;

    /// <summary>Per-minute statistics and route changes in a local SQLite file (off by default).</summary>
    public bool KeepHistory { get; set; }

    public int RetentionDays { get; set; } = 30;

    public PathAlertSettings Alerts { get; set; } = new();

    /// <summary>Error messages, field names first; empty when the settings can be used.</summary>
    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (IntervalMs is < MinIntervalMs or > MaxIntervalMs) e.Add("Interval: 100 ms to 1 hour.");
        if (RouteIntervalMs is < MinIntervalMs or > MaxIntervalMs) e.Add("Route trace interval: 100 ms to 1 hour.");
        if (MtuMaxSize is < PathMtu.Minimum or > MaxMtuSize) e.Add("Largest MTU to test: 576 to 9,216 bytes.");
        if (MaxHops is < 1 or > 64) e.Add("Maximum hops: 1 to 64.");
        if (TimeoutMs is < 100 or > 10_000) e.Add("Timeout: 100 to 10,000 ms.");
        if (Parallelism is < 1 or > 32) e.Add("Parallel probes: 1 to 32.");
        if (Protocol == PathProbeProtocol.Tcp && TcpPort is < 1 or > 65535) e.Add("TCP port: 1 to 65,535.");
        if (RetentionDays is < 1 or > 3650) e.Add("History retention: 1 to 3,650 days.");
        if (Alerts.LossPercent is < 0 or > 100) e.Add("Loss alert: 0 to 100 %.");
        if (Alerts.LatencyMs is < 0 or > 60_000) e.Add("Latency alert: 0 to 60,000 ms.");
        if (Alerts.Window is < 1 or > 3600) e.Add("Alert window: 1 to 3,600 rounds.");
        return e;
    }
}

/// <summary>Alert thresholds, judged on the end-to-end probe over the last <see cref="Window"/> rounds; 0 turns a threshold off.</summary>
public sealed record PathAlertSettings
{
    public double LossPercent { get; set; } = 10;

    public double LatencyMs { get; set; }

    public int Window { get; set; } = 20;

    public bool RouteChange { get; set; } = true;
}

public sealed record PathAlert(DateTimeOffset At, string Target, string Kind, string Message, bool Raised);

/// <summary>Raises an alert when a threshold is crossed and clears it when the value is back below (no repeat while it stays above).</summary>
public sealed class PathAlertState
{
    private bool _loss;
    private bool _latency;
    private int _lastEpoch = 1; // changes are kept by the epoch they started: a count stops moving once the list is full

    public IReadOnlyList<PathAlert> Evaluate(PathSnapshot s, PathAlertSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(settings);
        return Evaluate(s.Target, [.. s.Timeline.Where(p => p.EndToEndRound).TakeLast(Math.Max(1, settings.Window)).Select(p => p.EndToEndMs)], s.Epoch, s.Changes, settings, now);
    }

    /// <summary>The same judgement from the monitor itself, without a snapshot: what the probe loop calls after every round.</summary>
    public IReadOnlyList<PathAlert> Evaluate(PathMonitor m, PathAlertSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(settings);
        return Evaluate(m.Target, m.RecentEndToEnd(Math.Max(1, settings.Window)), m.CurrentRoute, m.ChangesAfter(_lastEpoch), settings, now);
    }

    private IReadOnlyList<PathAlert> Evaluate(string target, float[] recent, int epoch, IReadOnlyList<RouteChange> changes, PathAlertSettings settings, DateTimeOffset now)
    {
        var alerts = new List<PathAlert>();
        var window = recent.Where(v => !(v < 0)).ToList();
        if (window.Count >= Math.Min(settings.Window, 5))
        {
            var loss = 100.0 * window.Count(float.IsNaN) / window.Count;
            var answered = window.Where(v => !float.IsNaN(v)).Select(v => (double)v).ToList();
            Check(ref _loss, settings.LossPercent > 0 && loss >= settings.LossPercent, "Loss",
                $"End-to-end loss {loss:0.#} % over the last {window.Count} rounds (alert at {settings.LossPercent:0.#} %)", $"End-to-end loss back to {loss:0.#} %");
            var avg = answered.Count > 0 ? answered.Average() : (double?)null;
            Check(ref _latency, settings.LatencyMs > 0 && avg >= settings.LatencyMs, "Latency",
                $"Average end-to-end latency {avg:0.#} ms over the last {window.Count} rounds (alert at {settings.LatencyMs:0.#} ms)", $"Average end-to-end latency back to {avg:0.#} ms");
        }

        foreach (var c in changes.Where(c => c.ToEpoch > _lastEpoch))
        {
            if (settings.RouteChange) alerts.Add(new PathAlert(c.At, target, "Route", c.Description, true));
        }

        _lastEpoch = Math.Max(_lastEpoch, epoch);
        return alerts;

        void Check(ref bool active, bool now_, string kind, string raised, string cleared)
        {
            if (now_ == active) return;
            active = now_;
            alerts.Add(new PathAlert(now, target, kind, now_ ? raised : cleared, now_));
        }
    }
}

/// <summary>Per-minute statistics of one hop (TTL 0 = end to end) for the optional history database.</summary>
/// <summary><paramref name="Timed"/>: replies with a round trip (SumMs is their sum); a reply without one counts as received only.</summary>
public sealed record PathMinute(string Target, DateTimeOffset Minute, int Ttl, string Address, int Sent, int Received, double SumMs, double? MinMs, double? MaxMs, int Timed = 0)
{
    public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - Received) / Sent;

    public double? AverageMs => Timed > 0 ? SumMs / Timed : null;
}

/// <summary>Groups rounds into whole minutes; a minute is returned once a round of a later minute arrives (or on <see cref="Flush"/>).</summary>
public sealed class PathMinuteAggregator(string target)
{
    private readonly Dictionary<int, (Dictionary<IPAddress, int> Seen, int Sent, int Received, double Sum, double? Min, double? Max, int Timed)> _hops = [];
    private DateTimeOffset? _minute;

    public IReadOnlyList<PathMinute> Add(PathRound round)
    {
        ArgumentNullException.ThrowIfNull(round);
        var minute = new DateTimeOffset(round.At.UtcTicks - round.At.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var done = _minute is { } m && m != minute ? Flush() : [];
        _minute = minute;
        foreach (var h in round.Hops.Append(round.EndToEnd with { Ttl = 0 }).Where(h => h.Counts))
        {
            var s = _hops.TryGetValue(h.Ttl, out var x) ? x : ([], 0, 0, 0, null, null, 0);
            s.Sent++;
            if (h.Answered)
            {
                s.Received++;
                if (h.Address is { } a && (s.Seen.ContainsKey(a) || s.Seen.Count < 16)) s.Seen[a] = s.Seen.GetValueOrDefault(a) + 1;
                if (h.RttMs is { } ms)
                {
                    s.Sum += ms;
                    s.Timed++;
                    s.Min = s.Min is { } mn ? Math.Min(mn, ms) : ms;
                    s.Max = s.Max is { } mx ? Math.Max(mx, ms) : ms;
                }
            }

            _hops[h.Ttl] = s;
        }

        return done;
    }

    public IReadOnlyList<PathMinute> Flush()
    {
        if (_minute is not { } m) return [];
        var list = _hops.OrderBy(kv => kv.Key).Select(kv => new PathMinute(target, m, kv.Key,
            kv.Value.Seen.OrderByDescending(a => a.Value).Select(a => a.Key.ToString()).FirstOrDefault() ?? "", kv.Value.Sent, kv.Value.Received, kv.Value.Sum,
            kv.Value.Min, kv.Value.Max, kv.Value.Timed)).ToList();
        _hops.Clear();
        _minute = null;
        return list;
    }
}

/// <summary>Copy, CSV, HTML and session files of the Network Path Monitor (D-140). Numbers use the invariant culture in files.</summary>
public static class PathReports
{
    public const int SessionVersion = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false, // a session at 100 ms holds up to 36,000 points per target (D-144)
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new AddressConverter(), new JsonStringEnumConverter(), new FloatConverter() },
    };

    /// <summary>An interval for people: "100 ms", "1.5 s", "2 min".</summary>
    public static string Interval(double ms) => ms < 1000
        ? ms.ToString("0", CultureInfo.CurrentCulture) + " ms"
        : ms < 60_000 ? (ms / 1000).ToString("0.##", CultureInfo.CurrentCulture) + " s" : (ms / 60_000).ToString("0.##", CultureInfo.CurrentCulture) + " min";

    public static string Ms(double? v) => v is { } x ? x < 1 ? x.ToString("0.0#", CultureInfo.CurrentCulture) + " ms" : x.ToString("0.#", CultureInfo.CurrentCulture) + " ms" : "—";

    private static string F(double? v) => v?.ToString("0.###", CultureInfo.InvariantCulture) ?? "";

    private static readonly string[] Columns = ["hop", "address", "host_name", "sent", "received", "loss_pct", "last_ms", "min_ms", "avg_ms", "max_ms", "median_ms", "p95_ms", "jitter_ms", "not_sent", "addresses", "note"];

    private static string[] Cells(HopSummary h, Func<IPAddress, string?> hostName) =>
    [
        h.Ttl == 0 ? "end-to-end" : h.Ttl.ToString(CultureInfo.InvariantCulture), h.Address?.ToString() ?? "*", h.Address is { } a ? hostName(a) ?? "" : "",
        h.Sent.ToString(CultureInfo.InvariantCulture), h.Received.ToString(CultureInfo.InvariantCulture), F(h.LossPercent), F(h.LastMs), F(h.MinMs), F(h.AverageMs), F(h.MaxMs),
        F(h.MedianMs), F(h.P95Ms), F(h.JitterMs), h.NotSent.ToString(CultureInfo.InvariantCulture), string.Join(' ', h.Addresses), h.Note,
    ];

    /// <summary>Tab-separated hop table for the clipboard.</summary>
    public static string Text(PathSnapshot s, Func<IPAddress, string?> hostName)
    {
        ArgumentNullException.ThrowIfNull(s);
        var sb = new StringBuilder().AppendLine(CultureInfo.InvariantCulture, $"{s.Target} ({s.Destination}): {s.Rounds} rounds, route {s.Epoch}");
        sb.AppendLine(string.Join('\t', Columns));
        foreach (var h in s.Hops.Append(s.EndToEnd)) sb.AppendLine(string.Join('\t', Cells(h, hostName)));
        return sb.ToString();
    }

    /// <summary>CSV (RFC 4180) of the current route's hops and the end-to-end row; cells that start a formula are neutralised.</summary>
    public static string Csv(IEnumerable<PathSnapshot> snapshots, Func<IPAddress, string?> hostName)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        var sb = new StringBuilder().AppendLine("target,destination,route," + string.Join(',', Columns));
        foreach (var s in snapshots)
        {
            foreach (var h in s.Hops.Append(s.EndToEnd))
            {
                sb.AppendLine(string.Join(',', new[] { s.Target, s.Destination.ToString(), s.Epoch.ToString(CultureInfo.InvariantCulture) }.Concat(Cells(h, hostName)).Select(Csv)));
            }
        }

        return sb.ToString();
    }

    private static string Csv(string v)
    {
        if (v.Length > 0 && "=+-@\t\r".Contains(v[0], StringComparison.Ordinal) && !double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) v = "'" + v;
        return v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : v;
    }

    /// <summary>A self-contained HTML report (no scripts, no external resources).</summary>
    public static string Html(IReadOnlyList<PathSnapshot> snapshots, IReadOnlyList<PathAlert> alerts, Func<IPAddress, string?> hostName, DateTimeOffset generated)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentNullException.ThrowIfNull(alerts);
        static string E(string? v) => WebUtility.HtmlEncode(v ?? "");
        var sb = new StringBuilder("""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><title>IPMaster network path report</title>
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
            <style>body{font-family:system-ui,sans-serif;margin:2rem;color:#1b1b1b}table{border-collapse:collapse;margin:.5rem 0 1.5rem}
            th,td{border:1px solid #c8c8c8;padding:.25rem .5rem;text-align:left;font-size:.9rem}th{background:#f0f0f0}td.n{text-align:right}
            .note{color:#555;font-size:.85rem}</style></head><body>
            <h1>Network path report</h1>
            """);
        sb.Append(CultureInfo.InvariantCulture, $"<p class=\"note\">Generated {E(generated.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture))} by IPMaster. Missing replies from a router whose later hops answer are ICMP filtering or rate limiting, not loss. These measurements suggest where to look; they do not prove where a fault is.</p>");
        foreach (var s in snapshots)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<h2>{E(s.Target)} ({E(s.Destination.ToString())})</h2><p>{s.Rounds} rounds")
                .Append(s.Started is { } st ? $", {E(st.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))} to {E(s.LastRound?.ToString("HH:mm:ss", CultureInfo.InvariantCulture))}" : "")
                .Append(CultureInfo.InvariantCulture, $"; end to end ({E(s.EndToEnd.Note)}): loss {s.EndToEnd.LossPercent:0.#} %, average {E(Ms(s.EndToEnd.AverageMs))}, route {s.Epoch}.</p>");
            sb.Append("<table><tr><th>Hop</th><th>Address</th><th>Host name</th><th>Loss</th><th>Sent</th><th>Last</th><th>Min</th><th>Avg</th><th>Max</th><th>Median</th><th>95th</th><th>Jitter</th><th>Note</th></tr>");
            foreach (var h in s.Hops)
            {
                sb.Append(CultureInfo.InvariantCulture, $"<tr><td class=\"n\">{h.Ttl}</td><td>{E(h.Address?.ToString() ?? "*")}</td><td>{E(h.Address is { } a ? hostName(a) : "")}</td>")
                    .Append(CultureInfo.InvariantCulture, $"<td class=\"n\">{h.LossPercent:0.#} %</td><td class=\"n\">{h.Sent}</td>")
                    .Append(string.Concat(new[] { h.LastMs, h.MinMs, h.AverageMs, h.MaxMs, h.MedianMs, h.P95Ms, h.JitterMs }.Select(v => $"<td class=\"n\">{E(Ms(v))}</td>")))
                    .Append(CultureInfo.InvariantCulture, $"<td class=\"note\">{E(h.Note)}</td></tr>");
            }

            sb.Append("</table>");
            if (s.Changes.Count > 0)
            {
                sb.Append("<h3>Route changes</h3><table><tr><th>Time</th><th>Change</th></tr>");
                foreach (var c in s.Changes) sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{E(c.At.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}</td><td>{E(c.Description)}</td></tr>");
                sb.Append("</table>");
            }
        }

        if (alerts.Count > 0)
        {
            sb.Append("<h2>Alerts</h2><table><tr><th>Time</th><th>Target</th><th>Alert</th></tr>");
            foreach (var a in alerts) sb.Append(CultureInfo.InvariantCulture, $"<tr><td>{E(a.At.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))}</td><td>{E(a.Target)}</td><td>{E(a.Message)}</td></tr>");
            sb.Append("</table>");
        }

        return sb.Append("</body></html>\n").ToString();
    }

    /// <summary>The largest session file loaded: 10 targets of one hour at 100 ms with every round a full trace fit (D-144).</summary>
    public const long MaxSessionBytes = 256L * 1024 * 1024;

    public sealed record Session(int Version, DateTimeOffset Saved, PathMonitorSettings Settings, IReadOnlyList<PathSnapshot> Targets, IReadOnlyList<PathAlert> Alerts);

    /// <summary>A session file (JSON): the settings and everything measured, to review later. Loading shows it; it does not resume probing.</summary>
    public static string SaveSession(PathMonitorSettings settings, IReadOnlyList<PathSnapshot> targets, IReadOnlyList<PathAlert> alerts, DateTimeOffset saved) =>
        JsonSerializer.Serialize(new Session(SessionVersion, saved, settings, targets, alerts), Json);

    /// <summary>Reads a session file; throws <see cref="FormatException"/> for a file that is not a session of a supported version.</summary>
    public static Session LoadSession(string json)
    {
        Session? s;
        try
        {
            s = JsonSerializer.Deserialize<Session>(json, Json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new FormatException("This is not a Network Path Monitor session file: " + ex.Message, ex);
        }

        if (s is null || s.Version is < 1 or > SessionVersion || s.Targets is null || s.Settings is null) throw new FormatException("This is not a Network Path Monitor session file of a supported version.");
        if (s.Targets.Count > PathMonitorSettings.MaxTargets || s.Targets.Any(t => t is not null && (t.Timeline?.Count > 100_000 || t.Hops?.Count > 64)))
        {
            throw new FormatException("The session file is larger than IPMaster accepts.");
        }

        // the file is untrusted: every list and value the window reads must be present (JSON fills missing members with null)
        if (s.Targets.Any(t => !Complete(t)) || (s.Alerts?.Any(a => a?.Target is null || a.Kind is null || a.Message is null) ?? false))
        {
            throw new FormatException("The session file is incomplete or damaged.");
        }

        return s with { Alerts = s.Alerts ?? [] };
    }

    private static bool Complete(PathSnapshot? t) =>
        t is { Target: not null, Destination: not null, EndToEnd: not null, Hops: not null, Epochs: not null, Changes: not null, Timeline: not null }
        && Complete(t.EndToEnd) && t.Hops.All(Complete)
        && t.Epochs.All(e => e is { Hops: not null } && e.Hops.All(Complete))
        && t.Changes.All(c => c is { Description: not null })
        && t.Timeline.All(p => p is { HopMs: not null } && p.HopMs.Length <= 64);

    private static bool Complete(HopSummary? h) => h is { Addresses: not null, Note: not null } && h.Addresses.All(a => a is not null);

    private sealed class AddressConverter : JsonConverter<IPAddress>
    {
        public override IPAddress? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Null ? null : IPAddress.TryParse(reader.GetString(), out var a) ? a : throw new JsonException("invalid IP address");

        public override void Write(Utf8JsonWriter writer, IPAddress value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
    }

    /// <summary>NaN (no reply) is written as null, which JSON can represent.</summary>
    private sealed class FloatConverter : JsonConverter<float>
    {
        public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.Null ? float.NaN : reader.GetSingle();

        public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
        {
            if (float.IsNaN(value)) writer.WriteNullValue();
            else writer.WriteNumberValue(value);
        }
    }
}
