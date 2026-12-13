using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;

namespace IPMaster.Desktop.Views;

/// <summary>
/// DNS Tools → Benchmark (D-148): one toolbar, the resolver table with latency bars on one shared scale, an optional details panel
/// and a footer with progress. Nothing is sent until Start; closing the window stops the run (the tab is disposed).
/// </summary>
internal sealed class DnsBenchmarkView : UserControl, IDisposable
{
    private readonly DnsBenchmarkViewModel _vm;
    private static readonly string[] TextKeys = ["resolver", "address", "protocol", "p95", "success", "status"];
    private readonly Dictionary<string, (DataGridColumn Column, string Header)> _sortable = [];

    public DnsBenchmarkView(DnsBenchmarkViewModel vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        _vm = vm;
        Status = ToolKit.StatusLine();

        // ---------------- table ----------------
        Grid = Ui.Grid(("Resolver", nameof(DnsBenchRow.Title), 140), ("Address", nameof(DnsBenchRow.Address), 150), ("Protocol", nameof(DnsBenchRow.Protocol), 80),
            ("95th (ms)", nameof(DnsBenchRow.P95Text), 84), ("Success", nameof(DnsBenchRow.SuccessText), 80), ("Status", nameof(DnsBenchRow.Status), 0));
        foreach (var (at, width) in new[] { (2, 96.0), (3, 96.0), (4, 92.0) }) (Grid.Columns[at].Width, Grid.Columns[at].MinWidth) = (new DataGridLength(width), width); // short headers: no room for the helper's generous minimum
        Grid.Columns[^1].MinWidth = 150; // the status fills the rest; a long endpoint is complete in the details
        AutomationProperties.SetName(Grid, "Resolvers");
        Grid.ItemsSource = vm.Rows;
        foreach (var (column, key) in Grid.Columns.Zip(TextKeys)) Sortable(column, key);
        Grid.Columns.Insert(3, BarColumn("Repeated (ms)", "repeated", nameof(DnsBenchRow.RepeatedMs), nameof(DnsBenchRow.RepeatedText)));
        Grid.Columns.Insert(4, BarColumn("Lookup (ms)", "lookup", nameof(DnsBenchRow.LookupMs), nameof(DnsBenchRow.LookupText)));
        Grid.Columns.Insert(0, new DataGridTemplateColumn
        {
            Header = "", Width = new DataGridLength(36), CanUserSort = false, CanUserResize = false,
            CellTemplate = new FuncDataTemplate<DnsBenchRow>((row, _) =>
            {
                var box = new CheckBox { [!CheckBox.IsCheckedProperty] = new Binding(nameof(DnsBenchRow.Enabled)) { Mode = BindingMode.TwoWay }, HorizontalAlignment = HorizontalAlignment.Center };
                box.Bind(IsEnabledProperty, new Binding(nameof(DnsBenchmarkViewModel.IsRunning)) { Source = vm, Converter = Avalonia.Data.Converters.BoolConverters.Not });
                AutomationProperties.SetName(box, "Test this resolver");
                return box;
            }),
        });
        Grid.Sorting += (_, e) =>
        {
            e.Handled = true; // the view model sorts, so the order holds while values change during a run
            if (e.Column.Tag is not string key) return;
            Keep(() => vm.SortBy(key));
            Headers();
        };
        Grid.KeyDown += (_, e) =>
        {
            if (vm.IsRunning || Selected().Count == 0) return;
            if (e.Key == Key.Space)
            {
                var on = Selected().Any(r => !r.Enabled);
                foreach (var r in Selected()) r.Enabled = on;
                e.Handled = true;
            }
            else if (e.Key == Key.Delete)
            {
                vm.Remove(Selected());
                e.Handled = true;
            }
        };
        ToolTip.SetTip(Grid, "Space turns the selected resolvers on or off; Delete removes them.");
        Headers();

        // ---------------- details (optional) ----------------
        Details = ToolKit.ReportBox("Details of the selected resolver");
        Details.Height = 150;
        Details.Margin = new Thickness(0, Styling.Theme.TightGap, 0, 0);
        DetailsToggle = new Avalonia.Controls.Primitives.ToggleButton { Content = "Details", IsChecked = false };
        AutomationProperties.SetName(DetailsToggle, "Show details of the selected resolver");
        ToolTip.SetTip(DetailsToggle, "Negative-answer and set-up times, counts, minimum, maximum and the last error of the selected resolver.");
        Details.IsVisible = false;
        DetailsToggle.IsCheckedChanged += (_, _) =>
        {
            Details.IsVisible = DetailsToggle.IsChecked == true;
            ShowDetails();
        };
        Grid.SelectionChanged += (_, _) => ShowDetails();

        // ---------------- toolbar ----------------
        StartButton = Ui.Button("Start", vm.StartAsync, accent: true);
        StopButton = Ui.Button("Stop", () =>
        {
            vm.Stop();
            return Task.CompletedTask;
        });
        ToolTip.SetTip(StartButton, "Sends the queries now. Nothing is sent before you start, and the system's DNS settings are never changed.");
        var presets = new MenuItem { Header = "Add public resolvers" };
        foreach (var (group, list) in DnsBenchmark.Presets) presets.Items.Add(Item(group, () => Report(vm.AddResolvers(list), group)));
        ResolversButton = new Button
        {
            Content = "Resolvers ▾",
            Flyout = new MenuFlyout
            {
                Items =
                {
                    Item("Add resolver…", AddResolverAsync),
                    presets,
                    Item("Detect system resolvers", () =>
                    {
                        vm.DetectSystem();
                        Status.Text = "System resolvers detected.";
                        return Task.CompletedTask;
                    }),
                    new Separator(),
                    Item("Pin or unpin selected", () => Selection(vm.TogglePin)),
                    Item("Remove selected", () => Selection(vm.Remove)),
                    new Separator(),
                    Item("Import list…", ImportAsync),
                    Item("Export list…", () => ToolKit.SaveTextAsync(this, vm.ExportList(), "dns-resolvers.txt")),
                    Item("Restore default list", () =>
                    {
                        vm.RestoreDefaults();
                        return Task.CompletedTask;
                    }),
                },
            },
        };
        AutomationProperties.SetName(ResolversButton, "Resolvers");
        ProfileButton = Ui.Button("Test profile…", OpenSettingsAsync);
        ToolTip.SetTip(ProfileButton, "Quick, standard or thorough; rounds, timeout, query rate, protocols and the names that are asked.");
        ExportButton = new Button
        {
            Content = "Export ▾",
            Flyout = new MenuFlyout
            {
                Items =
                {
                    Item("Export CSV…", () => ToolKit.SaveTextAsync(this, vm.Csv(), $"dns-benchmark-{DateTime.Now:yyyyMMdd-HHmmss}.csv")),
                    Item("Export JSON…", () => ToolKit.SaveTextAsync(this, vm.Json(), $"dns-benchmark-{DateTime.Now:yyyyMMdd-HHmmss}.json")),
                },
            },
        };
        AutomationProperties.SetName(ExportButton, "Export");
        var spacer = new Control { Width = Styling.Theme.SectionGap };
        var toolbar = Ui.Row(StartButton, StopButton, ResolversButton, ProfileButton, ExportButton, spacer, DetailsToggle);

        // ---------------- footer ----------------
        Bar = new ProgressBar { Minimum = 0, Maximum = 100, Width = 160, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(Bar, "Benchmark progress");
        FooterText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Status.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(Status, AutomationLiveSetting.Polite);
        var footerRow = new DockPanel { Children = { Bar, FooterText } };
        DockPanel.SetDock(Bar, Dock.Left);
        FooterText.Margin = new Thickness(Styling.Theme.ControlGap, 0, 0, 0);
        var footer = new StackPanel { Spacing = Styling.Theme.TightGap, Children = { footerRow, Status } };

        var center = new DockPanel();
        DockPanel.SetDock(Details, Dock.Bottom);
        center.Children.Add(Details);
        center.Children.Add(Grid);
        Content = Ui.Layout(toolbar, center, footer);

        vm.PropertyChanged += OnVmChanged;
        vm.Rows.CollectionChanged += (_, _) => ShowDetails();
        Sync();
    }

    public DataGrid Grid { get; }

    public TextBox Details { get; }

    public Avalonia.Controls.Primitives.ToggleButton DetailsToggle { get; }

    public Button StartButton { get; }

    public Button StopButton { get; }

    public Button ResolversButton { get; }

    public Button ProfileButton { get; }

    public Button ExportButton { get; }

    public ProgressBar Bar { get; }

    public TextBlock FooterText { get; }

    public TextBlock Status { get; }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DnsBenchmarkViewModel.IsRunning) or nameof(DnsBenchmarkViewModel.Footer) or nameof(DnsBenchmarkViewModel.Progress)
            or nameof(DnsBenchmarkViewModel.Status) or nameof(DnsBenchmarkViewModel.Last))
            Sync();
        if (e.PropertyName == nameof(DnsBenchmarkViewModel.IsRunning) && !_vm.IsRunning) Headers(); // sorted on completion
        if (e.PropertyName == nameof(DnsBenchmarkViewModel.Last) && Details.IsVisible) ShowDetails();
    }

    private void Sync()
    {
        StartButton.IsEnabled = !_vm.IsRunning;
        StopButton.IsEnabled = _vm.IsRunning;
        ResolversButton.IsEnabled = ProfileButton.IsEnabled = !_vm.IsRunning;
        ExportButton.IsEnabled = !_vm.IsRunning && _vm.Last is not null;
        Bar.Value = _vm.Progress;
        Bar.IsVisible = _vm.IsRunning || _vm.Last is not null;
        FooterText.Text = _vm.Footer;
        Status.Text = _vm.Status;
        Status.IsVisible = _vm.Status.Length > 0;
    }

    private void ShowDetails()
    {
        if (!Details.IsVisible) return;
        Details.Text = Grid.SelectedItem is DnsBenchRow row ? _vm.Details(row) : "Select a resolver.";
    }

    private List<DnsBenchRow> Selected() => [.. Grid.SelectedItems.OfType<DnsBenchRow>()];

    private Task Selection(Action<IEnumerable<DnsBenchRow>> act)
    {
        var rows = Selected();
        if (rows.Count == 0) Status.Text = "Select one or more resolvers first.";
        else Keep(() => act(rows));
        Status.IsVisible = Status.Text?.Length > 0;
        return Task.CompletedTask;
    }

    /// <summary>Runs a reorder and restores the selection (a moved row is the same object).</summary>
    private void Keep(Action reorder)
    {
        var selected = Selected();
        reorder();
        Grid.SelectedItems.Clear();
        foreach (var r in selected.Where(_vm.Rows.Contains)) Grid.SelectedItems.Add(r);
        if (selected.FirstOrDefault(_vm.Rows.Contains) is { } first) Grid.ScrollIntoView(first, null);
    }

    private Task Report(int added, string what)
    {
        Status.Text = added == 0 ? $"{what}: already in the list." : $"{what}: {added} added.";
        Status.IsVisible = true;
        return Task.CompletedTask;
    }

    private void Sortable(DataGridColumn column, string key)
    {
        column.Tag = key;
        _sortable[key] = (column, (string)column.Header!);
    }

    /// <summary>The sort column shows ▲ or ▼ in its header (the view model owns the order).</summary>
    private void Headers()
    {
        foreach (var (key, (column, header)) in _sortable) column.Header = key == _vm.SortKey ? header + (_vm.SortDescending ? " ▼" : " ▲") : header;
    }

    private DataGridTemplateColumn BarColumn(string header, string key, string value, string text)
    {
        var column = new DataGridTemplateColumn
        {
            Header = header, Width = new DataGridLength(140), MinWidth = 120, CanUserSort = true, SortMemberPath = value,
            CellTemplate = new FuncDataTemplate<DnsBenchRow>((_, _) =>
            {
                var bar = new BenchBar { Height = 10, VerticalAlignment = VerticalAlignment.Center, [!BenchBar.ValueProperty] = new Binding(value), [!BenchBar.ScaleProperty] = new Binding(nameof(DnsBenchRow.Scale)) };
                var number = new TextBlock { [!TextBlock.TextProperty] = new Binding(text), MinWidth = 48, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(Styling.Theme.TightGap, 0, 0, 0) };
                var cell = new DockPanel { Margin = new Thickness(Styling.Theme.TightGap, 0), Children = { number, bar } };
                DockPanel.SetDock(number, Dock.Right);
                return cell;
            }),
        };
        Sortable(column, key);
        return column;
    }

    private static MenuItem Item(string header, Func<Task> action)
    {
        var m = new MenuItem { Header = header };
        m.Click += async (_, _) => await Ui.Guarded(action, _ => Task.CompletedTask);
        return m;
    }

    private async Task AddResolverAsync()
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        if (await new DnsResolverWindow().ShowDialog<DnsBenchResolver?>(owner) is { } r) await Report(_vm.AddResolvers([r]), r.Endpoint);
    }

    private async Task ImportAsync()
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import resolvers", AllowMultiple = false });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        if (new FileInfo(path).Length > 1024 * 1024)
        {
            Status.Text = "The file is larger than 1 MB.";
            Status.IsVisible = true;
            return;
        }

        Status.Text = _vm.Import(await File.ReadAllTextAsync(path));
        Status.IsVisible = true;
    }

    private async Task OpenSettingsAsync()
    {
        if (TopLevel.GetTopLevel(this) is Window owner && await new DnsBenchmarkSettingsWindow(_vm.Settings).ShowDialog<DnsBenchmarkSettings?>(owner) is { } s) _vm.UpdateSettings(s);
    }

    /// <summary>The tool window closed: the run is cancelled; its sockets and connections are released by the runner.</summary>
    public void Dispose()
    {
        _vm.PropertyChanged -= OnVmChanged;
        _vm.Dispose();
    }
}

