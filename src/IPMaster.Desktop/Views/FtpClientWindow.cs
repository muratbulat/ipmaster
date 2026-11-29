using System.Collections.ObjectModel;
using System;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using IPMaster.Core.Tools;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Tools → FTP Client (D-126): connects to an FTP server and lists, downloads and uploads files. Enter the host, port and
/// credentials, press Connect to list the directory; select a file to download it. Nothing is sent until you connect.
/// </summary>
internal sealed class FtpClientWindow : Window
{
    private sealed record Row(FtpEntry E)
    {
        public string Name => E.Name;

        public string Kind => E.IsDirectory ? "dir" : "file";

        public string Size => E.SizeText;

        public string Modified => E.Modified;
    }

    private readonly ObservableCollection<Row> _rows = [];
    private string _host = "";
    private int _port = 21;
    private string _user = "";
    private string _pass = "";
    private bool _secure;
    private string _path = "/";

    public FtpClientWindow()
    {
        Title = "FTP Client";
        Width = 960;
        Height = 600;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var status = ToolKit.StatusLine();

        var host = ToolKit.Text("Host", "ftp.example.com", 180);
        var port = ToolKit.Number(21, 1, 65535, "Port");
        var user = ToolKit.Text("User", "anonymous", 140);
        var pass = ToolKit.Text("Password", "", 140);
        var path = ToolKit.Text("Path", "/", 140);
        var secure = new CheckBox { Content = "FTPS", IsChecked = false, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var saveFolder = ToolKit.Text("Save folder", "~/Downloads", 160);

        var f = new Form();
        f.Add("Server", Ui.Row(host, port, secure));
        f.Add("Login", Ui.Row(user, pass, path));
        f.Add("Save to", saveFolder);
        f.Full(Form.Hint("Connects to an FTP server and lists, downloads and uploads files. Enter the host, port and credentials and press Connect to list "
                         + "the directory. Select a file to download it to a folder you choose. Use passive mode (the default). FTPS encrypts the control and "
                         + "data channels. Nothing is sent until you connect. IPMaster never changes firewall settings; Windows Firewall may ask about the "
                         + "outbound FTP traffic."));
        var error = new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap };
        f.Full(error);

        var grid = new DataGrid { ItemsSource = _rows, IsReadOnly = true, AutoGenerateColumns = false, CanUserReorderColumns = true, SelectionMode = DataGridSelectionMode.Single };
        void Col(string header, string path2, DataGridLength width) => grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path2), Width = width });
        Col("Name", nameof(Row.Name), new DataGridLength(1, DataGridLengthUnitType.Star));
        Col("Kind", nameof(Row.Kind), new DataGridLength(60));
        Col("Size", nameof(Row.Size), new DataGridLength(110));
        Col("Modified", nameof(Row.Modified), new DataGridLength(160));
        Avalonia.Automation.AutomationProperties.SetName(grid, "FTP listing");

        var counters = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        Avalonia.Automation.AutomationProperties.SetName(counters, "FTP counters");
        var main = new DockPanel();
        DockPanel.SetDock(counters, Dock.Top);
        main.Children.Add(counters);
        main.Children.Add(grid);

        void Connect()
        {
            error.Text = "";
            _host = (host.Text ?? "").Trim();
            _port = (int)(port.Value ?? 21);
            _user = user.Text ?? "";
            _pass = pass.Text ?? "";
            _path = (path.Text ?? "/").Trim();
            _secure = secure.IsChecked == true;
            if (_host.Length == 0)
            {
                error.Text = "Host: enter the FTP server's name or IP address.";
                return;
            }

            status.Text = "Connecting to " + _host + ":" + _port + " …";
            var ftp = new FtpClient(_user, _pass, _secure);
            var (greeting, connectError) = ftp.ConnectAsync(_host, _port).GetAwaiter().GetResult();
            if (connectError.Length > 0)
            {
                error.Text = "Connect failed: " + connectError;
                status.Text = "Connect failed: " + connectError;
                ftp.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return;
            }

            var (entries, listError) = ftp.ListAsync(_path).GetAwaiter().GetResult();
            ftp.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _rows.Clear();
            foreach (var e in entries) _rows.Add(new Row(e));
            counters.Text = entries.Count + " entries" + (listError.Length > 0 ? "  ·  " + listError : "");
            status.Text = listError.Length > 0 ? "Listed with errors: " + listError : "Listed " + entries.Count + " entries from " + _host + ":" + _port + _path;
        }

        var connect = Ui.Button("Connect", () =>
        {
            Connect();
            return Task.CompletedTask;
        }, accent: true);
        var download = Ui.Button("Download…", () =>
        {
            if (grid.SelectedItem is not Row { E.Name: var name })
            {
                error.Text = "Select a file to download.";
                return Task.CompletedTask;
            }

            var folder = (saveFolder.Text ?? "").Trim().Length > 0 ? (saveFolder.Text ?? "").Trim() : "~/Downloads";
            if (folder.StartsWith('~')) folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + folder[1..];
            Directory.CreateDirectory(folder);
            var local = System.IO.Path.Combine(folder, System.IO.Path.GetFileName(name));
            status.Text = "Downloading " + name + " …";
            var ftp = new FtpClient(_user, _pass, _secure);
            ftp.ConnectAsync(_host, _port).GetAwaiter().GetResult();
            using var file = File.Create(local);
            var (bytes, err) = ftp.DownloadAsync(_path + "/" + name, file).GetAwaiter().GetResult();
            ftp.DisposeAsync().AsTask().GetAwaiter().GetResult();
            status.Text = err.Length > 0 ? "Download failed: " + err : "Downloaded " + bytes + " bytes to " + local;
            return Task.CompletedTask;
        });
        var actions = Ui.Row(connect, download);
        Content = ToolKit.Layout(f.Grid, actions, main, status);
    }
}