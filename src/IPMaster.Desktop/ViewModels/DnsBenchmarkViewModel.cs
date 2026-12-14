using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Desktop.ViewModels;

/// <summary>One resolver of the benchmark table. Values update in place: the row keeps its position and selection during a run.</summary>
public sealed class DnsBenchRow(DnsBenchResolver resolver) : ObservableObject
{
    private string _status = "";
    private double? _repeated;
    private double? _lookup;
    private double? _p95;
    private double? _success;
    private double _scale;
    private int? _rank;

    public DnsBenchResolver Resolver { get; } = resolver;

    /// <summary>Raised when the user ticks or clears the row (the list is saved).</summary>
    public event EventHandler? EnabledChanged;

    public bool Enabled
    {
        get => Resolver.Enabled;
        set
        {
            if (Resolver.Enabled == value) return;
            Resolver.Enabled = value;
            OnPropertyChanged();
            EnabledChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>"★" marks a pinned row and "(System)" a resolver of this computer: in words and glyphs, never colour only.</summary>
    public string Title => (Resolver.Pinned ? "★ " : "") + (Resolver.Name.Length > 0 && Resolver.Name != "System" ? Resolver.Name + (Resolver.IsSystem ? " (System)" : "")
        : Resolver.IsSystem ? "System" : Resolver.Address);

    public string Address => Resolver.Endpoint;

    public string Protocol => Resolver.ProtocolName;

    public string Status { get => _status; set => SetProperty(ref _status, value); }

    public double? RepeatedMs { get => _repeated; set => SetMs(ref _repeated, value, nameof(RepeatedText)); }

    public double? LookupMs { get => _lookup; set => SetMs(ref _lookup, value, nameof(LookupText)); }

    public double? P95Ms { get => _p95; set => SetMs(ref _p95, value, nameof(P95Text)); }

    public double? Success
    {
        get => _success;
        set
        {
            if (SetProperty(ref _success, value)) OnPropertyChanged(nameof(SuccessText));
        }
    }

    public int? Rank { get => _rank; set => SetProperty(ref _rank, value); }

    /// <summary>The bar scale shared by every row and both latency columns, in milliseconds.</summary>
    public double Scale { get => _scale; set => SetProperty(ref _scale, value); }

    public string RepeatedText => DnsBenchmarkViewModel.FormatMs(RepeatedMs);

    public string LookupText => DnsBenchmarkViewModel.FormatMs(LookupMs);

    public string P95Text => DnsBenchmarkViewModel.FormatMs(P95Ms);

    public string SuccessText => Success is { } s ? (s * 100).ToString(s >= 0.995 || s == 0 ? "0" : "0.0", CultureInfo.CurrentCulture) + " %" : "";

    public DnsBenchResolverResult? Result { get; internal set; }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Address));
        OnPropertyChanged(nameof(Enabled));
    }

    internal void Clear(string status)
    {
        Result = null;
        RepeatedMs = LookupMs = P95Ms = Success = null;
        Rank = null;
        Status = status;
    }

    private void SetMs(ref double? field, double? value, string text)
    {
        if (field == value) return;
        field = value;
        OnPropertyChanged(text switch { nameof(RepeatedText) => nameof(RepeatedMs), nameof(LookupText) => nameof(LookupMs), _ => nameof(P95Ms) });
        OnPropertyChanged(text);
    }
}

/// <summary>
/// Tools → DNS Tools → Benchmark (D-148): the resolver list, the run and its table. Network activity starts only with
/// <see cref="StartAsync"/>; while a run is active the table is refreshed from the runner's snapshot four times a second (never per
/// response), and nothing polls when idle. Stop and Dispose cancel the run; partial results stay.
/// </summary>
public sealed partial class DnsBenchmarkViewModel : ObservableObject, IDisposable
{
    private readonly Func<DnsBenchmarkSettings, Task>? _save;
    private readonly Func<IReadOnlyList<IPAddress>> _systemServers;
    private CancellationTokenSource? _cts;
    private List<DnsBenchRow> _tested = [];

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private string _footer = "";

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _status = "";

