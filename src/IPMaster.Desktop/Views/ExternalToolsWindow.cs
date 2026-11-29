using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;
using IPMaster.Infrastructure.Management;
using IPMaster.Infrastructure.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Options → External Tools Manager (D-117): the external programs, drivers and Windows components IPMaster uses, their status,
/// saved paths and verified install routes. Window and layout only; rules are in <see cref="ExternalTools"/>, detection and
/// installs in <see cref="ExternalToolDetector"/> / <see cref="ExternalToolInstaller"/>, state in <see cref="ExternalToolsViewModel"/>.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The token source is disposed when each run ends.")]
internal sealed class ExternalToolsWindow : Window
{
    private readonly ExternalToolsViewModel _vm;
    private readonly DataGrid _grid;
    private readonly TextBlock _status = ToolKit.StatusLine();
    private readonly ProgressBar _progress = new() { Height = 6, IsVisible = false, Minimum = 0 };
    private readonly TextBox _log = ToolKit.ReportBox("External tools log");
    private readonly List<Button> _actions = [];
    private readonly Button _cancel;
    private readonly StackPanel _details = new() { Spacing = Styling.Theme.FormRowGap };
    private CancellationTokenSource? _cts;
    private ExternalToolRow? _shown;

    /// <summary>Opens the manager for the main window's settings (also used by features whose tool is missing).</summary>
    public static void Open(Window owner, MainWindowViewModel vm, ExternalToolId? select = null)
    {
        var w = new ExternalToolsWindow(new ExternalToolsViewModel(vm.Services.GetRequiredService<ExternalToolDetector>(), vm.Services.GetRequiredService<ExternalToolInstaller>(),
            () => vm.Settings, vm.UpdateSettingsAsync, a => Dispatcher.UIThread.Post(a)), select);
        w.Show(owner);
    }

    /// <summary>A button for windows whose feature needs a missing tool: opens this manager on that tool.</summary>
    public static Button OpenButton(MainWindowViewModel? vm, ExternalToolId tool)
    {
        Button? b = null;
        b = Ui.Button("External Tools Manager…", () =>
        {
            if (vm is not null && TopLevel.GetTopLevel(b) is Window owner) Open(owner, vm, tool);
            return Task.CompletedTask;
        });
        ToolTip.SetTip(b, "Options → External Tools Manager: check, locate or install " + ExternalTools.Get(tool).Name + ".");
        b.IsEnabled = vm is not null;
        return b;
    }

    public ExternalToolsWindow(ExternalToolsViewModel vm, ExternalToolId? select = null, bool checkOnOpen = true)
    {
        _vm = vm;
        Title = "External Tools Manager";
        Width = 1000;
        Height = 600; // fits 1366×768 at 125 % (1093×614 DIP)
        MinWidth = 680;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _grid = Ui.Grid(("Tool", nameof(ExternalToolRow.Tool), 170), ("Version", nameof(ExternalToolRow.Version), 110), ("Status", nameof(ExternalToolRow.Status), 0), ("Source", nameof(ExternalToolRow.Source), 120));
        _grid.SelectionMode = DataGridSelectionMode.Single;
        _grid.ItemsSource = vm.Rows;
        AutomationProperties.SetName(_grid, "External tools");
        _grid.SelectionChanged += (_, _) => ShowDetails(_grid.SelectedItem as ExternalToolRow);

        var checkAll = Action(Ui.Button("Check All", CheckAllAsync));
        ToolTip.SetTip(checkAll, "Checks every tool again: saved path, known folders, PATH, then WinGet. Only version checks run.");
        var installMissing = Action(Ui.Button("Install Missing…", InstallMissingAsync, accent: true));
        ToolTip.SetTip(installMissing, "Shows what would be installed, skipped or left to you, then asks before anything is installed.");
        _cancel = Ui.Button("Cancel", () =>
        {
            _cts?.Cancel();
            _status.Text = "Cancelling: the current step finishes (a running installer is never stopped); nothing new starts.";
            return Task.CompletedTask;
        });
        _cancel.IsVisible = false;
        var close = Ui.Button("Close", () =>
        {
            Close();
            return Task.CompletedTask;
        });
        close.IsCancel = true;

        var intro = Form.Hint("Programs, drivers and Windows components that IPMaster features use. Nothing is installed, changed or run at start-up: checks run only here, and installs only after you confirm.");
        var detailsScroll = new ScrollViewer { Content = _details, Width = 330, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Margin = new Thickness(Styling.Theme.SectionGap, 0, 0, 0) };
        DockPanel.SetDock(detailsScroll, Dock.Right);
        var center = new DockPanel { Children = { detailsScroll, _grid } };

        _log.Height = 140;
        var logBox = new Expander { Header = "Log", Content = new StackPanel { Spacing = Styling.Theme.TightGap, Children = { _log, Ui.Row(ToolKit.CopyButton(this, () => _vm.LogText)) } }, HorizontalAlignment = HorizontalAlignment.Stretch };
        vm.Logged += _ => ToolKit.SetReport(_log, vm.LogText);
        var closeRow = new DockPanel { Children = { close } };
        close.HorizontalAlignment = HorizontalAlignment.Right;
        var bottom = new StackPanel { Spacing = Styling.Theme.FormRowGap, Children = { Ui.Row(checkAll, installMissing, _cancel), _progress, _status, logBox, closeRow } };
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        Content = Ui.Layout(intro, center, bottom);

        foreach (var r in vm.Rows) r.PropertyChanged += (_, _) =>
        {
            if (r == _shown) ShowDetails(r);
        };
        Opened += async (_, _) =>
        {
            _grid.SelectedItem = vm.Rows.FirstOrDefault(r => r.Spec.Id == select) ?? vm.Rows.FirstOrDefault();
            if (checkOnOpen) await CheckAllAsync();
        };
        Closed += (_, _) => _cts?.Cancel();
    }

