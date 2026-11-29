using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Threading;
using IPMaster.Core.Results;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Desktop.Views;

/// <summary>Tools → HTTP Query Server. Listens only while started; Stop and closing the window release the port.</summary>
internal sealed class HttpServerWindow : Window
{
    private const int MaxDrainPerTick = 5000;

    private sealed record Row(HttpRequestReceived R)
    {
        public string Received => R.ReceivedUtc.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.CurrentCulture);

        public string Client => R.Client;

        public string Method => R.Method;

        public string Target => R.Target.Length > 200 ? R.Target[..200] + "…" : R.Target;

        public string Version => R.Version;

        public string Size => R.Size.ToString("N0", CultureInfo.CurrentCulture);

        public string Body => R.HasBody ? (R.BodyText.Length > 300 ? R.BodyText[..300] + "…" : R.BodyText) : "";
    }

    private HttpServerReceiver? _receiver;
    private readonly Queue<HttpRequestReceived> _history = new();
    private readonly ObservableCollection<Row> _rows = [];
    private long _evicted;
    private HttpServerStats? _lastStats;

    public HttpServerWindow()
    {
        Title = "HTTP Query Server";
        Width = 1200;
        Height = 800;
        MinWidth = 640;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var status = ToolKit.StatusLine();

        var addresses = new List<(string Label, IPAddress Address)>
        {
            ("All IPv4 addresses (0.0.0.0)", IPAddress.Any), ("All IPv4 and IPv6 addresses", IPAddress.IPv6Any), ("This computer only (127.0.0.1)", IPAddress.Loopback),
        };
        foreach (var a in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
                     .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address)
                     .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)).Distinct())
        {
            addresses.Add((a.ToString(), a));
        }

        var listen = ToolKit.Combo("Listen address", addresses.Select(a => a.Label), 0, 280);
        var port = ToolKit.Number(8080, 1, 65535, "Port");
        var historyLimit = ToolKit.Number(10_000, 100, 200_000, "Requests kept");
        var methodFilter = ToolKit.Combo("Method", ["All", "GET", "HEAD", "POST", "PUT", "DELETE", "PATCH", "OPTIONS"], 0, 140);
        var targetFilter = ToolKit.Text("Target or body contains", "path / body", 220);
        var pause = new Avalonia.Controls.Primitives.ToggleButton { Content = "Pause View" };
        ToolTip.SetTip(pause, "Freezes the list; requests are still received and kept.");

        var f = new Form();
        f.Add("Listen On", Ui.Row(listen, port));
        f.Add("History", historyLimit);
        f.Full(Form.Hint("Receives only: nothing is answered, forwarded or saved unless you export. The server reads each request line, its headers and its "
                         + "Content-Length body; chunked bodies are not parsed. IPMaster never changes firewall settings; Windows Firewall may block or ask about "
                         + "other computers' traffic. Ports below 1024 need administrator rights on Linux and macOS (use e.g. 8080)."));
        var error = new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap };
        f.Full(error);

        var grid = new DataGrid { ItemsSource = _rows, IsReadOnly = true, AutoGenerateColumns = false, CanUserReorderColumns = true, SelectionMode = DataGridSelectionMode.Single };
        void Col(string header, string path, double width) => grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = new DataGridLength(width) });
        Col("Received", nameof(Row.Received), 110);
        Col("Client", nameof(Row.Client), 130);
        Col("Method", nameof(Row.Method), 80);
        Col("Target", nameof(Row.Target), 260);
        Col("Version", nameof(Row.Version), 80);
        Col("Size", nameof(Row.Size), 70);
        grid.Columns.Add(new DataGridTextColumn { Header = "Body", Binding = new Binding(nameof(Row.Body)), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        Avalonia.Automation.AutomationProperties.SetName(grid, "Requests");
        var details = ToolKit.ReportBox("Request details");
        details.Height = 150;
        grid.SelectionChanged += (_, _) =>
        {
            if (grid.SelectedItem is not Row { R: var r }) return;
            var lines = new List<string>
            {
                $"Received {r.ReceivedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} from {r.Client}",
                $"{r.Method} {r.Target} {r.Version}",
                "",
                "Headers: " + (r.Headers.Count > 0 ? "" : "(none)"),
            };
            foreach (var h in r.Headers) lines.Add($"{h.Name}: {h.Value}");
            lines.Add("");
            lines.Add(r.HasBody ? $"Body ({r.Size} bytes):" : "Body: (none)");
            if (r.HasBody) lines.Add(r.BodyText);
            details.Text = string.Join('\n', lines);
        };
        var counters = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        Avalonia.Automation.AutomationProperties.SetName(counters, "Server counters");
        var filters = Ui.Row(methodFilter, targetFilter, pause);
        filters.Margin = new Thickness(0, 0, 0, 6);
        var main = new DockPanel();
        DockPanel.SetDock(counters, Dock.Top);
        DockPanel.SetDock(filters, Dock.Top);
        DockPanel.SetDock(details, Dock.Bottom);
        details.Margin = new Thickness(0, 6, 0, 0);
        main.Children.Add(counters);
        main.Children.Add(filters);
        main.Children.Add(details);
        main.Children.Add(grid);

        bool Matches(HttpRequestReceived r)
        {
            if (methodFilter.SelectedIndex > 0 && methodFilter.Items[methodFilter.SelectedIndex] is string m && !string.Equals(r.Method, m, StringComparison.OrdinalIgnoreCase)) return false;
            var t = targetFilter.Text?.Trim() ?? "";
            return t.Length == 0 || r.Target.Contains(t, StringComparison.OrdinalIgnoreCase) || (r.HasBody && r.BodyText.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        var limit = 10_000;
        void Rebuild()
        {
            _rows.Clear();
            foreach (var r in _history.Where(Matches)) _rows.Add(new Row(r));
        }

        methodFilter.SelectionChanged += (_, _) => Rebuild();
        targetFilter.TextChanged += (_, _) => Rebuild();
        pause.IsCheckedChanged += (_, _) =>
        {
            if (pause.IsChecked != true) Rebuild();
        };

        void UpdateCounters()
        {
            var s = _receiver?.Stats ?? _lastStats; // after Stop the final counters stay visible
            var listening = _receiver is null ? "Stopped" : "Listening on port " + _receiver.Port;
            counters.Text = $"{listening}  ·  received {s?.Received ?? 0:N0}  ·  kept {_history.Count:N0} (oldest removed: {_evicted:N0})  ·  shown {_rows.Count:N0}"
                            + $"  ·  dropped (queue full) {s?.Dropped ?? 0:N0}  ·  oversized {s?.Oversized ?? 0:N0}  ·  connections {s?.Connections ?? 0}"
                            + (s is { RejectedConnections: > 0 } ? $" (rejected {s.RejectedConnections:N0})" : "");
        }

        // batched UI updates: drain the bounded queue at most every 250 ms
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            if (_receiver is null) return;
            var added = 0;
            while (added < MaxDrainPerTick && _receiver.Requests.TryRead(out var r))
            {
                added++;
                _history.Enqueue(r);
                var removed = _history.Count > limit ? _history.Dequeue() : null;
                if (removed is not null) _evicted++;
                if (pause.IsChecked == true) continue;
                if (removed is not null && _rows.Count > 0 && ReferenceEquals(_rows[0].R, removed)) _rows.RemoveAt(0);
                if (Matches(r)) _rows.Add(new Row(r));
            }

            UpdateCounters();
        };

        Button? startButton = null;
        Button? stop = null;
        stop = Ui.Button("Stop", async () =>
        {
            timer.Stop();
            if (_receiver is { } r)
            {
                _receiver = null;
                await r.DisposeAsync(); // closes the socket: the port is free again
                _lastStats = r.Stats;
            }

            status.Text = "Stopped; the port is released.";
            UpdateCounters();
            SetRunning(false);
        });
        startButton = Ui.Button("Start", () =>
        {
            error.Text = "";
            limit = (int)(historyLimit.Value ?? 10_000);
            var o = new HttpServerListenOptions
            {
                Address = addresses[Math.Max(0, listen.SelectedIndex)].Address, Port = (int)(port.Value ?? 8080),
            };
            try
            {
                _receiver = HttpServerReceiver.Start(o);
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
            status.Text = "Listening.";
            UpdateCounters();
            SetRunning(true);
            return Task.CompletedTask;
        }, accent: true);
        void SetRunning(bool running)
        {
            startButton!.IsEnabled = !running;
            stop!.IsEnabled = running;
            listen.IsEnabled = port.IsEnabled = historyLimit.IsEnabled = !running;
        }

        SetRunning(false);
        var clear = Ui.Button("Clear", () =>
        {
            _history.Clear();
            _rows.Clear();
            _evicted = 0;
            details.Text = "";
            UpdateCounters();
            return Task.CompletedTask;
        });
        var exportCsv = Ui.Button("Export CSV…", () =>
        {
            using var w = new StringWriter(CultureInfo.InvariantCulture);
            CsvExporter.WriteRow(w, ["received_utc", "client", "method", "target", "version", "size", "body"], ',', true);
            foreach (var r in _history.Where(Matches))
            {
                CsvExporter.WriteRow(w, [r.ReceivedUtc.ToString("O", CultureInfo.InvariantCulture), r.Client, r.Method, r.Target, r.Version, r.Size.ToString(CultureInfo.InvariantCulture), r.HasBody ? r.BodyText : ""], ',', true);
            }

            return ToolKit.SaveTextAsync(this, w.ToString(), "httpserver.csv");
        });
        ToolTip.SetTip(exportCsv, "Exports the kept requests that match the current filters.");
        var actions = Ui.Row(startButton, stop, clear, exportCsv);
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
}