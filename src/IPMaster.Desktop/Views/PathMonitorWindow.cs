using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using IPMaster.Core.Scanning;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;
using IPMaster.Infrastructure.Monitoring;
using IPMaster.Infrastructure.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Tools → Network Path &amp; MTU Monitor (D-140, the upgraded D-093 analyzer; command id tools.path-analyzer kept). Several targets,
/// each traced continuously by its own bounded loop: hops with ICMP (TTLs in parallel), end to end with ICMP or a TCP connection.
/// Tabs: Live trace (per-hop statistics of the current route), Timeline (zoomable latency and loss), Route changes (every route
/// with its own statistics, and alerts), History (optional per-minute SQLite history) and Path MTU.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The runner is disposed when the window closes; the lookup slots outlive lookups still running.")]
internal sealed class PathMonitorWindow : Window
{
    internal sealed record TargetRow(PathTarget Target)
    {
        public string Name => Target.Name;

        public string State => Target.State;
    }

    internal sealed record HopRow(HopSummary H, string HostName)
    {
        public string Hop => H.Ttl == 0 ? "End to end" : H.Ttl.ToString(CultureInfo.CurrentCulture);

        public string Address => H.Address?.ToString() ?? "*";

        public string Loss => H.Sent == 0 ? "—" : $"{H.LossPercent.ToString("0.#", CultureInfo.CurrentCulture)} %";

        public string Sent => H.Sent.ToString(CultureInfo.CurrentCulture);

        public string Received => H.Received.ToString(CultureInfo.CurrentCulture);

        public string Last => PathReports.Ms(H.LastMs);

        public string Average => PathReports.Ms(H.AverageMs);

        public string Best => PathReports.Ms(H.MinMs);

        public string Worst => PathReports.Ms(H.MaxMs);

        public string Median => PathReports.Ms(H.MedianMs);

        public string P95 => PathReports.Ms(H.P95Ms);

        public string Jitter => PathReports.Ms(H.JitterMs);

        public string Note => H.Note;
    }

    internal sealed record ChangeRow(RouteChange C)
    {
        public string Time => C.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);

        public string Routes => $"{C.FromEpoch} → {C.ToEpoch}";

