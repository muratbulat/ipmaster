using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using IPMaster.Core.Tools;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Tools → Connection Inspector (D-125): a read-only netstat-style view of this computer's sockets — listening ports, established
/// connections, and UDP endpoints. Refresh re-reads the operating system's network statistics; nothing is sent or changed.
/// </summary>
internal sealed class NetstatWindow : Window
{
    private sealed record Row(NetstatSocket S)
    {
        public string Protocol => S.Protocol.ToString().ToUpperInvariant();

        public string Local => S.Endpoint;

        public string Remote => S.Peer;

        public string State => S.Protocol == NetstatProtocol.Tcp ? Netstat.StateName(S.State) : "-";
    }

    private readonly ObservableCollection<Row> _rows = [];

    public NetstatWindow()
    {
        Title = "Connection Inspector";
        Width = 1000;
        Height = 620;
        MinWidth = 560;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var status = ToolKit.StatusLine();

        var protocolFilter = ToolKit.Combo("Protocol", ["All", "TCP", "UDP"], 0, 110);
        var stateFilter = ToolKit.Combo("State", ["All", "Listening", "Established"], 0, 130);
        var addressFilter = ToolKit.Text("Address or port contains", "127.0.0.1 / 8080", 220);

        var f = new Form();
        f.Add("Filter", Ui.Row(protocolFilter, stateFilter, addressFilter));
        f.Full(Form.Hint("A read-only view of this computer's sockets, like a netstat tool. It reads the operating system's network statistics: the "
                         + "listening TCP ports, the established TCP connections, and the UDP endpoints. Refresh re-reads them. Nothing is sent or "
                         + "changed. A listening socket shows its remote peer as \"-\" (it has no peer). Loopback is 127.0.0.1."));

        var grid = new DataGrid { ItemsSource = _rows, IsReadOnly = true, AutoGenerateColumns = false, CanUserReorderColumns = true, SelectionMode = DataGridSelectionMode.Single };
        void Col(string header, string path, DataGridLength width) => grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path), Width = width });
        Col("Protocol", nameof(Row.Protocol), new DataGridLength(90));
        Col("Local", nameof(Row.Local), new DataGridLength(220));
        Col("Remote", nameof(Row.Remote), new DataGridLength(1, DataGridLengthUnitType.Star));
        Col("State", nameof(Row.State), new DataGridLength(140));
        Avalonia.Automation.AutomationProperties.SetName(grid, "Sockets");

        var counters = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        Avalonia.Automation.AutomationProperties.SetName(counters, "Socket counters");
        var main = new DockPanel();
        DockPanel.SetDock(counters, Dock.Top);
        main.Children.Add(counters);
        main.Children.Add(grid);

        bool Matches(NetstatSocket s)
        {
            if (protocolFilter.SelectedIndex > 0)
            {
                var want = protocolFilter.Items[protocolFilter.SelectedIndex] as string;
                if (want == "TCP" && s.Protocol != NetstatProtocol.Tcp) return false;
                if (want == "UDP" && s.Protocol != NetstatProtocol.Udp) return false;
            }

            if (stateFilter.SelectedIndex > 0)
            {
                var want = stateFilter.Items[stateFilter.SelectedIndex] as string;
                if (want == "Listening" && !s.IsListening) return false;
                if (want == "Established" && !s.IsEstablished) return false;
            }

            var t = (addressFilter.Text ?? "").Trim();
            return t.Length == 0 || s.Endpoint.Contains(t, StringComparison.OrdinalIgnoreCase) || s.Peer.Contains(t, StringComparison.OrdinalIgnoreCase);
        }

        void Refresh()
        {
            var sockets = Netstat.GetSockets();
            var (listening, established, udp) = Netstat.Group(sockets);
            _rows.Clear();
            foreach (var s in sockets.Where(Matches)) _rows.Add(new Row(s));
            counters.Text = "listening " + listening.Count + "  ·  established " + established.Count + "  ·  udp " + udp.Count
                            + "  ·  shown " + _rows.Count;
            status.Text = "Read " + sockets.Count + " sockets.";
        }

        protocolFilter.SelectionChanged += (_, _) => Refresh();
        stateFilter.SelectionChanged += (_, _) => Refresh();
        addressFilter.TextChanged += (_, _) => Refresh();

        var refresh = Ui.Button("Refresh", () =>
        {
            Refresh();
            return Task.CompletedTask;
        }, accent: true);
        var actions = Ui.Row(refresh);
        Content = ToolKit.Layout(f.Grid, actions, main, status);
        Refresh();
    }
}