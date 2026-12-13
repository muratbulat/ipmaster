using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using IPMaster.Desktop.ViewModels;
using IPMaster.Infrastructure.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace IPMaster.Desktop.Views;

/// <summary>
/// SMTP Tools → Server and mail capture tab (D-138): a local SMTP server that keeps every message it receives for inspection.
/// The simple path is address, port, Start; TLS, authentication and limits are under Advanced settings. Messages are shown
/// as text only (no script, no remote resource, no attachment is ever opened).
/// </summary>
internal sealed class MailCapturePanel : UserControl, IDisposable
{
    private readonly MailCaptureViewModel _vm;
    private readonly Action<MailCaptureViewModel> _useInTester;
    private DataGrid? _grid;
    private TabControl? _viewTabs;

    public MailCapturePanel(MailCaptureViewModel vm, Action<MailCaptureViewModel> useInTester)
    {
        _vm = vm;
        _useInTester = useInTester;
        DataContext = vm;
        vm.ConfirmExposure = ConfirmExposureAsync;

        var dock = new DockPanel();
        var top = ServerBar();
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);
        var exposed = Ui.Banner("⚠ Other computers can send mail to this capture server. Messages are stored here only, never relayed or forwarded.", "warning");
        AutomationProperties.SetName(exposed, "Other computers can send mail to this capture server");
        exposed.Margin = new Thickness(0, 0, 0, 6);
        exposed.Bind(IsVisibleProperty, new Binding(nameof(vm.Exposed)));
        DockPanel.SetDock(exposed, Dock.Top);
        dock.Children.Add(exposed);
        var advanced = Advanced();
        DockPanel.SetDock(advanced, Dock.Top);
        dock.Children.Add(advanced);