        public string Description => C.Description;
    }

    internal sealed record EpochRow(RouteEpoch E)
    {
        public string Number => E.Number.ToString(CultureInfo.CurrentCulture);

        public string From => E.Started.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);

        public string To => E.Ended?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture) ?? "now";

        public string Rounds => E.Rounds.ToString(CultureInfo.CurrentCulture);

        public string Route => E.Route;
    }

    internal sealed record AlertRow(PathAlert A)
    {
        public string Time => A.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);

        public string Target => A.Target;

        public string Message => (A.Raised ? "⚠ " : "✔ ") + A.Message;
    }

    internal sealed record MinuteRow(int Ttl, string Address, int Sent, int Received, double? Avg, double? Min, double? Max)
    {
        public string Hop => Ttl == 0 ? "End to end" : Ttl.ToString(CultureInfo.CurrentCulture);

        public string Loss => Sent == 0 ? "—" : $"{(100.0 * (Sent - Received) / Sent).ToString("0.#", CultureInfo.CurrentCulture)} %";

        public string Probes => Sent.ToString(CultureInfo.CurrentCulture);

        public string Average => PathReports.Ms(Avg);

        public string Best => PathReports.Ms(Min);

        public string Worst => PathReports.Ms(Max);
    }

    public const int MaxAlerts = 500;

    private readonly MainWindowViewModel _vm;
    private readonly IPathProber _prober;
    private readonly IHostNameResolver _dns;
    private readonly string _historyDirectory;
    private readonly Dictionary<IPAddress, string?> _names = [];
    private readonly SemaphoreSlim _dnsSlots = new(4, 4);
    private readonly DispatcherTimer _refresh;
    private readonly ToolRunner _mtuRunner;
    private PathHistoryStore? _history;

    public PathMonitorWindow(MainWindowViewModel vm, IPathProber prober, IHostNameResolver dns, string historyDirectory, string? target = null)
    {
        _vm = vm;
        _prober = prober;
        _dns = dns;
        _historyDirectory = historyDirectory;
        Title = "Network Path & MTU Monitor";
        Width = 1240;
        Height = 840;
        MinWidth = 860;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Settings = vm.Settings.Tools.PathMonitor;

        // ---------------- targets ----------------
        TargetGrid = Ui.Grid(("Target", nameof(TargetRow.Name), 0), ("State", nameof(TargetRow.State), 110));
        TargetGrid.ItemsSource = Targets;
        AutomationProperties.SetName(TargetGrid, "Targets");
        TargetGrid.SelectionChanged += (_, _) =>
        {
            if (TargetGrid.SelectedItem is TargetRow r && r.Target != _current)
            {
                _current = r.Target;
                Refresh();
            }
        };
        NewTarget = ToolKit.Text("New target", "host or IPv4/IPv6 address", double.NaN, target ?? "");
        var add = Ui.Button("Add", () =>
        {
            AddTarget(NewTarget.Text);
            return Task.CompletedTask;
        });
        var remove = Ui.Button("Remove", () =>
        {
            if (Selected is { } t)
            {
                t.Dispose();
                Targets.Remove(Targets.First(r => r.Target == t));
                Select(Targets.FirstOrDefault()?.Target);
            }

            return Task.CompletedTask;
        });
        var targetsPane = new DockPanel { Width = 250, Margin = new Thickness(0, 0, Styling.Theme.SectionGap, 0) };
        var adder = new StackPanel { Spacing = Styling.Theme.TightGap, Margin = new Thickness(0, Styling.Theme.TightGap, 0, 0), Children = { NewTarget, Ui.Row(add, remove) } };
        DockPanel.SetDock(adder, Dock.Bottom);
        targetsPane.Children.Add(adder);
        targetsPane.Children.Add(TargetGrid);

        // ---------------- actions ----------------
        Status = ToolKit.StatusLine();
        var start = Ui.Button("Start", () =>
        {
            if (Selected is { } t) StartTarget(t);
            return Task.CompletedTask;
        }, accent: true);
        var stop = Ui.Button("Stop", () =>
        {
            Selected?.Stop();
            return Task.CompletedTask;
        });
        var startAll = Ui.Button("Start all", () =>
        {
            foreach (var r in Targets) StartTarget(r.Target);
            return Task.CompletedTask;
        });
        var stopAll = Ui.Button("Stop all", () =>
        {
            foreach (var r in Targets) r.Target.Stop();
            return Task.CompletedTask;
        });
        var copy = ToolKit.CopyButton(this, () => Selected?.Snapshot is { } s ? PathReports.Text(s, HostName) : "");
        var csv = Ui.Button("Export CSV…", () => ToolKit.SaveTextAsync(this, PathReports.Csv(Snapshots(), HostName), $"network-path-{DateTime.Now:yyyyMMdd-HHmmss}.csv"));
        var html = Ui.Button("Export HTML…", () => ToolKit.SaveTextAsync(this, PathReports.Html(Snapshots(), [.. Alerts.Select(a => a.A)], HostName, DateTimeOffset.Now),
            $"network-path-{DateTime.Now:yyyyMMdd-HHmmss}.html"));
        var png = Ui.Button("Export PNG…", () => SavePngAsync(Tabs!.SelectedContent as Control ?? this));
        var save = Ui.Button("Save session…", () => ToolKit.SaveTextAsync(this, PathReports.SaveSession(CurrentSettings(), Snapshots(), [.. Alerts.Select(a => a.A)], DateTimeOffset.Now),
            $"network-path-session-{DateTime.Now:yyyyMMdd-HHmmss}.json"));
        var load = Ui.Button("Load session…", LoadSessionAsync);
        var actions = Ui.Row(start, stop, startAll, stopAll, copy, csv, html, png, save, load);

        // ---------------- advanced settings ----------------
        Protocol = ToolKit.Combo("End-to-end probe", ["ICMP echo", "TCP connection"], (int)Settings.Protocol, 160);
        TcpPort = ToolKit.Number(Settings.TcpPort, 1, 65535, "TCP port", 90);
        Interval = ToolKit.Number(Settings.IntervalSeconds, 1, 3600, "Interval in seconds", 80);
        MaxHops = ToolKit.Number(Settings.MaxHops, 1, 64, "Maximum hops", 70);
        Timeout = ToolKit.Number(Settings.TimeoutMs, 100, 10_000, "Timeout per probe in milliseconds", 90);
        Parallel = ToolKit.Number(Settings.Parallelism, 1, 32, "Parallel probes", 70);
        KeepHistory = new CheckBox { Content = "Keep history (per-minute statistics in a local database)", IsChecked = Settings.KeepHistory };
        Retention = ToolKit.Number(Settings.RetentionDays, 1, 3650, "History retention in days", 80);
        AlertLoss = ToolKit.Number((decimal)Settings.Alerts.LossPercent, 0, 100, "Loss alert in percent", 80);
        AlertLatency = ToolKit.Number((decimal)Settings.Alerts.LatencyMs, 0, 60_000, "Latency alert in milliseconds", 90);
        AlertWindow = ToolKit.Number(Settings.Alerts.Window, 1, 3600, "Alert window in rounds", 80);
        AlertRoute = new CheckBox { Content = "Alert on route changes", IsChecked = Settings.Alerts.RouteChange };
        TcpPort.IsEnabled = Protocol.SelectedIndex == 1;
        Protocol.SelectionChanged += (_, _) => TcpPort.IsEnabled = Protocol.SelectedIndex == 1;
        var advanced = new Expander
        {
            Header = "Advanced settings",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel
            {
                Spacing = Styling.Theme.TightGap,
                Children =
                {
                    new WrapPanel { Children = { SnmpTargetForm.Pair("End-to-end probe", Protocol), SnmpTargetForm.Pair("Port", TcpPort), SnmpTargetForm.Pair("Interval (s)", Interval),
                        SnmpTargetForm.Pair("Max hops", MaxHops), SnmpTargetForm.Pair("Timeout (ms)", Timeout), SnmpTargetForm.Pair("Parallel probes", Parallel) } },
                    Ui.Explained("Hops are always found with ICMP; a TCP probe measures the connection time to the port.",
                        "Hops are found with ICMP echo and an increasing TTL (IPv4) or hop limit (IPv6). TCP or UDP hop discovery needs raw sockets, which IPMaster does not "
                        + "use. The TCP probe opens and closes a connection to the port: accepted or refused, the destination answered. Windows retries a refused "
                        + "connection for about 2 seconds, so keep the timeout above that for closed ports."),
                    new WrapPanel { Children = { SnmpTargetForm.Pair("Loss alert (%)", AlertLoss), SnmpTargetForm.Pair("Latency alert (ms)", AlertLatency),
                        SnmpTargetForm.Pair("Over rounds", AlertWindow), AlertRoute } },
                    new WrapPanel { Children = { KeepHistory, SnmpTargetForm.Pair("Keep for (days)", Retention) } },
                },
            },
        };

        // ---------------- tabs ----------------
        Summary = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        AlertBanner = Ui.Banner("", "warning", false);
        HopGrid = Ui.Grid(("Hop", nameof(HopRow.Hop), 100), ("Address", nameof(HopRow.Address), 150), ("Host name", nameof(HopRow.HostName), 170), ("Loss", nameof(HopRow.Loss), 70),
            ("Sent", nameof(HopRow.Sent), 60), ("Last", nameof(HopRow.Last), 84), ("Avg", nameof(HopRow.Average), 84), ("Best", nameof(HopRow.Best), 84),
            ("Worst", nameof(HopRow.Worst), 84), ("Median", nameof(HopRow.Median), 84), ("95th", nameof(HopRow.P95), 84), ("Jitter", nameof(HopRow.Jitter), 84),
            ("Note", nameof(HopRow.Note), 520)); // fixed widths: a fill column would squeeze the numbers to their minimum
        HopGrid.ItemsSource = Hops;
        AutomationProperties.SetName(HopGrid, "Hops");
        var live = Ui.Layout(new StackPanel { Spacing = Styling.Theme.TightGap, Children = { AlertBanner, Summary } }, HopGrid, null);

        Range = ToolKit.Combo("Time range", ["Last 5 minutes", "Last 15 minutes", "Last hour", "Everything kept"], 1, 160);
        HopChoice = ToolKit.Combo("Hop", ["End to end"], 0, 220);
        Readout = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        Chart = new PathMonitorChart { MinHeight = 260 };
        AutomationProperties.SetName(Chart, "Latency and loss timeline");
        Chart.Hovered += s => Readout.Text = s;
        Range.SelectionChanged += (_, _) =>
        {
            Chart.Span = Range.SelectedIndex switch { 0 => TimeSpan.FromMinutes(5), 1 => TimeSpan.FromMinutes(15), 2 => TimeSpan.FromHours(1), _ => null };
            Chart.ResetZoom();
            Refresh();
        };
        HopChoice.SelectionChanged += (_, _) => Refresh();
        HopGrid.SelectionChanged += (_, _) =>
        {
            if (HopGrid.SelectedItem is HopRow r) HopChoice.SelectedIndex = Math.Min(r.H.Ttl, Math.Max(0, HopChoice.ItemCount - 1));
        };
        var timeline = Ui.Layout(new StackPanel
        {
            Spacing = Styling.Theme.TightGap,
            Children =
            {
                Ui.Row(Range, HopChoice, Ui.Button("Show all", () =>
                {
                    Chart.ResetZoom();
                    return Task.CompletedTask;
                }), Readout),
                new TextBlock { Text = "Mouse wheel zooms, dragging moves the range, double-click shows it all. The band below the line marks rounds without a reply.", Classes = { "hint" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
            },
        }, Chart, null);

        ChangeGrid = Ui.Grid(("Time", nameof(ChangeRow.Time), 150), ("Routes", nameof(ChangeRow.Routes), 70), ("Change", nameof(ChangeRow.Description), 0));
        ChangeGrid.ItemsSource = Changes;
        AutomationProperties.SetName(ChangeGrid, "Route changes");
        EpochGrid = Ui.Grid(("Route", nameof(EpochRow.Number), 60), ("From", nameof(EpochRow.From), 80), ("To", nameof(EpochRow.To), 80), ("Rounds", nameof(EpochRow.Rounds), 70),
            ("Path", nameof(EpochRow.Route), 0));
        EpochGrid.ItemsSource = Epochs;
        AutomationProperties.SetName(EpochGrid, "Routes");
        EpochHops = Ui.Grid(("Hop", nameof(HopRow.Hop), 84), ("Address", nameof(HopRow.Address), 150), ("Loss", nameof(HopRow.Loss), 70), ("Sent", nameof(HopRow.Sent), 60),
            ("Avg", nameof(HopRow.Average), 84), ("Best", nameof(HopRow.Best), 84), ("Worst", nameof(HopRow.Worst), 84), ("Note", nameof(HopRow.Note), 0));
        AutomationProperties.SetName(EpochHops, "Hops of the selected route");
        EpochGrid.SelectionChanged += (_, _) => EpochHops.ItemsSource = EpochGrid.SelectedItem is EpochRow e ? e.E.Hops.Select(h => new HopRow(h, "")).ToList() : null;
        AlertGrid = Ui.Grid(("Time", nameof(AlertRow.Time), 150), ("Target", nameof(AlertRow.Target), 160), ("Alert", nameof(AlertRow.Message), 0));
        AlertGrid.ItemsSource = Alerts;
        AutomationProperties.SetName(AlertGrid, "Alerts");
        var changes = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,*,Auto,*,Auto,*"), RowSpacing = Styling.Theme.TightGap };
        void Put(Control c, int row)
        {
            Grid.SetRow(c, row);
            changes.Children.Add(c);
        }

        Put(Heading("Route changes"), 0);
        Put(ChangeGrid, 1);
        Put(Heading("Routes (statistics are kept per route)"), 2);
        Put(EpochGrid, 3);
        Put(Heading("Hops of the selected route"), 4);
        Put(EpochHops, 5);
        Put(Heading("Alerts"), 6);
        Put(AlertGrid, 7);

        HistoryTarget = ToolKit.Combo("History target", Array.Empty<string>(), -1, 220);
        HistoryRange = ToolKit.Combo("History range", ["Last hour", "Last 24 hours", "Last 7 days", "Last 30 days"], 1, 160);
        HistoryNote = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        HistoryChart = new PathMonitorChart { MinHeight = 200, Span = null };
        AutomationProperties.SetName(HistoryChart, "History of end-to-end latency and loss");
        HistoryChart.Hovered += s => HistoryNote.Text = s;
        HistoryGrid = Ui.Grid(("Hop", nameof(MinuteRow.Hop), 84), ("Address", nameof(MinuteRow.Address), 160), ("Loss", nameof(MinuteRow.Loss), 70),
            ("Probes", nameof(MinuteRow.Probes), 80), ("Avg", nameof(MinuteRow.Average), 84), ("Best", nameof(MinuteRow.Best), 84), ("Worst", nameof(MinuteRow.Worst), 0));
        AutomationProperties.SetName(HistoryGrid, "History by hop");
        var showHistory = Ui.Button("Show", ShowHistoryAsync);
        var historyBody = new Grid { RowDefinitions = new RowDefinitions("*,*"), RowSpacing = Styling.Theme.TightGap, Children = { HistoryChart } };
        Grid.SetRow(HistoryGrid, 1);
        historyBody.Children.Add(HistoryGrid);
        var history = Ui.Layout(new StackPanel { Spacing = Styling.Theme.TightGap, Children = { Ui.Row(HistoryTarget, HistoryRange, showHistory), HistoryNote } }, historyBody, null);

        MtuResult = new SelectableTextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        _mtuRunner = new ToolRunner(Status);
        var mtu = Ui.Button("Discover path MTU", DiscoverMtuAsync);
        var mtuTab = new StackPanel
        {
            Spacing = Styling.Theme.SectionGap,
            Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0),
            Children =
            {
                Ui.Explained("Finds the largest packet that crosses the path to the selected target without fragmentation (IPv4).",
                    "Binary search with don't-fragment ICMP echo between 576 and 1,500 bytes. 'Fragmentation needed' replies are evidence; large packets that vanish "
                    + "without one suggest a PMTU black hole. IPv6 routers never fragment and this computer may fragment an IPv6 echo itself, so IPv6 is not measured."),
                Ui.Row(mtu), MtuResult,
            },
        };

        Tabs = new TabControl();
        Tabs.Items.Add(new TabItem { Header = "Live trace", Content = live });
        Tabs.Items.Add(new TabItem { Header = "Timeline", Content = timeline });
        Tabs.Items.Add(new TabItem { Header = "Route changes", Content = changes });
        Tabs.Items.Add(new TabItem { Header = "History", Content = history });
        Tabs.Items.Add(new TabItem { Header = "Path MTU", Content = mtuTab });
        Tabs.SelectionChanged += (_, _) =>
        {
            if (Tabs.SelectedIndex == 3) FillHistoryTargets();
        };

        var right = Ui.Layout(new StackPanel { Spacing = Styling.Theme.TightGap, Children = { actions, advanced } }, Tabs, null);
        var body = new DockPanel();
        DockPanel.SetDock(targetsPane, Dock.Left);
        body.Children.Add(targetsPane);
        body.Children.Add(right);
        var statusBorder = new Border { Padding = new Thickness(0, Styling.Theme.StatusGap, 0, 0), Child = Status };
        AutomationProperties.SetLiveSetting(Status, AutomationLiveSetting.Polite);
        Content = new Border { Padding = new Thickness(Styling.Theme.PageMargin), Child = Ui.Layout(null, body, statusBorder) };

        foreach (var t in Settings.Targets.Take(PathMonitorSettings.MaxTargets)) AddTarget(t);
        if (target is { Length: > 0 }) AddTarget(target); // selects an existing entry of the same name
        else Select(Targets.FirstOrDefault()?.Target);
        Status.Text = Targets.Count == 0 ? "Add a target, then Start. Nothing is sent until you start." : "Ready. Nothing is sent until you start.";

        _refresh = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh());
        _refresh.Start();
        var unhook = vm.AddShutdownHook(() => StopAllAsync()); // the last history minute is written before the application exits
        Closed += async (_, _) =>
        {
            _refresh.Stop();
            _mtuRunner.Dispose();
            await StopAllAsync();
            unhook();
        };
    }

    /// <summary>The window with the application's prober, resolver and settings folder (history next to the settings).</summary>
    public static PathMonitorWindow Open(MainWindowViewModel vm, string? target = null) =>
        new(vm, vm.Services.GetRequiredService<IPathProber>(), vm.Services.GetRequiredService<IHostNameResolver>(), vm.Services.GetRequiredService<Infrastructure.Configuration.SettingsStore>().Directory, target);

    private async Task<string?> StopAllAsync()
    {
        var running = Targets.Select(r => r.Target).ToList();
        foreach (var t in running) t.Stop();
        try
        {
            await Task.WhenAll(running.Select(t => t.Running)).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            // a probe round still in its timeout: its loop ends on its own
        }

        return null;
    }

    private static TextBlock Heading(string text) => new() { Text = text, Classes = { "section" } };

    // ---------------- state ----------------
    public PathMonitorSettings Settings { get; private set; }

    public ObservableCollection<TargetRow> Targets { get; } = [];

    public ObservableCollection<HopRow> Hops { get; } = [];

    public ObservableCollection<ChangeRow> Changes { get; } = [];

    public ObservableCollection<EpochRow> Epochs { get; } = [];

    public ObservableCollection<AlertRow> Alerts { get; } = [];

    public DataGrid TargetGrid { get; }

    public TextBox NewTarget { get; }

    public TextBlock Status { get; }

    public ComboBox Protocol { get; }

    public NumericUpDown TcpPort { get; }

    public NumericUpDown Interval { get; }

    public NumericUpDown MaxHops { get; }

    public NumericUpDown Timeout { get; }

    public NumericUpDown Parallel { get; }

    public CheckBox KeepHistory { get; }

    public NumericUpDown Retention { get; }

    public NumericUpDown AlertLoss { get; }

    public NumericUpDown AlertLatency { get; }

    public NumericUpDown AlertWindow { get; }

    public CheckBox AlertRoute { get; }

    public TextBlock Summary { get; }

    public Border AlertBanner { get; }

    public DataGrid HopGrid { get; }

    public ComboBox Range { get; }

    public ComboBox HopChoice { get; }

    public TextBlock Readout { get; }

    public PathMonitorChart Chart { get; }

    public DataGrid ChangeGrid { get; }

    public DataGrid EpochGrid { get; }

    public DataGrid EpochHops { get; }

    public DataGrid AlertGrid { get; }

    public ComboBox HistoryTarget { get; }

    public ComboBox HistoryRange { get; }

    public TextBlock HistoryNote { get; }

    public PathMonitorChart HistoryChart { get; }

    public DataGrid HistoryGrid { get; }

    public SelectableTextBlock MtuResult { get; }

    public TabControl Tabs { get; }

    /// <summary>The target the tabs show; kept apart from the grid selection, which a refreshed row would clear.</summary>
    public PathTarget? Selected => _current;

    private PathTarget? _current;

    private void Select(PathTarget? t)
    {
        _current = t;
        TargetGrid.SelectedItem = Targets.FirstOrDefault(r => r.Target == t);
        Refresh();
    }

    private List<PathSnapshot> Snapshots() => [.. Targets.Select(r => r.Target.Snapshot).OfType<PathSnapshot>()];

    public PathMonitorSettings CurrentSettings() => new()
    {
        Targets = [.. Targets.Select(r => r.Name)],
        Protocol = (PathProbeProtocol)Math.Clamp(Protocol.SelectedIndex, 0, 1),
        TcpPort = (int)(TcpPort.Value ?? 443),
        IntervalSeconds = (int)(Interval.Value ?? 2),
        MaxHops = (int)(MaxHops.Value ?? 30),
        TimeoutMs = (int)(Timeout.Value ?? 1000),
        Parallelism = (int)(Parallel.Value ?? 8),
        KeepHistory = KeepHistory.IsChecked == true,
        RetentionDays = (int)(Retention.Value ?? 30),
        Alerts = new PathAlertSettings
        {
            LossPercent = (double)(AlertLoss.Value ?? 0), LatencyMs = (double)(AlertLatency.Value ?? 0), Window = (int)(AlertWindow.Value ?? 20), RouteChange = AlertRoute.IsChecked == true,
        },
    };

    // ---------------- targets ----------------
    public PathTarget? AddTarget(string? text)
    {
        var name = text?.Trim() ?? "";
        if (name.Length == 0)
        {
            Status.Text = "Enter a host name or an IPv4/IPv6 address.";
            return null;
        }

        if (Targets.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            Select(existing.Target);
            return existing.Target;
        }

        if (Targets.Count >= PathMonitorSettings.MaxTargets)
        {
            Status.Text = $"At most {PathMonitorSettings.MaxTargets} targets at a time: remove one first.";
            return null;
        }

        var t = new PathTarget(name, this);
        var row = new TargetRow(t);
        Targets.Add(row);
        Select(t);
        NewTarget.Text = "";
        return t;
    }

    /// <summary>Shows saved snapshots (a session or demo data); they are not probing until started.</summary>
    public void ShowSnapshot(PathSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var t = AddTarget(snapshot.Target);
        if (t is null) return;
        t.Load(snapshot);
        Refresh();
    }

    public void StartTarget(PathTarget t)
    {
        var s = CurrentSettings();
        var errors = s.Validate();
        if (errors.Count > 0)
        {
            Status.Text = string.Join(" ", errors);
            return;
        }

        Settings = s;
        _ = _vm.UpdateSettingsAsync(x => x with { Tools = x.Tools with { PathMonitor = s } });
        if (s.KeepHistory)
        {
            try
            {
                _history ??= new PathHistoryStore(_historyDirectory);
                var store = _history;
                _ = Task.Run(() =>
                {
                    try
                    {
                        store.Cleanup(s.RetentionDays, DateTimeOffset.UtcNow);
                    }
                    catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        Dispatcher.UIThread.Post(() => Status.Text = "Old history could not be removed: " + ex.Message);
                    }
                });
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Status.Text = "History is unavailable: " + ex.Message;
                _history = null;
            }
        }

        t.Start(s, _prober, s.KeepHistory ? _history : null);
    }

    internal void Report(PathTarget t, IReadOnlyList<PathAlert> alerts) => Dispatcher.UIThread.Post(() =>
    {
        foreach (var a in alerts)
        {
            Alerts.Insert(0, new AlertRow(a));
            if (a.Raised) Status.Text = $"{a.Target}: {a.Message}";
        }

        while (Alerts.Count > MaxAlerts) Alerts.RemoveAt(Alerts.Count - 1);
    });

    // ---------------- views ----------------
    public void Refresh()
    {
        foreach (var r in Targets.ToList())
        {
            if (r.Target.StateChanged)
            {
                r.Target.StateChanged = false;
                var i = Targets.IndexOf(r);
                Targets[i] = r with { };
                if (r.Target == _current) TargetGrid.SelectedItem = Targets[i];
            }
        }

        var t = Selected;
        var s = t?.Snapshot;
        if (s is null)
        {
            Hops.Clear();
            Changes.Clear();
            Epochs.Clear();
            Summary.Text = t is null ? "No target selected." : $"{t.Name}: {t.State}.";
            AlertBanner.IsVisible = false;
            Chart.Points = [];
            Chart.InvalidateVisual();
            return;
        }

        var e2e = s.EndToEnd;
        Summary.Text = $"{s.Target} ({s.Destination}) · {t!.State} · {s.Rounds.ToString(CultureInfo.CurrentCulture)} rounds · route {s.Epoch} · end to end ({e2e.Note}): "
                       + $"loss {e2e.LossPercent.ToString("0.#", CultureInfo.CurrentCulture)} %, average {PathReports.Ms(e2e.AverageMs)}, last {PathReports.Ms(e2e.LastMs)}"
                       + (s.LastRound is { } at ? $" · {at.ToLocalTime():HH:mm:ss}" : "");
        var active = Alerts.Where(a => a.A.Target == s.Target).GroupBy(a => a.A.Kind).Select(g => g.First()).Where(a => a.A.Raised && a.A.Kind != "Route").ToList();
        AlertBanner.IsVisible = active.Count > 0;
        if (AlertBanner.Child is TextBlock banner) banner.Text = string.Join(" · ", active.Select(a => a.A.Message));

        Sync(Hops, [.. s.Hops.Append(e2e).Select(h => new HopRow(h, h.Address is { } a ? HostName(a) ?? "" : ""))]);
        Sync(Changes, [.. s.Changes.Reverse().Select(c => new ChangeRow(c))]);
        var keepEpoch = (EpochGrid.SelectedItem as EpochRow)?.E.Number;
        Sync(Epochs, [.. s.Epochs.Reverse().Select(e => new EpochRow(e))]);
        if (keepEpoch is { } k) EpochGrid.SelectedItem = Epochs.FirstOrDefault(e => e.E.Number == k);

        var hopNames = new List<string> { "End to end" };
        hopNames.AddRange(s.Hops.Select(h => $"Hop {h.Ttl}: {h.Address?.ToString() ?? "*"}"));
        if (!hopNames.SequenceEqual(HopChoice.ItemsSource?.Cast<string>() ?? []))
        {
            var keep = HopChoice.SelectedIndex;
            HopChoice.ItemsSource = hopNames;
            HopChoice.SelectedIndex = Math.Clamp(keep, 0, hopNames.Count - 1);
        }

        var ttl = Math.Max(0, HopChoice.SelectedIndex) == 0 ? 0 : s.Hops.ElementAtOrDefault(HopChoice.SelectedIndex - 1)?.Ttl ?? 0;
        Chart.Points = [.. s.Timeline.Select(p => (p.At, p.Hop(ttl)))];
        Chart.Marks = [.. s.Changes.Select(c => c.At)];
        Chart.InvalidateVisual();
    }

    /// <summary>Replaces rows only where they differ, so selection and scrolling survive the once-a-second refresh.</summary>
    private static void Sync<T>(ObservableCollection<T> target, List<T> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (i < target.Count)
            {
                if (!EqualityComparer<T>.Default.Equals(target[i], rows[i])) target[i] = rows[i];
            }
            else target.Add(rows[i]);
        }

        while (target.Count > rows.Count) target.RemoveAt(target.Count - 1);
    }

    /// <summary>The cached reverse lookup: "…" while it runs, empty when the address has no name. Lookups are bounded (4 at a time).</summary>
    public string? HostName(IPAddress address)
    {
        lock (_names)
        {
            if (_names.TryGetValue(address, out var name)) return name;
            _names[address] = "…";
        }

        _ = Task.Run(async () =>
        {
            string? result;
            await _dnsSlots.WaitAsync().ConfigureAwait(false);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                result = await _dns.ReverseLookupAsync(address, cts.Token).ConfigureAwait(false) ?? "";
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or TimeoutException or ArgumentException)
            {
                result = ""; // no name, or no answer in time: shown empty, as for an address without a PTR record
            }
            finally
            {
                _dnsSlots.Release();
            }

            lock (_names) _names[address] = result;
        });
        return "…";
    }

    // ---------------- history ----------------
    private void FillHistoryTargets()
    {
        if (!(KeepHistory.IsChecked == true) && _history is null && !File.Exists(Path.Combine(_historyDirectory, PathHistoryStore.FileName)))
        {
            HistoryNote.Text = "History is off. Turn on Keep history in Advanced settings; per-minute statistics are then stored on this computer.";
            return;
        }

        try
        {
            _history ??= new PathHistoryStore(_historyDirectory);
            var names = _history.Targets();
            var keep = HistoryTarget.SelectedItem as string;
            HistoryTarget.ItemsSource = names;
            HistoryTarget.SelectedItem = keep is not null && names.Contains(keep) ? keep : Selected is { } t && names.Contains(t.Name) ? t.Name : names.FirstOrDefault();
            HistoryNote.Text = names.Count == 0 ? "No history yet: it is written once a minute while targets are monitored." : "";
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            HistoryNote.Text = "History is unavailable: " + ex.Message;
        }
    }

    private async Task ShowHistoryAsync()
    {
        if (_history is null || HistoryTarget.SelectedItem is not string target) return;
        var to = DateTimeOffset.UtcNow;
        var from = to - (HistoryRange.SelectedIndex switch { 0 => TimeSpan.FromHours(1), 2 => TimeSpan.FromDays(7), 3 => TimeSpan.FromDays(30), _ => TimeSpan.FromDays(1) });
        var store = _history;
        var (minutes, changes) = await Task.Run(() => (store.Minutes(target, from, to), store.Changes(target, from, to)));
        var e2e = minutes.Where(m => m.Ttl == 0).ToList();
        HistoryChart.Points = [.. e2e.Select(m => (m.Minute, m.Received < m.Sent ? float.NaN : (float)(m.AverageMs ?? -1)))];
        HistoryChart.Marks = [.. changes.Select(c => c.At)];
        HistoryChart.ResetZoom();
        HistoryGrid.ItemsSource = minutes.GroupBy(m => m.Ttl).OrderBy(g => g.Key).Select(g =>
        {
            var timed = g.Sum(m => m.Timed);
            return new MinuteRow(g.Key, g.GroupBy(m => m.Address).OrderByDescending(a => a.Sum(m => m.Received)).First().Key, g.Sum(m => m.Sent), g.Sum(m => m.Received),
                timed > 0 ? g.Sum(m => m.SumMs) / timed : null, g.Min(m => m.MinMs), g.Max(m => m.MaxMs));
        }).ToList();
        HistoryNote.Text = e2e.Count == 0 ? "No history in this range." :
            $"{e2e.Count.ToString(CultureInfo.CurrentCulture)} minutes · {changes.Count.ToString(CultureInfo.CurrentCulture)} route changes · minutes with any missing end-to-end reply are marked in the band; hops are combined over every route in the range.";
    }

    // ---------------- MTU, files ----------------
    private async Task DiscoverMtuAsync()
    {
        if (Selected is not { } t)
        {
            Status.Text = "Select a target first.";
            return;
        }

        var wait = TimeSpan.FromMilliseconds(Math.Max(1000, (double)(Timeout.Value ?? 1000)));
        await _mtuRunner.RunAsync($"Discovering the path MTU to {t.Name}", async ct =>
        {
            var destination = t.Destination ?? await PathTarget.ResolveAsync(t.Name, ct);
            if (destination is null) return $"Host not found: '{t.Name}'. Check the name.";
            if (destination.AddressFamily != AddressFamily.InterNetwork) return "Path MTU discovery uses IPv4 don't-fragment pings: choose an IPv4 target.";
            var r = await PathMtu.DiscoverAsync((size, token) => PathProbes.MtuProbeAsync(destination, size, wait, token), 1500, ct);
            await Dispatcher.UIThread.InvokeAsync(() => MtuResult.Text = $"{destination}: {r.Evidence} ({r.Probes} probes)");
            return r.Mtu is { } m ? $"Path MTU {(r.AtLeast ? "≥ " : "")}{m} bytes." : "Path MTU unknown.";
        });
    }

    private async Task LoadSessionAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load session", AllowMultiple = false, FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        try
        {
            if (new FileInfo(path).Length > 64L * 1024 * 1024) throw new FormatException("The file is larger than 64 MB.");
            var session = PathReports.LoadSession(await File.ReadAllTextAsync(path));
            foreach (var s in session.Targets) ShowSnapshot(s);
            foreach (var a in session.Alerts.Take(MaxAlerts)) Alerts.Add(new AlertRow(a));
            Status.Text = $"Loaded {session.Targets.Count} {(session.Targets.Count == 1 ? "target" : "targets")} saved {session.Saved.ToLocalTime():yyyy-MM-dd HH:mm}. Start a target to monitor it again.";
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            Status.Text = "The session could not be loaded: " + ex.Message;
        }
    }

    private async Task SavePngAsync(Control view)
    {
        var size = new PixelSize(Math.Max(1, (int)view.Bounds.Width), Math.Max(1, (int)view.Bounds.Height));
        using var bitmap = new RenderTargetBitmap(size);
        bitmap.Render(view);
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export PNG", SuggestedFileName = $"network-path-{DateTime.Now:yyyyMMdd-HHmmss}.png", DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType("PNG") { Patterns = ["*.png"] }],
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            await Core.Results.AtomicFile.WriteAsync(path, s =>
            {
#pragma warning disable CS0618 // a plain PNG is all that is needed
                bitmap.Save(s);
#pragma warning restore CS0618
                return Task.CompletedTask;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = "The picture could not be saved: " + ex.Message;
        }
    }
}

