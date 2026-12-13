using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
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
/// Tools → Network Path &amp; MTU Monitor (D-140, compact layout and millisecond intervals D-144; command id tools.path-analyzer kept).
/// Several targets, each probed by its own bounded loop: the destination every interval (100 ms to 1 hour), the route (every hop,
/// ICMP with TTLs in parallel) at its own interval. Toolbar: target, start and stop, interval, settings, export and session menus.
/// A collapsible, resizable target list; summary cards; tabs: Trace (hop table with latency bars over synchronized end-to-end and hop
/// timelines), Route changes &amp; alerts, History (optional per-minute SQLite history) and Path MTU.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The runner is disposed when the window closes; the lookup slots outlive lookups still running.")]
internal sealed class PathMonitorWindow : Window
{
    /// <param name="State">Captured when the row is made: a changed state is a different (unequal) row, so the grid redraws it.</param>
    internal sealed record TargetRow(PathTarget Target, string State)
    {
        public string Name => Target.Name;
    }

    /// <param name="Scale">The largest worst round trip of the hops shown: the full width of every latency bar.</param>
    internal sealed record HopRow(HopSummary H, string HostName, double Scale = 0)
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

    /// <summary>How often the window redraws: independent of the probe interval (D-144), and skipped when nothing changed.</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromMilliseconds(500);

    private readonly MainWindowViewModel _vm;
    private readonly IPathProber _prober;
    private readonly IHostNameResolver _dns;
    private readonly string _historyDirectory;
    private readonly Dictionary<IPAddress, string?> _names = [];
    private readonly SemaphoreSlim _dnsSlots = new(4, 4);
    private readonly DispatcherTimer _refresh;
    private readonly ToolRunner _mtuRunner;
    private PathHistoryStore? _history;
    private bool _fillingIntervals;
    private (PathTarget? Target, long Version) _shown;
    private double _sidebarWidth = 220;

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
        Status = ToolKit.StatusLine();

        // ---------------- target list (collapsible, resizable) ----------------
        TargetGrid = Ui.Grid(("Target", nameof(TargetRow.Name), 0), ("State", nameof(TargetRow.State), 96));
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
        var sidebar = new DockPanel();
        var sidebarActions = Ui.Row(remove, startAll, stopAll);
        sidebarActions.Margin = new Thickness(0, Styling.Theme.TightGap, 0, 0);
        DockPanel.SetDock(sidebarActions, Dock.Bottom);
        sidebar.Children.Add(sidebarActions);
        sidebar.Children.Add(TargetGrid);

