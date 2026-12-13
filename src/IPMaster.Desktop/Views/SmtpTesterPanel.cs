using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;

namespace IPMaster.Desktop.Views;

/// <summary>
/// SMTP Tools → Client tester tab (a control, not a window: <see cref="SmtpToolsWindow"/>). The everyday fields (server, port, security, authentication, From, To,
/// Subject, Message) stay in view; options that change how the session runs are in collapsed sections that open by themselves
/// when they hold a value. All network work runs in the view-model's tester service.
/// </summary>
internal sealed class SmtpTesterPanel : UserControl, IDisposable
{
    private const double LabelWidth = 170;

    /// <summary>The window hosting the tab, for dialogs and file pickers.</summary>
    private Window Owner => TopLevel.GetTopLevel(this) as Window ?? throw new InvalidOperationException("The SMTP tester is not in a window.");

    public SmtpTesterViewModel ViewModel => _vm;

    public void Dispose() => _vm.Dispose();
    private readonly SmtpTesterViewModel _vm;
    private TextBox? _logBox;

    public SmtpTesterPanel(SmtpTesterViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        vm.ConfirmSend = ConfirmSendAsync;

        var left = new DockPanel();
        var actions = Actions();
        DockPanel.SetDock(actions, Dock.Bottom);
        left.Children.Add(actions);
        left.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 12, 0),
            Content = new StackPanel { Spacing = Styling.Theme.SectionGap, Children = { ServerCard(), ConnectionOptions(), MessageCard(), MessageOptions(), Envelope() } },
        });

        var root = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 440 }, new ColumnDefinition(6, GridUnitType.Pixel), new ColumnDefinition(1, GridUnitType.Star) { MinWidth = 300 } },
            Margin = new Thickness(0, Styling.Theme.TightGap, 0, 0),
        };
        root.Children.Add(left);
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };
        Grid.SetColumn(splitter, 1);
        root.Children.Add(splitter);
        var right = Results();
        Grid.SetColumn(right, 2);
        root.Children.Add(right);

        var dock = new DockPanel();
        var top = Profiles();
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);
        var banner = Banner("⚠ Certificate validation is off for this profile: any server certificate is accepted. Use it only for diagnostics.", nameof(vm.CertificateWarning));
        DockPanel.SetDock(banner, Dock.Top);
        dock.Children.Add(banner);
        var lab = Banner("⚠ Lab override: the password may be sent over an unencrypted connection. Use it only on an isolated test network.", nameof(vm.PlaintextWarning));
        DockPanel.SetDock(lab, Dock.Top);
        dock.Children.Add(lab);
        var status = new Border
        {
            Padding = new Thickness(0, 4),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = Bound(new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "status" } }, TextBlock.TextProperty, nameof(vm.Status)),
        };
        status.Bind(Border.BorderBrushProperty, status.GetResourceObservable(Styling.Theme.Keys.Border));
        DockPanel.SetDock(status, Dock.Bottom);
        dock.Children.Add(status);
        dock.Children.Add(root);
        Content = dock;

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.LogText)) ScrollLogToEnd();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape && vm.IsBusy)
            {
                vm.Cancel();
                e.Handled = true;
            }
        };
    }

    // ---------------- binding helpers ----------------
    private static T Bound<T>(T control, AvaloniaProperty property, string path, BindingMode mode = BindingMode.OneWay) where T : Control
    {
        control.Bind(property, new Binding(path) { Mode = mode });
        return control;
    }

    private static TextBox Text(string path, string placeholder = "", string tip = "")
    {
        var t = new TextBox { PlaceholderText = placeholder };
        if (tip.Length > 0) ToolTip.SetTip(t, tip);
        return Bound(t, TextBox.TextProperty, path, BindingMode.TwoWay);
    }

    private static NumericUpDown Number(string path, decimal min, decimal max) =>
        Bound(new NumericUpDown { Minimum = min, Maximum = max, Increment = 1, FormatString = "0", Width = 130, HorizontalAlignment = HorizontalAlignment.Left }, NumericUpDown.ValueProperty, path, BindingMode.TwoWay);

    private static ComboBox Combo(IEnumerable<string> items, string path, string tip = "")
    {
        var c = new ComboBox { ItemsSource = items.ToList(), MinWidth = 220 };
        if (tip.Length > 0) ToolTip.SetTip(c, tip);
        return Bound(c, SelectingItemsControl.SelectedIndexProperty, path, BindingMode.TwoWay);
    }

    private static CheckBox Check(string text, string path, string tip = "")
    {
        var c = new CheckBox { Content = text };
        if (tip.Length > 0) ToolTip.SetTip(c, tip);
        return Bound(c, ToggleButton.IsCheckedProperty, path, BindingMode.TwoWay);
    }

    /// <summary>A form whose labels line up across the cards and sections of the left column.</summary>
    private static Form NewForm()
    {
        var f = new Form();
        f.Grid.ColumnDefinitions[0].MinWidth = LabelWidth;
        return f;
    }

    private static Border Card(string title, Form form) =>
        TransferCalculatorWindow.Card(new StackPanel { Spacing = Styling.Theme.ControlGap, Children = { new TextBlock { Text = title, Classes = { "section" } }, form.Grid } });

    /// <summary>A collapsed section that opens by itself once <paramref name="holdsValue"/> is true (a loaded profile, a set override), never closing on its own.</summary>
    private Expander Section(string header, string tip, Control content, Func<bool> holdsValue)
    {
        var e = new Expander { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch, Content = content, IsExpanded = holdsValue() };
        AutomationProperties.SetName(e, header);
        ToolTip.SetTip(e, tip);
        _vm.PropertyChanged += (_, _) =>
        {
            if (!e.IsExpanded && holdsValue()) e.IsExpanded = true;
        };
        return e;
    }

    private static Border Banner(string text, string visiblePath)
    {
        var b = Ui.Banner(text, "warning");
        b.Margin = new Thickness(0, 0, 0, 6);
        AutomationProperties.SetName(b, text);
        return Bound(b, IsVisibleProperty, visiblePath);
    }

    // ---------------- profiles ----------------
    private Control Profiles()
    {
        var combo = new ComboBox { ItemsSource = _vm.ProfileNames, MinWidth = 240, PlaceholderText = "No profile" };
        AutomationProperties.SetName(combo, "Profile");
        Bound(combo, SelectingItemsControl.SelectedItemProperty, nameof(_vm.SelectedProfile), BindingMode.TwoWay);
        var include = Check("Include message", nameof(_vm.SaveMessageWithProfile), "Also save From, To, Subject, Message and the other message fields with the profile. Passwords are never saved in profiles.");
        var row = Ui.Row(
            new TextBlock { Text = "Profile", VerticalAlignment = VerticalAlignment.Center },
            combo,
            Ui.Button("Load", () =>
            {
                if (_vm.SelectedProfile is { } n) _vm.LoadProfile(n);
                return Task.CompletedTask;
            }),
            Ui.Button("Save", async () =>
            {
                var name = _vm.SelectedProfile ?? await Dialogs.PromptAsync(Owner, "Save profile", "Profile name:", _vm.Server.Trim());
                if (!string.IsNullOrWhiteSpace(name)) await _vm.SaveProfileAsync(name);
            }),
            Ui.Button("Save as…", async () =>
            {
                if (await Dialogs.PromptAsync(Owner, "Save profile as", "Profile name:", _vm.SelectedProfile ?? _vm.Server.Trim()) is { } name) await _vm.SaveProfileAsync(name);
            }),
            Ui.Button("Rename…", async () =>
            {
                if (_vm.SelectedProfile is not { } old) return;
                if (await Dialogs.PromptAsync(Owner, "Rename profile", "New name:", old) is { } name && await _vm.RenameProfileAsync(old, name) is { } error)
                {
                    await Dialogs.MessageAsync(Owner, "Rename profile", error, false);
                }
            }),
            Ui.Button("Delete", async () =>
            {
                if (_vm.SelectedProfile is { } n && await Dialogs.MessageAsync(Owner, "Delete profile", $"Delete the profile '{n}'?", true)) await _vm.DeleteProfileAsync(n);
            }),
            include);
        row.Margin = new Thickness(0, Styling.Theme.SectionGap, 0, Styling.Theme.SectionGap);
        foreach (var c in row.Children.OfType<Control>()) c.VerticalAlignment = VerticalAlignment.Center;
        return Bound(row, IsEnabledProperty, nameof(_vm.IsIdle));
    }

    // ---------------- connection ----------------
    private Control ServerCard()
    {
        var f = NewForm();
        f.Add("SMTP server", Text(nameof(_vm.Server), "mail.example.com or 192.0.2.10",
            "Hostname or IP address. TLS checks the server certificate against this name and sends it as SNI, so an IP address usually fails the name check."));
        var portBox = Number(nameof(_vm.Port), 1, 65535);
        AutomationProperties.SetName(portBox, "Port");
        var port = Ui.Row(portBox);
        foreach (var p in new[] { 25, 587, 465 })
        {
            var b = new Button { Content = p.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            ToolTip.SetTip(b, p switch { 25 => "Relay or MX, with STARTTLS", 587 => "Submission, with STARTTLS", _ => "Submission, with implicit TLS" });
            AutomationProperties.SetName(b, $"Use port {p}");
            b.Click += (_, _) => _vm.ApplyPreset(p);
            port.Children.Add(b);
        }

        f.Add("Port", port);
        f.Add("Security", Combo(SmtpTesterViewModel.SecurityNames, nameof(_vm.SecurityIndex), "STARTTLS required never falls back to an unencrypted session."));
        f.Add("Authentication", Combo(SmtpTesterViewModel.AuthNames, nameof(_vm.AuthIndex)));

        var cred = new ComboBox { ItemsSource = _vm.Credentials, HorizontalAlignment = HorizontalAlignment.Stretch };
        Bound(cred, SelectingItemsControl.SelectedItemProperty, nameof(_vm.Credential), BindingMode.TwoWay);
        ToolTip.SetTip(cred, "Type the password for this session, or use one stored, encrypted, in the Credential Manager.");
        var pass = Text(nameof(_vm.Password));
        Bound(pass, TextBox.PasswordCharProperty, nameof(_vm.PasswordChar));
        AutomationProperties.SetName(pass, "Password");
        var reveal = new ToggleButton { Content = "Show" };
        AutomationProperties.SetName(reveal, "Show password");
        Bound(reveal, ToggleButton.IsCheckedProperty, nameof(_vm.RevealPassword), BindingMode.TwoWay);
        var store = Ui.Button("Save to Credential Manager…", async () =>
        {
            if (await _vm.SavePasswordToCredentialManagerAsync() is { } error) await Dialogs.MessageAsync(Owner, "Credential Manager", error, false);
        });
        ToolTip.SetTip(store, "Encrypt the password in the Credential Manager so a profile can refer to it. Profiles never contain passwords.");
        var passRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = Styling.Theme.ControlGap };
        Grid.SetColumn(reveal, 1);
        passRow.Children.Add(pass);
        passRow.Children.Add(reveal);

        // a form of its own, hidden as a whole: hidden grid rows would still add their row spacing
        var auth = NewForm();
        auth.Add("Password source", cred);
        auth.Add("Username", Text(nameof(_vm.UserName)));
        auth.Add("Password", Bound(passRow, IsEnabledProperty, nameof(_vm.TypedPassword)));
        auth.Add("", Bound(store, IsEnabledProperty, nameof(_vm.TypedPassword)));
        store.HorizontalAlignment = HorizontalAlignment.Left;
        Bound(auth.Grid, IsVisibleProperty, nameof(_vm.UsesAuth));
        return TransferCalculatorWindow.Card(new StackPanel
        {
            Spacing = Styling.Theme.ControlGap,
            Children = { new TextBlock { Text = "Server", Classes = { "section" } }, f.Grid, auth.Grid },
        });
    }

    private Control ConnectionOptions()
    {
        var f = NewForm();
        f.Add("Connection timeout (s)", Number(nameof(_vm.ConnectTimeout), 1, 600));
        f.Add("Operation timeout (s)", Number(nameof(_vm.OperationTimeout), 1, 600));
        f.Add("EHLO name", Text(nameof(_vm.EhloName), $"Default: {_vm.DefaultEhlo}", "The name this computer announces in EHLO."));
        f.Add("Authentication mechanism", Bound(Combo(SmtpTesterViewModel.Mechanisms, nameof(_vm.MechanismIndex),
            "Auto chooses the strongest password mechanism the server offers. OAuth (XOAUTH2, OAUTHBEARER) is not supported."), IsEnabledProperty, nameof(_vm.UsesAuth)));
        f.Full(Check("Validate server certificate", nameof(_vm.ValidateCertificate), "Turn off only to diagnose a server with a self-signed or mismatched certificate."));
        f.Full(Bound(Check("Allow authentication without encryption (lab only)", nameof(_vm.AllowPlaintextAuth),
            "Sends the password over an unencrypted connection when Security is None. Use only on an isolated test network."), IsEnabledProperty, nameof(_vm.UsesAuth)));
        return Section("Connection options", "Timeouts, EHLO name, authentication mechanism and certificate checks", f.Grid, () => _vm.HasConnectionOptions);
    }

    // ---------------- message ----------------
    private Control MessageCard()
    {
        var f = NewForm();
        f.Add("From", Text(nameof(_vm.From), "Name <sender@example.com>"));
        f.Add("To", Text(nameof(_vm.To), "One or more addresses", "Separate addresses with a comma or a semicolon."));
        f.Add("Subject", Text(nameof(_vm.Subject)));
        var body = Text(nameof(_vm.Body));
        body.AcceptsReturn = true;
        body.TextWrapping = TextWrapping.Wrap;
        body.Height = 150;
        body.FontFamily = ToolKit.Mono;
        f.Add("Message", body);
        var gen = Ui.Button("Generate test message", () =>
        {
            _vm.GenerateTestMessage();
            return Task.CompletedTask;
        });
        gen.HorizontalAlignment = HorizontalAlignment.Left;
        ToolTip.SetTip(gen, "Fill in the subject and message with a marked diagnostic message, a timestamp and a unique test ID.");
        f.Add("", gen);
        return Card("Message", f);
    }

    private Control MessageOptions()
    {
        var f = NewForm();
        f.Add("Cc", Text(nameof(_vm.Cc)));
        f.Add("Bcc", Text(nameof(_vm.Bcc), "", "Bcc addresses are only in the SMTP envelope, never in the message headers."));
        f.Add("Body format", Combo(SmtpTesterViewModel.BodyFormatNames, nameof(_vm.BodyFormatIndex)));

        var list = new ListBox { ItemsSource = _vm.Attachments, Height = 72 };
        AutomationProperties.SetName(list, "Attachments");
        ToolTip.SetTip(list, "The log records attachment names and sizes, never their content.");
        var add = Ui.Button("Add…", async () =>
        {
            var files = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Add attachments", AllowMultiple = true });
            foreach (var file in files)
            {
                if (file.TryGetLocalPath() is { } p && !_vm.Attachments.Contains(p)) _vm.Attachments.Add(p);
            }
        });
        AutomationProperties.SetName(add, "Add attachments");
        var remove = Ui.Button("Remove", () =>
        {
            if (list.SelectedItem is string s) _vm.Attachments.Remove(s);
            return Task.CompletedTask;
        });
        AutomationProperties.SetName(remove, "Remove attachment");
        var att = new DockPanel();
        var buttons = new StackPanel { Spacing = Styling.Theme.TightGap, Margin = new Thickness(Styling.Theme.ControlGap, 0, 0, 0), Children = { add, remove } };
        DockPanel.SetDock(buttons, Dock.Right);
        att.Children.Add(buttons);
        att.Children.Add(list);
        f.Add("Attachments", att);
        return Section("More message options", "Cc, Bcc, body format and attachments", f.Grid, () => _vm.HasMoreMessageOptions);
    }

    private Control Envelope()
    {
        var f = NewForm();
        var sender = Text(nameof(_vm.EnvelopeSender), "", "Leave empty to use the From address. Set it to test MAIL FROM separately from the message headers.");
        Bound(sender, TextBox.PlaceholderTextProperty, nameof(_vm.EnvelopeSenderAuto));
        f.Add("SMTP sender (MAIL FROM)", sender);
        var rcpts = Text(nameof(_vm.EnvelopeRecipients), "", "Leave empty to use To, Cc and Bcc. Separate addresses with a comma or a semicolon.");
        Bound(rcpts, TextBox.PlaceholderTextProperty, nameof(_vm.EnvelopeRecipientsAuto));
        f.Add("SMTP recipients (RCPT TO)", rcpts);
        var notes = Bound(new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "warning" } }, TextBlock.TextProperty, nameof(_vm.EnvelopeNotes));
        notes.Bind(IsVisibleProperty, new Binding(nameof(_vm.EnvelopeNotes)) { Converter = Avalonia.Data.Converters.StringConverters.IsNotNullOrEmpty });
        f.Full(notes);
        return Section("SMTP envelope", "MAIL FROM and RCPT TO come from From, To, Cc and Bcc unless you set them here.", f.Grid, () => _vm.HasEnvelopeOverride);
    }

    // ---------------- actions ----------------
    private Control Actions()
    {
        Button Act(string text, Func<Task> run, string tip, bool accent = false)
        {
            var b = Ui.Button(text, run, accent);
            ToolTip.SetTip(b, tip);
            return Bound(b, IsEnabledProperty, nameof(_vm.IsIdle));
        }

        var cancel = Ui.Button("Cancel", () =>
        {
            _vm.Cancel();
            return Task.CompletedTask;
        });
        ToolTip.SetTip(cancel, "Stop and close the connection (Esc)");
        Bound(cancel, IsEnabledProperty, nameof(_vm.IsBusy));
        var row = Ui.Row(
            Act("Test connection", _vm.TestConnectionAsync, "DNS, TCP, greeting, TLS and authentication. Sends no MAIL FROM, RCPT TO or message."),
            Act("Test recipients", _vm.TestRecipientsAsync, "MAIL FROM and RCPT TO for each recipient, then RSET. Sends no message."),
            Act("Send test email", _vm.SendAsync, "Sends the message after you confirm the server and recipients.", accent: true),
            cancel);
        row.Margin = new Thickness(0, Styling.Theme.SectionGap, 12, 10);

        var validation = Bound(new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 12, 0) }, TextBlock.TextProperty, nameof(_vm.ValidationText));
        validation.Bind(IsVisibleProperty, new Binding(nameof(_vm.ValidationText)) { Converter = Avalonia.Data.Converters.StringConverters.IsNotNullOrEmpty });
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Assertive);
        return new StackPanel { Children = { validation, row } };
    }

    // ---------------- results and log ----------------
    private Control Results()
    {
        var empty = Form.Info("Run a test to see the result of each stage here.");
        empty.Bind(IsVisibleProperty, new Binding(nameof(_vm.HasResults)) { Converter = Avalonia.Data.Converters.BoolConverters.Not });

        var headline = Bound(new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold, FontSize = Styling.Theme.TypeScale.Section }, TextBlock.TextProperty, nameof(_vm.Headline));
        AutomationProperties.SetName(headline, "Result");
        AutomationProperties.SetLiveSetting(headline, AutomationLiveSetting.Polite);
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(_vm.HeadlineState)) Styling.Theme.SetState(headline, _vm.HeadlineState);
        };
        var note = Bound(new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "hint" } }, TextBlock.TextProperty, nameof(_vm.Note));
        note.Bind(IsVisibleProperty, new Binding(nameof(_vm.Note)) { Converter = Avalonia.Data.Converters.StringConverters.IsNotNullOrEmpty });

        var stageList = new ItemsControl { ItemsSource = _vm.Stages, ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SmtpStageRow>((r, _) => StageRow(r), supportsRecycling: false) };
        AutomationProperties.SetName(stageList, "Results by stage");
        var stages = TransferCalculatorWindow.Card(new StackPanel { Children = { TableHeader("Stage", "Status", "Code", "Duration"), stageList } });

        var recipients = new ItemsControl { ItemsSource = _vm.Recipients, ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SmtpRecipientRow>((r, _) => RecipientRow(r), supportsRecycling: false) };
        AutomationProperties.SetName(recipients, "Recipients");
        var recipientsCard = TransferCalculatorWindow.Card(new StackPanel { Children = { TableHeader("Recipient", "Status", "Code", ""), recipients } });
        _vm.Recipients.CollectionChanged += (_, _) => recipientsCard.IsVisible = _vm.Recipients.Count > 0;
        recipientsCard.IsVisible = false;

        var results = new StackPanel { Spacing = Styling.Theme.ControlGap, Children = { headline, note, stages, recipientsCard } };
        results.Bind(IsVisibleProperty, new Binding(nameof(_vm.HasResults)));

        var body = new StackPanel
        {
            Spacing = Styling.Theme.SectionGap, Margin = new Thickness(Styling.Theme.ControlGap, 0, 0, Styling.Theme.SectionGap),
            Children = { new TextBlock { Text = "Results", Classes = { "section" } }, empty, results, Log() },
        };
        return new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 4, 0) };
    }

    private Expander Log()
    {
        _logBox = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontFamily = ToolKit.Mono, FontSize = Styling.Theme.TypeScale.Small, Height = 280,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_logBox, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_logBox, "SMTP session log");
        Bound(_logBox, TextBox.TextProperty, nameof(_vm.LogText));
        var buttons = Ui.Row(
            ToolKit.CopyButton(this, _vm.ExportLog, "Copy log"),
            Ui.Button("Save log…", SaveLogAsync),
            Ui.Button("Clear log", () =>
            {
                _vm.ClearLog();
                return Task.CompletedTask;
            }));
        var log = new Expander
        {
            Header = "SMTP session log", HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Spacing = Styling.Theme.ControlGap, Children = { buttons, _logBox } },
        };
        AutomationProperties.SetName(log, "SMTP session log");
        ToolTip.SetTip(log, "Every command and reply of the session. Passwords, authentication data and message content are never recorded; copy and save export the same text.");
        return log;
    }

    private static Grid Columns(Control stage, Control status, Control code, Control duration)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,96,80,60"), ColumnSpacing = Styling.Theme.ControlGap };
        Grid.SetColumn(status, 1);
        Grid.SetColumn(code, 2);
        Grid.SetColumn(duration, 3);
        g.Children.Add(stage);
        g.Children.Add(status);
        g.Children.Add(code);
        g.Children.Add(duration);
        return g;
    }

    private static Control TableHeader(string a, string b, string c, string d)
    {
        TextBlock H(string t) => new() { Text = t, Classes = { "label" }, FontSize = Styling.Theme.TypeScale.Caption, FontWeight = FontWeight.SemiBold };
        var g = Columns(H(a), H(b), H(c), H(d));
        g.Margin = new Thickness(0, 0, 0, Styling.Theme.TightGap);
        AutomationProperties.SetAccessibilityView(g, AccessibilityView.Raw); // each row's name states its columns
        return g;
    }

    /// <summary>Stage | status | code | duration on one line; what went wrong and what to do only below a stage that needs attention.</summary>
    private static Control StageRow(SmtpStageRow? r)
    {
        if (r is null) return new TextBlock();
        var status = new TextBlock { Text = r.Status, FontWeight = r.Raw == StageOutcome.Failed ? FontWeight.SemiBold : FontWeight.Normal };
        Styling.Theme.SetState(status, r.Raw switch { StageOutcome.Failed => "error", StageOutcome.Warning or StageOutcome.Cancelled => "warning", StageOutcome.Success => "success", _ => null });
        var panel = new StackPanel
        {
            Margin = new Thickness(0, 3),
            Children = { Columns(new TextBlock { Text = r.Stage, TextTrimming = TextTrimming.CharacterEllipsis }, status, new TextBlock { Text = r.Code, FontFamily = ToolKit.Mono }, new TextBlock { Text = r.Duration, Classes = { "label" } }) },
        };
        if (r.Detail.Length > 0) panel.Children.Add(new SelectableTextBlock { Text = r.Detail, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 2, 0, 2) });
        if (r.Tip.Length > 0) ToolTip.SetTip(panel, r.Tip);
        AutomationProperties.SetName(panel, string.Join(", ", new[] { r.Stage, r.Status, r.Code, r.Duration }.Where(s => s.Length > 0)) + (r.Detail.Length > 0 ? ". " + r.Detail : ""));
        return panel;
    }

    private static Control RecipientRow(SmtpRecipientRow? r)
    {
        if (r is null) return new TextBlock();
        var status = new TextBlock { Text = r.Status };
        Styling.Theme.SetState(status, r.Accepted ? "success" : "error");
        var panel = new StackPanel
        {
            Margin = new Thickness(0, 3),
            Children = { Columns(new TextBlock { Text = r.Address, TextTrimming = TextTrimming.CharacterEllipsis }, status, new TextBlock { Text = r.Code, FontFamily = ToolKit.Mono }, new TextBlock()) },
        };
        if (r.Detail.Length > 0) panel.Children.Add(new SelectableTextBlock { Text = r.Detail, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 2, 0, 2) });
        AutomationProperties.SetName(panel, $"{r.Address}, {r.Status}, {r.Code}" + (r.Detail.Length > 0 ? ". " + r.Detail : ""));
        return panel;
    }

    private void ScrollLogToEnd()
    {
        if (_logBox?.Text is { } t) _logBox.CaretIndex = t.Length;
    }

    private async Task SaveLogAsync()
    {
        var file = await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save SMTP session log",
            SuggestedFileName = $"smtp-session-{DateTime.Now:yyyyMMdd-HHmmss}.log",
            DefaultExtension = "log",
            FileTypeChoices = [new FilePickerFileType("Log file") { Patterns = ["*.log", "*.txt"] }],
        });
        if (file is null) return;
        await using var s = await file.OpenWriteAsync();
        s.SetLength(0);
        await using var w = new StreamWriter(s, new System.Text.UTF8Encoding(false));
        await w.WriteAsync(_vm.ExportLog()); // the same redacted text the window shows
        _vm.Status = "Log saved. Secrets are never recorded.";
    }

    private async Task<SmtpSendDecision?> ConfirmSendAsync(string summary)
    {
        var d = Ui.Window("Send test email", 560, 360);
        d.Height = double.NaN;
        d.MinHeight = 0;
        d.SizeToContent = SizeToContent.Height;
        d.ShowInTaskbar = false;
        var partial = new CheckBox { Content = "Send to the accepted recipients if some are rejected" };
        ToolTip.SetTip(partial, "Off: stop before DATA when any recipient is rejected, so nothing is sent.");
        SmtpSendDecision? result = null;
        var send = Ui.Button("Send", () =>
        {
            result = new SmtpSendDecision(partial.IsChecked == true);
            d.Close();
            return Task.CompletedTask;
        }, accent: true);
        var cancel = Ui.Button("Cancel", () =>
        {
            d.Close();
            return Task.CompletedTask;
        });
        cancel.IsCancel = true;
        d.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 12,
            Children = { new SelectableTextBlock { Text = summary, TextWrapping = TextWrapping.Wrap }, partial, Ui.Row(send, cancel) },
        };
        d.Opened += (_, _) => cancel.Focus();
        await d.ShowDialog(Owner);
        return result;
    }
}