/// <summary>One monitored destination: its loop, monitor, alerts and history writer. The loop is the only thing that probes.</summary>
internal sealed class PathTarget(string name, PathMonitorWindow window) : IDisposable
{
    private CancellationTokenSource? _cts;
    private PathMonitor? _monitor;

    public string Name { get; } = name;

    public IPAddress? Destination { get; private set; }

    public PathSnapshot? Loaded { get; set; }

    /// <summary>Probing and not asked to stop; a Start right after Stop begins a new run while the old one winds down.</summary>
    public bool IsRunning => _cts is { IsCancellationRequested: false };

    /// <summary>The current loop (completed when idle); the window waits for it on exit so the last history minute is written.</summary>
    public Task Running { get; private set; } = Task.CompletedTask;

    private int _run;

    public string State
    {
        get;
        set
        {
            field = value;
            StateChanged = true;
        }
    } = "stopped";

    public bool StateChanged { get; set; }

    public PathSnapshot? Snapshot => _monitor?.Snapshot() ?? Loaded;

    public static async Task<IPAddress?> ResolveAsync(string name, CancellationToken ct)
    {
        if (IPAddress.TryParse(name.Trim('[', ']'), out var ip)) return ip;
        try
        {
            return (await Dns.GetHostAddressesAsync(name, ct)).OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).FirstOrDefault();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or OperationCanceledException)
        {
            return null; // not found, an invalid name, or stopped while resolving
        }
    }

    public void Start(PathMonitorSettings s, IPathProber prober, PathHistoryStore? history)
    {
        if (IsRunning) return;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var run = ++_run;
        State = "resolving…";
        Running = Task.Run(() => RunAsync(s, prober, history, cts.Token), CancellationToken.None).ContinueWith(task =>
        {
            if (run == Volatile.Read(ref _run)) // a newer run or a loaded session owns the state now
            {
                Interlocked.CompareExchange(ref _cts, null, cts);
                State = task.IsFaulted ? "stopped on an error: " + task.Exception!.GetBaseException().Message : State.StartsWith("host not found", StringComparison.Ordinal) ? State : "stopped";
            }

            cts.Dispose();
        }, TaskScheduler.Default);
    }

    private async Task RunAsync(PathMonitorSettings s, IPathProber prober, PathHistoryStore? history, CancellationToken ct)
    {
        var destination = await ResolveAsync(Name, ct);
        if (ct.IsCancellationRequested) return;
        if (destination is null)
        {
            State = "host not found";
            return;
        }

        Destination = destination;
        var monitor = new PathMonitor(Name, destination, s.Protocol, s.TcpPort, new PathMonitorLimits { MaxHops = s.MaxHops });
        _monitor = monitor;
        Loaded = null;
        var alerts = new PathAlertState();
        var minutes = history is null ? null : new PathMinuteAggregator(Name);
        var written = 1; // the last epoch whose change is stored
        State = "● monitoring";
        var request = new PathProbeRequest(destination, s.MaxHops, TimeSpan.FromMilliseconds(s.TimeoutMs), s.Protocol, s.TcpPort, s.Parallelism);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(s.IntervalSeconds)); // a round longer than the interval skips ticks
        try
        {
            do
            {
                var round = await prober.ProbeAsync(request, ct);
                if (ct.IsCancellationRequested) break;
                monitor.Add(round);
                var snap = monitor.Snapshot();
                var raised = alerts.Evaluate(snap, s.Alerts, DateTimeOffset.UtcNow);
                if (raised.Count > 0) window.Report(this, raised);
                if (minutes is not null) Write(history!, minutes.Add(round), snap, ref written);
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (minutes is not null) Write(history!, minutes.Flush(), monitor.Snapshot(), ref written);
        }
    }

    private void Write(PathHistoryStore history, IReadOnlyList<PathMinute> done, PathSnapshot snap, ref int written)
    {
        var last = written;
        var changes = snap.Changes.Where(c => c.ToEpoch > last).ToList(); // by epoch: the list is capped, so a count would stop moving
        try
        {
            history.Write(done, changes, Name);
            written = snap.Epoch;
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            State = "● monitoring (history not saved: " + ex.Message + ")";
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

    /// <summary>Shows a saved snapshot instead of this target's own measurements (which a stopped monitor would otherwise keep showing).</summary>
    public void Load(PathSnapshot snapshot)
    {
        Stop();
        Interlocked.Increment(ref _run);
        _cts = null;
        _monitor = null;
        Loaded = snapshot;
        State = "saved session";
    }

    public void Dispose() => Stop();
}