        // ---------------- toolbar ----------------
        NewTarget = ToolKit.Text("New target", "host or IP address", 150, target ?? "");
        NewTarget.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            AddTarget(NewTarget.Text);
            e.Handled = true;
        };
        var add = Ui.Button("Add", () =>
        {
            AddTarget(NewTarget.Text);
            return Task.CompletedTask;
        });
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
        IntervalBox = new ComboBox { Width = 104 };
        AutomationProperties.SetName(IntervalBox, "Interval");
        ToolTip.SetTip(IntervalBox, "Time between two end-to-end probes of each target. The route is traced at its own interval, set in the settings dialog.");
        FillIntervals(Settings.IntervalMs);
        IntervalBox.SelectionChanged += async (_, _) => await Ui.Guarded(IntervalChosenAsync, ex =>
        {
            Status.Text = "The interval could not be changed: " + ex.Message;
            return Task.CompletedTask;
        });
        var settings = Ui.Button("Settings…", OpenSettingsAsync);
        var export = new Button
        {
            Content = "Export ▾",
            Flyout = new MenuFlyout
            {
                Items =
                {
                    Item("Copy report", async () =>
                    {
                        await Ui.CopyAsync(this, Selected?.Snapshot is { } s ? PathReports.Text(s, HostName) : "");
                        Status.Text = "Report copied.";
                    }),
                    Item("Export CSV…", () => ToolKit.SaveTextAsync(this, PathReports.Csv(Snapshots(), HostName), $"network-path-{DateTime.Now:yyyyMMdd-HHmmss}.csv")),
                    Item("Export HTML…", () => ToolKit.SaveTextAsync(this, PathReports.Html(Snapshots(), [.. Alerts.Select(a => a.A)], HostName, DateTimeOffset.Now),
                        $"network-path-{DateTime.Now:yyyyMMdd-HHmmss}.html")),
                    Item("Export PNG…", () => SavePngAsync(Tabs!.SelectedContent as Control ?? this)),
                },
            },
        };
        AutomationProperties.SetName(export, "Export");
        var session = new Button
        {
            Content = "Session ▾",
            Flyout = new MenuFlyout
            {
                Items =
                {
                    Item("Save session…", () => ToolKit.SaveTextAsync(this, PathReports.SaveSession(CurrentSettings(), Snapshots(), [.. Alerts.Select(a => a.A)], DateTimeOffset.Now),
                        $"network-path-session-{DateTime.Now:yyyyMMdd-HHmmss}.json")),
                    Item("Load session…", LoadSessionAsync),
                },
            },
        };
        AutomationProperties.SetName(session, "Session");
        SidebarToggle = new ToggleButton { Content = "Targets", IsChecked = true };
        AutomationProperties.SetName(SidebarToggle, "Show the target list");
        ToolTip.SetTip(SidebarToggle, "Shows or hides the target list; drag its edge to resize it.");
        var toolbar = Ui.Row(SidebarToggle, NewTarget, add, start, stop, SnmpTargetForm.Pair("Interval", IntervalBox), settings, export, session);

        // ---------------- summary ----------------
        Summary = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        AlertBanner = Ui.Banner("", "warning", false);
        (var latency, LatencyValue, LatencyDetail) = Card("Latency", "End-to-end round trip: the average of the samples kept, the last one and the 95th percentile.");
        (var loss, LossValue, LossDetail) = Card("Packet loss", "End-to-end probes without a reply, of all probes sent to the destination.");
        (var jitter, JitterValue, JitterDetail) = Card("Jitter", "The mean difference between consecutive end-to-end round trips, and their median.");
        (var sampling, SamplingValue, SamplingDetail) = Card("Sampling", "The interval asked for and the one measured. A round cannot start before the previous one ends, "
            + "and a probe without a reply waits for its timeout, so lost probes can stretch the interval.");
        (var route, RouteValue, RouteDetail) = Card("Route", "The route measured now (1 = the first one seen), its hops and the number of route changes.");
        // one row that shares the width: the cards never wrap into a second row and take the charts' height at the minimum size
        var cards = new Avalonia.Controls.Primitives.UniformGrid { Rows = 1, Children = { latency, loss, jitter, sampling, route } };
        foreach (var c in cards.Children) c.Margin = new Thickness(0, 0, Styling.Theme.ControlGap, 0);
        var summary = new StackPanel { Spacing = Styling.Theme.TightGap, Children = { Summary, cards, AlertBanner } };

        // ---------------- trace tab: hops over synchronized timelines ----------------
        HopGrid = Ui.Grid(("Hop", nameof(HopRow.Hop), 112), ("Address", nameof(HopRow.Address), 140), ("Host name", nameof(HopRow.HostName), 170), ("Loss", nameof(HopRow.Loss), 68),
            ("Sent", nameof(HopRow.Sent), 64), ("Last", nameof(HopRow.Last), 78), ("Avg", nameof(HopRow.Average), 78), ("Best", nameof(HopRow.Best), 78),
            ("Worst", nameof(HopRow.Worst), 78), ("Median", nameof(HopRow.Median), 84), ("95th", nameof(HopRow.P95), 78), ("Jitter", nameof(HopRow.Jitter), 78),
            ("Note", nameof(HopRow.Note), 420)); // fixed widths: a fill column would squeeze the numbers to their minimum
        HopGrid.Columns.Insert(4, new DataGridTemplateColumn
        {
            Header = "Best · avg · worst", Width = new DataGridLength(180), MinWidth = 120, CanUserSort = false,
            CellTemplate = new FuncDataTemplate<HopRow>((_, _) => new LatencyBar { Height = 14, Margin = new Thickness(Styling.Theme.TightGap, 0), VerticalAlignment = VerticalAlignment.Center }),
        });
        HopGrid.ItemsSource = Hops;
        AutomationProperties.SetName(HopGrid, "Hops");

        Range = ToolKit.Combo("Time range", ["Last minute", "Last 5 minutes", "Last 15 minutes", "Last hour", "Everything kept"], 2, 150);
        HopChoice = ToolKit.Combo("Hop chart", Array.Empty<string>(), -1, 260);
        Readout = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        Chart = new PathMonitorChart { MinHeight = 80, Caption = "End to end" };
        AutomationProperties.SetName(Chart, "End-to-end latency and loss timeline");
        HopChart = new PathMonitorChart { MinHeight = 80 };
        AutomationProperties.SetName(HopChart, "Latency and loss timeline of the selected hop");
        foreach (var (a, b) in new[] { (Chart, HopChart), (HopChart, Chart) })
        {
            a.Hovered += s => Readout.Text = s;
            a.ZoomChanged += z => b.SetZoom(z); // one time range for both charts
        }

        Range.SelectionChanged += (_, _) =>
        {
            var span = Range.SelectedIndex switch { 0 => TimeSpan.FromMinutes(1), 1 => TimeSpan.FromMinutes(5), 2 => TimeSpan.FromMinutes(15), 3 => TimeSpan.FromHours(1), _ => (TimeSpan?)null };
            Chart.Span = HopChart.Span = span;
            Chart.ResetZoom();
            Refresh();
        };
        HopChoice.SelectionChanged += (_, _) => Refresh();
        HopGrid.SelectionChanged += (_, _) =>
        {
            if (HopGrid.SelectedItem is HopRow { H.Ttl: > 0 } r && Hops.IndexOf(r) is var i and >= 0 && i < HopChoice.ItemCount) HopChoice.SelectedIndex = i;
        };
        var showAll = Ui.Button("Show all", () =>
        {
            Chart.ResetZoom();
            return Task.CompletedTask;
        });
        ToolTip.SetTip(showAll, "Mouse wheel zooms, dragging moves the range and double-click shows it all; both charts follow. The band under a line marks rounds without a reply.");
        var charts = new Grid { RowDefinitions = new RowDefinitions("Auto,*,*"), RowSpacing = Styling.Theme.TightGap };
        Place(charts, Ui.Row(Range, SnmpTargetForm.Pair("Hop", HopChoice), showAll, Readout), 0);
        Place(charts, Chart, 1);
        Place(charts, HopChart, 2);
        var trace = new Grid { RowDefinitions = { new RowDefinition(1, GridUnitType.Star) { MinHeight = 100 }, new RowDefinition(6, GridUnitType.Pixel), new RowDefinition(1.3, GridUnitType.Star) { MinHeight = 200 } } };
        trace.Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0);
        Place(trace, HopGrid, 0);
        Place(trace, new GridSplitter { ResizeDirection = GridResizeDirection.Rows, Background = Brushes.Transparent }, 1);
        Place(trace, charts, 2);

        // ---------------- route changes and alerts ----------------
        ChangeGrid = Ui.Grid(("Time", nameof(ChangeRow.Time), 150), ("Routes", nameof(ChangeRow.Routes), 70), ("Change", nameof(ChangeRow.Description), 0));
        ChangeGrid.ItemsSource = Changes;
        AutomationProperties.SetName(ChangeGrid, "Route changes");
        EpochGrid = Ui.Grid(("Route", nameof(EpochRow.Number), 60), ("From", nameof(EpochRow.From), 80), ("To", nameof(EpochRow.To), 80), ("Rounds", nameof(EpochRow.Rounds), 70),
            ("Path", nameof(EpochRow.Route), 0));
        EpochGrid.ItemsSource = Epochs;
        AutomationProperties.SetName(EpochGrid, "Routes");
        EpochHops = Ui.Grid(("Hop", nameof(HopRow.Hop), 64), ("Address", nameof(HopRow.Address), 140), ("Loss", nameof(HopRow.Loss), 68), ("Sent", nameof(HopRow.Sent), 64),
            ("Avg", nameof(HopRow.Average), 78), ("Best", nameof(HopRow.Best), 78), ("Worst", nameof(HopRow.Worst), 78), ("Note", nameof(HopRow.Note), 0));
        AutomationProperties.SetName(EpochHops, "Hops of the selected route");
        EpochGrid.SelectionChanged += (_, _) => EpochHops.ItemsSource = EpochGrid.SelectedItem is EpochRow e ? e.E.Hops.Select(h => new HopRow(h, "")).ToList() : null;
        AlertGrid = Ui.Grid(("Time", nameof(AlertRow.Time), 150), ("Target", nameof(AlertRow.Target), 150), ("Alert", nameof(AlertRow.Message), 0));
        AlertGrid.ItemsSource = Alerts;
        AutomationProperties.SetName(AlertGrid, "Alerts");
        var changes = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,*,Auto,*"), ColumnSpacing = Styling.Theme.SectionGap,
            RowSpacing = Styling.Theme.TightGap, Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0),
        };
        Place(changes, Heading("Route changes"), 0);
        Place(changes, ChangeGrid, 1);
        Place(changes, Heading("Routes (statistics are kept per route)"), 2);
        Place(changes, EpochGrid, 3);
        Place(changes, Heading("Hops of the selected route"), 0, 1);
        Place(changes, EpochHops, 1, 1);
        Place(changes, Heading("Alerts"), 2, 1);
        Place(changes, AlertGrid, 3, 1);

        // ---------------- history ----------------
        HistoryTarget = ToolKit.Combo("History target", Array.Empty<string>(), -1, 220);
        HistoryRange = ToolKit.Combo("History range", ["Last hour", "Last 24 hours", "Last 7 days", "Last 30 days"], 1, 160);
        HistoryNote = new TextBlock { TextWrapping = TextWrapping.Wrap };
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
        history.Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0);

        // ---------------- path MTU ----------------
        _mtuRunner = new ToolRunner(Status);
        MtuMaxSize = ToolKit.Number(Settings.MtuMaxSize, PathMtu.Minimum, PathMonitorSettings.MaxMtuSize, "Largest size to test in bytes", 110);
        MtuValue = new SelectableTextBlock { Text = "—", FontSize = Styling.Theme.TypeScale.Display, FontWeight = FontWeight.SemiBold };
        MtuKind = Ui.Banner("Not measured yet.", "info");
        MtuProbes = Fact();
        MtuPayload = Fact();
        MtuTested = Fact();
        MtuTarget = Fact();
        MtuResult = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
        var facts = new Form();
        facts.Add("Target", MtuTarget);
        facts.Add("Probes sent", MtuProbes);
        facts.Add("Ping payload", MtuPayload);
        facts.Add("Largest size tested", MtuTested);
        var mtuCard = Outlined(new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = Styling.Theme.PageMargin * 2,
            Children = { new StackPanel { Spacing = Styling.Theme.TightGap, MinWidth = 220, Children = { new TextBlock { Text = "Path MTU", Classes = { "label" } }, MtuValue, MtuKind } } },
        });
        Grid.SetColumn(facts.Grid, 1);
        ((Grid)mtuCard.Child!).Children.Add(facts.Grid);
        var mtuTab = new StackPanel
        {
            Spacing = Styling.Theme.SectionGap,
            Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0),
            Children =
            {
                Ui.Row(Ui.Button("Discover path MTU", DiscoverMtuAsync, accent: true), SnmpTargetForm.Pair("Largest size (bytes)", MtuMaxSize),
                    Ui.Explained("1,500 for Ethernet; 9,000 or 9,216 for jumbo frames.",
                        "Binary search with don't-fragment ICMP echo between 576 bytes and the largest size. 'Fragmentation needed' replies are evidence; large packets "
                        + "that vanish without one suggest a PMTU black hole. If the largest size is answered, the result is a lower bound: the path may carry more. "
                        + "IPv6 routers never fragment and this computer may fragment an IPv6 echo itself, so IPv6 is not measured.")),
                mtuCard,
                Heading("Evidence"),
                MtuResult,
            },
        };

        Tabs = new TabControl();
        Tabs.Items.Add(new TabItem { Header = "Trace", Content = trace });
        Tabs.Items.Add(new TabItem { Header = "Route changes & alerts", Content = changes });
        Tabs.Items.Add(new TabItem { Header = "History", Content = history });
        Tabs.Items.Add(new TabItem { Header = "Path MTU", Content = new ScrollViewer { Content = mtuTab } });
        Tabs.SelectionChanged += (_, _) =>
        {
            if (Tabs.SelectedIndex == HistoryTab) FillHistoryTargets();
        };

        var main = Ui.Layout(summary, Tabs, null);
        main.Margin = new Thickness(0);
        var body = new Grid
        {
            ColumnDefinitions =
            {
                new ColumnDefinition(_sidebarWidth, GridUnitType.Pixel) { MinWidth = 160, MaxWidth = 420 }, new ColumnDefinition(6, GridUnitType.Pixel),
                new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 480 },
            },
            Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0),
        };
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };
        Place(body, sidebar, 0, 0);
        Place(body, splitter, 0, 1);
        Place(body, main, 0, 2);
        SidebarToggle.IsCheckedChanged += (_, _) =>
        {
            var on = SidebarToggle.IsChecked == true;
            var column = body.ColumnDefinitions[0];
            if (!on) _sidebarWidth = Math.Max(160, column.ActualWidth);
            column.MinWidth = on ? 160 : 0;
            column.Width = new GridLength(on ? _sidebarWidth : 0);
            body.ColumnDefinitions[1].Width = new GridLength(on ? 6 : 0);
            sidebar.IsVisible = splitter.IsVisible = on;
        };

        var statusBorder = new Border { Padding = new Thickness(0, Styling.Theme.StatusGap, 0, 0), Child = Status };
        AutomationProperties.SetLiveSetting(Status, AutomationLiveSetting.Polite);
        Content = Ui.Layout(toolbar, body, statusBorder);
        ((Control)Content).Margin = Styling.Theme.Page;

        foreach (var t in Settings.Targets.Take(PathMonitorSettings.MaxTargets)) AddTarget(t);
        if (target is { Length: > 0 }) AddTarget(target); // selects an existing entry of the same name
        else Select(Targets.FirstOrDefault()?.Target);
        Status.Text = Targets.Count == 0 ? "Add a target, then Start. Nothing is sent until you start." : "Ready. Nothing is sent until you start.";

        _refresh = new DispatcherTimer(RefreshEvery, DispatcherPriority.Background, (_, _) => Render(force: false));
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

    public const int HistoryTab = 2;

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

    private static SelectableTextBlock Fact() => new() { Text = "—", VerticalAlignment = VerticalAlignment.Center };

    private static void Place(Grid grid, Control child, int row, int column = 0)
    {
        Grid.SetRow(child, row);
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
    }

    private static MenuItem Item(string header, Func<Task> run)
    {
        var m = new MenuItem { Header = header };
        m.Click += async (_, _) => await Ui.Guarded(run, ex => TopLevel.GetTopLevel(m) is Window { IsVisible: true } owner
            ? Dialogs.MessageAsync(owner, "Action failed", $"{header.TrimEnd('…')} failed: {ex.Message}", confirm: false)
            : Task.CompletedTask);
        return m;
    }

    private static Border Outlined(Control child)
    {
        var b = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(Styling.Theme.PageMargin, Styling.Theme.SectionGap), Child = child };
        b.Bind(Border.BorderBrushProperty, b.GetResourceObservable(Styling.Theme.Keys.Border));
        return b;
    }

    /// <summary>A summary card: caption, a large value and one line of detail; the explanation is the tooltip and help text.</summary>
    private static (Border Card, TextBlock Value, TextBlock Detail) Card(string caption, string help)
    {
        var value = new TextBlock { Text = "—", FontSize = Styling.Theme.TypeScale.Value, FontWeight = FontWeight.SemiBold };
        var detail = new TextBlock { Classes = { "hint" }, FontSize = Styling.Theme.TypeScale.Caption, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        var card = Outlined(new StackPanel { Children = { new TextBlock { Text = caption, Classes = { "label" }, FontSize = Styling.Theme.TypeScale.Caption }, value, detail } });
        card.Padding = new Thickness(Styling.Theme.ControlGap, Styling.Theme.TightGap);
        ToolTip.SetTip(card, help);
        AutomationProperties.SetName(card, caption);
        AutomationProperties.SetHelpText(card, help);
        return (card, value, detail);
    }

    // ---------------- state ----------------
    public PathMonitorSettings Settings { get; private set; }

    public ObservableCollection<TargetRow> Targets { get; } = [];

    public ObservableCollection<HopRow> Hops { get; } = [];

    public ObservableCollection<ChangeRow> Changes { get; } = [];

    public ObservableCollection<EpochRow> Epochs { get; } = [];

    public ObservableCollection<AlertRow> Alerts { get; } = [];

    public DataGrid TargetGrid { get; }

    public ToggleButton SidebarToggle { get; }

    public TextBox NewTarget { get; }

    public ComboBox IntervalBox { get; }

    public TextBlock Status { get; }

    public TextBlock Summary { get; }

    public TextBlock LatencyValue { get; }

    public TextBlock LatencyDetail { get; }

    public TextBlock LossValue { get; }

    public TextBlock LossDetail { get; }

    public TextBlock JitterValue { get; }

    public TextBlock JitterDetail { get; }

    public TextBlock SamplingValue { get; }

    public TextBlock SamplingDetail { get; }

    public TextBlock RouteValue { get; }

    public TextBlock RouteDetail { get; }

    public Border AlertBanner { get; }

    public DataGrid HopGrid { get; }

    public ComboBox Range { get; }

    public ComboBox HopChoice { get; }

    public TextBlock Readout { get; }

    public PathMonitorChart Chart { get; }

    public PathMonitorChart HopChart { get; }

    public DataGrid ChangeGrid { get; }

    public DataGrid EpochGrid { get; }

    public DataGrid EpochHops { get; }

    public DataGrid AlertGrid { get; }

    public ComboBox HistoryTarget { get; }

    public ComboBox HistoryRange { get; }

    public TextBlock HistoryNote { get; }

    public PathMonitorChart HistoryChart { get; }

    public DataGrid HistoryGrid { get; }

    public NumericUpDown MtuMaxSize { get; }

    public SelectableTextBlock MtuValue { get; }

    public Border MtuKind { get; }

    public SelectableTextBlock MtuTarget { get; }

    public SelectableTextBlock MtuProbes { get; }

    public SelectableTextBlock MtuPayload { get; }

    public SelectableTextBlock MtuTested { get; }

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

    /// <summary>The settings in use: the dialog's, the toolbar interval, the targets listed and the largest MTU size.</summary>
    public PathMonitorSettings CurrentSettings() => Settings with
    {
        Targets = [.. Targets.Select(r => r.Name)],
        MtuMaxSize = (int)(MtuMaxSize.Value ?? Settings.MtuMaxSize),
    };

    private void Save(PathMonitorSettings s) => _ = _vm.UpdateSettingsAsync(x => x with { Tools = x.Tools with { PathMonitor = s } });

    // ---------------- interval ----------------
    private void FillIntervals(int ms)
    {
        var presets = PathMonitorSettings.IntervalPresetsMs;
        var items = presets.Select(v => PathReports.Interval(v)).ToList();
        var i = presets.ToList().IndexOf(ms);
        if (i < 0)
        {
            items.Add(PathReports.Interval(ms) + " (custom)");
            i = items.Count - 1;
        }

        items.Add("Custom…");
        _fillingIntervals = true;
        if (!items.SequenceEqual(IntervalBox.ItemsSource?.Cast<string>() ?? [])) IntervalBox.ItemsSource = items; // an open list is not rebuilt for a preset
        IntervalBox.SelectedIndex = i;
        _fillingIntervals = false;
    }

    private async Task IntervalChosenAsync()
    {
        var i = IntervalBox.SelectedIndex;
        if (_fillingIntervals || i < 0) return;
        var presets = PathMonitorSettings.IntervalPresetsMs;
        if (i < presets.Count)
        {
            SetInterval(presets[i]);
            return;
        }

        if (i < IntervalBox.ItemCount - 1) return; // the custom interval already in use
        var text = await Dialogs.PromptAsync(this, "Custom interval", "Time between two rounds, in milliseconds (100 to 3,600,000):",
            Settings.IntervalMs.ToString(CultureInfo.CurrentCulture));
        if (text is not null)
        {
            if (int.TryParse(text.Trim(), NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var ms)
                && ms is >= PathMonitorSettings.MinIntervalMs and <= PathMonitorSettings.MaxIntervalMs)
            {
                SetInterval(ms);
            }
            else
            {
                Status.Text = "Enter an interval from 100 to 3,600,000 milliseconds.";
            }
        }

        FillIntervals(Settings.IntervalMs);
    }

    /// <summary>A new interval applies at once, also to targets being monitored (their next round).</summary>
    public void SetInterval(int ms)
    {
        Settings = Settings with { IntervalMs = Math.Clamp(ms, PathMonitorSettings.MinIntervalMs, PathMonitorSettings.MaxIntervalMs) };
        foreach (var r in Targets) r.Target.IntervalMs = Settings.IntervalMs;
        FillIntervals(Settings.IntervalMs);
        Save(CurrentSettings());
        Refresh();
    }

    private async Task OpenSettingsAsync()
    {
        if (await new PathMonitorSettingsWindow(Settings).ShowDialog<PathMonitorSettings?>(this) is not { } s) return;
        Settings = s with { IntervalMs = Settings.IntervalMs };
        Save(CurrentSettings());
        Status.Text = Targets.Any(r => r.Target.IsRunning)
            ? "Settings saved. Targets being monitored use them after Stop and Start (the interval applies at once)."
            : "Settings saved.";
    }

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
        Targets.Add(new TargetRow(t, t.State));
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
        Save(s);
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
        Status.Text = $"Monitoring {t.Name}: the destination every {PathReports.Interval(s.IntervalMs)}, the route every {PathReports.Interval(Math.Max(s.IntervalMs, s.RouteIntervalMs))}.";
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
    /// <summary>Redraws now (after a choice in the window, and in tests).</summary>
    public void Refresh() => Render(force: true);

    /// <summary>The timer's redraw skips the work when the target shown has no new round and nothing else changed.</summary>
    private void Render(bool force)
    {
        foreach (var r in Targets.ToList())
        {
            if (r.Target.StateChanged)
            {
                r.Target.StateChanged = false;
                var i = Targets.IndexOf(r);
                Targets[i] = r with { State = r.Target.State };
                if (r.Target == _current) TargetGrid.SelectedItem = Targets[i];
                force = true;
            }
        }

        var t = Selected;
        var shown = (t, t?.Version ?? -1);
        if (!force && shown == _shown) return;
        _shown = shown;
        var s = t?.Snapshot;
        if (s is null)
        {
            Hops.Clear();
            Changes.Clear();
            Epochs.Clear();
            Summary.Text = t is null ? "No target selected." : $"{t.Name}: {t.State}.";
            foreach (var v in new[] { LatencyValue, LossValue, JitterValue, RouteValue }) v.Text = "—";
            foreach (var d in new[] { LatencyDetail, LossDetail, JitterDetail, RouteDetail }) d.Text = "";
            ShowSampling(null, t);
            AlertBanner.IsVisible = false;
            Chart.Points = HopChart.Points = [];
            Chart.InvalidateVisual();
            HopChart.InvalidateVisual();
            return;
        }

        var e2e = s.EndToEnd;
        Summary.Text = $"{s.Target} ({s.Destination}) · {t!.State} · {(s.Protocol == PathProbeProtocol.Tcp ? $"TCP port {s.TcpPort}" : "ICMP")}"
                       + (s.LastRound is { } at ? $" · last round {at.ToLocalTime():HH:mm:ss}" : "");
        LatencyValue.Text = PathReports.Ms(e2e.AverageMs);
        LatencyDetail.Text = $"last {PathReports.Ms(e2e.LastMs)} · 95th {PathReports.Ms(e2e.P95Ms)}";
        LossValue.Text = e2e.Sent == 0 ? "—" : $"{e2e.LossPercent.ToString("0.#", CultureInfo.CurrentCulture)} %";
        LossDetail.Text = $"{e2e.Lost.ToString("N0", CultureInfo.CurrentCulture)} of {e2e.Sent.ToString("N0", CultureInfo.CurrentCulture)} lost";
        JitterValue.Text = PathReports.Ms(e2e.JitterMs);
        JitterDetail.Text = $"median {PathReports.Ms(e2e.MedianMs)}";
        RouteValue.Text = $"Route {s.Epoch.ToString(CultureInfo.CurrentCulture)}";
        RouteDetail.Text = $"{s.Hops.Count} {(s.Hops.Count == 1 ? "hop" : "hops")} · {s.Changes.Count} {(s.Changes.Count == 1 ? "change" : "changes")}";
        ShowSampling(s, t);
        var active = Alerts.Where(a => a.A.Target == s.Target).GroupBy(a => a.A.Kind).Select(g => g.First()).Where(a => a.A.Raised && a.A.Kind != "Route").ToList();
        AlertBanner.IsVisible = active.Count > 0;
        if (AlertBanner.Child is TextBlock banner) banner.Text = string.Join(" · ", active.Select(a => a.A.Message));

        var all = s.Hops.Append(e2e).ToList();
        var scale = Math.Max(1, all.Max(h => h.MaxMs ?? 0)); // at least 1 ms: sub-millisecond hops show as short bars, not as nothing
        Sync(Hops, [.. all.Select(h => new HopRow(h, h.Address is { } a ? HostName(a) ?? "" : "", scale))]);
        Sync(Changes, [.. s.Changes.Reverse().Select(c => new ChangeRow(c))]);
        var keepEpoch = (EpochGrid.SelectedItem as EpochRow)?.E.Number;
        Sync(Epochs, [.. s.Epochs.Reverse().Select(e => new EpochRow(e))]);
        if (keepEpoch is { } k) EpochGrid.SelectedItem = Epochs.FirstOrDefault(e => e.E.Number == k);

        var hopNames = s.Hops.Select(h => $"{h.Ttl}: {h.Address?.ToString() ?? "*"}").ToList();
        if (!hopNames.SequenceEqual(HopChoice.ItemsSource?.Cast<string>() ?? []))
        {
            var keep = HopChoice.SelectedIndex;
            HopChoice.ItemsSource = hopNames;
            HopChoice.SelectedIndex = hopNames.Count == 0 ? -1 : Math.Clamp(keep, 0, hopNames.Count - 1);
        }

        var ttl = s.Hops.ElementAtOrDefault(HopChoice.SelectedIndex)?.Ttl ?? 0;
        HopChart.Caption = ttl == 0 ? "" : "Hop " + HopChoice.SelectedItem;
        Chart.End = HopChart.End = s.LastRound;
        Chart.Points = [.. s.Timeline.Where(p => p.EndToEndRound).Select(p => (p.At, p.EndToEndMs))];
        HopChart.Points = ttl == 0 ? [] : [.. s.Timeline.Where(p => p.Traced).Select(p => (p.At, p.Hop(ttl)))];
        Chart.Marks = HopChart.Marks = [.. s.Changes.Select(c => c.At)];
        Chart.InvalidateVisual();
        HopChart.InvalidateVisual();
    }

    /// <summary>The interval asked for and the one measured; why they differ when the measured one is longer (D-144).</summary>
    private void ShowSampling(PathSnapshot? s, PathTarget? t)
    {
        var requested = Settings.IntervalMs;
        var measured = s?.MeasuredIntervalMs;
        SamplingValue.Text = t?.Loaded is not null && measured is { } m0 ? PathReports.Interval(m0) : PathReports.Interval(requested);
        if (t?.Loaded is not null)
        {
            SamplingDetail.Text = measured is null ? "saved session" : "measured in the saved session";
            return;
        }

        var why = PathSchedule.Limited(measured, requested, (t?.RunSettings ?? Settings).TimeoutMs); // the timeout of the run measured
        SamplingDetail.Text = measured is not { } m ? "not measured yet" : why is null ? $"measured {PathReports.Interval(m)}" : $"⚠ {why}";
        ToolTip.SetTip(SamplingDetail, why);
    }

    /// <summary>Replaces rows only where they differ, so selection and scrolling survive the refresh.</summary>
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
            Dispatcher.UIThread.Post(Refresh); // the name shows without waiting for the next round
        });
        return "…";
    }

    // ---------------- history ----------------
    private void FillHistoryTargets()
    {
        if (!Settings.KeepHistory && _history is null && !File.Exists(Path.Combine(_historyDirectory, PathHistoryStore.FileName)))
        {
            HistoryNote.Text = "History is off. Turn on Keep history in Settings; per-minute statistics are then stored on this computer.";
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

        var wait = TimeSpan.FromMilliseconds(Math.Max(1000, Settings.TimeoutMs));
        var largest = (int)(MtuMaxSize.Value ?? 1500);
        Settings = Settings with { MtuMaxSize = largest };
        Save(CurrentSettings());
        await _mtuRunner.RunAsync($"Discovering the path MTU to {t.Name}", async ct =>
        {
            var destination = t.Destination ?? await PathTarget.ResolveAsync(t.Name, ct);
            if (destination is null) return $"Host not found: '{t.Name}'. Check the name.";
            if (destination.AddressFamily != AddressFamily.InterNetwork) return "Path MTU discovery uses IPv4 don't-fragment pings: choose an IPv4 target.";
            var r = await PathMtu.DiscoverAsync((size, token) => PathProbes.MtuProbeAsync(destination, size, wait, token), largest, ct);
            await Dispatcher.UIThread.InvokeAsync(() => ShowMtu(destination, r));
            return r.Mtu is { } m ? $"Path MTU {(r.AtLeast ? "≥ " : "")}{m} bytes." : "Path MTU unknown.";
        });
    }

    /// <summary>The measured value, whether it is exact or a lower bound (in words, not colour alone), and how it was found.</summary>
    public void ShowMtu(IPAddress destination, PathMtuResult r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var n = (int v) => v.ToString("N0", CultureInfo.CurrentCulture) + " bytes";
        MtuValue.Text = r.Mtu is { } m ? (r.AtLeast ? "≥ " : "") + n(m) : "Unknown";
        var (state, text) = r.Exact ? ("success", "Exact: a larger packet was refused or lost.")
            : r.Mtu is not null ? ("info", "Lower bound: the largest size tested was answered. Test a larger size to find the limit.")
            : ("warning", "Not measured: no don't-fragment packet was answered.");
        foreach (var c in new[] { "success", "info", "warning" }) MtuKind.Classes.Remove(c);
        MtuKind.Classes.Add(state);
        if (MtuKind.Child is TextBlock kind) kind.Text = text;
        MtuTarget.Text = destination.ToString();
        MtuProbes.Text = r.Probes.ToString(CultureInfo.CurrentCulture);
        MtuPayload.Text = r.PayloadBytes is { } p ? n(p) + " (ICMP echo data)" : "—";
        MtuTested.Text = r.MaxTested > 0 ? n(r.MaxTested) : "—";
        MtuResult.Text = r.Evidence;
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
            if (new FileInfo(path).Length > PathReports.MaxSessionBytes) throw new FormatException($"The file is larger than {PathReports.MaxSessionBytes / (1024 * 1024)} MB.");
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

/// <summary>
/// A hop's latency in the hop table: the bar runs from the best to the worst round trip and the mark is the average, on one scale
/// for every row (the largest worst round trip shown), so the hop where latency grows stands out. The numbers are in the columns.
/// </summary>
internal sealed class LatencyBar : Styling.ThemedControl
{
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (DataContext is not PathMonitorWindow.HopRow { Scale: > 0 } row || row.H.MinMs is not { } best || row.H.MaxMs is not { } worst) return;
        var w = Bounds.Width;
        var h = Bounds.Height;
        double X(double ms) => Math.Clamp(ms / row.Scale, 0, 1) * w;
        context.FillRectangle(Brush(Styling.Theme.Keys.ChartSurface), new Rect(0, (h / 2) - 2, w, 4));
        context.FillRectangle(Tint(Styling.Theme.Keys.Series1, 0.45), new Rect(X(best), 2, Math.Max(2, X(worst) - X(best)), h - 4));
        if (row.H.AverageMs is { } avg) context.FillRectangle(Brush(Styling.Theme.Keys.Series1), new Rect(X(avg) - 1, 0, 2, h));
    }
}

/// <summary>Settings of the Network Path Monitor that are set once (D-144): probes, route tracing, alerts and history.</summary>
internal sealed class PathMonitorSettingsWindow : Window
{
    public PathMonitorSettingsWindow(PathMonitorSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        Title = "Network path settings";
        Width = 520;
        MinWidth = 460;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var protocol = ToolKit.Combo("End-to-end probe", ["ICMP echo", "TCP connection"], (int)s.Protocol, 170);
        var port = ToolKit.Number(s.TcpPort, 1, 65535, "TCP port", 110);
        var route = ToolKit.Number(s.RouteIntervalMs, PathMonitorSettings.MinIntervalMs, PathMonitorSettings.MaxIntervalMs, "Route trace interval in milliseconds", 130);
        var hops = ToolKit.Number(s.MaxHops, 1, 64, "Maximum hops", 110);
        var timeout = ToolKit.Number(s.TimeoutMs, 100, 10_000, "Timeout per probe in milliseconds", 110);
        var parallel = ToolKit.Number(s.Parallelism, 1, 32, "Parallel probes", 110);
        var loss = ToolKit.Number((decimal)s.Alerts.LossPercent, 0, 100, "Loss alert in percent", 110);
        var latency = ToolKit.Number((decimal)s.Alerts.LatencyMs, 0, 60_000, "Latency alert in milliseconds", 110);
        var window = ToolKit.Number(s.Alerts.Window, 1, 3600, "Alert window in rounds", 110);
        var routeAlert = new CheckBox { Content = "Alert on route changes", IsChecked = s.Alerts.RouteChange };
        var keep = new CheckBox { Content = "Keep history (per-minute statistics in a local database)", IsChecked = s.KeepHistory };
        var retention = ToolKit.Number(s.RetentionDays, 1, 3650, "History retention in days", 110);
        port.IsEnabled = protocol.SelectedIndex == 1;
        protocol.SelectionChanged += (_, _) => port.IsEnabled = protocol.SelectedIndex == 1;
        retention.IsEnabled = keep.IsChecked == true;
        keep.IsCheckedChanged += (_, _) => retention.IsEnabled = keep.IsChecked == true;

        var form = new Form();
        form.Add("End-to-end probe", protocol);
        form.Add("TCP port", port);
        form.Add("Trace the route every (ms)", route);
        form.Add("Maximum hops", hops);
        form.Add("Timeout per probe (ms)", timeout);
        form.Add("Parallel probes", parallel);
        form.Full(Ui.Explained("Hops are always found with ICMP; a TCP probe measures the connection time to the port.",
            "Hops are found with ICMP echo and an increasing TTL (IPv4) or hop limit (IPv6). TCP or UDP hop discovery needs raw sockets, which IPMaster does not "
            + "use. The TCP probe opens and closes a connection to the port: accepted or refused, the destination answered. Windows retries a refused "
            + "connection for about 2 seconds, so keep the timeout above that for closed ports. With an interval shorter than the route trace interval, the "
            + "rounds in between probe only the destination, and the trace runs beside them."));
        form.Full(new TextBlock { Text = "Alerts", Classes = { "section" } });
        form.Add("Loss alert (%)", loss);
        form.Add("Latency alert (ms, 0 = off)", latency);
        form.Add("Over rounds", window);
        form.Full(routeAlert);
        form.Full(new TextBlock { Text = "History", Classes = { "section" } });
        form.Full(keep);
        form.Add("Keep for (days)", retention);

        Errors = new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var ok = new Button { Content = "OK", IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) =>
        {
            var result = s with
            {
                Protocol = (PathProbeProtocol)Math.Clamp(protocol.SelectedIndex, 0, 1),
                TcpPort = (int)(port.Value ?? 443),
                RouteIntervalMs = (int)(route.Value ?? 1000),
                MaxHops = (int)(hops.Value ?? 30),
                TimeoutMs = (int)(timeout.Value ?? 1000),
                Parallelism = (int)(parallel.Value ?? 8),
                KeepHistory = keep.IsChecked == true,
                RetentionDays = (int)(retention.Value ?? 30),
                Alerts = new PathAlertSettings
                {
                    LossPercent = (double)(loss.Value ?? 0), LatencyMs = (double)(latency.Value ?? 0), Window = (int)(window.Value ?? 20), RouteChange = routeAlert.IsChecked == true,
                },
            };
            var errors = result.Validate();
            Errors.Text = string.Join(" ", errors);
            Errors.IsVisible = errors.Count > 0;
            if (errors.Count == 0) Close(result);
        };
        cancel.Click += (_, _) => Close(null);
        var buttons = Ui.Row(ok, cancel);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new StackPanel { Margin = Styling.Theme.Page, Spacing = Styling.Theme.SectionGap, Children = { form.Grid, Errors, buttons } };
    }

    public TextBlock Errors { get; }
}

/// <summary>One monitored destination: its loop, monitor, alerts and history writer. The loop is the only thing that probes.</summary>
internal sealed class PathTarget(string name, PathMonitorWindow window) : IDisposable
{
    private CancellationTokenSource? _cts;
    private PathMonitor? _monitor;
    private int _intervalMs = 1000;
    private long _version;
    private CancellationTokenSource? _wake; // cancelled by a new interval: the wait for the next round starts over with it

    public string Name { get; } = name;

    public IPAddress? Destination { get; private set; }

    public PathSnapshot? Loaded { get; private set; }

    /// <summary>Probing and not asked to stop; a Start right after Stop begins a new run while the old one winds down.</summary>
    public bool IsRunning => _cts is { IsCancellationRequested: false };

    /// <summary>The current loop (completed when idle); the window waits for it on exit so the last history minute is written.</summary>
    public Task Running { get; private set; } = Task.CompletedTask;

    /// <summary>Time between two rounds; a change applies from the next round.</summary>
    public int IntervalMs
    {
        get => Volatile.Read(ref _intervalMs);
        set
        {
            Volatile.Write(ref _intervalMs, Math.Clamp(value, PathMonitorSettings.MinIntervalMs, PathMonitorSettings.MaxIntervalMs));
            try
            {
                Volatile.Read(ref _wake)?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // the wait already ended
            }
        }
    }

    /// <summary>The settings of the current or last run (the sampling card explains with its timeout).</summary>
    public PathMonitorSettings? RunSettings { get; private set; }

    /// <summary>Counts the rounds recorded and the sessions loaded: the window redraws only when it moved.</summary>
    public long Version => Interlocked.Read(ref _version);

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
        IntervalMs = s.IntervalMs;
        RunSettings = s;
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

    /// <summary>
    /// The probe loop (D-144): rounds start on a fixed cadence (<see cref="PathSchedule.Next"/>), never overlapping and without a burst
    /// after a slow round. With a route trace interval longer than the interval, rounds probe only the destination and one trace at a
    /// time runs beside them (its hops only), so silent routers waiting for their timeout never delay the end-to-end cadence.
    /// </summary>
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
        Interlocked.Increment(ref _version);
        var alerts = new PathAlertState();
        var minutes = history is null ? null : new PathMinuteAggregator(Name);
        var written = 1; // the last epoch whose change is stored
        var gate = new object(); // a trace and a round can end together: one records at a time
        var last = DateTimeOffset.MinValue;
        void Record(PathRound round)
        {
            lock (gate)
            {
                if (round.At < last) round = round with { At = last }; // keeps the timeline and the minutes in time order
                last = round.At;
                monitor.Add(round);
                var raised = alerts.Evaluate(monitor, s.Alerts, DateTimeOffset.UtcNow);
                if (raised.Count > 0) window.Report(this, raised);
                if (minutes is not null) Write(history!, minutes.Add(round), monitor, ref written);
            }

            Interlocked.Increment(ref _version);
        }

        State = "● monitoring";
        var request = new PathProbeRequest(destination, s.MaxHops, TimeSpan.FromMilliseconds(s.TimeoutMs), s.Protocol, s.TcpPort, s.Parallelism);
        var routeEvery = TimeSpan.FromMilliseconds(s.RouteIntervalMs);
        var trace = Task.CompletedTask;
        using var traceCts = CancellationTokenSource.CreateLinkedTokenSource(ct); // also ends a trace when the run fails
        DateTimeOffset? lastTrace = null;
        var due = DateTimeOffset.UtcNow;
        var started = due;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var wait = due - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Volatile.Write(ref _wake, wake);
                    try
                    {
                        await Task.Delay(wait, wake.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        due = started + TimeSpan.FromMilliseconds(IntervalMs); // a new interval: due from the last round's start, now if already past
                        continue;
                    }
                    finally
                    {
                        Volatile.Write(ref _wake, null);
                    }
                }

                var interval = TimeSpan.FromMilliseconds(IntervalMs);
                var now = DateTimeOffset.UtcNow;
                started = now;
                if (routeEvery <= interval)
                {
                    await trace; // left from a shorter interval: one trace at a time
                    var round = await prober.ProbeAsync(request, ct); // the trace measures the destination too
                    if (ct.IsCancellationRequested) break;
                    Record(round);
                }
                else
                {
                    if (trace.IsCompleted)
                    {
                        await trace; // a trace that failed ends the run, as a failed round does
                        if (PathSchedule.TraceDue(lastTrace, now, routeEvery, interval))
                        {
                            lastTrace = now;
                            trace = Task.Run(async () =>
                            {
                                var hops = await prober.ProbeAsync(request with { EndToEnd = false }, traceCts.Token);
                                if (!traceCts.IsCancellationRequested) Record(hops with { At = DateTimeOffset.UtcNow }); // stamped when its last hop answered
                            }, CancellationToken.None);
                        }
                    }

                    var round = await prober.ProbeAsync(request with { TraceHops = false }, ct);
                    if (ct.IsCancellationRequested) break;
                    Record(round);
                }

                due = PathSchedule.Next(due, DateTimeOffset.UtcNow, TimeSpan.FromMilliseconds(IntervalMs));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            await traceCts.CancelAsync(); // a failed run does not wait out a trace's timeouts
            await Task.WhenAny(trace); // never throws: a trace's own error must not replace the run's
            _ = trace.Exception; // observed
            if (minutes is not null)
            {
                lock (gate) Write(history!, minutes.Flush(), monitor, ref written);
            }
        }
    }

    /// <summary>Stores finished minutes and new route changes; a round that finished neither writes nothing (D-144).</summary>
    private void Write(PathHistoryStore history, IReadOnlyList<PathMinute> done, PathMonitor monitor, ref int written)
    {
        var changes = monitor.ChangesAfter(written); // by epoch: the list is capped, so a count would stop moving
        if (done.Count == 0 && changes.Count == 0) return;
        try
        {
            history.Write(done, changes, Name);
            written = monitor.CurrentRoute;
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
        Interlocked.Increment(ref _version);
        State = "saved session";
    }

    public void Dispose() => Stop();
}