    internal ExternalToolsViewModel ViewModel => _vm;

    internal TextBlock StatusLine => _status;

    private Button Action(Button b)
    {
        _actions.Add(b);
        return b;
    }

    private void SetBusy(bool busy)
    {
        foreach (var b in _actions) b.IsEnabled = !busy;
        _cancel.IsVisible = busy;
        _progress.IsVisible = busy;
        ShowDetails(_shown);
    }

    private bool Busy => _cts is not null;

    private async Task RunAsync(string what, Func<CancellationToken, Task<string>> work)
    {
        if (Busy) return;
        _cts = new CancellationTokenSource();
        SetBusy(true);
        _status.Text = what + "…";
        try
        {
            _status.Text = await work(_cts.Token);
        }
        catch (OperationCanceledException)
        {
            _status.Text = "Cancelled.";
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
        }
    }

    private void Progress(int done, int total)
    {
        _progress.Maximum = Math.Max(1, total);
        _progress.Value = done;
    }

    private Task CheckAllAsync() => RunAsync("Checking external tools", async ct =>
    {
        await _vm.CheckAllAsync((d, t) => Dispatcher.UIThread.Post(() => Progress(d, t)), ct);
        var notReady = _vm.Rows.Count(r => r.State.Status != ExternalToolStatus.Ready);
        return notReady == 0 ? $"All {_vm.Rows.Count} tools are ready." : $"Checked {_vm.Rows.Count} tools: {notReady} need attention (select one for details).";
    });