    [ObservableProperty]
    private DnsBenchSnapshot? _last;

    public DnsBenchmarkViewModel(DnsBenchmarkSettings settings, Func<DnsBenchmarkSettings, Task>? save = null, Func<IReadOnlyList<IPAddress>>? systemServers = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Settings = settings;
        _save = save;
        _systemServers = systemServers ?? DnsClient.SystemServers;
        // a hand-edited or damaged settings file: invalid entries are dropped (as an import would), the list stays within the limit
        foreach (var r in (settings.Resolvers ?? DnsBenchmark.DefaultResolvers()).Where(r => r is not null && r.Validate().Count == 0).DistinctBy(r => r.Key).Take(DnsBenchmarkSettings.MaxResolvers))
            Add(new DnsBenchRow(r with { IsSystem = false, DetectedOnly = false }));
        DetectSystem(save: false);
        Sort();
        Footer = Rows.Count == 0 ? "Add resolvers, then start." : $"{Rows.Count(r => r.Enabled):N0} of {Rows.Count:N0} resolvers enabled.";
    }

    public ObservableCollection<DnsBenchRow> Rows { get; } = [];

    public DnsBenchmarkSettings Settings { get; private set; }

    /// <summary>Sort column ("status" = rank, the order after a run) and direction. Pinned rows stay on top.</summary>
    public string SortKey { get; private set; } = "status";

    public bool SortDescending { get; private set; }

    internal static string FormatMs(double? ms) => ms switch
    {
        null => "",
        < 10 => ms.Value.ToString("0.00", CultureInfo.CurrentCulture),
        < 100 => ms.Value.ToString("0.0", CultureInfo.CurrentCulture),
        _ => ms.Value.ToString("0", CultureInfo.CurrentCulture),
    };

    // ---------------- resolver list ----------------

    private void Add(DnsBenchRow row)
    {
        row.EnabledChanged += (_, _) => PersistUnlessBatch();
        Rows.Add(row);
    }

    /// <summary>Adds resolvers that are not in the list yet (by endpoint); returns how many were added.</summary>
    public int AddResolvers(IEnumerable<DnsBenchResolver> resolvers)
    {
        ArgumentNullException.ThrowIfNull(resolvers);
        var keys = Rows.Select(r => r.Resolver.Key).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        foreach (var r in resolvers)
        {
            if (Rows.Count >= DnsBenchmarkSettings.MaxResolvers || !keys.Add(r.Key)) continue;
            Add(new DnsBenchRow(r with { IsSystem = false, DetectedOnly = false }) { Status = "" });
            added++;
        }

        if (added > 0) Persist();
        return added;
    }

    /// <summary>Adds this computer's DNS servers (UDP), marked System; an entry already in the list is marked instead of repeated.</summary>
    public void DetectSystem(bool save = true)
    {
        var at = 0;
        foreach (var ip in _systemServers())
        {
            var r = new DnsBenchResolver { Name = "System", Address = ip.ToString(), Protocol = DnsBenchProtocol.Udp, IsSystem = true, DetectedOnly = true };
            r.Pinned = Settings.PinnedSystem.Contains(r.Key, StringComparer.Ordinal);
            r.Enabled = !Settings.DisabledSystem.Contains(r.Key, StringComparer.Ordinal);
            if (Rows.FirstOrDefault(x => x.Resolver.Key == r.Key) is { } existing)
            {
                existing.Resolver.IsSystem = true; // marked only: it stays a saved entry of the list
                existing.Refresh();
                continue;
            }

            if (Rows.Count >= DnsBenchmarkSettings.MaxResolvers) break;
            var row = new DnsBenchRow(r);
            row.EnabledChanged += (_, _) => PersistUnlessBatch();
            Rows.Insert(at++, row);
        }

        if (save) Persist();
    }

