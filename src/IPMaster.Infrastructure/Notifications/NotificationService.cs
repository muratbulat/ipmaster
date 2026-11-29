using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using IPMaster.Core.Configuration;
using IPMaster.Core.Monitoring;
using IPMaster.Core.Notifications;
using IPMaster.Core.Targets;

namespace IPMaster.Infrastructure.Notifications;

public enum NotificationStatus
{
    Delivered,
    Failed,
    Suppressed,

    /// <summary>The queue was full: the event was not queued (counted and recorded, never silent).</summary>
    Dropped,

    /// <summary>Waited longer than the maximum pending age.</summary>
    Expired,

    /// <summary>Still queued or sending when the application stopped.</summary>
    Cancelled,
}

/// <summary>One history line (D-122): what happened to an event for one profile. Text is the redacted text that was (or would be) sent.</summary>
public sealed record NotificationRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public DateTimeOffset At { get; set; }

    public NotificationSource Source { get; set; }

    public string Type { get; set; } = "";

    public string Target { get; set; } = "";

    public NotificationSeverity Severity { get; set; }

    public string Rule { get; set; } = "";

    public Guid? ProfileId { get; set; }

    public string Profile { get; set; } = "";

    public NotificationProviderKind? Provider { get; set; }

    public NotificationStatus Status { get; set; }

    public int Attempts { get; set; }

    public long DurationMs { get; set; }

    /// <summary>Why it failed or was suppressed; never a credential (providers report status and server text only).</summary>
    public string Detail { get; set; } = "";

    public string Title { get; set; } = "";

    public string Message { get; set; } = "";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(NotificationRecord))]
internal sealed partial class NotificationJsonContext : JsonSerializerContext;

/// <summary>
/// Delivery history (D-122): newest last, bounded by count and age, kept in <c>notification-history.jsonl</c> next to the settings.
/// Appends one line per record; the file is rewritten (temp file + move) when it holds twice the limit.
/// </summary>
public sealed class NotificationHistory
{
    public const string FileName = "notification-history.jsonl";
    private readonly object _lock = new();
    private readonly List<NotificationRecord> _items = [];
    private readonly string? _path;
    private int _linesInFile;

    public NotificationHistory(string? directory)
    {
        _path = directory is null ? null : Path.Combine(directory, FileName);
        Load();
    }

    public int MaxEntries { get; set; } = 5000;

    public int RetentionDays { get; set; } = 30;

    /// <summary>Raised after every change (thread pool).</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<NotificationRecord> Items
    {
        get
        {
            lock (_lock) return _items.ToList();
        }
    }