/// <summary>A latency bar on the scale every row shares (the number is beside it, so the bar never carries the value alone).</summary>
internal sealed class BenchBar : Styling.ThemedControl
{
    public static readonly StyledProperty<double?> ValueProperty = AvaloniaProperty.Register<BenchBar, double?>(nameof(Value));
    public static readonly StyledProperty<double> ScaleProperty = AvaloniaProperty.Register<BenchBar, double>(nameof(Scale));

    static BenchBar() => AffectsRender<BenchBar>(ValueProperty, ScaleProperty);

    public double? Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public double Scale { get => GetValue(ScaleProperty); set => SetValue(ScaleProperty, value); }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        context.FillRectangle(Brush(Styling.Theme.Keys.ChartSurface), new Rect(0, 0, w, h));
        if (Value is not { } v || Scale <= 0) return;
        context.FillRectangle(Brush(Styling.Theme.Keys.Series1), new Rect(0, 0, Math.Max(2, Math.Clamp(v / Scale, 0, 1) * w), h));
    }
}

/// <summary>Adds one resolver: protocol, address, port and, for DoT and DoH, the TLS name (D-148).</summary>
internal sealed class DnsResolverWindow : Window
{
    public DnsResolverWindow()
    {
        Title = "Add resolver";
        Width = 480;
        MinWidth = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Protocol = ToolKit.Combo("Protocol", ["UDP (TCP after a truncated reply)", "TCP", "DNS over TLS (DoT)", "DNS over HTTPS (DoH)"], 0, 260);
        Address = ToolKit.Text("Address", "IPv4 or IPv6 address", 260);
        Port = ToolKit.Number(0, 0, 65535, "Port", 110);
        ToolTip.SetTip(Port, "0 uses the protocol's port: 53, 853 for DoT, 443 for DoH.");
        TlsName = ToolKit.Text("TLS name", "dns.example.net or https://dns.example.net/dns-query", 260);
        ToolTip.SetTip(TlsName, "The name the resolver's certificate is issued for. For DoH a URL may be pasted; its path is used.");
        var name = ToolKit.Text("Name", "optional", 260);
        var lookUp = Ui.Button("Look up address", LookUpAsync);
        ToolTip.SetTip(lookUp, "Finds the address of the TLS name with this computer's resolver, once, now. The benchmark then connects to that address.");
        Errors = new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var form = new Form();
        form.Add("Protocol", Protocol);
        form.Add("TLS name", TlsName);
        form.Add("Address", Ui.Row(Address, lookUp));
        form.Add("Port", Port);
        form.Add("Name", name);
        void Encrypted() => TlsName.IsEnabled = lookUp.IsEnabled = Protocol.SelectedIndex >= 2;
        Protocol.SelectionChanged += (_, _) => Encrypted();
        Encrypted();
        var ok = new Button { Content = "Add", IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) =>
        {
            var r = Build();
            r.Name = name.Text?.Trim() ?? "";
            var errors = r.Validate();
            Errors.Text = string.Join(" ", errors);
            Errors.IsVisible = errors.Count > 0;
            if (errors.Count == 0) Close(r);
        };
        cancel.Click += (_, _) => Close(null);
        var buttons = Ui.Row(ok, cancel);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        Content = new StackPanel { Margin = Styling.Theme.Page, Spacing = Styling.Theme.SectionGap, Children = { form.Grid, Errors, buttons } };
    }

