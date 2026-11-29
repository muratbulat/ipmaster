using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Tools → Port Forwarding (D-127): builds and runs SSH tunnels (local, remote, dynamic/SOCKS), like MobaXterm's MobaSSHTunnel.
/// Enter the SSH server and the tunnel, press Start to run the system ssh command; the tunnel is live while ssh runs. Stop kills it.
/// </summary>
internal sealed class PortForwardingWindow : Window
{
    private readonly PortForwardingService _service;

    public PortForwardingWindow(PortForwardingService service)
    {
        _service = service;
        Title = "Port Forwarding";
        Width = 920;
        Height = 560;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var status = ToolKit.StatusLine();

        var kind = ToolKit.Combo("Tunnel", ["Local port forwarding", "Remote port forwarding", "Dynamic (SOCKS proxy)"], 0, 220);
        var sshHost = ToolKit.Text("SSH host", "ssh.example.com", 180);
        var sshPort = ToolKit.Number(22, 1, 65535, "SSH port");
        var user = ToolKit.Text("User", "", 140);
        var identity = ToolKit.Text("Identity file", "~/.ssh/id_ed25519", 180);
        var localPort = ToolKit.Number(8080, 1, 65535, "Local port");
        var destHost = ToolKit.Text("Destination host", "", 160);
        var destPort = ToolKit.Number(443, 1, 65535, "Destination port");

        var f = new Form();
        f.Add("Tunnel", kind);
        f.Add("SSH server", Ui.Row(sshHost, sshPort, user));
        f.Add("Identity", identity);
        f.Add("Ports", Ui.Row(localPort, destHost, destPort));
        f.Full(Form.Hint("Builds and runs an SSH tunnel with the system ssh command, like MobaXterm's port-forwarding tool. Local: a client on this computer "
                         + "connects to the local port and is forwarded to the destination through the SSH server. Remote: the SSH server listens on the local "
                         + "port and forwards to the destination on this computer. Dynamic: a SOCKS proxy on the local port. The tunnel is live while ssh runs; "
                         + "Stop kills it. Nothing is sent until you press Start. IPMaster never changes firewall settings."));
        var error = new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap };
        f.Full(error);
        var command = ToolKit.ReportBox("ssh command");
        command.Height = 60;

        var main = new DockPanel();
        var state = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        Avalonia.Automation.AutomationProperties.SetName(state, "Tunnel state");
        DockPanel.SetDock(state, Dock.Top);
        main.Children.Add(state);
        main.Children.Add(command);

        TunnelOptions Options() => new()
        {
            Kind = (TunnelKind)kind.SelectedIndex,
            SshHost = (sshHost.Text ?? "").Trim(),
            SshPort = (int)(sshPort.Value ?? 22),
            User = (user.Text ?? "").Trim(),
            IdentityFile = (identity.Text ?? "").Trim(),
            LocalPort = (int)(localPort.Value ?? 8080),
            DestHost = (destHost.Text ?? "").Trim(),
            DestPort = (int)(destPort.Value ?? 443),
        };

        void UpdateState()
        {
            var s = _service.Status;
            state.Text = s.State + (s.Detail.Length > 0 ? " — " + s.Detail : "");
            command.Text = PortForwarding.CommandLine(Options());
        }

        void SetDestEnabled()
        {
            var dynamic = kind.SelectedIndex == 2;
            destHost.IsEnabled = destPort.IsEnabled = !dynamic;
        }

        kind.SelectionChanged += (_, _) =>
        {
            SetDestEnabled();
            UpdateState();
        };

        SetDestEnabled();
        var start = Ui.Button("Start tunnel", async () =>
        {
            error.Text = "";
            var o = Options();
            var errors = PortForwarding.Validate(o);
            if (errors.Count > 0)
            {
                error.Text = string.Join(" ", errors);
                return;
            }

            status.Text = "Starting tunnel …";
            var (ok, detail) = await _service.StartAsync(o);
            status.Text = ok ? detail : "Tunnel failed: " + detail;
            UpdateState();
        }, accent: true);
        var stop = Ui.Button("Stop", () =>
        {
            _service.Stop();
            status.Text = "Stopped.";
            UpdateState();
            return Task.CompletedTask;
        });
        var actions = Ui.Row(start, stop);
        Content = ToolKit.Layout(f.Grid, actions, main, status);
        UpdateState();
        Closing += (_, _) => _service.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}