    public void Add(NotificationRecord r)
    {
        ArgumentNullException.ThrowIfNull(r);
        lock (_lock)
        {
            _items.Add(r);
            Trim();
            Append(r);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _items.Clear();
            if (_path is not null)
            {
                try
                {
                    using var _ = FileLock();
                    WriteFile(_items); // empty, without merging the file back in (Clear means clear, for every process)
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Trim()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(1, RetentionDays));
        _items.RemoveAll(i => i.At < cutoff);
        var max = Math.Clamp(MaxEntries, 100, 100_000);
        if (_items.Count > max) _items.RemoveRange(0, _items.Count - max);
    }

    private void Load()
    {
        if (_path is null) return;
        try
        {
            using var _ = FileLock();
            _items.AddRange(ReadFile());
            var before = _items.Count;
            Trim();
            _linesInFile = before;
            if (_items.Count < before) WriteFile(_items); // rewrite only when something aged out or exceeded the limit
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // history is a convenience: an unreadable file starts an empty history
        }
    }

    private List<NotificationRecord> ReadFile()
    {
        var list = new List<NotificationRecord>();
        if (_path is null || !File.Exists(_path)) return list;
        foreach (var line in File.ReadLines(_path))
        {
            if (line.Length == 0) continue;
            try
            {
                if (JsonSerializer.Deserialize(line, NotificationJsonContext.Default.NotificationRecord) is { } r) list.Add(r);
            }
            catch (JsonException)
            {
                // a damaged line (e.g. power loss mid-write) is skipped; the rest is kept
            }
        }

        return list;
    }

    private void Append(NotificationRecord r)
    {
        if (_path is null) return;
        try
        {
            if (_linesInFile >= 2 * Math.Clamp(MaxEntries, 100, 100_000))
            {
                Rewrite();
                return;
            }

            using var _ = FileLock();
            File.AppendAllText(_path, JsonSerializer.Serialize(r, NotificationJsonContext.Default.NotificationRecord) + "\n");
            _linesInFile++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // kept in memory; the file catches up at the next rewrite
        }
    }

    /// <summary>
    /// Compacts the file. The desktop app and the command line may share it: under the file lock, lines another process
    /// appended are merged in (by record id) before the rewrite, so none are lost (security review of D-122, F-3).
    /// </summary>
    private void Rewrite()
    {
        if (_path is null) return;
        try
        {
            using var _ = FileLock();
            var known = _items.Select(i => i.Id).ToHashSet();
            var merged = _items.Concat(ReadFile().Where(r => known.Add(r.Id))).OrderBy(r => r.At).ToList();
            _items.Clear();
            _items.AddRange(merged);
            Trim();
            WriteFile(_items);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void WriteFile(IReadOnlyCollection<NotificationRecord> items)
    {
        var tmp = $"{_path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp"; // unique: two processes never share a temp file
        File.WriteAllLines(tmp, items.Select(i => JsonSerializer.Serialize(i, NotificationJsonContext.Default.NotificationRecord)));
        File.Move(tmp, _path!, overwrite: true);
        _linesInFile = items.Count;
    }

    /// <summary>Cross-process lock for the history file (named mutex per file path); waits at most 2 s, then goes ahead.</summary>
    private Lease FileLock()
    {
        var name = "IPMaster.NotificationHistory." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(_path!).ToUpperInvariant())))[..16];
        var m = new Mutex(false, name);
        bool owned;
        try
        {
            owned = m.WaitOne(TimeSpan.FromSeconds(2));
        }
        catch (AbandonedMutexException)
        {
            owned = true; // the other process ended while holding it: the lock is ours now
        }

        return new Lease(m, owned);
    }

    private readonly struct Lease(Mutex mutex, bool owned) : IDisposable
    {
        public void Dispose()
        {
            if (owned) mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }
}
/// <summary>Counters for the Overview and <c>/notify:status</c>.</summary>
public sealed record NotificationStatusSnapshot(bool Running, bool Enabled, bool Paused, int QueuedEvents, int PendingDeliveries, long Delivered, long Failed, long Suppressed,
    long Dropped, DateTimeOffset? LastDelivery, int Workers, int QueueCapacity);

/// <summary>
/// The notification engine (D-122), shared by the desktop app and the command line.
/// <para><see cref="Publish"/> never blocks: it writes to a bounded event queue (full → counted and recorded as dropped). One
/// evaluator applies the rules (suppressions are recorded) and feeds a bounded delivery queue served by a fixed number of
/// workers; each delivery retries temporary failures with back-off (Retry-After respected) and is recorded in the history.</para>
/// <para>Stop policy: <see cref="StopAsync"/> stops accepting events, lets queued deliveries finish for up to the drain time,
/// then cancels the rest and records them as cancelled. With retries a delivery is at-least-once: a provider that accepted a
/// message but whose answer was lost may get it twice.</para>
/// </summary>
public sealed class NotificationService : IAsyncDisposable
{
    private readonly Dictionary<NotificationProviderKind, INotificationProvider> _providers;
    private readonly NotificationRuleEngine _engine;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private Channel<NotificationEvent>? _events;
    private Channel<NotificationDecision>? _jobs;
    private CancellationTokenSource? _cts;
    private Task? _evaluator;
    private Task[] _workers = [];
    private int _workerCount;
    private long _delivered;
    private long _failed;
    private long _suppressed;
    private long _dropped;
    private long _droppedReported;
    private int _pending;
    private long _lastDeliveryTicks;
    private bool _closed;
    private int _capacity;

    public NotificationService(IEnumerable<INotificationProvider> providers, NotificationHistory history, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToDictionary(p => p.Kind);
        History = history ?? throw new ArgumentNullException(nameof(history));
        _time = time ?? TimeProvider.System;
        _engine = new NotificationRuleEngine(_time);
    }

    /// <summary>The current settings (the desktop app's or the command line's loaded file). Without it nothing is sent.</summary>
    public Func<AppSettings>? Settings { get; set; }

    public NotificationHistory History { get; }

    public IReadOnlyList<NotificationProviderCapabilities> Providers => _providers.Values.Select(p => p.Capabilities).ToList();

    public INotificationProvider? Provider(NotificationProviderKind kind) => _providers.GetValueOrDefault(kind);

    /// <summary>Time queued deliveries get to finish at <see cref="StopAsync"/> before they are cancelled.</summary>
    public TimeSpan DrainTime { get; set; } = TimeSpan.FromSeconds(5);

    private NotificationSettings Current => Settings?.Invoke().Notifications ?? new NotificationSettings();

    public NotificationStatusSnapshot Status()
    {
        var s = Current;
        lock (_gate)
        {
            return new NotificationStatusSnapshot(_cts is not null, s.Enabled, s.Paused, _events?.Reader.Count ?? 0, Volatile.Read(ref _pending),
                Interlocked.Read(ref _delivered), Interlocked.Read(ref _failed), Interlocked.Read(ref _suppressed), Interlocked.Read(ref _dropped),
                Interlocked.Read(ref _lastDeliveryTicks) is var t and > 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null, _workerCount,
                _capacity > 0 ? _capacity : Math.Clamp(s.QueueCapacity, 10, 100_000)); // the queue's real size (settings apply at the next start)
        }
    }

    /// <summary>Queues an event without blocking. False when notifications are off or the queue is full (counted as dropped).</summary>
    public bool Publish(NotificationEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        var s = Current;
        if (!s.Enabled) return false;
        if (!EnsureStarted(s)) return false; // stopped for good (application shutdown)
        Channel<NotificationEvent>? events;
        lock (_gate) events = _events;
        if (events is not null && events.Writer.TryWrite(e)) return true;
        Interlocked.Increment(ref _dropped); // reported in the history by the evaluator (one summary line)
        return false;
    }

    private bool EnsureStarted(NotificationSettings s)
    {
        lock (_gate)
        {
            if (_closed) return false;
            if (_cts is not null) return true;
            var capacity = _capacity = Math.Clamp(s.QueueCapacity, 10, 100_000);
            _events = Channel.CreateBounded<NotificationEvent>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
            _jobs = Channel.CreateBounded<NotificationDecision>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait, SingleWriter = true });
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _workerCount = Math.Clamp(s.MaxConcurrency, 1, 16);
            History.MaxEntries = s.HistoryMaxEntries;
            History.RetentionDays = s.HistoryRetentionDays;
            // locals, not the fields: StopAsync clears the fields, possibly before these tasks start
            var (events, jobs) = (_events, _jobs);
            _evaluator = Task.Run(() => EvaluateAsync(events.Reader, jobs.Writer, ct), CancellationToken.None);
            _workers = [.. Enumerable.Range(0, _workerCount).Select(_ => Task.Run(() => WorkAsync(jobs.Reader, ct), CancellationToken.None))];
            return true;
        }
    }