    /// <summary>Turns several rows on or off with one settings save.</summary>
    public void SetEnabled(IEnumerable<DnsBenchRow> rows, bool on)
    {
        _batch = true;
        try
        {
            foreach (var r in rows) r.Enabled = on;
        }
        finally
        {
            _batch = false;
        }

        Persist();
    }

    private bool _batch;

    private void PersistUnlessBatch()
    {
        if (!_batch) Persist();
    }

    public void Remove(IEnumerable<DnsBenchRow> rows)
    {
        foreach (var r in rows.ToList()) Rows.Remove(r);
        Persist();
    }

    public void TogglePin(IEnumerable<DnsBenchRow> rows)
    {
        var list = rows.ToList();
        var pin = list.Any(r => !r.Resolver.Pinned);
        foreach (var r in list)
        {
            r.Resolver.Pinned = pin;
            r.Refresh();
        }

        Sort();
        Persist();
    }

    public void RestoreDefaults()
    {
        Rows.Clear();
        foreach (var r in DnsBenchmark.DefaultResolvers()) Add(new DnsBenchRow(r with { }));
        DetectSystem(save: false);
        Persist();
    }

    /// <summary>Imports a list file; returns a short report (added, skipped, the first errors).</summary>
    public string Import(string text)
    {
        var (list, errors) = DnsBenchmark.ParseList(text);
        var added = AddResolvers(list);
        var report = $"{added:N0} resolver{(added == 1 ? "" : "s")} added, {list.Count - added:N0} already listed";
        return errors.Count == 0 ? report + "." : $"{report}; {errors.Count:N0} line{(errors.Count == 1 ? "" : "s")} skipped ({errors[0]})";
    }

    public string ExportList() => DnsBenchmark.FormatList(Rows.Select(r => r.Resolver).Where(r => !r.DetectedOnly));

    public void UpdateSettings(DnsBenchmarkSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        Settings = s;
        Persist();
    }

    private void Persist()
    {
        Settings = Settings with
        {
            Resolvers = [.. Rows.Where(r => !r.Resolver.DetectedOnly).Select(r => r.Resolver with { })],
            PinnedSystem = [.. Rows.Where(r => r.Resolver.DetectedOnly && r.Resolver.Pinned).Select(r => r.Resolver.Key)],
            DisabledSystem = [.. Rows.Where(r => r.Resolver.DetectedOnly && !r.Resolver.Enabled).Select(r => r.Resolver.Key)],
        };
        if (_save is not null) _ = _save(Settings);
    }

    // ---------------- run ----------------

