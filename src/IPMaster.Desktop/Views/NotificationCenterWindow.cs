using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using IPMaster.Core.Configuration;
using IPMaster.Core.Notifications;
using IPMaster.Core.Results;
using IPMaster.Desktop.ViewModels;
using IPMaster.Infrastructure.Notifications;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Options → Notification Center (D-122): engine state, delivery profiles, rules, the delivery history and the engine settings.
/// Window and layout only: rules and delivery are in <see cref="NotificationService"/>; settings are saved through the main
/// window's settings update. No secret is shown or asked for here: profiles refer to Credential Manager entries.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The token source is cancelled and disposed when the window closes.")]
internal sealed class NotificationCenterWindow : Window
{
    internal const string CredentialHint = "Add tokens and passwords in Tools → Credential Manager. This window never shows them.";

    internal const string NtfyPrivacy = "Messages to the public ntfy.sh server pass through a third-party service and its mobile push providers (Firebase/APNs); "
        + "the topic name acts as a password. Use a self-hosted server or enable redaction for internal details.";

    private const string AllItems = "All";
    private static readonly string[] DayChoices = ["All days", "Last 1 day", "Last 7 days", "Last 30 days"];

    private readonly NotificationService _service;
    private readonly Func<AppSettings> _settings;
    private readonly Func<Func<AppSettings, AppSettings>, Task> _update;
    private readonly CancellationTokenSource _closing = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly TextBlock _status = ToolKit.StatusLine();
    private int _refreshQueued;
    private bool _testing;

    // overview
    private readonly TextBlock _engine = Value("Notifications state");
    private readonly TextBlock _paused = Value("Delivery state");
    private readonly TextBlock _worker = Value("Engine");
    private readonly TextBlock _profilesCount = Value("Enabled profiles");
    private readonly TextBlock _rulesCount = Value("Active rules");
    private readonly TextBlock _queued = Value("Queued events");
    private readonly TextBlock _pending = Value("Pending deliveries");
    private readonly TextBlock _counters = Value("Counters");
    private readonly TextBlock _lastDelivery = Value("Last delivery");

    // grids
    private readonly DataGrid _profiles = Ui.Grid(("Name", nameof(ProfileRow.Name), 150), ("Provider", nameof(ProfileRow.Provider), 110), ("Endpoint", nameof(ProfileRow.Endpoint), 0),
        ("Auth", nameof(ProfileRow.Auth), 80), ("Enabled", nameof(ProfileRow.Enabled), 90), ("Last result", nameof(ProfileRow.LastResult), 200));

    private readonly DataGrid _rules = Ui.Grid(("Name", nameof(RuleRow.Name), 140), ("Events", nameof(RuleRow.Events), 0), ("Min severity", nameof(RuleRow.MinSeverity), 120),
        ("Targets", nameof(RuleRow.Targets), 120), ("Profiles", nameof(RuleRow.Profiles), 130), ("Cooldown", nameof(RuleRow.Cooldown), 100), ("Enabled", nameof(RuleRow.Enabled), 90));

    private readonly DataGrid _history = Ui.Grid(("Time", nameof(HistoryRow.Time), 150), ("Source", nameof(HistoryRow.Source), 110), ("Event", nameof(HistoryRow.Event), 160),
        ("Target", nameof(HistoryRow.Target), 120), ("Severity", nameof(HistoryRow.Severity), 100), ("Profile", nameof(HistoryRow.Profile), 110), ("Status", nameof(HistoryRow.Status), 100),
        ("Attempts", nameof(HistoryRow.Attempts), 90), ("Duration ms", nameof(HistoryRow.DurationMs), 110), ("Detail", nameof(HistoryRow.Detail), 0));

    private readonly TextBox _search = ToolKit.Text("Search history", "Search", 180);
    private readonly ComboBox _statusFilter = ToolKit.Combo("Status filter", [AllItems, .. Enum.GetNames<NotificationStatus>()], 0, 130);
    private readonly ComboBox _severityFilter = ToolKit.Combo("Severity filter", [AllItems, .. Enum.GetNames<NotificationSeverity>()], 0, 130);
    private readonly ComboBox _profileFilter = ToolKit.Combo("Profile filter", [AllItems], 0, 150);
    private readonly ComboBox _daysFilter = ToolKit.Combo("Date range", DayChoices, 0, 140);
    private readonly Button _sendTest;
    private readonly Button _retry;
    private readonly Button _toggleProfile;
    private readonly Button _toggleRule;

    // settings tab
    private readonly CheckBox _enabled = Check("Send notifications (master switch)");
    private readonly CheckBox _pausedBox = Check("Pause delivery (events are recorded as suppressed)");
    private readonly NumericUpDown _queueCapacity = ToolKit.Number(1000, 10, 100_000, "Queue capacity");
    private readonly NumericUpDown _concurrency = ToolKit.Number(4, 1, 16, "Maximum concurrent deliveries");
    private readonly NumericUpDown _historyMax = ToolKit.Number(5000, 100, 100_000, "History maximum entries");
    private readonly NumericUpDown _retention = ToolKit.Number(30, 1, 3650, "History retention days");
    private readonly NumericUpDown _pendingAge = ToolKit.Number(60, 1, 1440, "Maximum pending age minutes");
    private readonly NumericUpDown _flapThreshold = ToolKit.Number(6, 0, 100, "Flap threshold");
    private readonly NumericUpDown _flapWindow = ToolKit.Number(10, 1, 1440, "Flap window minutes");
    private readonly CheckBox _redactAddresses = Check("Replace IP and MAC addresses with [redacted] in sent text");
    private readonly CheckBox _redactHosts = Check("Replace host names with [redacted] in sent text");
    private readonly CheckBox _quiet = Check("Quiet hours");
    private readonly TextBox _quietStart = ToolKit.Text("Quiet hours start", "HH:mm", 90);
    private readonly TextBox _quietEnd = ToolKit.Text("Quiet hours end", "HH:mm", 90);
    private readonly CheckBox _allowCritical = Check("Let critical events through");
    private readonly DataGrid _maintenance = Ui.Grid(("Name", nameof(MaintenanceRow.Name), 140), ("Start", nameof(MaintenanceRow.Start), 150), ("End", nameof(MaintenanceRow.End), 150),
        ("Targets", nameof(MaintenanceRow.Targets), 0));

    private List<MaintenanceWindow> _maintenanceEdit = [];