    // ---------------- details ----------------
    private void ShowDetails(ExternalToolRow? row)
    {
        _shown = row;
        _details.Children.Clear();
        if (row is null) return;
        var s = row.State;
        var spec = row.Spec;
        var route = spec.Route(_vm.IsWindows);
        _details.Children.Add(new TextBlock { Text = spec.Name, Classes = { Styling.Theme.Classes.Section } });
        var status = new TextBlock { Text = s.StatusText + (s.Version.Length > 0 ? "  " + s.Version : ""), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        Styling.Theme.SetState(status, s.Status switch
        {
            ExternalToolStatus.Ready when s.Currency == ExternalToolCurrency.UpdateAvailable => Styling.Theme.Classes.Warning,
            ExternalToolStatus.Ready => Styling.Theme.Classes.Success,
            ExternalToolStatus.Checking or ExternalToolStatus.Unsupported => null,
            _ => Styling.Theme.Classes.Warning,
        });
        _details.Children.Add(status);
        if (s.Reason.Length > 0) _details.Children.Add(new TextBlock { Text = s.Reason, TextWrapping = TextWrapping.Wrap });
        _details.Children.Add(Labelled("Needed by", spec.UsedBy));
        if (s.Path.Length > 0)
        {
            var path = new TextBlock { Text = s.Path, TextTrimming = TextTrimming.PathSegmentEllipsis, Classes = { Styling.Theme.Classes.Mono } };
            ToolTip.SetTip(path, s.Path);
            AutomationProperties.SetName(path, "Path " + s.Path);
            _details.Children.Add(new StackPanel { Spacing = 2, Children = { new TextBlock { Text = "Path" + (s.Source.Length > 0 ? " (" + s.Source + ")" : ""), Classes = { "label" } }, path } });
        }

        if (s.Others.Count > 0) _details.Children.Add(Labelled("Also installed", string.Join("\n", s.Others)));
        if (spec.Download is { } latest)
        {
            _details.Children.Add(Labelled("Latest verified release", $"{latest.Version} ({latest.Released}), pinned in this IPMaster build"
                + (s.Currency switch { ExternalToolCurrency.UpdateAvailable => $": your copy {s.Version} is older.", ExternalToolCurrency.Current => ": your copy is current.", _ => "." })));
        }

        var buttons = new List<Control>();
        if (spec.Configurable)
        {
            var browse = Ui.Button("Browse…", () => BrowseAsync(row));
            ToolTip.SetTip(browse, "Choose the program. It is checked with its version command and saved only if it is " + spec.Name + ".");
            buttons.Add(browse);
            if (s.Status == ExternalToolStatus.NotConfigured && s.Path.Length > 0 && s.Source != "Saved path" && s.Source != "WinGet")
            {
                var use = Ui.Button("Use This Path", () => RunAsync("Checking " + s.Path, ct => _vm.UsePathAsync(row, s.Path, ct)), accent: true);
                ToolTip.SetTip(use, "Saves " + s.Path + " so the feature uses it now. PATH is not changed.");
                buttons.Add(use);
            }

            if (_vm.HasSavedPath(row))
            {
                var clear = Ui.Button("Clear Path", () => RunAsync("Clearing the saved path", ct => _vm.ClearPathAsync(row, ct)));
                ToolTip.SetTip(clear, "Forgets the saved path; the feature searches PATH (and known folders) again.");
                buttons.Add(clear);
            }
        }

        if (route is ExternalToolRoute.WinGet or ExternalToolRoute.Download)
        {
            var how = route == ExternalToolRoute.Download ? $"the official {spec.Download!.FileName} (SHA-256 checked first)" : $"the WinGet package {spec.WinGetId}";
            if (s.Currency == ExternalToolCurrency.UpdateAvailable)
            {
                var update = Ui.Button("Update…", () => InstallOneAsync(row), accent: true);
                ToolTip.SetTip(update, $"Updates {s.Version} to {s.Latest} with {how}, after showing what will happen. Not part of Install Missing.");
                buttons.Add(update);
            }
            else
            {
                var install = Ui.Button("Install…", () => InstallOneAsync(row));
                install.IsEnabled = s.Status is ExternalToolStatus.NotInstalled or ExternalToolStatus.Incompatible or ExternalToolStatus.InstallFailed && !Busy;
                ToolTip.SetTip(install, s.Status == ExternalToolStatus.Ready ? "Already working: nothing to install." : $"Installs {how} after showing what will happen.");
                buttons.Add(install);
            }
        }

        if (_vm.IsManaged(row))
        {
            var remove = Ui.Button("Remove IPMaster Copy", () => RunAsync("Removing " + spec.Name, ct => _vm.RemoveManagedAsync(row, ct)));
            ToolTip.SetTip(remove, "Deletes only the files IPMaster downloaded for this tool (checked by their SHA-256) and clears the saved path.");
            buttons.Add(remove);
        }

        var site = Ui.Button("Open Official Website", () =>
        {
            _status.Text = Shell.OpenUrl(spec.Website).Message; // a constant HTTPS address from the catalog
            return Task.CompletedTask;
        });
        ToolTip.SetTip(site, spec.Website);
        buttons.Add(site);
        var check = Ui.Button("Check", () => RunAsync("Checking " + spec.Name, async ct =>
        {
            var st = await _vm.CheckAsync(row, ct);
            return $"{spec.Name}: {st.StatusText}.";
        }));
        buttons.Add(check);
        foreach (var b in buttons.OfType<Button>()) b.IsEnabled &= !Busy;
        _details.Children.Add(Ui.Row([.. buttons]));

        if (route is ExternalToolRoute.Manual or ExternalToolRoute.Builtin && s.Status != ExternalToolStatus.Ready) _details.Children.Add(Labelled(route == ExternalToolRoute.Builtin ? "Windows component" : "Manual install", spec.ManualSteps));
        if (route == ExternalToolRoute.WinGet) _details.Children.Add(Labelled("Install", $"WinGet package {spec.WinGetId} by {spec.Publisher}. {spec.AdminNote}"));
        if (route == ExternalToolRoute.Download && spec.Download is { } d)
        {
            _details.Children.Add(Labelled("Install", $"Official download {d.FileName} {d.Version} from {new Uri(d.Url).Host} ({spec.Publisher}). IPMaster checks its size and SHA-256 {d.Sha256} "
                + $"before it saves or runs it.{(spec.WinGetId is not null ? $" WinGet's {spec.WinGetId} is used instead only when it is as new." : "")} {spec.AdminNote}"));
        }
        _details.Children.Add(Labelled("Licence", spec.Licence));
    }

    /// <summary>Where an offer comes from, as shown before installing.</summary>
    private static string Source(ExternalToolOffer o) => o.Package is { } p
        ? $"WinGet package {p.Id} from the {p.Source} source (WinGet checks the installer's SHA-256)"
        : $"official download {o.Download!.Url} ({o.Download.Size:N0} bytes, SHA-256 {o.Download.Sha256}, checked before use)"
          + (o.Download.RunsInstaller ? "; the installer opens its own window" : "; saved as a program in IPMaster's tools folder");

    private static StackPanel Labelled(string label, string text) => new()
    {
        Spacing = 2, Children = { new TextBlock { Text = label, Classes = { "label" } }, new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap } },
    };

    private async Task BrowseAsync(ExternalToolRow row)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose " + row.Spec.Name, AllowMultiple = false });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        await RunAsync("Checking " + path, ct => _vm.UsePathAsync(row, path, ct));
    }

    // ---------------- installing ----------------
    private async Task InstallOneAsync(ExternalToolRow row)
    {
        if (Busy) return;
        if (_vm.InstallerRunning)
        {
            _status.Text = WinGet.StillRunning;
            return;
        }

        _status.Text = $"Comparing the install options for {row.Spec.Name}…";
        var offer = await _vm.PrepareAsync(row, CancellationToken.None);
        if (!offer.CanInstall)
        {
            _status.Text = $"{row.Spec.Name}: nothing installed. {offer.Problem}";
            return;
        }

        if (await ConfirmAsync(this, (offer.Replaces.Length > 0 ? "Update " : "Install ") + row.Spec.Name, [offer], null) is not { } accept)
        {
            _status.Text = "Install cancelled. Nothing was changed.";
            return;
        }

        await RunAsync("Installing " + row.Spec.Name, async ct =>
        {
            Progress(0, 1);
            var (_, message) = await _vm.InstallAsync(row, offer, accept, ct);
            Progress(1, 1);
            return message;
        });
    }

    private async Task InstallMissingAsync()
    {
        if (Busy) return;
        if (_vm.Rows.Any(r => r.State.Status == ExternalToolStatus.Checking)) await CheckAllAsync();
        var plan = _vm.Plan();
        var installs = plan.Where(p => p.Action == ExternalPlanAction.Install).ToList();
        var offers = new Dictionary<ExternalToolId, ExternalToolOffer>();
        if (installs.Count > 0)
        {
            if (_vm.InstallerRunning)
            {
                _status.Text = WinGet.StillRunning;
                return;
            }

            _status.Text = "Comparing the install options (WinGet and pinned official releases)…";
            foreach (var i in installs) offers[i.Tool.Spec.Id] = await _vm.PrepareAsync(_vm.Row(i.Tool.Spec.Id), CancellationToken.None);
        }

        if (await PreflightAsync(plan, offers) is not { } accept)
        {
            _status.Text = "Install Missing cancelled. Nothing was changed.";
            return;
        }

        _vm.ClearQueue();
        await RunAsync("Installing missing tools", async ct =>
        {
            Progress(0, installs.Count);
            var summary = await _vm.InstallMissingAsync(plan, accept, (d, t) => Dispatcher.UIThread.Post(() => Progress(d, t)), ct, offers);
            return summary.Text;
        });
    }

    /// <summary>Install Missing preflight: what is installed (and needs admin), skipped, or left to you; Cancel or Continue.</summary>
    private async Task<bool?> PreflightAsync(IReadOnlyList<ExternalPlanItem> plan, IReadOnlyDictionary<ExternalToolId, ExternalToolOffer> offers)
    {
        string Lines(ExternalPlanAction action) => string.Join("\n", plan.Where(p => p.Action == action).Select(p => $"• {p.Tool.Spec.Name}: {p.Reason}"));
        var installs = plan.Where(p => p.Action == ExternalPlanAction.Install).ToList();
        var sections = new List<(string Title, string Text)>
        {
            ($"Install ({installs.Count})", string.Join("\n", installs.Select(p => offers.TryGetValue(p.Tool.Spec.Id, out var o) && o.CanInstall
                ? $"• {p.Tool.Spec.Name} {o.Version} — {Source(o)}, {p.Tool.Spec.Publisher}{(p.NeedsAdmin ? " · needs admin" : "")}"
                : $"• {p.Tool.Spec.Name}: cannot be installed now ({(offers.TryGetValue(p.Tool.Spec.Id, out var bad) ? bad.Problem : "not looked up")})"))),
            ("Needs admin", string.Join("\n", installs.Where(p => p.NeedsAdmin).Select(p => "• " + p.Tool.Spec.Name + ": " + p.Tool.Spec.AdminNote))),
            ("Manual action required (Install Missing is not complete until you do these)", Lines(ExternalPlanAction.Manual)),
            ("Unavailable", Lines(ExternalPlanAction.Unavailable)),
            ("Updates available (not installed by Install Missing)", Lines(ExternalPlanAction.Update)),
            ("Skip (already working or nothing to do)", Lines(ExternalPlanAction.Skip)),
        };
        if (installs.Count == 0)
        {
            await Dialogs.MessageAsync(this, "Install Missing", "Nothing can be installed automatically.\n\n" + string.Join("\n\n", sections.Where(x => x.Text.Length > 0).Select(x => x.Title + "\n" + x.Text)), confirm: false);
            return null;
        }

        return await ConfirmAsync(this, "Install Missing", [.. installs.Select(p => offers.GetValueOrDefault(p.Tool.Spec.Id)).OfType<ExternalToolOffer>().Where(o => o.CanInstall)], sections);
    }

    /// <summary>
    /// The install confirmation: tool, publisher, version, package, destination, administrator needs and licence of each package,
    /// the agreement box (unticked by default) and Cancel/Continue. Returns whether to accept agreements, or null when cancelled.
    /// </summary>
    internal static async Task<bool?> ConfirmAsync(Window owner, string title, IReadOnlyList<ExternalToolOffer> offers, IReadOnlyList<(string Title, string Text)>? summary)
    {
        var d = Ui.Window(title, 600, 520);
        var panel = new StackPanel { Spacing = Styling.Theme.SectionGap };
        if (summary is not null)
        {
            foreach (var (t, text) in summary.Where(x => x.Text.Length > 0))
            {
                panel.Children.Add(Labelled(t, text));
            }
        }

        foreach (var o in offers)
        {
            var s = o.Spec;
            panel.Children.Add(new TextBlock { Text = $"{s.Name} {o.Version}", Classes = { Styling.Theme.Classes.Section } });
            panel.Children.Add(new SelectableTextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = $"Publisher: {s.Publisher}\nSource: {Source(o)}\n"
                       + (o.Replaces.Length > 0
                           ? o.Download is { RunsInstaller: false }
                               ? $"Current copy: {o.Replaces}. It is not touched; the saved path changes to the new copy in IPMaster's tools folder.\n"
                               : $"Updates: {o.Replaces} (the installer updates it in its own window)\n"
                           : "")
                       + (o.Note.Length > 0 ? o.Note + "\n" : "")
                       + $"Destination: {(s.InstallLocation.Length > 0 ? s.InstallLocation : "chosen by the installer")}\nAdministrator: {s.AdminNote}\nLicence: {s.Licence}",
            });
        }

        panel.Children.Add(Ui.Banner("Installers run one at a time and are never stopped once started. Windows may ask for administrator approval: approving it is your consent to elevate. A download that does not match its published SHA-256 is deleted and never run. Nothing runs in the background after this window closes.", Styling.Theme.Classes.Warning));
        var accept = new CheckBox { Content = "Accept the package and source agreements of these packages" };
        ToolTip.SetTip(accept, "Off: a package that needs an agreement fails with \"agreement not accepted\" and nothing is installed.");
        panel.Children.Add(accept);
        bool? result = null;
        var ok = Ui.Button("Continue", () =>
        {
            result = accept.IsChecked == true;
            d.Close();
            return Task.CompletedTask;
        }, accent: true);
        var cancel = Ui.Button("Cancel", () =>
        {
            d.Close();
            return Task.CompletedTask;
        });
        cancel.IsCancel = true;
        var actions = Ui.Row(cancel, ok);
        DockPanel.SetDock(actions, Dock.Bottom);
        actions.Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0);
        d.Content = new DockPanel { Margin = Styling.Theme.Page, Children = { actions, new ScrollViewer { Content = panel } } };
        d.Opened += (_, _) => cancel.Focus();
        await d.ShowDialog(owner);
        return result;
    }
}