    /// <summary>Runs the benchmark until it completes or is stopped; the table updates in place meanwhile.</summary>
    public async Task StartAsync()
    {
        if (IsRunning) return;
        if (Settings.Validate() is { Count: > 0 } invalid)
        {
            Status = string.Join(" ", invalid);
            return;
        }

        _tested = [.. Rows.Where(r => r.Enabled && Settings.Includes(r.Resolver))];
        if (_tested.Count == 0)
        {
            Status = "No enabled resolver matches the protocol and address filters.";
            return;
        }

        DnsBenchmarkRun run;
        try
        {
            run = new DnsBenchmarkRun(Settings, [.. _tested.Select(r => r.Resolver)]);
        }
        catch (ArgumentException ex)
        {
            Status = ex.Message;
            return;
        }

        foreach (var r in Rows) r.Clear(!r.Enabled ? "Off" : _tested.Contains(r) ? "Waiting" : "Filtered out");
        _cts = new CancellationTokenSource();
        IsRunning = true;
        Status = "";
        var task = Task.Run(() => run.RunAsync(_cts.Token));
        try
        {
            while (!task.IsCompleted)
            {
                await Task.WhenAny(task, Task.Delay(250));
                Apply(run.Snapshot());
            }

            await task;
            var s = run.Snapshot();
            Apply(s);
            Sort(); // on completion: the ranking, pinned rows first
            var best = s.Resolvers.FirstOrDefault(r => r.Rank == 1);
            Status = s.Cancelled ? "Stopped. The results so far are kept; incomplete resolvers are not ranked."
                : best is null ? "Done. No resolver met the ranking criteria (all queries answered, at least 95 % valid)."
                : $"Done. Fastest lookup: {(best.Resolver.Name.Length > 0 ? best.Resolver.Name : best.Resolver.Address)} ({best.Resolver.ProtocolName}), median {FormatMs(best[DnsBenchKind.Lookup].MedianMs ?? best[DnsBenchKind.Repeated].MedianMs)} ms.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status = "The benchmark stopped on an error: " + ex.Message;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsRunning = false;
        }
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Copies a snapshot into the rows it measured (in place: no row is added, removed or moved).</summary>
    internal void Apply(DnsBenchSnapshot s, IReadOnlyList<DnsBenchRow>? tested = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (tested is not null) _tested = [.. tested];
        Last = s;
        foreach (var r in s.Resolvers)
        {
            if (r.Index >= _tested.Count) continue;
            var row = _tested[r.Index];
            row.Result = r;
            row.RepeatedMs = r[DnsBenchKind.Repeated].MedianMs;
            row.LookupMs = r[DnsBenchKind.Lookup].MedianMs;
            row.P95Ms = r[DnsBenchKind.Lookup].P95Ms;
            row.Success = r.ValidRate;
            row.Rank = r.Rank;
            row.Status = r.StatusText;
        }

        var max = _tested.SelectMany(r => new[] { r.RepeatedMs, r.LookupMs }).Max() ?? 0;
        var scale = NiceScale(max);
        foreach (var row in Rows) row.Scale = scale;
        Progress = s.PlannedQueries == 0 ? 0 : 100.0 * s.CompletedQueries / s.PlannedQueries;
        var text = $"{s.CompletedQueries:N0} of {s.PlannedQueries:N0} queries · {Clock(s.Elapsed)} elapsed";
        Footer = s.Running ? text + (s.Remaining is { } left ? $" · about {Clock(left)} left" : "") : text + $" · seed {s.Seed.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string Clock(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    /// <summary>1, 2 or 5 × 10ⁿ at or above the largest median: bars of every row share it.</summary>
    private static readonly int[] Steps = [1, 2, 5, 10];

    internal static double NiceScale(double max)
    {
        if (max <= 0) return 0;
        var p = Math.Pow(10, Math.Floor(Math.Log10(max)));
        return Steps.Select(m => m * p).First(v => v >= max);
    }

    // ---------------- sorting ----------------

    /// <summary>Sorts by a column on request; the same column again reverses it.</summary>
    public void SortBy(string key)
    {
        SortDescending = SortKey == key && !SortDescending;
        SortKey = key;
        Sort();
    }

    /// <summary>
    /// Puts rows into the current order, keeping the row objects so the view can restore the selection. Remove and insert, not Move:
    /// the DataGrid's collection view drew a moved row in its old place (seen in a render, guarded by a view test).
    /// </summary>
    public void Sort()
    {
        var ordered = Rows.OrderByDescending(r => r.Resolver.Pinned).ThenBy(r => r, new RowComparer(SortKey, SortDescending)).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var at = Rows.IndexOf(ordered[i]);
            if (at == i) continue;
            Rows.RemoveAt(at);
            Rows.Insert(i, ordered[i]);
        }
    }

    private sealed class RowComparer(string key, bool descending) : IComparer<DnsBenchRow>
    {
        public int Compare(DnsBenchRow? x, DnsBenchRow? y)
        {
            if (x is null || y is null) return 0;
            int c = key switch
            {
                "resolver" => Text(x.Title, y.Title),
                "address" => Text(x.Address, y.Address),
                "protocol" => Text(x.Protocol, y.Protocol),
                "repeated" => Number(x.RepeatedMs, y.RepeatedMs),
                "lookup" => Number(x.LookupMs, y.LookupMs),
                "p95" => Number(x.P95Ms, y.P95Ms),
                "success" => Number(y.Success, x.Success), // highest first
                _ => Number(x.Rank, y.Rank) is var r && r != 0 ? r : Number(Order(x), Order(y)),
            };
            return c;
        }

        private int Text(string a, string b) => (descending ? -1 : 1) * string.Compare(a, b, StringComparison.CurrentCultureIgnoreCase);

        /// <summary>By value; rows without one stay last in both directions.</summary>
        private int Number(double? a, double? b) => (a, b) switch
        {
            (null, null) => 0,
            (null, _) => 1,
            (_, null) => -1,
            _ => (descending ? -1 : 1) * a.Value.CompareTo(b.Value),
        };

        private int Number(int? a, int? b) => Number(a is null ? null : (double)a, b is null ? null : (double)b);

        private static int? Order(DnsBenchRow r) => r.Result?.Verdict switch
        {
            DnsBenchVerdict.Testing or DnsBenchVerdict.Waiting => 1,
            DnsBenchVerdict.Incomplete => 2,
            DnsBenchVerdict.Unreliable or DnsBenchVerdict.RewritesNxDomain => 3,
            DnsBenchVerdict.TlsFailed or DnsBenchVerdict.Unreachable => 4,
            _ => r.Enabled ? 5 : 6,
        };
    }

    // ---------------- details and exports ----------------

    /// <summary>The statistics that do not fit the table, for the selected row.</summary>
    public string Details(DnsBenchRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        var r = row.Resolver;
        var sb = new StringBuilder();
        sb.Append(CultureInfo.CurrentCulture, $"{row.Title}  {r.ProtocolName}  {r.Address} port {r.EffectivePort}");
        if (r.TlsName.Length > 0) sb.Append(CultureInfo.CurrentCulture, $"  TLS name {r.TlsName}{(r.Protocol == DnsBenchProtocol.Https ? "  path " + r.EffectivePath : "")}");
        sb.AppendLine();
        if (row.Result is not { } res)
        {
            sb.Append(row.Status.Length > 0 ? row.Status : "Not measured yet.");
            return sb.ToString();
        }

        sb.AppendLine("Test        Valid/sent   Planned  Timeouts  Errors  Skipped  Median    95th      Min       Max       Mean");
        void Line(string name, DnsBenchStats s) => sb.AppendLine(CultureInfo.CurrentCulture,
            $"{name,-11} {$"{s.Valid}/{s.Completed}",-12} {s.Planned,-8} {s.Timeouts,-9} {s.Errors,-7} {s.Skipped,-8} {Ms(s.MedianMs),-9} {Ms(s.P95Ms),-9} {Ms(s.MinMs),-9} {Ms(s.MaxMs),-9} {Ms(s.MeanMs)}");
        foreach (var k in Enum.GetValues<DnsBenchKind>()) Line(DnsBenchmark.KindName(k), res[k]);
        if (res.SetUp.Completed > 0) Line("Set-up", res.SetUp);
        var all = res.Stats.Values.ToList();
        sb.AppendLine(CultureInfo.CurrentCulture, $"No data (NOERROR, no {DnsWire.TypeName((ushort)(Last?.Settings.QueryType ?? Settings.QueryType))} record): {all.Sum(s => s.NoData)}   NXDOMAIN rewritten: {res[DnsBenchKind.Negative].Rewritten}   "
            + $"TCP after truncation: {all.Sum(s => s.TcpFallbacks)}   CNAME follow-ups: {all.Sum(s => s.CnameFollowUps)}");
        sb.Append("Repeated: the same name each round (normally answered from the cache). Lookup: each name once (it may still be cached). Negative: a random name (NXDOMAIN expected).");
        if (res.LastError.Length > 0) sb.AppendLine().Append("Last error: ").Append(res.LastError);
        return sb.ToString();

        static string Ms(double? v) => v is null ? "-" : FormatMs(v) + " ms";
    }

    public string Csv() => Last is { } s ? DnsBenchmark.Csv(s) : "";

    public string Json() => Last is { } s ? DnsBenchmark.Json(s) : "";

    public void Dispose() => Stop();
}
