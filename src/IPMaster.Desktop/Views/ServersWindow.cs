using System.Globalization;
using System.IO;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Tools → Servers (D-130): start and stop the built-in servers, like MobaXterm's "Servers management" window. The TFTP and Telnet
/// servers run here; the HTTP file server and the iPerf server are separate tools in the menu. Start binds the port and the server
/// runs until Stop or the window closes (the port is released). Nothing is sent until you press Start.
/// </summary>
internal sealed class ServersWindow : Window
{
    private TftpServer? _tftp;
    private TelnetServer? _telnet;
    private FtpServer? _ftp;
    private CronServer? _cron;

    public ServersWindow()
    {
        Title = "Servers";
        Width = 900;
        Height = 560;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var status = ToolKit.StatusLine();

        var tftpDir = ToolKit.Text("TFTP directory", "~/TFTP-Root", 200);
        var tftpPort = ToolKit.Number(69, 1, 65535, "TFTP port");
        var telnetBanner = ToolKit.Text("Telnet banner", "IPMaster Telnet server", 240);
        var telnetPort = ToolKit.Number(23, 1, 65535, "Telnet port");
        var ftpDir = ToolKit.Text("FTP directory", "~/FTP-Root", 200);
        var ftpPort = ToolKit.Number(21, 1, 65535, "FTP port");
        var cronCommand = ToolKit.Text("Cron command", "echo cron job ran", 240);

        async Task PickFolder(TextBox target, string title)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = title, AllowMultiple = false });
            if (folders.Count > 0) target.Text = folders[0].Path.LocalPath;
        }

        var tftpBrowse = Ui.Button("Browse…", () => PickFolder(tftpDir, "Choose the TFTP folder to serve"));
        var ftpBrowse = Ui.Button("Browse…", () => PickFolder(ftpDir, "Choose the FTP folder to serve"));

        var f = new Form();
        f.Add("TFTP server", Ui.Row(tftpDir, tftpBrowse, tftpPort));
        f.Add("Telnet server", Ui.Row(telnetBanner, telnetPort));
        f.Add("FTP server", Ui.Row(ftpDir, ftpBrowse, ftpPort));
        f.Add("Cron server", cronCommand);
        f.Add("HTTP file server", ToolKit.Text("", "separate tool in the menu (Servers → HTTP Server)", 300));
        f.Add("iPerf server", ToolKit.Text("", "separate tool in the menu (iPerf, server mode)", 300));
        f.Full(Form.Hint("Starts and stops the built-in servers, like MobaXterm's Servers management window. The TFTP server serves files over UDP "
                         + "port 69 (RRQ) from the chosen directory; the Telnet server listens on a TCP port and sends the banner on each connection; "
                         + "the FTP server lists and serves files from a directory; the Cron server runs a command on a schedule. "
                         + "The HTTP file server and the iPerf server are separate tools in the menu. Start binds the port and runs the server until Stop "
                         + "or the window closes (the port is then released). Nothing is sent until you press Start. IPMaster never changes firewall "
                         + "settings; Windows Firewall may ask about the inbound traffic. Ports below 1024 need administrator rights on Linux and macOS."));
        var error = new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap };
        f.Full(error);

        var tftpState = new TextBlock { Text = "Stopped", Margin = new Thickness(0, 0, 0, 4) };
        var telnetState = new TextBlock { Text = "Stopped", Margin = new Thickness(0, 0, 0, 4) };
        var ftpState = new TextBlock { Text = "Stopped", Margin = new Thickness(0, 0, 0, 4) };
        var cronState = new TextBlock { Text = "Stopped", Margin = new Thickness(0, 0, 0, 4) };
        var tftpRow = Ui.Row(tftpState, Button("Start TFTP", () => StartTftp(tftpDir, tftpPort, tftpState, error)), Button("Stop TFTP", () => StopTftp(tftpState)));
        var telnetRow = Ui.Row(telnetState, Button("Start Telnet", () => StartTelnet(telnetBanner, telnetPort, telnetState, error)), Button("Stop Telnet", () => StopTelnet(telnetState)));
        var ftpRow = Ui.Row(ftpState, Button("Start FTP", () => StartFtp(ftpDir, ftpPort, ftpState, error)), Button("Stop FTP", () => StopFtp(ftpState)));
        var cronRow = Ui.Row(cronState, Button("Start Cron", () => StartCron(cronCommand, cronState, error)), Button("Stop Cron", () => StopCron(cronState)));
        var dock = new DockPanel();
        DockPanel.SetDock(tftpRow, Dock.Top);
        DockPanel.SetDock(telnetRow, Dock.Top);
        DockPanel.SetDock(ftpRow, Dock.Top);
        DockPanel.SetDock(cronRow, Dock.Top);
        dock.Children.Add(tftpRow);
        dock.Children.Add(telnetRow);
        dock.Children.Add(ftpRow);
        dock.Children.Add(cronRow);

        Button Button(string text, Func<Task> action) => Ui.Button(text, action);

        Task StartTftp(TextBox dir, NumericUpDown port, TextBlock state, TextBlock err)
        {
            err.Text = "";
            var root = (dir.Text ?? "").Trim();
            if (root.Length == 0)
            {
                err.Text = "TFTP directory: choose the folder to serve.";
                return Task.CompletedTask;
            }

            if (root.StartsWith('~')) root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + root[1..];
            if (!Directory.Exists(root))
            {
                err.Text = "TFTP directory: that folder does not exist.";
                return Task.CompletedTask;
            }

            try
            {
                _tftp = TftpServer.Start(root, (int)(port.Value ?? 69));
            }
            catch (SocketException ex)
            {
                err.Text = "TFTP: " + ex.SocketErrorCode + " — " + ex.Message;
                return Task.CompletedTask;
            }

            state.Text = "Running on port " + _tftp.Port + " (serving " + root + ")";
            status.Text = "TFTP server running on port " + _tftp.Port + ".";
            return Task.CompletedTask;
        }

        Task StopTftp(TextBlock state)
        {
            if (_tftp is { } t)
            {
                _tftp = null;
                t.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            state.Text = "Stopped";
            status.Text = "TFTP server stopped; the port is released.";
            return Task.CompletedTask;
        }

        Task StartTelnet(TextBox banner, NumericUpDown port, TextBlock state, TextBlock err)
        {
            err.Text = "";
            try
            {
                _telnet = TelnetServer.Start(banner.Text ?? "IPMaster Telnet server", (int)(port.Value ?? 23));
            }
            catch (SocketException ex)
            {
                err.Text = "Telnet: " + ex.SocketErrorCode + " — " + ex.Message;
                return Task.CompletedTask;
            }

            state.Text = "Running on port " + _telnet.Port;
            status.Text = "Telnet server running on port " + _telnet.Port + ".";
            return Task.CompletedTask;
        }

        Task StopTelnet(TextBlock state)
        {
            if (_telnet is { } t)
            {
                _telnet = null;
                t.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            state.Text = "Stopped";
            status.Text = "Telnet server stopped; the port is released.";
            return Task.CompletedTask;
        }

        Task StartFtp(TextBox dir, NumericUpDown port, TextBlock state, TextBlock err)
        {
            err.Text = "";
            var root = (dir.Text ?? "").Trim();
            if (root.Length == 0)
            {
                err.Text = "FTP directory: choose the folder to serve.";
                return Task.CompletedTask;
            }

            if (root.StartsWith('~')) root = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + root[1..];
            if (!Directory.Exists(root))
            {
                err.Text = "FTP directory: that folder does not exist.";
                return Task.CompletedTask;
            }

            try
            {
                _ftp = FtpServer.Start(root, (int)(port.Value ?? 21));
            }
            catch (SocketException ex)
            {
                err.Text = "FTP: " + ex.SocketErrorCode + " — " + ex.Message;
                return Task.CompletedTask;
            }

            state.Text = "Running on port " + _ftp.Port + " (serving " + root + ")";
            status.Text = "FTP server running on port " + _ftp.Port + ".";
            return Task.CompletedTask;
        }

        Task StopFtp(TextBlock state)
        {
            if (_ftp is { } t)
            {
                _ftp = null;
                t.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            state.Text = "Stopped";
            status.Text = "FTP server stopped; the port is released.";
            return Task.CompletedTask;
        }

        Task StartCron(TextBox command, TextBlock state, TextBlock err)
        {
            err.Text = "";
            var cmd = (command.Text ?? "").Trim();
            if (cmd.Length == 0)
            {
                err.Text = "Cron command: enter the command to run.";
                return Task.CompletedTask;
            }

            _cron = CronServer.Start();
            _cron.AddJob(new CronJobOptions { Name = "job", Repeat = CronRepeat.Once, Command = cmd });
            state.Text = "Running (command: " + cmd + ")";
            status.Text = "Cron server started; the command will run on its schedule.";
            return Task.CompletedTask;
        }

        Task StopCron(TextBlock state)
        {
            if (_cron is { } t)
            {
                _cron = null;
                t.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            state.Text = "Stopped";
            status.Text = "Cron server stopped.";
            return Task.CompletedTask;
        }

        var actions = Ui.Row();
        Content = ToolKit.Layout(f.Grid, actions, dock, status);
        Closing += async (_, _) =>
        {
            if (_tftp is { } t)
            {
                _tftp = null;
                await t.DisposeAsync();
            }

            if (_telnet is { } n)
            {
                _telnet = null;
                await n.DisposeAsync();
            }

            if (_ftp is { } f)
            {
                _ftp = null;
                await f.DisposeAsync();
            }

            if (_cron is { } c)
            {
                _cron = null;
                await c.DisposeAsync();
            }
        };
    }
}