        var main = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(3, GridUnitType.Star) { MinWidth = 320 }, new ColumnDefinition(6, GridUnitType.Pixel), new ColumnDefinition(2, GridUnitType.Star) { MinWidth = 300 } },
            Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0),
        };
        main.Children.Add(MessageList());
        var splitter = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent };
        Grid.SetColumn(splitter, 1);
        main.Children.Add(splitter);
        var viewer = Viewer();
        Grid.SetColumn(viewer, 2);
        main.Children.Add(viewer);
        dock.Children.Add(main);
        Content = dock;
    }

    public MailCaptureViewModel ViewModel => _vm;

    private Window Owner => TopLevel.GetTopLevel(this) as Window ?? throw new InvalidOperationException("The mail capture is not in a window.");

    public void Dispose() => _vm.Dispose();

    private static T Bound<T>(T control, AvaloniaProperty property, string path, BindingMode mode = BindingMode.OneWay) where T : Control
    {
        control.Bind(property, new Binding(path) { Mode = mode });
        return control;
    }

    private static NumericUpDown Number(string path, string name, decimal min, decimal max, double width = 110)
    {
        var n = new NumericUpDown { Minimum = min, Maximum = max, Increment = 1, FormatString = "0", Width = width, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(n, name);
        return Bound(n, NumericUpDown.ValueProperty, path, BindingMode.TwoWay);
    }

    // ---------------- server ----------------
    private Control ServerBar()
    {
        var address = Bound(new TextBox { Width = 170 }, TextBox.TextProperty, nameof(_vm.ListenAddress), BindingMode.TwoWay);
        AutomationProperties.SetName(address, "Listen address");
        ToolTip.SetTip(address, "127.0.0.1 accepts mail from this computer only. 0.0.0.0 or another address of this computer lets other computers connect, after a confirmation.");
        var port = Number(nameof(_vm.Port), "Port", 1, 65535);
        var settings = Ui.Row(Label("Listen address", address), address, Label("Port", port), port);
        Bound(settings, IsEnabledProperty, nameof(_vm.IsIdle));

        var start = Ui.Button("Start", _vm.StartAsync, accent: true);
        ToolTip.SetTip(start, "Start listening. The server never starts by itself.");
        Bound(start, IsEnabledProperty, nameof(_vm.IsIdle));
        var stop = Ui.Button("Stop", _vm.StopAsync);
        ToolTip.SetTip(stop, "Stop listening and close every session");
        Bound(stop, IsEnabledProperty, nameof(_vm.IsRunning));
        var test = Ui.Button("Test with client tester", () =>
        {
            _useInTester(_vm);
            return Task.CompletedTask;
        });
        ToolTip.SetTip(test, "Switch to the client tester, set up to send to this capture server");
        Bound(test, IsEnabledProperty, nameof(_vm.IsRunning));

        var status = Bound(new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }, TextBlock.TextProperty, nameof(_vm.Status));
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(status, "Server status");
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(_vm.StatusState)) Styling.Theme.SetState(status, _vm.StatusState.Length > 0 ? _vm.StatusState : null);
        };

        var validation = Bound(new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap }, TextBlock.TextProperty, nameof(_vm.ValidationText));
        validation.Bind(IsVisibleProperty, new Binding(nameof(_vm.ValidationText)) { Converter = StringConverters.IsNotNullOrEmpty });
        AutomationProperties.SetLiveSetting(validation, AutomationLiveSetting.Assertive);

        var row = Ui.Row(settings, start, stop, test);
        foreach (var c in row.Children.OfType<Control>()) c.VerticalAlignment = VerticalAlignment.Center;
        return new StackPanel { Spacing = Styling.Theme.TightGap, Margin = new Thickness(0, Styling.Theme.SectionGap, 0, Styling.Theme.SectionGap), Children = { row, status, validation } };
    }

    private static Label Label(string text, Control target) => new() { Content = text, Target = target, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0) };

    private Control Advanced()
    {
        var f = new Form();
        f.Grid.ColumnDefinitions[0].MinWidth = 170;
        var security = Bound(new ComboBox { ItemsSource = MailCaptureViewModel.SecurityNames, MinWidth = 220 }, SelectingItemsControl.SelectedIndexProperty, nameof(_vm.SecurityIndex), BindingMode.TwoWay);
        ToolTip.SetTip(security, "STARTTLS: clients upgrade a plain connection. Implicit TLS: TLS from the first byte, as on port 465.");
        f.Add("Security", security);
        var cert = Bound(new ComboBox { ItemsSource = MailCaptureViewModel.CertificateNames, MinWidth = 220 }, SelectingItemsControl.SelectedIndexProperty, nameof(_vm.CertificateIndex), BindingMode.TwoWay);
        ToolTip.SetTip(cert, "Temporary: a self-signed certificate created in memory when the server starts, never installed. Clients must be told not to validate it.");
        foreach (var c in f.AddPair("Certificate", cert)) Bound(c, IsVisibleProperty, nameof(_vm.UsesTls));

        var path = Bound(new TextBox(), TextBox.TextProperty, nameof(_vm.CertificatePath), BindingMode.TwoWay);
        AutomationProperties.SetName(path, "Certificate file");
        var browse = Ui.Button("Browse…", async () =>
        {
            var files = await Owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a certificate", AllowMultiple = false, FileTypeFilter = [new FilePickerFileType("PKCS #12 certificate") { Patterns = ["*.pfx", "*.p12"] }],
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } p) _vm.CertificatePath = p;
        });
        AutomationProperties.SetName(browse, "Browse for a certificate file");
        var certPassword = Bound(new TextBox { PasswordChar = '•' }, TextBox.TextProperty, nameof(_vm.CertificatePassword), BindingMode.TwoWay);
        ToolTip.SetTip(certPassword, "Kept for this session only, never saved");
        foreach (var c in f.AddPair("Certificate file", Form.WithButton(path, browse)).Concat(f.AddPair("Certificate password", certPassword))) Bound(c, IsVisibleProperty, nameof(_vm.UsesCertificateFile));

        f.Full(Bound(new CheckBox { Content = "Require authentication" }, ToggleButton.IsCheckedProperty, nameof(_vm.RequireAuthentication), BindingMode.TwoWay));
        var user = Bound(new TextBox(), TextBox.TextProperty, nameof(_vm.UserName), BindingMode.TwoWay);
        var password = Bound(new TextBox { PasswordChar = '•' }, TextBox.TextProperty, nameof(_vm.Password), BindingMode.TwoWay);
        ToolTip.SetTip(password, "The password clients must use. Kept for this session only, never saved.");
        foreach (var c in f.AddPair("Username", user).Concat(f.AddPair("Password", password))) Bound(c, IsVisibleProperty, nameof(_vm.RequireAuthentication));

        f.Add("Maximum message size (MB)", Number(nameof(_vm.MaxMessageMegabytes), "Maximum message size in megabytes", 1, Core.Tools.MailCapture.MaxMessageMegabytesLimit));
        f.Add("Maximum connections", Number(nameof(_vm.MaxConnections), "Maximum connections", 1, Core.Tools.MailCapture.MaxConnectionsLimit));
        f.Add("Messages kept", Number(nameof(_vm.MaxMessages), "Messages kept", 1, Core.Tools.MailCapture.MaxMessagesLimit));
        f.Add("Storage limit (MB)", Number(nameof(_vm.MaxStorageMegabytes), "Storage limit in megabytes", 1, Core.Tools.MailCapture.MaxStorageMegabytesLimit));
        var history = Bound(new CheckBox { Content = "Keep message history" }, ToggleButton.IsCheckedProperty, nameof(_vm.KeepHistory), BindingMode.TwoWay);
        ToolTip.SetTip(history, _vm.HistoryNote);
        f.Full(history);
        f.Full(Bound(Form.Info(_vm.HistoryNote), IsVisibleProperty, nameof(_vm.KeepHistory)));
        Bound(f.Grid, IsEnabledProperty, nameof(_vm.IsIdle));

        var e = new Expander { Header = "Advanced settings", HorizontalAlignment = HorizontalAlignment.Stretch, Content = f.Grid, IsExpanded = _vm.HasAdvancedSettings };
        AutomationProperties.SetName(e, "Advanced settings");
        ToolTip.SetTip(e, "TLS, authentication, limits and message history");
        return e;
    }

    // ---------------- messages ----------------
    private Control MessageList()
    {
        var search = Bound(new TextBox { PlaceholderText = "Search From, To and Subject" }, TextBox.TextProperty, nameof(_vm.Search), BindingMode.TwoWay);
        AutomationProperties.SetName(search, "Search messages");
        _grid = Ui.Grid(("Received", nameof(CapturedMailRow.Received), 120), ("From", nameof(CapturedMailRow.From), 0), ("To", nameof(CapturedMailRow.To), 0),
            ("Subject", nameof(CapturedMailRow.Subject), 0), ("Size", nameof(CapturedMailRow.Size), 80), ("Attachments", nameof(CapturedMailRow.Attachments), 90));
        _grid.ItemsSource = _vm.Messages;
        AutomationProperties.SetName(_grid, "Captured messages");
        _grid.Bind(DataGrid.SelectedItemProperty, new Binding(nameof(_vm.Selected)) { Mode = BindingMode.TwoWay });

        var empty = Form.Info("No messages yet. Start the server and send mail to it, or use Test with client tester.");
        empty.Bind(IsVisibleProperty, new Binding(nameof(_vm.HasMessages)) { Converter = BoolConverters.Not });

        var export = Ui.Button("Export .eml…", ExportAsync);
        ToolTip.SetTip(export, "Save the selected messages as .eml files, exactly as received");
        var delete = Ui.Button("Delete", () =>
        {
            _vm.Delete(SelectedMails());
            return Task.CompletedTask;
        });
        ToolTip.SetTip(delete, "Delete the selected messages, from the history too");
        foreach (var b in new[] { export, delete }) Bound(b, IsEnabledProperty, nameof(_vm.HasSelection));
        var clear = Ui.Button("Clear", async () =>
        {
            if (await Dialogs.MessageAsync(Owner, "Clear messages", "Delete every captured message, from the history too?", true)) _vm.Clear();
        });
        Bound(clear, IsEnabledProperty, nameof(_vm.HasMessages));

        var top = new StackPanel { Spacing = Styling.Theme.ControlGap, Margin = new Thickness(0, 0, 0, Styling.Theme.ControlGap), Children = { search, empty } };
        var buttons = Ui.Row(export, delete, clear);
        buttons.Margin = new Thickness(0, Styling.Theme.ControlGap, 0, 0);
        var dock = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        dock.Children.Add(top);
        dock.Children.Add(buttons);
        dock.Children.Add(_grid);
        return dock;
    }

    private List<Core.Tools.CapturedMail> SelectedMails() => _grid?.SelectedItems.OfType<CapturedMailRow>().Select(r => r.Mail).ToList() ?? [];

    private async Task ExportAsync()
    {
        var mails = SelectedMails();
        if (mails.Count == 0) return;
        if (mails.Count == 1)
        {
            var file = await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export message", SuggestedFileName = Core.Tools.MailCapture.FileName(mails[0]), DefaultExtension = "eml",
                FileTypeChoices = [new FilePickerFileType("Email message") { Patterns = ["*.eml"] }],
            });
            if (file is null || _vm.Raw(mails[0]) is not { } raw) return;
            await using var s = await file.OpenWriteAsync();
            s.SetLength(0);
            await s.WriteAsync(raw);
            return;
        }

        var folders = await Owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"Export {mails.Count} messages to a folder" });
        if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { } dir) return;
        foreach (var m in mails)
        {
            if (_vm.Raw(m) is not { } raw) continue;
            var path = Path.Combine(dir, Core.Tools.MailCapture.FileName(m));
            for (var i = 2; File.Exists(path); i++) path = Path.Combine(dir, Path.GetFileNameWithoutExtension(Core.Tools.MailCapture.FileName(m)) + $" ({i}).eml");
            await File.WriteAllBytesAsync(path, raw);
        }
    }

    // ---------------- viewer ----------------
    private Control Viewer()
    {
        SelectableTextBlock Value(string path)
        {
            var t = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
            t.Bind(TextBlock.TextProperty, new Binding("Selected.Mail." + path));
            return t;
        }

        var subject = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold, FontSize = Styling.Theme.TypeScale.Section };
        subject.Bind(TextBlock.TextProperty, new Binding("Selected.Subject"));
        AutomationProperties.SetName(subject, "Subject");
        var envelope = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "hint" } };
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(_vm.Selected)) return;
            envelope.Text = _vm.Selected?.Mail is { } m
                ? $"MAIL FROM {(m.EnvelopeFrom.Length > 0 ? m.EnvelopeFrom : "<>")} · RCPT TO {string.Join(", ", m.EnvelopeTo)} · from {m.Client}{(m.Secure ? " over TLS" : "")}{(m.AuthenticatedUser.Length > 0 ? $" as {m.AuthenticatedUser}" : "")}"
                : "";
        };
        var head = new StackPanel
        {
            Spacing = Styling.Theme.TightGap,
            Children = { subject, TransferCalculatorWindow.Rows(("From", Value(nameof(Core.Tools.CapturedMail.From))), ("To", Value(nameof(Core.Tools.CapturedMail.To))), ("Received", Bound(new SelectableTextBlock(), TextBlock.TextProperty, "Selected.Received"))), envelope },
        };

        TextBox Box(string path, string name, bool mono)
        {
            var b = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = mono ? TextWrapping.NoWrap : TextWrapping.Wrap };
            if (mono)
            {
                b.FontFamily = ToolKit.Mono;
                b.FontSize = Styling.Theme.TypeScale.Small;
                ScrollViewer.SetHorizontalScrollBarVisibility(b, ScrollBarVisibility.Auto);
            }

            AutomationProperties.SetName(b, name);
            b.Bind(TextBox.TextProperty, new Binding("Content." + path));
            return b;
        }

        var htmlNote = Bound(new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "hint" }, Margin = new Thickness(0, 0, 0, Styling.Theme.TightGap) }, TextBlock.TextProperty, nameof(_vm.HtmlNote));
        var html = new DockPanel();
        DockPanel.SetDock(htmlNote, Dock.Top);
        html.Children.Add(htmlNote);
        html.Children.Add(Box(nameof(MailCaptureContent.HtmlText), "HTML as text", false));

        var attachments = new ListBox
        {
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<MailAttachment>((a, _) => new TextBlock
            {
                Text = a is null ? "" : $"{a.FileName} · {a.ContentType} · {MailCaptureViewModel.Size(a.Size)}",
            }),
        };
        attachments.Bind(ItemsControl.ItemsSourceProperty, new Binding("Content.Attachments"));
        AutomationProperties.SetName(attachments, "Attachments");
        var save = Ui.Button("Save attachment…", () => SaveAttachmentAsync(attachments.SelectedItem as MailAttachment));
        ToolTip.SetTip(save, "Save the attachment to a file. IPMaster never opens or runs attachments.");
        save.Bind(IsEnabledProperty, new Binding(nameof(ListBox.SelectedItem)) { Source = attachments, Converter = ObjectConverters.IsNotNull });
        var attachmentsNote = Form.Info("Attachments are never opened or run here. Save one to inspect it with a program you trust.");
        var attachmentsPanel = new DockPanel();
        DockPanel.SetDock(attachmentsNote, Dock.Top);
        DockPanel.SetDock(save, Dock.Bottom);
        save.Margin = new Thickness(0, Styling.Theme.ControlGap, 0, 0);
        save.HorizontalAlignment = HorizontalAlignment.Left;
        attachmentsNote.Margin = new Thickness(0, 0, 0, Styling.Theme.TightGap);
        attachmentsPanel.Children.Add(attachmentsNote);
        attachmentsPanel.Children.Add(save);
        attachmentsPanel.Children.Add(attachments);

        _viewTabs = new TabControl
        {
            Classes = { "compact" },
            Items =
            {
                new TabItem { Header = "Text", Content = Box(nameof(MailCaptureContent.Text), "Plain text", false) },
                new TabItem { Header = "HTML", Content = html },
                new TabItem { Header = "Headers", Content = Box(nameof(MailCaptureContent.Headers), "Headers", true) },
                new TabItem { Header = "Source", Content = Box(nameof(MailCaptureContent.Source), "Raw MIME source", true) },
                new TabItem { Header = "Attachments", Content = attachmentsPanel },
            },
        };
        var copy = ToolKit.CopyButton(this, CurrentViewText, "Copy");
        ToolTip.SetTip(copy, "Copy the text of the open tab");
        copy.HorizontalAlignment = HorizontalAlignment.Left;
        copy.Margin = new Thickness(0, Styling.Theme.ControlGap, 0, 0);

        var view = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(copy, Dock.Bottom);
        view.Children.Add(head);
        view.Children.Add(copy);
        view.Children.Add(_viewTabs);
        view.Bind(IsVisibleProperty, new Binding(nameof(_vm.HasSelection)));

        var none = Form.Info("Select a message to see it here.");
        none.Bind(IsVisibleProperty, new Binding(nameof(_vm.HasSelection)) { Converter = BoolConverters.Not });
        return new Panel { Margin = new Thickness(Styling.Theme.ControlGap, 0, 0, 0), Children = { none, view } };
    }

    private string CurrentViewText() => _vm.Content is not { } c ? "" : (_viewTabs?.SelectedIndex ?? 0) switch
    {
        0 => c.Text,
        1 => c.HtmlText,
        2 => c.Headers,
        3 => c.Source,
        _ => string.Join(Environment.NewLine, c.Attachments.Select(a => $"{a.FileName}\t{a.ContentType}\t{a.Size}")),
    };

    private async Task SaveAttachmentAsync(MailAttachment? a)
    {
        if (a is null || _vm.Selected?.Mail is not { } m || _vm.Raw(m) is not { } raw) return;
        var file = await Owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Save attachment", SuggestedFileName = a.FileName });
        if (file is null) return;
        await using var s = await file.OpenWriteAsync();
        s.SetLength(0);
        await Task.Run(() => MailCaptureContent.SaveAttachment(raw, a.Index, s));
    }

    private async Task<bool> ConfirmExposureAsync(string question) => await Dialogs.MessageAsync(Owner, "Listen on the network", question, true);
}

