using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Desktop.ViewModels;

/// <summary>One row of the captured message list.</summary>
public sealed record CapturedMailRow(CapturedMail Mail, string Received, string From, string To, string Subject, string Size, int Attachments);

/// <summary>
/// SMTP Tools → Server and mail capture (D-138). Holds the settings, the server's state and the captured messages; the server and
/// the store live in Infrastructure. The server never starts by itself and is stopped when the tab's window closes.
/// </summary>
public sealed partial class MailCaptureViewModel : ObservableObject, IDisposable
{
    public static readonly IReadOnlyList<string> SecurityNames = ["None", "STARTTLS", "Implicit TLS"];
    public static readonly IReadOnlyList<string> CertificateNames = ["Temporary (this session only)", "From a file"];

    private readonly MainWindowViewModel _main;
    private readonly List<CapturedMail> _all = [];
    private readonly DispatcherTimer _timer;
    private MailCaptureServer? _server;
    private bool _disposed;
    private int _contentVersion;

    public MailCaptureViewModel(MainWindowViewModel main, string historyDirectory)
    {
        _main = main;
        Store = new MailCaptureStore(historyDirectory);
        var s = main.Settings.Tools.MailCapture;
        ListenAddress = s.ListenAddress;
        Port = s.Port;
        SecurityIndex = (int)s.Security;
        CertificateIndex = (int)s.Certificate;
        CertificatePath = s.CertificatePath;
        RequireAuthentication = s.RequireAuthentication;
        UserName = s.UserName;
        MaxMessageMegabytes = s.MaxMessageMegabytes;
        MaxConnections = s.MaxConnections;
        MaxMessages = s.MaxMessages;
        MaxStorageMegabytes = s.MaxStorageMegabytes;
        KeepHistory = s.KeepHistory;
        Store.Added += m => Dispatcher.UIThread.Post(() => OnAdded(m));
        Store.Removed += ids => Dispatcher.UIThread.Post(() => OnRemoved(ids));
        Store.Configure(s.MaxMessages, (long)s.MaxStorageMegabytes * 1024 * 1024, s.KeepHistory);
        if (s.KeepHistory) HistoryLoaded = LoadHistoryAsync();

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => UpdateStatus());
        UpdateStatus();
    }

    public MailCaptureStore Store { get; }

    /// <summary>The history folder is read in the background, so opening SMTP Tools never waits for it.</summary>
    public Task HistoryLoaded { get; } = Task.CompletedTask;

    private async Task LoadHistoryAsync()
    {
        await Task.Run(Store.LoadHistory);
        if (_disposed) return;
        foreach (var m in Store.Snapshot().Where(m => !_all.Any(x => x.Id == m.Id))) _all.Add(m);
        _all.Sort((a, b) => a.Received.CompareTo(b.Received));
        Refilter();
        UpdateStatus();
    }

    /// <summary>Asks the user to confirm listening where other computers can connect; false = do not start.</summary>
    public Func<string, Task<bool>>? ConfirmExposure { get; set; }

    // ---------------- settings ----------------
    [ObservableProperty] public partial string ListenAddress { get; set; } = MailCaptureSettings.DefaultAddress;
    [ObservableProperty] public partial decimal? Port { get; set; } = MailCaptureSettings.DefaultPort;
    [ObservableProperty] public partial int SecurityIndex { get; set; }
    [ObservableProperty] public partial int CertificateIndex { get; set; }
    [ObservableProperty] public partial string CertificatePath { get; set; } = "";
    [ObservableProperty] public partial string CertificatePassword { get; set; } = "";
    [ObservableProperty] public partial bool RequireAuthentication { get; set; }
    [ObservableProperty] public partial string UserName { get; set; } = "";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial decimal? MaxMessageMegabytes { get; set; } = 25;
    [ObservableProperty] public partial decimal? MaxConnections { get; set; } = 10;
    [ObservableProperty] public partial decimal? MaxMessages { get; set; } = 500;
    [ObservableProperty] public partial decimal? MaxStorageMegabytes { get; set; } = 256;
    [ObservableProperty] public partial bool KeepHistory { get; set; }

    public bool UsesTls => SecurityIndex != (int)MailCaptureSecurity.None;

    public bool UsesCertificateFile => UsesTls && CertificateIndex == (int)MailCaptureCertificate.File;

    /// <summary>Whether an advanced setting differs from its default, so the view opens that section.</summary>
    public bool HasAdvancedSettings => UsesTls || RequireAuthentication || KeepHistory || MaxMessageMegabytes != 25 || MaxConnections != 10 || MaxMessages != 500 || MaxStorageMegabytes != 256;

    public string HistoryNote => $"Kept as .eml files in {Store.HistoryDirectory}, within the limits above.";

    partial void OnSecurityIndexChanged(int value)
    {
        OnPropertyChanged(nameof(UsesTls));
        OnPropertyChanged(nameof(UsesCertificateFile));
    }

    partial void OnCertificateIndexChanged(int value) => OnPropertyChanged(nameof(UsesCertificateFile));

    public MailCaptureSettings Settings() => new()
    {
        ListenAddress = ListenAddress.Trim(),
        Port = (int)(Port ?? 0),
        Security = (MailCaptureSecurity)Math.Clamp(SecurityIndex, 0, 2),
        Certificate = (MailCaptureCertificate)Math.Clamp(CertificateIndex, 0, 1),
        CertificatePath = CertificatePath.Trim(),
        RequireAuthentication = RequireAuthentication,
        UserName = UserName.Trim(),
        MaxMessageMegabytes = (int)(MaxMessageMegabytes ?? 0),
        MaxConnections = (int)(MaxConnections ?? 0),
        MaxMessages = (int)(MaxMessages ?? 0),
        MaxStorageMegabytes = (int)(MaxStorageMegabytes ?? 0),
        KeepHistory = KeepHistory,
    };

    // ---------------- server ----------------
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial bool IsStarting { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string StatusState { get; set; } = "";
    [ObservableProperty] public partial string ValidationText { get; set; } = "";

    /// <summary>The server listens where other computers can connect.</summary>
    [ObservableProperty] public partial bool Exposed { get; set; }

    public bool IsIdle => !IsRunning && !IsStarting;

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(IsIdle));

    partial void OnIsStartingChanged(bool value) => OnPropertyChanged(nameof(IsIdle));

    /// <summary>The bound endpoint while running.</summary>
    public IPEndPoint? Endpoint => _server?.LocalEndPoint;

    public async Task StartAsync()
    {
        if (!IsIdle) return;
        var s = Settings();
        var errors = MailCapture.Validate(s, Password.Length > 0, File.Exists(s.CertificatePath));
        ValidationText = string.Join(Environment.NewLine, errors);
        if (errors.Count > 0) return;
        var address = MailCapture.ParseAddress(s.ListenAddress, out _)!;
        if (MailCapture.IsExposed(address))
        {
            var where = address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ? "every network interface" : address.ToString();
            var question = $"Listen on {where}, port {s.Port}?\n\nOther computers that can reach this address can send mail to the capture server. "
                           + "Messages are only stored here, never relayed or forwarded."
                           + (s.RequireAuthentication && s.Security == MailCaptureSecurity.None
                               ? "\n\nWithout STARTTLS or TLS, clients send the username and password in clear text: anyone on the network path can read them."
                               : "");
            if (ConfirmExposure is null || !await ConfirmExposure(question))
            {
                Status = "Not started: the server listens on this computer only unless you confirm another address.";
                return;
            }
        }

        IsStarting = true;
        X509Certificate2? cert = null;
        try
        {
            if (s.Security != MailCaptureSecurity.None)
            {
                cert = s.Certificate == MailCaptureCertificate.File
                    ? await Task.Run(() => MailCaptureCertificates.Load(s.CertificatePath, CertificatePassword))
                    : await Task.Run(() => MailCaptureCertificates.CreateTemporary());
            }

            if (_disposed) return;
            Store.Configure(s.MaxMessages, (long)s.MaxStorageMegabytes * 1024 * 1024, s.KeepHistory);
            var server = await MailCaptureServer.StartAsync(s, RequireAuthentication ? Password : null, cert, ownsCertificate: true, Store);
            cert = null; // the server owns it now
            if (_disposed)
            {
                await server.DisposeAsync(); // the window closed while the server was starting
                return;
            }

            _server = server;
            Exposed = MailCapture.IsExposed(address);
            IsRunning = true;
            _timer.Start();
            await _main.UpdateSettingsAsync(x => x with { Tools = x.Tools with { MailCapture = s } });
        }
        catch (Exception ex) when (ex is SocketException or CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ValidationText = ex switch
            {
                SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } => $"Port {s.Port} is already in use on {s.ListenAddress}. Choose another port or stop the program using it.",
                SocketException { SocketErrorCode: SocketError.AddressNotAvailable } => $"{s.ListenAddress} is not an address of this computer.",
                SocketException { SocketErrorCode: SocketError.AccessDenied } => $"Listening on port {s.Port} is not allowed. Choose a port above 1023.",
                CryptographicException => "The certificate cannot be used: " + ex.Message,
                _ => "The server could not start: " + ex.Message,
            };
        }
        finally
        {
            cert?.Dispose();
            IsStarting = false;
            UpdateStatus();
        }
    }

    public async Task StopAsync()
    {
        if (_server is not { } server) return;
        _server = null;
        _timer.Stop();
        await server.DisposeAsync();
        IsRunning = false;
        Exposed = false;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        var count = _all.Count;
        var messages = count == 1 ? "1 message" : $"{count.ToString(CultureInfo.CurrentCulture)} messages";
        if (_server is { } s)
        {
            Status = $"● Listening on {Format(s.LocalEndPoint)} · {s.ActiveSessions} active {(s.ActiveSessions == 1 ? "session" : "sessions")} · {messages}";
            StatusState = Exposed ? "warning" : "success";
        }
        else
        {
            Status = IsStarting ? "Starting…" : $"Stopped · {messages}";
            StatusState = "";
        }

        if (Store.HistoryError is { } e) Status += " · History not saved: " + e;
    }

    private static string Format(IPEndPoint ep) => ep.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ep.Address}]:{ep.Port}" : $"{ep.Address}:{ep.Port}";

    /// <summary>Where the SMTP Client Tester should connect: a wildcard listener is reached through loopback.</summary>
    public (string Host, int Port, SmtpConnectionSecurity Security, bool ValidateCertificate) ClientTarget()
    {
        var s = Settings();
        var ep = Endpoint;
        var address = ep?.Address ?? MailCapture.ParseAddress(s.ListenAddress, out _) ?? IPAddress.Loopback;
        var host = address.Equals(IPAddress.Any) ? "127.0.0.1" : address.Equals(IPAddress.IPv6Any) ? "::1" : address.ToString();
        var security = s.Security switch
        {
            MailCaptureSecurity.StartTls => SmtpConnectionSecurity.StartTlsRequired,
            MailCaptureSecurity.ImplicitTls => SmtpConnectionSecurity.ImplicitTls,
            _ => SmtpConnectionSecurity.None,
        };
        // the temporary certificate is self-signed for this session: only that tester profile skips validation, nothing global
        return (host, ep?.Port ?? s.Port, security, !(s.Security != MailCaptureSecurity.None && s.Certificate == MailCaptureCertificate.Temporary));
    }

    // ---------------- messages ----------------
    public ObservableCollection<CapturedMailRow> Messages { get; } = [];

    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial CapturedMailRow? Selected { get; set; }
    [ObservableProperty] public partial MailCaptureContent? Content { get; set; }

    public bool HasSelection => Selected is not null;

    public bool HasMessages => _all.Count > 0;

    /// <summary>"3 remote images or resources were not loaded. Scripts never run." or empty.</summary>
    public string HtmlNote => Content is not { HtmlSource.Length: > 0 } c
        ? "This message has no HTML part."
        : "Text of the HTML part only: scripts never run and nothing is downloaded"
          + (c.RemoteResources > 0 ? $" ({c.RemoteResources} remote {(c.RemoteResources == 1 ? "resource was" : "resources were")} not loaded)." : ".");

    partial void OnSearchChanged(string value) => Refilter();

    partial void OnSelectedChanged(CapturedMailRow? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        var version = ++_contentVersion;
        Content = null;
        if (value is not null && Store.Raw(value.Mail.Id) is { } raw) _ = ReadContentAsync(raw, version);
    }

    /// <summary>Parsing a large message and its HTML happens off the UI thread; a newer selection wins.</summary>
    private async Task ReadContentAsync(byte[] raw, int version)
    {
        var content = await Task.Run(() => MailCaptureContent.Read(raw));
        if (version == _contentVersion && !_disposed) Content = content;
    }

    partial void OnContentChanged(MailCaptureContent? value) => OnPropertyChanged(nameof(HtmlNote));

    public byte[]? Raw(CapturedMail m) => Store.Raw(m.Id);

    public void Delete(IReadOnlyCollection<CapturedMail> mails) => Store.Delete([.. mails.Select(m => m.Id)]);

    public void Clear() => Store.Clear();

    private void OnAdded(CapturedMail m)
    {
        if (_all.Any(x => x.Id == m.Id)) return;
        _all.Add(m);
        if (MailCapture.Matches(m, Search)) Messages.Insert(0, Row(m));
        OnPropertyChanged(nameof(HasMessages));
        UpdateStatus();
    }

    private void OnRemoved(IReadOnlyList<Guid> ids)
    {
        _all.RemoveAll(m => ids.Contains(m.Id));
        foreach (var r in Messages.Where(r => ids.Contains(r.Mail.Id)).ToList()) Messages.Remove(r);
        if (Selected is { } s && ids.Contains(s.Mail.Id)) Selected = null;
        OnPropertyChanged(nameof(HasMessages));
        UpdateStatus();
    }

    private void Refilter()
    {
        var keep = Selected?.Mail.Id;
        Messages.Clear();
        foreach (var m in _all.Where(m => MailCapture.Matches(m, Search)).Reverse()) Messages.Add(Row(m));
        Selected = Messages.FirstOrDefault(r => r.Mail.Id == keep);
        OnPropertyChanged(nameof(HasMessages));
    }

    internal static CapturedMailRow Row(CapturedMail m) => new(
        m,
        m.Received.ToLocalTime().ToString(m.Received.ToLocalTime().Date == DateTime.Today ? "T" : "g", CultureInfo.CurrentCulture), // today: the time only
        m.From,
        m.To,
        m.Subject,
        Size(m.Size),
        m.Attachments);

    internal static string Size(long bytes)
    {
        var bits = Rational.FromInteger(bytes * 8);
        return TransferCalculator.Format(bits, TransferCalculator.Best(bits, UnitGroup.DecimalBytes), CultureInfo.CurrentCulture, decimals: 1);
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        Password = "";
        CertificatePassword = "";
        if (_server is { } s)
        {
            _server = null;
            _ = s.DisposeAsync().AsTask(); // closing the window: the listener closes at once, sessions end in the background
        }
    }
}