    /// <summary>Opens the Notification Center for the main window's settings and notification engine.</summary>
    public static NotificationCenterWindow Open(Window owner, MainWindowViewModel vm)
    {
        var w = new NotificationCenterWindow(vm.Notifications, () => vm.Settings, vm.UpdateSettingsAsync);
        w.Show(owner);
        return w;
    }

    public NotificationCenterWindow(NotificationService service, Func<AppSettings> settings, Func<Func<AppSettings, AppSettings>, Task> update)
    {
        _service = service;
        _settings = settings;
        _update = update;
        Title = "Notification Center";
        Width = 1000;
        Height = 600; // fits 1366×768 at 125 % (1093×614 DIP)
        MinWidth = 680;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _sendTest = Ui.Button("Send Test", SendTestAsync, accent: true);
        ToolTip.SetTip(_sendTest, "Sends one test message to the selected profile now. Rules and quiet hours do not apply. The result is recorded in the history.");
        _retry = Ui.Button("Retry Failed", RetryFailedAsync);
        ToolTip.SetTip(_retry, "Sends the selected failed entries again to their profiles (same redacted text).");
        _toggleProfile = Ui.Button("Enable/Disable", () => ToggleProfileAsync());
        _toggleRule = Ui.Button("Enable/Disable", () => ToggleRuleAsync());
        AutomationProperties.SetName(_profiles, "Notification profiles");
        AutomationProperties.SetName(_rules, "Notification rules");
        AutomationProperties.SetName(_history, "Notification history");
        AutomationProperties.SetName(_maintenance, "Maintenance windows");
        _profiles.DoubleTapped += async (_, _) => await EditSelectedProfileAsync();
        _rules.DoubleTapped += async (_, _) => await EditSelectedRuleAsync();

        Tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Overview", Content = OverviewTab() },
                new TabItem { Header = "Providers", Content = ProvidersTab() },
                new TabItem { Header = "Rules", Content = RulesTab() },
                new TabItem { Header = "History", Content = HistoryTab() },
                new TabItem { Header = "Settings", Content = SettingsTab() },
            },
        };
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Content = Ui.Layout(null, Tabs, _status);

        foreach (var c in new[] { _statusFilter, _severityFilter, _profileFilter, _daysFilter }) c.SelectionChanged += (_, _) => RefreshHistory();
        _search.TextChanged += (_, _) => RefreshHistory();
        _service.History.Changed += OnHistoryChanged;
        _timer.Tick += (_, _) => RefreshOverview();
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _service.History.Changed -= OnHistoryChanged;
            _closing.Cancel();
            _closing.Dispose();
        };
        LoadSettingsTab();
        RefreshAll();
    }

    internal TabControl Tabs { get; }

    internal TextBlock StatusLine => _status;

    internal DataGrid ProfilesGrid => _profiles;

    internal DataGrid RulesGrid => _rules;

    internal DataGrid HistoryGrid => _history;

    internal ComboBox HistoryStatusFilter => _statusFilter;

    internal Button SendTestButton => _sendTest;

    private NotificationSettings Current => _settings().Notifications;

    private static TextBlock Value(string name)
    {
        var t = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(t, name);
        return t;
    }

    private static CheckBox Check(string text) => new() { Content = text };

    private static ScrollViewer Scroll(Control c) => new() { Content = c, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

    private Task SaveAsync(Func<NotificationSettings, NotificationSettings> change) => _update(s => s with { Notifications = change(s.Notifications) });

    private void OnHistoryChanged(object? sender, EventArgs e)
    {
        // raised on a thread-pool thread, possibly in bursts: one refresh on the UI thread per burst
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _refreshQueued, 0);
            RefreshHistory();
            RefreshProfiles();
            RefreshOverview();
        }, DispatcherPriority.Background);
    }

    private void RefreshAll()
    {
        RefreshOverview();
        RefreshProfiles();
        RefreshRules();
        RefreshHistory();
    }

    /// <summary>New rows for a grid, keeping the user's sort order and the selection (by key).</summary>
    private static void Bind<T>(DataGrid grid, IEnumerable<T> rows, Func<T, object> key)
    {
        var selected = grid.SelectedItems.OfType<T>().Select(key).ToHashSet();
        var view = new DataGridCollectionView((IEnumerable)rows.ToList());
        if (grid.ItemsSource is DataGridCollectionView old)
        {
            foreach (var sort in old.SortDescriptions) view.SortDescriptions.Add(sort);
        }

        grid.ItemsSource = view;
        foreach (var r in view.OfType<T>().Where(r => selected.Contains(key(r)))) grid.SelectedItems.Add(r);
    }

    // ---------------- overview ----------------
    private Control OverviewTab()
    {
        var f = new Form();
        f.Full(new TextBlock { Text = "Notification engine", Classes = { Styling.Theme.Classes.Section } });
        f.Add("Notifications", _engine);
        f.Add("Delivery", _paused);
        f.Add("Engine", _worker);
        f.Add("Enabled profiles", _profilesCount);
        f.Add("Active rules", _rulesCount);
        f.Add("Queued events", _queued);
        f.Add("Pending deliveries", _pending);
        f.Add("Since IPMaster started", _counters);
        f.Add("Last delivery", _lastDelivery);
        f.Full(Form.Info("Notifications are off by default. Nothing is sent until you turn them on in the Settings tab, and external services get messages only from profiles and rules you set up."));
        return Scroll(f.Grid);
    }

    private void RefreshOverview()
    {
        var n = Current;
        var s = _service.Status();
        _engine.Text = n.Enabled ? "✔ On: matching events are sent." : "✖ Off: nothing is sent. Turn notifications on in the Settings tab.";
        Styling.Theme.SetState(_engine, n.Enabled ? Styling.Theme.Classes.Success : Styling.Theme.Classes.Warning);
        _paused.Text = n.Paused ? "⏸ Paused: events are recorded as suppressed and not sent." : "▶ Not paused.";
        Styling.Theme.SetState(_paused, n.Paused ? Styling.Theme.Classes.Warning : null);
        _worker.Text = s.Running ? $"Started ({s.Workers} delivery workers)." : "Not started. It starts with the first event after notifications are on.";
        _profilesCount.Text = $"{n.Profiles.Count(p => p.Enabled)} of {n.Profiles.Count}";
        _rulesCount.Text = $"{n.Rules.Count(r => r.Enabled)} of {n.Rules.Count}";
        _queued.Text = $"{s.QueuedEvents} (capacity {s.QueueCapacity})";
        _pending.Text = s.PendingDeliveries.ToString(CultureInfo.InvariantCulture);
        _counters.Text = $"Delivered {s.Delivered} · Failed {s.Failed} · Suppressed {s.Suppressed} · Dropped {s.Dropped}";
        _lastDelivery.Text = s.LastDelivery is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "None since IPMaster started.";
    }

    // ---------------- providers ----------------
    internal sealed record ProfileRow(NotificationProfile Profile, string Name, string Provider, string Endpoint, string Auth, string Enabled, string LastResult);

    private string ProviderName(NotificationProviderKind kind) => _service.Provider(kind)?.Capabilities.Name ?? kind.ToString();

    // shared with the CLI: no URL path, query or full ntfy topic is shown (security review of D-122, F-5)
    private static string Endpoint(NotificationProfile p) => NotificationEndpoints.Display(p);

    private Control ProvidersTab()
    {
        var top = new StackPanel { Spacing = Styling.Theme.TightGap };
        top.Children.Add(Form.Info("A profile says where notifications go. " + CredentialHint));
        foreach (var c in _service.Providers.Where(c => !c.Available)) top.Children.Add(new TextBlock { Text = $"⚠ {c.Name}: not available. {c.Reason}", TextWrapping = TextWrapping.Wrap, Classes = { Styling.Theme.Classes.Hint, Styling.Theme.Classes.Warning } });
        top.Children.Add(Form.Info("Planned (not in this build): " + string.Join(", ", PlannedNotificationProviders.Names) + "."));
        var actions = Ui.Row(
            Ui.Button("Add…", () => EditProfileAsync(new NotificationProfile { Name = "", Kind = NotificationProviderKind.Ntfy, Url = "https://ntfy.sh" }, isNew: true)),
            Ui.Button("Edit…", EditSelectedProfileAsync),
            Ui.Button("Duplicate", DuplicateProfileAsync),
            Ui.Button("Delete", DeleteProfileAsync),
            _toggleProfile,
            _sendTest);
        return Ui.Layout(top, _profiles, actions);
    }

    private void RefreshProfiles()
    {
        var last = new Dictionary<Guid, NotificationRecord>();
        foreach (var r in _service.History.Items)
        {
            if (r.ProfileId is { } id && r.Status is NotificationStatus.Delivered or NotificationStatus.Failed) last[id] = r; // newest last
        }

        Bind(_profiles, Current.Profiles.Select(p => new ProfileRow(p, p.Name, ProviderName(p.Kind), Endpoint(p), p.Auth.ToString(), p.Enabled ? "✔ Yes" : "✖ No",
            last.TryGetValue(p.Id, out var r) ? $"{(r.Status == NotificationStatus.Delivered ? "✔" : "✖")} {r.Status} {r.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}: {r.Detail}" : "")), r => r.Profile.Id);
        var names = Current.Profiles.Select(p => p.Name).Concat(_service.History.Items.Select(i => i.Profile)).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        var keep = _profileFilter.SelectedItem as string;
        List<string> items = [AllItems, .. names];
        if (!items.SequenceEqual(_profileFilter.ItemsSource?.OfType<string>() ?? []))
        {
            _profileFilter.ItemsSource = items;
            _profileFilter.SelectedIndex = Math.Max(0, items.IndexOf(keep ?? AllItems));
        }
    }

    private NotificationProfile? SelectedProfile() => (_profiles.SelectedItem as ProfileRow)?.Profile;

    private async Task EditSelectedProfileAsync()
    {
        if (SelectedProfile() is { } p) await EditProfileAsync(p, isNew: false);
        else _status.Text = "No profile is selected. Select a profile first.";
    }

    private async Task DuplicateProfileAsync()
    {
        if (SelectedProfile() is not { } p)
        {
            _status.Text = "No profile is selected. Select a profile first.";
            return;
        }

        var copy = p with { Id = Guid.NewGuid(), Name = UniqueName(p.Name + " (copy)", Current.Profiles.Select(x => x.Name)), Enabled = false };
        await SaveAsync(n => n with { Profiles = [.. n.Profiles, copy] });
        RefreshAll();
        _status.Text = $"Profile '{copy.Name}' added (disabled). Edit it, then enable it.";
    }

    private static string UniqueName(string name, IEnumerable<string> taken)
    {
        var set = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = name;
        for (var i = 2; set.Contains(result); i++) result = $"{name} {i}";
        return result;
    }

    private async Task DeleteProfileAsync()
    {
        if (SelectedProfile() is not { } p)
        {
            _status.Text = "No profile is selected. Select a profile first.";
            return;
        }

        var used = Current.Rules.Count(r => r.ProfileIds.Contains(p.Id));
        if (!await Dialogs.MessageAsync(this, "Delete Profile", $"Delete the profile '{p.Name}'?" + (used > 0 ? $"\n\n{used} rule(s) use it and stop sending to it." : ""), confirm: true)) return;
        await SaveAsync(n => n with
        {
            Profiles = [.. n.Profiles.Where(x => x.Id != p.Id)],
            Rules = [.. n.Rules.Select(r => r.ProfileIds.Contains(p.Id) ? r with { ProfileIds = [.. r.ProfileIds.Where(id => id != p.Id)] } : r)],
        });
        RefreshAll();
        _status.Text = $"Profile '{p.Name}' deleted.";
    }

    private async Task ToggleProfileAsync()
    {
        if (SelectedProfile() is not { } p)
        {
            _status.Text = "No profile is selected. Select a profile first.";
            return;
        }

        if (!p.Enabled && Validate(p) is { } problem)
        {
            _status.Text = $"Profile '{p.Name}' is not enabled. {problem} Edit the profile.";
            return;
        }

        if (p.Enabled) await SaveAsync(n => n with { Profiles = [.. n.Profiles.Select(x => x.Id == p.Id ? x with { Enabled = false } : x)] }); // disabling never needs a valid profile
        else if (await SaveProfileAsync(p with { Enabled = true }) is { } why)
        {
            _status.Text = $"Profile '{p.Name}' is not enabled. {why} Edit the profile.";
            return;
        }

        RefreshAll();
        _status.Text = $"Profile '{p.Name}' {(p.Enabled ? "disabled" : "enabled")}.";
    }

    /// <summary>The configuration problem of a profile in plain words, or null when it can be used.</summary>
    internal string? Validate(NotificationProfile p)
    {
        if (string.IsNullOrWhiteSpace(p.Name)) return "The profile has no name.";
        if (Current.Profiles.Any(x => x.Id != p.Id && string.Equals(x.Name, p.Name.Trim(), StringComparison.OrdinalIgnoreCase))) return $"Another profile is already called '{p.Name.Trim()}'.";
        if (p.Auth != NotificationAuth.None && p.Kind is not (NotificationProviderKind.Email or NotificationProviderKind.Desktop)
            && (p.CredentialId is not { } id || _settings().Credentials.All(c => c.Id != id)))
        {
            return "The authentication needs a Credential Manager entry. " + CredentialHint;
        }

        return _service.Provider(p.Kind) is { } provider ? provider.Validate(p) : $"{p.Kind} is not available in this build.";
    }

    /// <summary>Adds or replaces (by id) a profile after validation; returns the problem when it is not saved.</summary>
    internal async Task<string?> SaveProfileAsync(NotificationProfile p)
    {
        p = p with { Name = p.Name.Trim() };
        if (Validate(p) is { } problem) return problem;
        await SaveAsync(n => n with { Profiles = n.Profiles.Any(x => x.Id == p.Id) ? [.. n.Profiles.Select(x => x.Id == p.Id ? p : x)] : [.. n.Profiles, p] });
        RefreshAll();
        return null;
    }

    private async Task EditProfileAsync(NotificationProfile p, bool isNew)
    {
        var d = Ui.Window(isNew ? "Add Notification Profile" : "Edit Notification Profile", 620, 600);
        var f = new Form();
        var kinds = Enum.GetValues<NotificationProviderKind>();
        var name = f.Add("Name", ToolKit.Text("Profile name", "e.g. Phone", text: p.Name));
        var kind = f.Add("Provider", ToolKit.Combo("Provider", kinds.Select(ProviderName), Array.IndexOf(kinds, p.Kind), 220));
        var availability = f.Full(new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { Styling.Theme.Classes.Hint, Styling.Theme.Classes.Warning } });
        var url = ToolKit.Text("Server URL", "https://ntfy.sh", text: p.Url);
        var urlRow = f.AddPair("Server URL", url);
        var topic = ToolKit.Text("Topic", "letters, digits, - and _ (up to 64)", text: p.Topic);
        var topicRow = f.AddPair("Topic", topic);
        var auths = Enum.GetValues<NotificationAuth>();
        var auth = ToolKit.Combo("Authentication", ["None", "Basic (user name and password)", "Token (the entry's password is the token)"], Array.IndexOf(auths, p.Auth), 300);
        var authRow = f.AddPair("Authentication", auth);
        List<(Guid? Id, string Label)> creds = [(null, "(none)"), .. _settings().Credentials.Select(c => ((Guid?)c.Id, c.Display))];
        var cred = ToolKit.Combo("Credential", creds.Select(c => c.Label), Math.Max(0, creds.FindIndex(c => c.Id == p.CredentialId)), 300);
        var credRow = f.AddPair("Credential", cred);
        var credHint = f.Full(Form.Info(CredentialHint));
        var tags = ToolKit.Text("Tags", "comma-separated, e.g. warning,server", text: p.Tags);
        var tagsRow = f.AddPair("Tags", tags);
        var click = ToolKit.Text("Click URL", "https://… (opened when the message is tapped)", text: p.ClickUrl);
        var clickRow = f.AddPair("Click URL", click);
        var to = ToolKit.Text("Recipients", "name@example.com; other@example.com", text: p.EmailTo);
        var toRow = f.AddPair("Recipients", to);
        var emailHint = f.Full(Form.Info("Set the SMTP server in the background scan panel: Events… → E-mail Settings…"));
        var timeout = f.Add("Timeout (seconds)", ToolKit.Number(Math.Clamp(p.TimeoutSeconds, 1, 120), 1, 120, "Timeout seconds"));
        var attempts = f.Add("Maximum attempts", ToolKit.Number(Math.Clamp(p.MaxAttempts, 1, 10), 1, 10, "Maximum attempts"));
        var enabled = f.Full(new CheckBox { Content = "Enabled", IsChecked = p.Enabled });
        var privacy = f.Full(Ui.Banner("⚠ " + NtfyPrivacy, Styling.Theme.Classes.Warning));
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { Styling.Theme.Classes.Error } };
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Assertive);

        NotificationProviderKind Kind() => kinds[Math.Max(0, kind.SelectedIndex)];
        void Show(Control[] row, bool visible)
        {
            foreach (var c in row) c.IsVisible = visible;
        }

        void Update()
        {
            var k = Kind();
            var http = k is NotificationProviderKind.Ntfy or NotificationProviderKind.Webhook or NotificationProviderKind.Gotify;
            Show(urlRow, http);
            ((TextBlock)urlRow[0]).Text = k == NotificationProviderKind.Webhook ? "URL" : "Server URL";
            Show(topicRow, k == NotificationProviderKind.Ntfy);
            Show(authRow, k is NotificationProviderKind.Ntfy or NotificationProviderKind.Webhook);
            Show(credRow, http);
            credHint.IsVisible = http;
            Show(tagsRow, k == NotificationProviderKind.Ntfy);
            Show(clickRow, k == NotificationProviderKind.Ntfy);
            Show(toRow, k == NotificationProviderKind.Email);
            emailHint.IsVisible = k == NotificationProviderKind.Email;
            privacy.IsVisible = k == NotificationProviderKind.Ntfy;
            var cap = _service.Provider(k)?.Capabilities;
            availability.Text = cap is null ? "⚠ Not available in this build." : cap.Available ? "" : "⚠ Not available: " + cap.Reason;
            availability.IsVisible = availability.Text.Length > 0;
            if (k == NotificationProviderKind.Gotify) ((TextBlock)credRow[0]).Text = "Credential (token)";
            else ((TextBlock)credRow[0]).Text = "Credential";
        }

        kind.SelectionChanged += (_, _) => Update();
        Update();

        NotificationProfile Collect()
        {
            var k = Kind();
            var a = k switch
            {
                NotificationProviderKind.Gotify => NotificationAuth.Token, // the application token is required
                NotificationProviderKind.Ntfy or NotificationProviderKind.Webhook => auths[Math.Max(0, auth.SelectedIndex)],
                _ => NotificationAuth.None,
            };
            var http = k is NotificationProviderKind.Ntfy or NotificationProviderKind.Webhook or NotificationProviderKind.Gotify;
            return p with
            {
                Name = name.Text?.Trim() ?? "",
                Kind = k,
                Url = http ? url.Text?.Trim() ?? "" : "",
                Topic = k == NotificationProviderKind.Ntfy ? topic.Text?.Trim() ?? "" : "",
                Auth = a,
                CredentialId = a == NotificationAuth.None ? null : creds[Math.Max(0, cred.SelectedIndex)].Id,
                Tags = k == NotificationProviderKind.Ntfy ? tags.Text?.Trim() ?? "" : "",
                ClickUrl = k == NotificationProviderKind.Ntfy ? click.Text?.Trim() ?? "" : "",
                EmailTo = k == NotificationProviderKind.Email ? to.Text?.Trim() ?? "" : "",
                TimeoutSeconds = (int)(timeout.Value ?? 15),
                MaxAttempts = (int)(attempts.Value ?? 3),
                Enabled = enabled.IsChecked == true,
            };
        }

        var ok = Ui.Button("Save", async () =>
        {
            var saved = Collect();
            if (await SaveProfileAsync(saved) is { } why)
            {
                problem.Text = why + " Correct it and save again.";
                return;
            }

            _status.Text = $"Profile '{saved.Name}' saved.";
            d.Close();
        }, accent: true);
        var cancel = Ui.Button("Cancel", () =>
        {
            d.Close();
            return Task.CompletedTask;
        });
        cancel.IsCancel = true;
        d.Content = Ui.Layout(null, Scroll(f.Grid), new StackPanel { Spacing = Styling.Theme.TightGap, Children = { problem, Ui.Row(ok, cancel) } });
        d.Opened += (_, _) => name.Focus();
        await d.ShowDialog(this);
    }

    internal async Task SendTestAsync()
    {
        if (_testing) return;
        if (SelectedProfile() is not { } p)
        {
            _status.Text = "No profile is selected. Select a profile first.";
            return;
        }

        if (Validate(p) is { } problem)
        {
            _status.Text = $"Profile '{p.Name}' cannot send. {problem} Edit the profile.";
            return;
        }

        _testing = true;
        _sendTest.IsEnabled = false;
        _status.Text = $"Sending a test message to '{p.Name}'…";
        try
        {
            var ct = _closing.Token;
            var r = await Task.Run(() => _service.SendTestAsync(p, ct), ct);
            _status.Text = r.Success ? $"✔ Test message to '{p.Name}' delivered. {r.Message}" : $"✖ Test message to '{p.Name}' failed. {r.Message}";
        }
        finally
        {
            _testing = false;
            if (!_closing.IsCancellationRequested)
            {
                _sendTest.IsEnabled = true;
                RefreshAll();
            }
        }
    }

    // ---------------- rules ----------------
    internal sealed record RuleRow(NotificationRule Rule, string Name, string Events, string MinSeverity, string Targets, string Profiles, string Cooldown, string Enabled);

    private Control RulesTab()
    {
        var top = Form.Info("A rule says which events go to which profiles. A problem alerts once when it starts; the recovery closes it. Cooldown, rate limit, quiet hours and maintenance windows reduce noise.");
        var actions = Ui.Row(
            Ui.Button("Add…", () => EditRuleAsync(new NotificationRule { Name = "", ProfileIds = [.. Current.Profiles.Where(p => p.Enabled).Select(p => p.Id)] }, isNew: true), accent: true),
            Ui.Button("Edit…", EditSelectedRuleAsync),
            Ui.Button("Duplicate", DuplicateRuleAsync),
            Ui.Button("Delete", DeleteRuleAsync),
            _toggleRule);
        return Ui.Layout(top, _rules, actions);
    }

    private static string EventLabel(string id) => id == NotificationCatalog.Test ? "Test message" : NotificationCatalog.Get(id)?.Label ?? id;

    private void RefreshRules()
    {
        var n = Current;
        Bind(_rules, n.Rules.Select(r => new RuleRow(r, r.Name, string.Join(", ", r.EventTypes.Select(EventLabel)), r.MinSeverity.ToString(), r.TargetFilter.Length > 0 ? r.TargetFilter : "All targets",
            string.Join(", ", r.ProfileIds.Select(id => n.Profile(id)?.Name ?? "(deleted)")), r.CooldownMinutes + " min", r.Enabled ? "✔ Yes" : "✖ No")), r => r.Rule.Id);
    }

    private NotificationRule? SelectedRule() => (_rules.SelectedItem as RuleRow)?.Rule;

    private async Task EditSelectedRuleAsync()
    {
        if (SelectedRule() is { } r) await EditRuleAsync(r, isNew: false);
        else _status.Text = "No rule is selected. Select a rule first.";
    }

    private async Task DuplicateRuleAsync()
    {
        if (SelectedRule() is not { } r)
        {
            _status.Text = "No rule is selected. Select a rule first.";
            return;
        }

        var copy = r with { Id = Guid.NewGuid(), Name = UniqueName(r.Name + " (copy)", Current.Rules.Select(x => x.Name)), Enabled = false };
        await SaveAsync(n => n with { Rules = [.. n.Rules, copy] });
        RefreshAll();
        _status.Text = $"Rule '{copy.Name}' added (disabled). Edit it, then enable it.";
    }

    private async Task DeleteRuleAsync()
    {
        if (SelectedRule() is not { } r)
        {
            _status.Text = "No rule is selected. Select a rule first.";
            return;
        }

        if (!await Dialogs.MessageAsync(this, "Delete Rule", $"Delete the rule '{r.Name}'?", confirm: true)) return;
        await SaveAsync(n => n with { Rules = [.. n.Rules.Where(x => x.Id != r.Id)] });
        RefreshAll();
        _status.Text = $"Rule '{r.Name}' deleted.";
    }

    private async Task ToggleRuleAsync()
    {
        if (SelectedRule() is not { } r)
        {
            _status.Text = "No rule is selected. Select a rule first.";
            return;
        }

        if (await SaveRuleAsync(r with { Enabled = !r.Enabled }) is { } problem) _status.Text = $"Rule '{r.Name}' is not enabled. {problem} Edit the rule.";
        else _status.Text = $"Rule '{r.Name}' {(r.Enabled ? "disabled" : "enabled")}.";
    }

    /// <summary>The problem of a rule in plain words, or null when it can be saved.</summary>
    internal static string? Validate(NotificationRule r)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return "The rule has no name.";
        if (r.EventTypes.Count == 0) return "The rule has no event types.";
        if (r.Enabled && r.ProfileIds.Count == 0) return "The rule sends to no profile.";
        return null;
    }

    /// <summary>Adds or replaces (by id) a rule after validation; returns the problem when it is not saved.</summary>
    internal async Task<string?> SaveRuleAsync(NotificationRule r)
    {
        r = r with { Name = r.Name.Trim(), TargetFilter = r.TargetFilter.Trim() };
        if (Validate(r) is { } problem) return problem;
        await SaveAsync(n => n with { Rules = n.Rules.Any(x => x.Id == r.Id) ? [.. n.Rules.Select(x => x.Id == r.Id ? r : x)] : [.. n.Rules, r] });
        RefreshAll();
        return null;
    }

    private async Task EditRuleAsync(NotificationRule r, bool isNew)
    {
        var d = Ui.Window(isNew ? "Add Notification Rule" : "Edit Notification Rule", 640, 620);
        var f = new Form();
        var name = f.Add("Name", ToolKit.Text("Rule name", "e.g. Servers down", text: r.Name));
        var events = new StackPanel { Spacing = 2 };
        var eventBoxes = NotificationCatalog.All.Select(k => (k.Id, Box: new CheckBox { Content = $"{k.Label} ({k.Source}, {k.DefaultSeverity})", IsChecked = r.EventTypes.Contains(k.Id) })).ToList();
        foreach (var (_, box) in eventBoxes) events.Children.Add(box);
        f.Add("Events", events);
        var severities = Enum.GetValues<NotificationSeverity>();
        var severity = f.Add("Minimum severity", ToolKit.Combo("Minimum severity", severities.Select(s => s.ToString()), Array.IndexOf(severities, r.MinSeverity), 180));
        var targets = f.Add("Targets", ToolKit.Text("Target filter", "empty = all; e.g. 10.0.0.5, 192.168.1.0/24, srv-*", text: r.TargetFilter));
        f.Full(Form.Info("Targets: IP addresses, CIDR blocks or host names with * and ?, separated by commas. A recovery event matches whatever its severity."));
        var profiles = new StackPanel { Spacing = 2 };
        var profileBoxes = Current.Profiles.Select(p => (p.Id, Box: new CheckBox { Content = $"{p.Name} ({ProviderName(p.Kind)}{(p.Enabled ? "" : ", disabled")})", IsChecked = r.ProfileIds.Contains(p.Id) })).ToList();
        foreach (var (_, box) in profileBoxes) profiles.Children.Add(box);
        if (profileBoxes.Count == 0) profiles.Children.Add(Form.Info("No profiles yet. Add one in the Providers tab."));
        f.Add("Profiles", profiles);
        var cooldown = f.Add("Cooldown (minutes)", ToolKit.Number(Math.Clamp(r.CooldownMinutes, 0, 1440), 0, 1440, "Cooldown minutes"));
        var occurrences = f.Add("Consecutive occurrences", ToolKit.Number(Math.Clamp(r.MinOccurrences, 1, 100), 1, 100, "Consecutive occurrences"));
        var perHour = f.Add("Maximum per hour (0 = no limit)", ToolKit.Number(Math.Clamp(r.MaxPerHour, 0, 1000), 0, 1000, "Maximum per hour"));
        var recovery = f.Full(new CheckBox { Content = "Notify when the problem is resolved (recovery)", IsChecked = r.NotifyRecovery });
        var enabled = f.Full(new CheckBox { Content = "Enabled", IsChecked = r.Enabled });
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { Styling.Theme.Classes.Error } };
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Assertive);

        var ok = Ui.Button("Save", async () =>
        {
            var saved = r with
            {
                Name = name.Text ?? "",
                EventTypes = [.. eventBoxes.Where(e => e.Box.IsChecked == true).Select(e => e.Id)],
                MinSeverity = severities[Math.Max(0, severity.SelectedIndex)],
                TargetFilter = targets.Text ?? "",
                ProfileIds = [.. profileBoxes.Where(p => p.Box.IsChecked == true).Select(p => p.Id)],
                CooldownMinutes = (int)(cooldown.Value ?? 15),
                MinOccurrences = (int)(occurrences.Value ?? 1),
                MaxPerHour = (int)(perHour.Value ?? 30),
                NotifyRecovery = recovery.IsChecked == true,
                Enabled = enabled.IsChecked == true,
            };
            if (await SaveRuleAsync(saved) is { } why)
            {
                problem.Text = why + " Correct it and save again.";
                return;
            }

            _status.Text = $"Rule '{saved.Name.Trim()}' saved.";
            d.Close();
        }, accent: true);
        var cancel = Ui.Button("Cancel", () =>
        {
            d.Close();
            return Task.CompletedTask;
        });
        cancel.IsCancel = true;
        d.Content = Ui.Layout(null, Scroll(f.Grid), new StackPanel { Spacing = Styling.Theme.TightGap, Children = { problem, Ui.Row(ok, cancel) } });
        d.Opened += (_, _) => name.Focus();
        await d.ShowDialog(this);
    }

    // ---------------- history ----------------
    internal sealed record HistoryRow(NotificationRecord Record, string Time, string Source, string Event, string Target, string Severity, string Profile, string Status, int Attempts, long DurationMs, string Detail);

    private Control HistoryTab()
    {
        var filters = Ui.Row(_search, _statusFilter, _severityFilter, _profileFilter, _daysFilter);
        var actions = Ui.Row(_retry,
            Ui.Button("Export CSV…", () => ToolKit.SaveTextAsync(this, HistoryCsv(), "notification-history.csv")),
            Ui.Button("Export JSON…", () => ToolKit.SaveTextAsync(this, HistoryJson(), "notification-history.json")),
            Ui.Button("Clear…", ClearHistoryAsync));
        return Ui.Layout(filters, _history, actions);
    }

    /// <summary>The history rows the filters let through, newest first (what the grid shows before the user sorts it).</summary>
    internal IReadOnlyList<HistoryRow> FilteredHistory()
    {
        var text = _search.Text?.Trim() ?? "";
        var status = _statusFilter.SelectedItem as string ?? AllItems;
        var severity = _severityFilter.SelectedItem as string ?? AllItems;
        var profile = _profileFilter.SelectedItem as string ?? AllItems;
        var days = _daysFilter.SelectedIndex switch { 1 => 1, 2 => 7, 3 => 30, _ => 0 };
        var since = days > 0 ? DateTimeOffset.UtcNow.AddDays(-days) : DateTimeOffset.MinValue;
        return
        [
            .. _service.History.Items.AsEnumerable().Reverse()
                .Where(r => r.At >= since && (status == AllItems || r.Status.ToString() == status) && (severity == AllItems || r.Severity.ToString() == severity)
                            && (profile == AllItems || string.Equals(r.Profile, profile, StringComparison.OrdinalIgnoreCase)))
                .Select(r => new HistoryRow(r, r.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), r.Source.ToString(), EventLabel(r.Type), r.Target,
                    r.Severity.ToString(), r.Profile, r.Status.ToString(), r.Attempts, r.DurationMs, r.Detail))
                .Where(r => text.Length == 0 || new[] { r.Event, r.Target, r.Profile, r.Detail, r.Record.Rule, r.Record.Title }.Any(v => v.Contains(text, StringComparison.OrdinalIgnoreCase))),
        ];
    }

    private void RefreshHistory()
    {
        Bind(_history, FilteredHistory(), r => r.Record.Id);
    }

    /// <summary>The rows in the grid's current order (filters and sort applied).</summary>
    private List<HistoryRow> GridRows() => [.. (_history.ItemsSource as IEnumerable)?.OfType<HistoryRow>() ?? []];

    private static readonly string[] Headers = ["Time", "Source", "Event", "Target", "Severity", "Profile", "Status", "Attempts", "Duration ms", "Detail"];

    private static string[] Fields(HistoryRow r) =>
        [r.Time, r.Source, r.Event, r.Target, r.Severity, r.Profile, r.Status, r.Attempts.ToString(CultureInfo.InvariantCulture), r.DurationMs.ToString(CultureInfo.InvariantCulture), r.Detail];

    internal string HistoryCsv()
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(',', Headers)).Append("\r\n");
        foreach (var r in GridRows()) sb.Append(string.Join(',', Fields(r).Select(v => CsvExporter.Escape(v, ',', protectFormulas: true)))).Append("\r\n");
        return sb.ToString();
    }

    internal string HistoryJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartArray();
            foreach (var r in GridRows())
            {
                w.WriteStartObject();
                w.WriteString("time", r.Record.At);
                w.WriteString("source", r.Source);
                w.WriteString("event", r.Record.Type);
                w.WriteString("eventLabel", r.Event);
                w.WriteString("target", r.Target);
                w.WriteString("severity", r.Severity);
                w.WriteString("rule", r.Record.Rule);
                w.WriteString("profile", r.Profile);
                w.WriteString("status", r.Status);
                w.WriteNumber("attempts", r.Attempts);
                w.WriteNumber("durationMs", r.DurationMs);
                w.WriteString("detail", r.Detail);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private async Task RetryFailedAsync()
    {
        var failed = _history.SelectedItems.OfType<HistoryRow>().Where(r => r.Record.Status == NotificationStatus.Failed).Select(r => r.Record).ToList();
        if (failed.Count == 0)
        {
            _status.Text = "No failed entry is selected. Select one or more Failed rows first.";
            return;
        }

        _retry.IsEnabled = false;
        _status.Text = $"Sending {failed.Count} failed notification(s) again…";
        var ct = _closing.Token;
        try
        {
            var results = await Task.Run(async () =>
            {
                var list = new List<NotificationDeliveryResult>();
                foreach (var r in failed) list.Add(await _service.RetryAsync(r, ct));
                return list;
            }, ct);
            var ok = results.Count(r => r.Success);
            _status.Text = ok == results.Count ? $"✔ {ok} notification(s) delivered." : $"✖ {results.Count - ok} of {results.Count} failed again. {results.First(r => !r.Success).Message}";
        }
        finally
        {
            if (!_closing.IsCancellationRequested)
            {
                _retry.IsEnabled = true;
                RefreshAll();
            }
        }
    }

    private async Task ClearHistoryAsync()
    {
        if (!await Dialogs.MessageAsync(this, "Clear History", "Delete every notification history entry? This cannot be undone.", confirm: true)) return;
        _service.History.Clear();
        RefreshAll();
        _status.Text = "Notification history cleared.";
    }

    // ---------------- settings ----------------
    internal sealed record MaintenanceRow(MaintenanceWindow Window, string Name, string Start, string End, string Targets);

    private const string TimeFormat = "yyyy-MM-dd HH:mm";

    private Control SettingsTab()
    {
        var f = new Form();
        f.Full(_enabled);
        f.Full(Form.Info("Off by default. Nothing is sent until you turn it on. External providers get messages only from profiles and rules you set up."));
        f.Full(_pausedBox);
        f.Full(new TextBlock { Text = "Engine", Classes = { Styling.Theme.Classes.Section } });
        f.Add("Queue capacity", _queueCapacity);
        f.Add("Maximum concurrent deliveries", _concurrency);
        f.Add("Maximum pending age (minutes)", _pendingAge);
        f.Full(Form.Info("Queue and worker changes take effect the next time IPMaster starts."));
        f.Full(new TextBlock { Text = "History", Classes = { Styling.Theme.Classes.Section } });
        f.Add("Maximum entries", _historyMax);
        f.Add("Keep for (days)", _retention);
        f.Full(new TextBlock { Text = "Noise reduction", Classes = { Styling.Theme.Classes.Section } });
        f.Add("Flapping: state changes (0 = off)", _flapThreshold);
        f.Add("Flapping window (minutes)", _flapWindow);
        f.Full(new TextBlock { Text = "Privacy", Classes = { Styling.Theme.Classes.Section } });
        f.Full(_redactAddresses);
        f.Full(_redactHosts);
        f.Full(new TextBlock { Text = "Quiet hours (local time)", Classes = { Styling.Theme.Classes.Section } });
        f.Full(_quiet);
        f.Add("From – to", Ui.Row(_quietStart, _quietEnd));
        f.Full(_allowCritical);
        f.Full(new TextBlock { Text = "Maintenance windows", Classes = { Styling.Theme.Classes.Section } });
        f.Full(Form.Info("Events for matching targets are suppressed during a maintenance window and recorded as suppressed."));
        _maintenance.Height = 140;
        f.Full(_maintenance);
        f.Full(Ui.Row(Ui.Button("Add Window…", AddMaintenanceAsync), Ui.Button("Delete Window", () =>
        {
            var gone = _maintenance.SelectedItems.OfType<MaintenanceRow>().Select(r => r.Window).ToHashSet();
            _maintenanceEdit = [.. _maintenanceEdit.Where(m => !gone.Contains(m))];
            BindMaintenance();
            _status.Text = gone.Count == 0 ? "No maintenance window is selected. Select one first." : "Maintenance window removed. Save to apply.";
            return Task.CompletedTask;
        })));
        var save = Ui.Button("Save", SaveSettingsAsync, accent: true);
        var revert = Ui.Button("Revert", () =>
        {
            LoadSettingsTab();
            _status.Text = "Settings reverted to the saved values.";
            return Task.CompletedTask;
        });
        return Ui.Layout(null, Scroll(f.Grid), Ui.Row(save, revert));
    }

    private void LoadSettingsTab()
    {
        var n = Current;
        _enabled.IsChecked = n.Enabled;
        _pausedBox.IsChecked = n.Paused;
        _queueCapacity.Value = Math.Clamp(n.QueueCapacity, 10, 100_000);
        _concurrency.Value = Math.Clamp(n.MaxConcurrency, 1, 16);
        _historyMax.Value = Math.Clamp(n.HistoryMaxEntries, 100, 100_000);
        _retention.Value = Math.Clamp(n.HistoryRetentionDays, 1, 3650);
        _pendingAge.Value = Math.Clamp(n.MaxPendingAgeMinutes, 1, 1440);
        _flapThreshold.Value = Math.Clamp(n.FlapThreshold, 0, 100);
        _flapWindow.Value = Math.Clamp(n.FlapWindowMinutes, 1, 1440);
        _redactAddresses.IsChecked = n.RedactAddresses;
        _redactHosts.IsChecked = n.RedactHostNames;
        _quiet.IsChecked = n.QuietHours.Enabled;
        _quietStart.Text = n.QuietHours.Start;
        _quietEnd.Text = n.QuietHours.End;
        _allowCritical.IsChecked = n.QuietHours.AllowCritical;
        _maintenanceEdit = [.. n.Maintenance];
        BindMaintenance();
    }

    private void BindMaintenance() => Bind(_maintenance, _maintenanceEdit.Select(m => new MaintenanceRow(m, m.Name, m.Start.ToLocalTime().ToString(TimeFormat, CultureInfo.InvariantCulture),
        m.End.ToLocalTime().ToString(TimeFormat, CultureInfo.InvariantCulture), m.TargetFilter.Length > 0 ? m.TargetFilter : "All targets")), r => r.Window);

    private static bool IsTime(string? s) => TimeOnly.TryParseExact(s?.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private async Task SaveSettingsAsync()
    {
        if (!IsTime(_quietStart.Text) || !IsTime(_quietEnd.Text))
        {
            _status.Text = "✖ Quiet hours need times as HH:mm (e.g. 22:00). Correct them and save again.";
            return;
        }

        int N(NumericUpDown n, int fallback) => (int)(n.Value ?? fallback);
        var maintenance = _maintenanceEdit.ToList();
        await SaveAsync(n => n with
        {
            Enabled = _enabled.IsChecked == true,
            Paused = _pausedBox.IsChecked == true,
            QueueCapacity = N(_queueCapacity, 1000),
            MaxConcurrency = N(_concurrency, 4),
            HistoryMaxEntries = N(_historyMax, 5000),
            HistoryRetentionDays = N(_retention, 30),
            MaxPendingAgeMinutes = N(_pendingAge, 60),
            FlapThreshold = N(_flapThreshold, 6),
            FlapWindowMinutes = N(_flapWindow, 10),
            RedactAddresses = _redactAddresses.IsChecked == true,
            RedactHostNames = _redactHosts.IsChecked == true,
            QuietHours = new QuietHours { Enabled = _quiet.IsChecked == true, Start = _quietStart.Text!.Trim(), End = _quietEnd.Text!.Trim(), AllowCritical = _allowCritical.IsChecked == true },
            Maintenance = maintenance,
        });
        _service.History.MaxEntries = Current.HistoryMaxEntries;
        _service.History.RetentionDays = Current.HistoryRetentionDays;
        RefreshAll();
        _status.Text = Current.Enabled ? "Notification settings saved. Notifications are on." : "Notification settings saved. Notifications are off: nothing is sent.";
    }

    private async Task AddMaintenanceAsync()
    {
        var d = Ui.Window("Add Maintenance Window", 520, 340);
        var f = new Form();
        var now = DateTime.Now;
        var name = f.Add("Name", ToolKit.Text("Maintenance name", "e.g. Router firmware update"));
        var start = f.Add("Start", ToolKit.Text("Maintenance start", TimeFormat, 160, now.ToString(TimeFormat, CultureInfo.InvariantCulture)));
        var end = f.Add("End", ToolKit.Text("Maintenance end", TimeFormat, 160, now.AddHours(2).ToString(TimeFormat, CultureInfo.InvariantCulture)));
        var targets = f.Add("Targets", ToolKit.Text("Maintenance targets", "empty = all; e.g. 10.0.0.0/24, srv-*"));
        f.Full(Form.Info("Local time, as yyyy-MM-dd HH:mm."));
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { Styling.Theme.Classes.Error } };
        var ok = Ui.Button("Add", () =>
        {
            static DateTimeOffset? Parse(string? s) => DateTime.TryParseExact(s?.Trim(), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? new DateTimeOffset(t) : null;
            if (string.IsNullOrWhiteSpace(name.Text)) problem.Text = "The maintenance window has no name. Enter a name.";
            else if (Parse(start.Text) is not { } a || Parse(end.Text) is not { } b) problem.Text = $"Start and end need the format {TimeFormat}. Correct them.";
            else if (b <= a) problem.Text = "The end is not after the start. Correct the times.";
            else
            {
                _maintenanceEdit = [.. _maintenanceEdit, new MaintenanceWindow { Name = name.Text.Trim(), Start = a.ToUniversalTime(), End = b.ToUniversalTime(), TargetFilter = targets.Text?.Trim() ?? "" }];
                BindMaintenance();
                _status.Text = "Maintenance window added. Save to apply.";
                d.Close();
            }

            return Task.CompletedTask;
        }, accent: true);
        var cancel = Ui.Button("Cancel", () =>
        {
            d.Close();
            return Task.CompletedTask;
        });
        cancel.IsCancel = true;
        d.Content = Ui.Layout(null, Scroll(f.Grid), new StackPanel { Spacing = Styling.Theme.TightGap, Children = { problem, Ui.Row(ok, cancel) } });
        await d.ShowDialog(this);
    }
}
