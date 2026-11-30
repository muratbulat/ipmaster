using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Threading;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Tools → HTTP Server (D-124): serves a directory over HTTP, exactly like MobaXterm's built-in HTTP server. Pick a root directory
/// and a port, press Start, and open http://127.0.0.1:port (or the LAN address) in a browser to view and download the files. Stop
/// and closing the window release the port.
/// </summary>
internal sealed class HttpServerWindow : Window
{
    private sealed record LogRow(DateTime AtUtc, string Client, string Target, int Status)
    {
        public string Time => AtUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);

        public string StatusText => Status switch
        {
            200 => "200 OK",
            404 => "404 Not Found",
            403 => "403 Forbidden",
            405 => "405 Method Not Allowed",
            _ => Status.ToString(CultureInfo.CurrentCulture),
        };
    }

    private HttpFileServerReceiver? _receiver;
    private readonly ObservableCollection<LogRow> _log = [];
    private string _root = "";
    private int _autoStopMinutes;
    private DateTime _lastRequestUtc;
    private Button? _startButton;
    private Button? _stopButton;
    private CheckBox? _rootEnabled;

    public HttpServerWindow()
    {
        Title = "HTTP Server";
        Width = 1000;
        Height = 640;
        MinWidth = 560;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var status = ToolKit.StatusLine();

        var root = ToolKit.Text("Root directory", "the folder to serve", 360);
        var browse = Ui.Button("Browse…", async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = "Choose the folder to serve", AllowMultiple = false });
            if (folders.Count > 0) root.Text = folders[0].Path.LocalPath;
        });
        var port = ToolKit.Number(8080, 1, 65535, "Port");
        var dirListing = new CheckBox { Content = "Allow directory listing", IsChecked = true, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var loopback = new CheckBox { Content = "This computer only (127.0.0.1)", IsChecked = true, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        ToolTip.SetTip(loopback, "When checked, only this computer can reach the server; other computers on the network cannot.");
        var autoStop = ToolKit.Number(0, 0, 1440, "Auto-stop after (minutes, 0 = off)");
        _rootEnabled = dirListing;

        var f = new Form();
        f.Add("Serve", Ui.Row(root, browse));
        f.Add("Listen", Ui.Row(port, dirListing, loopback));
        f.Add("Idle", autoStop);
        f.Full(Form.Hint("Serves the chosen folder over HTTP, like MobaXterm's HTTP server. Press Start and open the shown address in a browser to view and download the "
                         + "files. GET on a folder shows index.html when present, otherwise a listing (when allowed). Only GET and HEAD are answered; other methods get a 405. "
                         + "Paths that try to climb above the root are refused (403). IPMaster never changes firewall settings; Windows Firewall may ask about other computers' "
                         + "traffic. Ports below 1024 need administrator rights on Linux and macOS (use e.g. 8080)."));
        var error = new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap };
        f.Full(error);

        var grid = new DataGrid { ItemsSource = _log, IsReadOnly = true, AutoGenerateColumns = false, CanUserReorderColumns = true, SelectionMode = DataGridSelectionMode.Single };
        void Col(string header, string path, DataGridLength width) => grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = width });
        Col("Time", nameof(LogRow.Time), new DataGridLength(110));
        Col("Client", nameof(LogRow.Client), new DataGridLength(150));
        Col("Target", nameof(LogRow.Target), new DataGridLength(1, DataGridLengthUnitType.Star));
        Col("Status", nameof(LogRow.StatusText), new DataGridLength(150));
        Avalonia.Automation.AutomationProperties.SetName(grid, "Server output");

        var counters = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        Avalonia.Automation.AutomationProperties.SetName(counters, "Server counters");
        var main = new DockPanel();
        DockPanel.SetDock(counters, Dock.Top);
        main.Children.Add(counters);
        main.Children.Add(grid);

        void UpdateCounters()
        {
            var s = _receiver?.Stats;
            var listening = _receiver is null ? "Stopped" : "Serving " + _root + " on port " + _receiver.Port;
            counters.Text = listening + "  ·  requests " + (s?.Requests ?? 0).ToString("N0", CultureInfo.CurrentCulture)
                            + "  ·  served " + (s?.Served ?? 0).ToString("N0", CultureInfo.CurrentCulture)
                            + "  ·  not found " + (s?.NotFound ?? 0).ToString("N0", CultureInfo.CurrentCulture)
                            + "  ·  forbidden " + (s?.Forbidden ?? 0).ToString("N0", CultureInfo.CurrentCulture)
                            + "  ·  bad method " + (s?.MethodNotAllowed ?? 0).ToString("N0", CultureInfo.CurrentCulture)
                            + "  ·  too large " + (s?.PayloadTooLarge ?? 0).ToString("N0", CultureInfo.CurrentCulture);
        }

        async Task StopAsync()
        {
            _timer?.Stop();
            if (_receiver is { } r)
            {
                _receiver = null;
                await r.DisposeAsync();
            }

            status.Text = "Stopped; the port is released.";
            UpdateCounters();
            SetRunning(false);
        }

        void SetRunning(bool running)
        {
            _startButton!.IsEnabled = !running;
            _stopButton!.IsEnabled = running;
            root.IsEnabled = port.IsEnabled = autoStop.IsEnabled = dirListing.IsEnabled = loopback.IsEnabled = browse.IsEnabled = !running;
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer = timer;
        timer.Tick += async (_, _) =>
        {
            if (_receiver is null) return;
            var added = 0;
            while (added < 5000 && _receiver.Log.TryRead(out var rec))
            {
                added++;
                _lastRequestUtc = rec.AtUtc;
                _log.Add(new LogRow(rec.AtUtc, rec.Client, rec.Target, (int)rec.Outcome));
                if (_log.Count > 20000) _log.RemoveAt(0);
            }

            UpdateCounters();
            if (_autoStopMinutes > 0 && (DateTime.UtcNow - _lastRequestUtc).TotalMinutes >= _autoStopMinutes)
            {
                status.Text = "Auto-stopped after " + _autoStopMinutes + " minutes idle.";
                await StopAsync();
            }
        };

        _stopButton = Ui.Button("Stop", async () => await StopAsync());
        _startButton = Ui.Button("Start", () =>
        {
            error.Text = "";
            _root = (root.Text ?? "").Trim().Trim('"');
            if (_root.Length == 0)
            {
                error.Text = "Root directory: choose the folder to serve.";
                return Task.CompletedTask;
            }

            if (!Directory.Exists(_root))
            {
                error.Text = "Root directory: that folder does not exist.";
                return Task.CompletedTask;
            }

            _autoStopMinutes = (int)(autoStop.Value ?? 0);
            _lastRequestUtc = DateTime.UtcNow;
            var o = new HttpFileServerOptions
            {
                RootDirectory = _root,
                Port = (int)(port.Value ?? 8080),
                AllowDirectoryListing = dirListing.IsChecked == true,
                LoopbackOnly = loopback.IsChecked == true,
                AutoStopAfterMinutes = _autoStopMinutes,
            };
            try
            {
                _receiver = HttpFileServerReceiver.Start(o);
            }
            catch (SocketException ex)
            {
                error.Text = ex.SocketErrorCode switch
                {
                    SocketError.AddressAlreadyInUse => "The port is already in use by another program (for example another web server).",
                    SocketError.AccessDenied => "Access denied: the port needs administrator rights here (ports below 1024 on Linux/macOS), or is reserved.",
                    SocketError.AddressNotAvailable => "That address is not assigned to this computer.",
                    _ => $"{ex.SocketErrorCode}: {ex.Message}",
                };
                return Task.CompletedTask;
            }

            timer.Start();
            status.Text = "Serving " + _root + " on port " + _receiver.Port + ". Open http://127.0.0.1:" + _receiver.Port + " in a browser.";
            UpdateCounters();
            SetRunning(true);
            return Task.CompletedTask;
        }, accent: true);

        SetRunning(false);
        var clear = Ui.Button("Clear log", () =>
        {
            _log.Clear();
            return Task.CompletedTask;
        });
        var actions = Ui.Row(_startButton, _stopButton, clear);
        Content = ToolKit.Layout(f.Grid, actions, main, status);
        UpdateCounters();
        Closing += async (_, _) =>
        {
            timer.Stop();
            if (_receiver is { } r)
            {
                _receiver = null;
                await r.DisposeAsync();
            }
        };
    }

    private DispatcherTimer? _timer;
}