/// <summary>
/// Tools → SMTP Tools (D-138): the SMTP client tester and the local server with mail capture, one tab each (D-111 tool tabs).
/// The command id of the client tester is unchanged; the capture tab has a command of its own.
/// </summary>
internal sealed class SmtpToolsWindow : ToolTabsWindow
{
    public const int ClientTab = 0;
    public const int CaptureTab = 1;

    /// <param name="testerVm">A prepared client tester view model (the website gallery sets a demo EHLO name); null = a new one.</param>
    public SmtpToolsWindow(MainWindowViewModel vm, int tab = ClientTab, SmtpTesterViewModel? testerVm = null)
        : base("SMTP Tools", 1180, 820, 820, 560)
    {
        var tester = new SmtpTesterPanel(testerVm ?? new SmtpTesterViewModel(vm, vm.Services.GetRequiredService<ISmtpTester>()));
        var historyDir = Path.Combine(vm.Services.GetRequiredService<Infrastructure.Configuration.SettingsStore>().Directory, "mail-capture");
        var capture = new MailCapturePanel(new MailCaptureViewModel(vm, historyDir), c =>
        {
            var (host, port, security, validate) = c.ClientTarget();
            tester.ViewModel.UseCaptureServer(host, port, security, validate, c.RequireAuthentication ? c.UserName.Trim() : null, c.RequireAuthentication ? c.Password : null);
            Tabs.SelectedIndex = ClientTab;
        });
        AddTabs(tab, ("Client tester", tester), ("Server & mail capture", capture));
    }

    public SmtpTesterPanel Tester => (SmtpTesterPanel)((TabItem)Tabs.Items[ClientTab]!).Content!;

    public MailCapturePanel Capture => (MailCapturePanel)((TabItem)Tabs.Items[CaptureTab]!).Content!;
}