    public ComboBox Protocol { get; }

    public TextBox Address { get; }

    public NumericUpDown Port { get; }

    public TextBox TlsName { get; }

    public TextBlock Errors { get; }

    internal DnsBenchResolver Build()
    {
        var protocol = (DnsBenchProtocol)Math.Clamp(Protocol.SelectedIndex, 0, 3);
        var (list, _) = DnsBenchmark.ParseList($"{protocol} {Address.Text?.Trim()} {(protocol >= DnsBenchProtocol.Tls ? TlsName.Text?.Trim() : "")}");
        var r = list.FirstOrDefault() ?? new DnsBenchResolver { Protocol = protocol, Address = Address.Text?.Trim() ?? "", TlsName = TlsName.Text?.Trim() ?? "" };
        if (Port.Value is { } p && p > 0) r.Port = (int)p;
        return r;
    }

    private async Task LookUpAsync()
    {
        var host = Build().TlsName;
        if (Uri.CheckHostName(host) != UriHostNameType.Dns)
        {
            Errors.Text = "Enter the TLS name first.";
            Errors.IsVisible = true;
            return;
        }

        var (addresses, detail, _) = await IPMaster.Infrastructure.Tools.DnsClient.OsResolveAsync(host, TimeSpan.FromSeconds(5), CancellationToken.None);
        var pick = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
        Errors.Text = pick is null ? $"{host} was not found ({detail})." : "";
        Errors.IsVisible = pick is null;
        if (pick is not null) Address.Text = pick.ToString();
    }
}