    private async Task EvaluateAsync(ChannelReader<NotificationEvent> events, ChannelWriter<NotificationDecision> jobs, CancellationToken ct)
    {
        try
        {
            await foreach (var e in events.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                ReportDrops(e);
                var s = Current;
                IReadOnlyList<NotificationDecision> decisions;
                try
                {
                    decisions = _engine.Evaluate(e, s);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // one bad event (or rule) must not end the evaluator, after which every event would be dropped (F-2)
                    History.Add(new NotificationRecord
                    {
                        At = _time.GetUtcNow(), Source = e.Source, Type = e.Type, Target = NotificationRedactor.Apply(e.Target, e, s), Severity = e.Severity,
                        Status = NotificationStatus.Failed, Detail = $"Rules could not be evaluated: {ex.GetType().Name}: {ex.Message}",
                    });
                    continue;
                }

                foreach (var d in decisions)
                {
                    if (!d.Deliver)
                    {
                        Interlocked.Increment(ref _suppressed);
                        History.Add(Record(d, NotificationStatus.Suppressed, 0, 0, d.Suppressed!, s));
                        continue;
                    }

                    Interlocked.Increment(ref _pending);
                    try
                    {
                        await jobs.WriteAsync(d, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Decrement(ref _pending);
                        History.Add(Record(d, NotificationStatus.Cancelled, 0, 0, "The application stopped before it was queued.", s));
                    }
                }
            }
        }
        finally
        {
            jobs.TryComplete();
        }
    }

    private void ReportDrops(NotificationEvent next)
    {
        var dropped = Interlocked.Read(ref _dropped);
        var reported = Interlocked.Exchange(ref _droppedReported, dropped);
        if (dropped > reported)
        {
            History.Add(new NotificationRecord
            {
                At = _time.GetUtcNow(), Source = next.Source, Type = "queue.full", Severity = NotificationSeverity.Warning, Status = NotificationStatus.Dropped,
                Detail = $"{dropped - reported} event(s) were not queued: the notification queue was full.",
            });
        }
    }

    private async Task WorkAsync(ChannelReader<NotificationDecision> jobs, CancellationToken ct)
    {
        await foreach (var d in jobs.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
        {
            var s = Current;
            try
            {
                if (ct.IsCancellationRequested)
                {
                    History.Add(Record(d, NotificationStatus.Cancelled, 0, 0, "The application stopped before it was sent.", s));
                    continue;
                }

                if (_time.GetUtcNow() - d.Event.At > TimeSpan.FromMinutes(Math.Max(1, s.MaxPendingAgeMinutes)))
                {
                    History.Add(Record(d, NotificationStatus.Expired, 0, 0, $"Waited more than {s.MaxPendingAgeMinutes} min in the queue.", s));
                    continue;
                }

                await DeliverAsync(d.Profile, d.Event, d, s, ct).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _pending);
            }
        }
    }

    /// <summary>Sends with retries and records the outcome; returns the last attempt's result.</summary>
    private async Task<NotificationDeliveryResult> DeliverAsync(NotificationProfile profile, NotificationEvent e, NotificationDecision? decision, NotificationSettings s, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var message = new NotificationMessage(NotificationRedactor.Apply(e.Title, e, s), NotificationRedactor.Apply(e.Message, e, s), e.Severity, e);
        NotificationDeliveryResult result;
        var attempt = 0;
        if (!_providers.TryGetValue(profile.Kind, out var provider))
        {
            result = NotificationDeliveryResult.Fail($"{profile.Kind} is not available in this build.", permanent: true);
        }
        else
        {
            while (true)
            {
                attempt++;
                try
                {
                    result = await provider.SendAsync(message, profile, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    result = NotificationDeliveryResult.Fail("Cancelled: the application stopped while sending.", permanent: true);
                    History.Add(Done(NotificationStatus.Cancelled));
                    return result;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // a provider bug or an unexpected library exception (e.g. a TLS handshake error) is a recorded failure;
                    // it must never end the worker (security review of D-122, F-1)
                    result = NotificationDeliveryResult.Fail($"{ex.GetType().Name}: {ex.Message}", permanent: true);
                }

                if (result.Success || result.Permanent || attempt >= Math.Clamp(profile.MaxAttempts, 1, 10)) break;
                try
                {
                    await Task.Delay(NotificationRetry.Delay(attempt + 1, result.RetryAfter, Random.Shared), _time, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    History.Add(Done(NotificationStatus.Cancelled));
                    return result;
                }
            }
        }

        if (result.Success)
        {
            Interlocked.Increment(ref _delivered);
            Interlocked.Exchange(ref _lastDeliveryTicks, _time.GetUtcNow().UtcTicks);
        }
        else
        {
            Interlocked.Increment(ref _failed);
        }

        History.Add(Done(result.Success ? NotificationStatus.Delivered : NotificationStatus.Failed));
        return result;

        NotificationRecord Done(NotificationStatus status) =>
            (decision is null ? Record(profile, e, "", status, attempt, sw.ElapsedMilliseconds, result.Message, s) : Record(decision, status, attempt, sw.ElapsedMilliseconds, result.Message, s))
            with
            { Title = message.Title, Message = message.Body };
    }

    private NotificationRecord Record(NotificationDecision d, NotificationStatus status, int attempts, long ms, string detail, NotificationSettings s) =>
        Record(d.Profile, d.Event, d.Rule.Name, status, attempts, ms, detail, s);

    private NotificationRecord Record(NotificationProfile p, NotificationEvent e, string rule, NotificationStatus status, int attempts, long ms, string detail, NotificationSettings s) => new()
    {
        At = _time.GetUtcNow(), Source = e.Source, Type = e.Type, Target = NotificationRedactor.Apply(e.Target, e, s), Severity = e.Severity, Rule = rule,
        ProfileId = p.Id, Profile = p.Name, Provider = p.Kind, Status = status, Attempts = attempts, DurationMs = ms, Detail = detail,
        Title = NotificationRedactor.Apply(e.Title, e, s), Message = NotificationRedactor.Apply(e.Message, e, s),
    };

    /// <summary>Test message to one profile now (no rules, one attempt); recorded in the history.</summary>
    public Task<NotificationDeliveryResult> SendTestAsync(NotificationProfile profile, CancellationToken ct) =>
        SendAsync(profile, "IPMaster test notification", $"Test from IPMaster at {_time.GetLocalNow():yyyy-MM-dd HH:mm:ss}. Ğüşiöç ✓", ct, maxAttempts: 1);

    /// <summary>A message to one profile now (CLI <c>/notifysend</c>, Retry), with the profile's retry policy unless <paramref name="maxAttempts"/> is given.</summary>
    public Task<NotificationDeliveryResult> SendAsync(NotificationProfile profile, string title, string message, CancellationToken ct, int? maxAttempts = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var e = new NotificationEvent(NotificationCatalog.Test, NotificationSource.Test, NotificationSeverity.Information, profile.Name, title, message, _time.GetUtcNow());
        return DeliverAsync(maxAttempts is { } m ? profile with { MaxAttempts = m } : profile, e, null, Current, ct);
    }

    /// <summary>Sends a failed history entry again to its profile (same redacted text).</summary>
    public async Task<NotificationDeliveryResult> RetryAsync(NotificationRecord failed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(failed);
        if (failed.ProfileId is not { } id || Current.Profile(id) is not { } profile) return NotificationDeliveryResult.Fail("The profile of this entry no longer exists.", permanent: true);
        return await SendAsync(profile, failed.Title, failed.Message, ct).ConfigureAwait(false);
    }

    /// <summary>The engine of a hidden rule-engine state: lets a host that leaves monitoring drop its open alerts.</summary>
    public void ForgetTarget(string target) => _engine.Forget(target);

    /// <summary>
    /// Accepts events again after <see cref="StopAsync"/>: the user cancelled closing the window (review of D-122). The next
    /// event starts fresh queues.
    /// </summary>
    public void Reopen()
    {
        lock (_gate) _closed = false;
    }

    /// <summary>Stops accepting events, drains queued deliveries for up to <see cref="DrainTime"/>, then cancels the rest (recorded).</summary>
    public async Task StopAsync()
    {
        Channel<NotificationEvent>? events;
        CancellationTokenSource? cts;
        Task[] tasks;
        lock (_gate)
        {
            _closed = true; // final: a late Publish never restarts the queue after shutdown
            (events, cts, tasks) = (_events, _cts, [.. _workers, .. _evaluator is null ? [] : new[] { _evaluator }]);
            (_events, _jobs, _cts, _evaluator, _workers, _workerCount) = (null, null, null, null, [], 0);
        }

        if (cts is null) return;
        events!.Writer.TryComplete();
        try
        {
            await Task.WhenAll(tasks).WaitAsync(DrainTime).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            await cts.CancelAsync().ConfigureAwait(false); // remaining deliveries are recorded as cancelled
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }
        finally
        {
            cts.Dispose();
            ReportDrops(new NotificationEvent("queue.full", NotificationSource.Test, NotificationSeverity.Warning, "", "", "", _time.GetUtcNow())); // drops after the last event
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

/// <summary>Scan completed / failed events (D-122), shared by the desktop app and the command line.</summary>
public static class ScanNotifications
{
    /// <summary>Null for a scan the user stopped: a deliberate stop is not an event.</summary>
    public static NotificationEvent? From(Core.Scanning.ScanSummary summary, string targets)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var failed = summary.State == Core.Scanning.ScanState.Faulted;
        if (!failed && summary.State != Core.Scanning.ScanState.Completed) return null;
        var type = failed ? NotificationCatalog.ScanFailed : NotificationCatalog.ScanCompleted;
        var text = failed
            ? $"Scan of {targets} failed after {summary.Processed:N0} address(es): {summary.Error}"
            : $"Scan of {targets} completed: {summary.Processed:N0} address(es), {summary.Online:N0} online, {summary.Elapsed.TotalSeconds:0.#} s.";
        return new NotificationEvent(type, NotificationSource.Scan, NotificationCatalog.Get(type)!.DefaultSeverity, targets,
            failed ? "IPMaster: scan failed" : "IPMaster: scan completed", text, DateTimeOffset.UtcNow)
        {
            HostNames = NamedTargets(targets), // host-name redaction covers named targets too (security review)
        };
    }

    /// <summary>The range entries that are host names, not addresses, CIDR blocks or address ranges.</summary>
    public static IReadOnlyList<string> NamedTargets(string targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        static bool Address(string x) => System.Net.IPAddress.TryParse(x.Trim('[', ']'), out _);
        return [.. targets.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(t => t.Split('#')[0].Trim())
            .Where(t => t.Length > 0 && !Address(t) && !System.Net.IPNetwork.TryParse(t, out _) && !(t.Split('-') is [var a, var b] && Address(a) && (Address(b) || int.TryParse(b, out _))))];
    }
}

/// <summary>
/// Turns live-monitoring snapshots into transition events (D-122): host down / recovered and link critical / normal. The first
/// observation of a host is its baseline (no event), so a restart or Start does not cause an alert storm; a stopped host is
/// forgotten, so Stop ends its events. Reads the monitor only: it never starts or restarts monitoring.
/// </summary>
public sealed class MonitorNotificationBridge : IDisposable
{
    private readonly LiveMonitor _monitor;
    private readonly NotificationService _notifications;
    private readonly Dictionary<AddressKey, (bool Down, bool Critical)> _state = [];
    private readonly object _lock = new();

    public MonitorNotificationBridge(LiveMonitor monitor, NotificationService notifications)
    {
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _monitor.Updated += OnUpdated;
    }

    /// <summary>The last error of the bridge (never thrown: an exception in an Updated handler would end LiveMonitor's loop).</summary>
    public string? LastError { get; private set; }

    private void OnUpdated(object? sender, IReadOnlyList<AddressKey> keys)
    {
        try
        {
            Observe(keys);
        }
        catch (Exception ex)
        {
            LastError = ex.GetType().Name + ": " + ex.Message;
        }
    }

    private void Observe(IReadOnlyList<AddressKey> keys)
    {
        var s = _monitor.Settings;
        var active = _monitor.Active.ToHashSet();
        var events = new List<NotificationEvent>();
        lock (_lock)
        {
            foreach (var gone in _state.Keys.Where(k => !active.Contains(k)).ToList())
            {
                _state.Remove(gone);
                _notifications.ForgetTarget(gone.ToString()); // no recovery will come for it
            }
            foreach (var key in keys)
            {
                if (!active.Contains(key) || _monitor.Series(key) is not { } series) continue;
                var window = series.Last(Math.Max(s.WindowSamples, s.DownAfterLost));
                if (window.Count < Math.Max(1, s.DownAfterLost)) continue;
                var snap = MonitorMetrics.Compute(window, s);
                var down = window.TakeLast(Math.Max(1, s.DownAfterLost)).All(x => x.Lost);
                // while down the link state is unknown: keep the last one, so link.normal still follows a link.critical (review of D-122)
                var critical = down ? _state.TryGetValue(key, out var before) && before.Critical : snap.Quality == LinkQuality.Critical;
                if (_state.TryGetValue(key, out var was))
                {
                    var ip = key.ToString();
                    if (down && !was.Down) events.Add(Event(NotificationCatalog.HostDown, key, $"{ip} is down", $"{ip} did not answer {s.DownAfterLost} pings in a row."));
                    if (!down && was.Down) events.Add(Event(NotificationCatalog.HostRecovered, key, $"{ip} recovered", $"{ip} answers again ({snap.LatencyMs:0.#} ms)."));
                    if (critical && !was.Critical) events.Add(Event(NotificationCatalog.LinkCritical, key, $"{ip}: poor link", $"{ip}: latency {snap.LatencyMs:0.#} ms, loss {snap.LossPercent:0.#} % (critical above {s.CriticalLatencyMs} ms or {s.CriticalLossPercent:0.#} %)."));
                    if (!critical && was.Critical && !down) events.Add(Event(NotificationCatalog.LinkNormal, key, $"{ip}: link normal again", $"{ip}: latency {snap.LatencyMs:0.#} ms, loss {snap.LossPercent:0.#} %."));
                }

                _state[key] = (down, critical);
            }
        }

        foreach (var e in events) _notifications.Publish(e);
    }

    private static NotificationEvent Event(string type, AddressKey key, string title, string message) =>
        new(type, NotificationSource.Monitoring, NotificationCatalog.Get(type)!.DefaultSeverity, key.ToString(), "IPMaster: " + title, message, DateTimeOffset.UtcNow)
        { Address = key.ToIPAddress() };

    public void Dispose() => _monitor.Updated -= OnUpdated;
}