/// <summary>Test profile and the run's limits and names (D-148). A profile fills in the numbers; changing one makes it Custom.</summary>
internal sealed class DnsBenchmarkSettingsWindow : Window
{
    public DnsBenchmarkSettingsWindow(DnsBenchmarkSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);
        Title = "DNS benchmark settings";
        Width = 540;
        MinWidth = 480;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Profile = ToolKit.Combo("Test profile", ["Quick", "Standard", "Thorough", "Custom"], (int)s.Profile, 160);
        Rounds = ToolKit.Number(s.Rounds, 1, 500, "Rounds", 110);
        ToolTip.SetTip(Rounds, "Each round asks every resolver the repeated name, one lookup name and one random name, in a random order.");
        var timeout = ToolKit.Number(s.TimeoutMs, 100, 10_000, "Timeout per query in milliseconds", 110);
        var rate = ToolKit.Number(s.QueriesPerSecond, 1, 200, "Queries per second", 110);
        ToolTip.SetTip(rate, "All resolvers together, CNAME follow-ups included. The wait for a send slot is never part of a measured time.");
        var concurrency = ToolKit.Number(s.Concurrency, 1, 16, "Resolvers at once", 110);
        var type = ToolKit.Combo("Query type", ["A", "AAAA"], s.QueryType == (int)DnsType.AAAA ? 1 : 0, 110);
        var udp = new CheckBox { Content = "UDP", IsChecked = s.Udp };
        var tcp = new CheckBox { Content = "TCP", IsChecked = s.Tcp };
        var tls = new CheckBox { Content = "DoT", IsChecked = s.Tls };
        var https = new CheckBox { Content = "DoH", IsChecked = s.Https };
        var v4 = new CheckBox { Content = "IPv4", IsChecked = s.Ipv4 };
        var v6 = new CheckBox { Content = "IPv6", IsChecked = s.Ipv6 };
        var repeated = ToolKit.Text("Repeated query name", "www.example.com", 260, s.RepeatedName);
        var negative = ToolKit.Text("Negative test domain", "example.com", 260, s.NegativeDomain);
        ToolTip.SetTip(negative, "Random names under this domain should not exist: the right answer is NXDOMAIN. A resolver that returns addresses instead is marked.");
        var domains = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Height = 110, Text = string.Join('\n', s.Domains), Classes = { Styling.Theme.Classes.Mono } };
        AutomationProperties.SetName(domains, "Lookup names, one per line");
        var seed = ToolKit.Number(s.Seed, 0, int.MaxValue, "Order seed", 130);
        ToolTip.SetTip(seed, "0 picks a new random order for every run; the seed used is in the footer and the exports, so a run can be repeated.");

        var numbers = new[] { Rounds, timeout, rate, concurrency };
        var applying = false;
        Profile.SelectionChanged += (_, _) =>
        {
            if (applying || Profile.SelectedIndex is < 0 or 3) return;
            var p = s.WithProfile((DnsBenchProfile)Profile.SelectedIndex);
            applying = true;
            (Rounds.Value, timeout.Value, rate.Value, concurrency.Value) = (p.Rounds, p.TimeoutMs, p.QueriesPerSecond, p.Concurrency);
            applying = false;
        };
        foreach (var n in numbers)
        {
            n.ValueChanged += (_, _) =>
            {
                if (!applying) Profile.SelectedIndex = (int)DnsBenchProfile.Custom;
            };
        }

        var form = new Form();
        form.Add("Test profile", Profile);
        form.Add("Rounds", Rounds);
        form.Add("Timeout (ms)", timeout);
        form.Add("Queries per second", rate);
        form.Add("Resolvers at once", concurrency);
        form.Add("Query type", type);
        form.Add("Protocols", Ui.Row(udp, tcp, tls, https));
        form.Add("Addresses", Ui.Row(v4, v6));
        form.Add("Repeated query name", repeated);
        form.Add("Negative test domain", negative);
        form.Add("Lookup names", domains);
        form.Add("Order seed", seed);
        form.Full(Ui.Explained("One attempt per query; a truncated UDP reply is asked again over TCP and recorded.",
            "Every query is sent once, straight to the resolver, and timed from the first byte sent to the last received. Retries would hide loss, so "
            + "there are none; a reply truncated over UDP is asked again over TCP, timed and counted. A warm-up query per resolver is not counted. "
            + "Encrypted resolvers keep one connection; the query that opens it is a set-up time, shown in the details."));

        Errors = new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var ok = new Button { Content = "OK", IsDefault = true, Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        ok.Click += (_, _) =>
        {
            var result = s with
            {
                Profile = (DnsBenchProfile)Math.Clamp(Profile.SelectedIndex, 0, 3),
                Rounds = (int)(Rounds.Value ?? 20),
                TimeoutMs = (int)(timeout.Value ?? 2000),
                QueriesPerSecond = (int)(rate.Value ?? 25),
                Concurrency = (int)(concurrency.Value ?? 4),
                QueryType = type.SelectedIndex == 1 ? (int)DnsType.AAAA : (int)DnsType.A,
                Udp = udp.IsChecked == true,
                Tcp = tcp.IsChecked == true,
                Tls = tls.IsChecked == true,
                Https = https.IsChecked == true,
                Ipv4 = v4.IsChecked == true,
                Ipv6 = v6.IsChecked == true,
                RepeatedName = repeated.Text?.Trim() ?? "",
                NegativeDomain = negative.Text?.Trim() ?? "",
                Domains = [.. (domains.Text ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)],
                Seed = (int)(seed.Value ?? 0),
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

    public ComboBox Profile { get; }

    public NumericUpDown Rounds { get; }

    public TextBlock Errors { get; }
}
