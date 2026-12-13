using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using IPMaster.Core.Security;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Desktop.ViewModels;

/// <summary>
/// One stage of the results table: stage, status (a symbol plus a word, never colour alone), SMTP reply code and duration.
/// <see cref="Detail"/> is only set when the stage needs attention; <see cref="Tip"/> keeps the full summary of every stage.
/// </summary>
public sealed record SmtpStageRow(string Stage, string Status, string Code, string Duration, string Detail, string Tip, StageOutcome Raw);

/// <summary>One RCPT TO result; <see cref="Detail"/> (server reply and explanation) only for a rejected recipient.</summary>
public sealed record SmtpRecipientRow(string Address, string Status, string Code, string Detail, bool Accepted);

/// <summary>Choices of the Credential list: typed per session (index 0) or a Credential Manager entry.</summary>
public sealed record SmtpCredentialChoice(Guid? Id, string Display)
{
    public override string ToString() => Display;
}

/// <summary>Decision taken in the send confirmation.</summary>
public sealed record SmtpSendDecision(bool SendToAcceptedOnly);

/// <summary>Tools → SMTP Client Tester. Network work happens in <see cref="ISmtpTester"/>; this class holds UI state only.</summary>
public sealed partial class SmtpTesterViewModel : ObservableObject, IDisposable
{
    public static readonly IReadOnlyList<string> SecurityNames = ["None", "STARTTLS required", "Implicit TLS"];
    public static readonly IReadOnlyList<string> AuthNames = ["None", "Username and Password"];
    public static readonly IReadOnlyList<string> BodyFormatNames = ["Plain Text", "HTML"];

    private readonly MainWindowViewModel _main;
    private readonly ISmtpTester _tester;
    private readonly ConcurrentQueue<SmtpLogEntry> _pending = new();
    private readonly StringBuilder _log = new();
    private readonly DispatcherTimer _flush;
    private CancellationTokenSource? _cts;

    public SmtpTesterViewModel(MainWindowViewModel main, ISmtpTester tester)
    {
        _main = main;
        _tester = tester;
        DefaultEhlo = SmtpMessages.DefaultEhloName();
        _flush = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => FlushLog());
        _flush.Start();
        RefreshProfiles();
        RefreshCredentials();
        Attachments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasMoreMessageOptions));
    }

    /// <summary>Asks the view to confirm a submission (summary text) and how to treat rejected recipients; null = cancelled.</summary>
    public Func<string, Task<SmtpSendDecision?>>? ConfirmSend { get; set; }

    /// <summary>The computer name EHLO falls back to (the website gallery sets a demo name).</summary>
    public string DefaultEhlo { get; init; }

    // ---------------- connection ----------------
    [ObservableProperty] public partial string Server { get; set; } = "";
    [ObservableProperty] public partial decimal? Port { get; set; } = 587;
    [ObservableProperty] public partial int SecurityIndex { get; set; } = (int)SmtpConnectionSecurity.StartTlsRequired;
    [ObservableProperty] public partial decimal? ConnectTimeout { get; set; } = 15;
    [ObservableProperty] public partial decimal? OperationTimeout { get; set; } = 30;
    [ObservableProperty] public partial string EhloName { get; set; } = "";
    [ObservableProperty] public partial int AuthIndex { get; set; }
    [ObservableProperty] public partial string UserName { get; set; } = "";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial bool RevealPassword { get; set; }
    [ObservableProperty] public partial int MechanismIndex { get; set; }
    [ObservableProperty] public partial bool ValidateCertificate { get; set; } = true;
    [ObservableProperty] public partial bool AllowPlaintextAuth { get; set; }
    [ObservableProperty] public partial SmtpCredentialChoice? Credential { get; set; }

    public ObservableCollection<SmtpCredentialChoice> Credentials { get; } = [];

    public static IReadOnlyList<string> Mechanisms => SmtpText.Mechanisms;

    public bool UsesAuth => AuthIndex == (int)SmtpAuthMode.UsernamePassword;

    public bool TypedPassword => UsesAuth && Credential?.Id is null;

    public bool CertificateWarning => !ValidateCertificate;

    public bool PlaintextWarning => UsesAuth && AllowPlaintextAuth;

    public char PasswordChar => RevealPassword ? '\0' : '•';

    /// <summary>Whether a collapsed connection option differs from its default, so the view opens that section.</summary>
    public bool HasConnectionOptions => ConnectTimeout != 15 || OperationTimeout != 30 || EhloName.Trim().Length > 0 || MechanismIndex != 0 || !ValidateCertificate || AllowPlaintextAuth;

    partial void OnAuthIndexChanged(int value)
    {
        OnPropertyChanged(nameof(UsesAuth));
        OnPropertyChanged(nameof(TypedPassword));
        OnPropertyChanged(nameof(PlaintextWarning));
    }

    partial void OnCredentialChanged(SmtpCredentialChoice? value)
    {
        OnPropertyChanged(nameof(TypedPassword));
        if (value?.Id is { } id && _main.Settings.Credentials.FirstOrDefault(c => c.Id == id) is { } c) UserName = c.UserName;
    }

    partial void OnValidateCertificateChanged(bool value) => OnPropertyChanged(nameof(CertificateWarning));

    partial void OnAllowPlaintextAuthChanged(bool value) => OnPropertyChanged(nameof(PlaintextWarning));

    partial void OnRevealPasswordChanged(bool value) => OnPropertyChanged(nameof(PasswordChar));

    // the capture server's lab settings (no certificate validation, sign-in without TLS) never follow the tester to another server
    private (string Host, int Port)? _captureTarget;

    partial void OnServerChanged(string value) => LeaveCaptureServer();

    partial void OnPortChanged(decimal? value) => LeaveCaptureServer();

    private void LeaveCaptureServer()
    {
        if (_captureTarget is not { } c || (Server.Trim() == c.Host && Port == c.Port)) return;
        _captureTarget = null;
        ValidateCertificate = true;
        AllowPlaintextAuth = false;
    }

    /// <summary>
    /// Points the tester at IPMaster's own capture server (SMTP Tools → Server and mail capture): its address, port and security,
    /// and its username and password when it requires them (session only). Empty From and To get reserved .test addresses:
    /// the capture server stores every message and delivers none.
    /// </summary>
    public void UseCaptureServer(string host, int port, SmtpConnectionSecurity security, bool validateCertificate, string? userName, string? password)
    {
        SelectedProfile = null;
        Server = host;
        Port = port;
        SecurityIndex = (int)security;
        ValidateCertificate = validateCertificate;
        AllowPlaintextAuth = userName is not null && security == SmtpConnectionSecurity.None; // a loopback capture server, not a network
        AuthIndex = (int)(userName is null ? SmtpAuthMode.None : SmtpAuthMode.UsernamePassword);
        if (userName is not null)
        {
            Credential = Credentials[0];
            UserName = userName;
            Password = password ?? "";
        }

        if (From.Trim().Length == 0) From = "IPMaster <sender@example.test>";
        if (To.Trim().Length == 0 && Cc.Trim().Length == 0 && Bcc.Trim().Length == 0) To = "recipient@example.test";
        if (Subject.Trim().Length == 0) GenerateTestMessage();
        _captureTarget = (host, port);
        Status = $"Set up for the local capture server at {(host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host)}:{port}.";
    }

    /// <summary>Port presets: fill port and suggested security; both stay editable.</summary>
    public void ApplyPreset(int port)
    {
        Port = port;
        SecurityIndex = (int)SmtpText.SuggestedSecurity(port);
        Status = port switch
        {
            25 => "Port 25: server-to-server relay/MX. STARTTLS suggested; many networks block outbound port 25.",
            465 => "Port 465: message submission over implicit TLS.",
            _ => "Port 587: message submission with STARTTLS, usually with authentication.",
        };
    }

    // ---------------- message ----------------
    [ObservableProperty] public partial string EnvelopeSender { get; set; } = "";
    [ObservableProperty] public partial string EnvelopeRecipients { get; set; } = "";
    [ObservableProperty] public partial string From { get; set; } = "";
    [ObservableProperty] public partial string To { get; set; } = "";
    [ObservableProperty] public partial string Cc { get; set; } = "";
    [ObservableProperty] public partial string Bcc { get; set; } = "";
    [ObservableProperty] public partial string Subject { get; set; } = "";
    [ObservableProperty] public partial string Body { get; set; } = "";
    [ObservableProperty] public partial int BodyFormatIndex { get; set; }

    public ObservableCollection<string> Attachments { get; } = [];

    /// <summary>What MAIL FROM uses while its override is empty: the From address (the field's placeholder).</summary>
    public string EnvelopeSenderAuto
    {
        get
        {
            var from = SmtpMessages.Build(Template() with { EnvelopeSender = "" }, false, out var errors, createMessage: false).Sender.Address;
            return errors.Any(e => e.StartsWith("Enter a From", StringComparison.Ordinal)) ? "Automatic: the From address" : "Automatic: " + from;
        }
    }

    /// <summary>What RCPT TO uses while its override is empty: To, Cc and Bcc (the field's placeholder).</summary>
    public string EnvelopeRecipientsAuto
    {
        get
        {
            var env = SmtpMessages.Build(Template() with { EnvelopeRecipients = "" }, false, out _, createMessage: false);
            return env.Recipients.Count == 0 ? "Automatic: To, Cc and Bcc" : "Automatic: " + string.Join(", ", env.Recipients.Select(r => r.Address));
        }
    }

    /// <summary>Envelope caveats that are not errors (Bcc ignored by an override); empty when there are none.</summary>
    public string EnvelopeNotes => string.Join(" ", SmtpMessages.EnvelopeNotes(Template()));

    /// <summary>Whether the collapsed envelope section holds a value, so the view opens it.</summary>
    public bool HasEnvelopeOverride => EnvelopeSender.Trim().Length > 0 || EnvelopeRecipients.Trim().Length > 0;

    /// <summary>Whether the collapsed message options hold a value, so the view opens them.</summary>
    public bool HasMoreMessageOptions => Cc.Trim().Length > 0 || Bcc.Trim().Length > 0 || Attachments.Count > 0 || BodyFormatIndex != 0;

    private void EnvelopeChanged()
    {
        OnPropertyChanged(nameof(EnvelopeSenderAuto));
        OnPropertyChanged(nameof(EnvelopeRecipientsAuto));
        OnPropertyChanged(nameof(EnvelopeNotes));
        OnPropertyChanged(nameof(HasEnvelopeOverride));
        OnPropertyChanged(nameof(HasMoreMessageOptions));
    }

    partial void OnEnvelopeSenderChanged(string value) => EnvelopeChanged();

    partial void OnEnvelopeRecipientsChanged(string value) => EnvelopeChanged();

    partial void OnFromChanged(string value) => EnvelopeChanged();

    partial void OnToChanged(string value) => EnvelopeChanged();

    partial void OnCcChanged(string value) => EnvelopeChanged();

    partial void OnBccChanged(string value) => EnvelopeChanged();

    partial void OnBodyFormatIndexChanged(int value) => OnPropertyChanged(nameof(HasMoreMessageOptions));

    public void GenerateTestMessage()
    {
        var (subject, body, id) = SmtpText.GenerateTestMessage(DateTimeOffset.Now, Guid.NewGuid(), $"{Server}:{Port}", (SmtpBodyFormat)BodyFormatIndex);
        Subject = subject;
        Body = body;
        Status = $"Test message {id} generated.";
    }

    public SmtpMessageTemplate Template() => new()
    {
        EnvelopeSender = EnvelopeSender, EnvelopeRecipients = EnvelopeRecipients, From = From, To = To, Cc = Cc, Bcc = Bcc,
        Subject = Subject, Body = Body, BodyFormat = (SmtpBodyFormat)Math.Clamp(BodyFormatIndex, 0, 1), Attachments = Attachments.ToList(),
    };

    // ---------------- run state ----------------
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "Ready";
    [ObservableProperty] public partial string ValidationText { get; set; } = "";
    /// <summary>One-line result of the last run ("✔ Connection test passed · 0.42 s"); empty before the first run.</summary>
    [ObservableProperty] public partial string Headline { get; set; } = "";

    /// <summary>The state class of <see cref="Headline"/>: success, warning or error.</summary>
    [ObservableProperty] public partial string HeadlineState { get; set; } = "";

    /// <summary>What the result means (acceptance is not delivery; whether content was sent).</summary>
    [ObservableProperty] public partial string Note { get; set; } = "";

    [ObservableProperty] public partial string LogText { get; set; } = "";

    public bool HasResults => Headline.Length > 0;

    partial void OnHeadlineChanged(string value) => OnPropertyChanged(nameof(HasResults));

    public bool IsIdle => !IsBusy;

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(IsIdle));

    public ObservableCollection<SmtpStageRow> Stages { get; } = [];

    public ObservableCollection<SmtpRecipientRow> Recipients { get; } = [];

    /// <summary>Log already redacted at the source (<see cref="SmtpSessionLogger"/>); export uses the same text.</summary>
    public string ExportLog()
    {
        FlushLog();
        return _log.ToString();
    }

    public void ClearLog()
    {
        FlushLog();
        _log.Clear();
        LogText = "";
    }

    private void FlushLog()
    {
        if (_pending.IsEmpty) return;
        while (_pending.TryDequeue(out var e))
        {
            SmtpText.AppendBounded(_log, e.Format()); // bounded across all runs of this window (review S-05)
        }

        LogText = _log.ToString();
    }

    public Task TestConnectionAsync() => RunAsync(SmtpOperation.Connection);

    public Task TestRecipientsAsync() => RunAsync(SmtpOperation.Recipients);

    public Task SendAsync() => RunAsync(SmtpOperation.Send);

    public void Cancel()
    {
        if (_cts is not { IsCancellationRequested: false } cts) return;
        try
        {
            cts.Cancel();
            Status = "Cancelling…";
        }
        catch (ObjectDisposedException)
        {
            // the operation finished at the same moment
        }
    }

    /// <summary>Connection settings as a profile (no password).</summary>
    public SmtpProfile Connection() => new()
    {
        Server = Server.Trim(),
        Port = (int)(Port ?? 0),
        Security = (SmtpConnectionSecurity)Math.Clamp(SecurityIndex, 0, 2),
        ConnectTimeoutSeconds = (int)(ConnectTimeout ?? 15),
        OperationTimeoutSeconds = (int)(OperationTimeout ?? 30),
        EhloName = EhloName.Trim(),
        AuthMode = (SmtpAuthMode)Math.Clamp(AuthIndex, 0, 1),
        UserName = UserName.Trim(),
        CredentialId = Credential?.Id,
        Mechanism = SmtpText.Mechanisms[Math.Clamp(MechanismIndex, 0, SmtpText.Mechanisms.Count - 1)],
        ValidateCertificate = ValidateCertificate,
        AllowPlaintextAuth = AllowPlaintextAuth,
    };

    /// <summary>Actionable validation; empty = ready.</summary>
    public IReadOnlyList<string> Validate(SmtpOperation op)
    {
        var e = new List<string>();
        var host = Server.Trim().Trim('[', ']');
        if (host.Length == 0) e.Add("SMTP server: enter a hostname or an IPv4/IPv6 address.");
        else if (Uri.CheckHostName(host) == UriHostNameType.Unknown) e.Add($"SMTP Server: '{host}' is not a valid host name or IP address.");
        if (Port is not (>= 1 and <= 65535)) e.Add("Port: enter a number from 1 to 65535.");
        if (ConnectTimeout is not (>= 1 and <= 600)) e.Add("Connection timeout: 1–600 seconds.");
        if (OperationTimeout is not (>= 1 and <= 600)) e.Add("Operation timeout: 1–600 seconds.");
        if (EhloName.Trim().Length > 0 && Uri.CheckHostName(EhloName.Trim().Trim('[', ']')) == UriHostNameType.Unknown) e.Add("Local EHLO name: enter a hostname or an address literal.");
        if (UsesAuth)
        {
            if (UserName.Trim().Length == 0) e.Add("Username: required for authentication.");
            if (Credential?.Id is null && Password.Length == 0) e.Add("Password: type it (kept for this session only) or choose a stored credential.");
            if ((SmtpConnectionSecurity)SecurityIndex == SmtpConnectionSecurity.None && !AllowPlaintextAuth)
            {
                e.Add("Authentication over an unencrypted connection is disabled: choose STARTTLS required or implicit TLS (or tick the lab override).");
            }
        }

        if (op != SmtpOperation.Connection)
        {
            SmtpMessages.Build(Template(), op == SmtpOperation.Send, out var msgErrors, createMessage: false);
            e.AddRange(msgErrors);
        }

        return e;
    }

    private async Task RunAsync(SmtpOperation op)
    {
        if (IsBusy) return; // one operation per window
        var errors = Validate(op);
        ValidationText = string.Join(Environment.NewLine, errors);
        if (errors.Count > 0)
        {
            Status = "Fix the highlighted settings first.";
            return;
        }

        string? password = null;
        if (UsesAuth)
        {
            if (Credential?.Id is { } id)
            {
                try
                {
                    password = _main.Vault.Credential(id)?.Password;
                }
                catch (InvalidOperationException ex)
                {
                    ValidationText = "The stored credential cannot be read: " + ex.Message;
                    return;
                }

                if (password is null)
                {
                    ValidationText = "The stored credential no longer exists; choose another one.";
                    return;
                }
            }
            else
            {
                password = Password;
            }
        }

        var decision = new SmtpSendDecision(false);
        if (op == SmtpOperation.Send)
        {
            var env = SmtpMessages.Build(Template(), true, out _, createMessage: false);
            var summary = $"Submit this message to {Server.Trim()}:{Port} ({SecurityNames[SecurityIndex]})?\n\n"
                          + $"SMTP sender (MAIL FROM): {env.Sender.Address}\nSMTP recipients (RCPT TO, {env.Recipients.Count}): {string.Join(", ", env.Recipients.Select(r => r.Address))}\n"
                          + $"Subject: {Subject}\nAttachments: {Attachments.Count}\n\nAcceptance by the server does not confirm delivery to the mailbox.";
            if (ConfirmSend is null || await ConfirmSend(summary) is not { } d)
            {
                Status = "Send cancelled; nothing was sent.";
                return;
            }

            decision = d;
        }

        IsBusy = true;
        Recipients.Clear();
        Stages.Clear();
        Headline = Note = HeadlineState = "";
        Status = op switch { SmtpOperation.Connection => "Testing the connection…", SmtpOperation.Recipients => "Testing recipients…", _ => "Sending the test message…" };
        _cts = new CancellationTokenSource();
        try
        {
            var request = new SmtpTestRequest
            {
                Operation = op, Connection = Connection(), Password = password, Message = Template(), SendToAcceptedOnly = decision.SendToAcceptedOnly,
            };
            var report = await Task.Run(() => _tester.RunAsync(request, _pending.Enqueue, _cts.Token));
            FlushLog();
            foreach (var row in StageRows(report)) Stages.Add(row);
            foreach (var r in report.Recipients) Recipients.Add(RecipientRow(r));
            (Headline, Note, HeadlineState) = Outcome(report);
            var rejected = report.Recipients.Count(r => !r.Accepted);
            Status = report.Succeeded && rejected > 0 && op == SmtpOperation.Send ? $"Finished: submitted to the accepted recipients only; {rejected} recipient(s) were rejected." : report.Succeeded ? "Finished: all stages passed." : report.Stages.Any(s => s.Outcome == StageOutcome.Cancelled) ? "Cancelled." : "Finished with failures — see the explanations.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // the tester reports every failure as a stage; this only guards the async-void button handler (review S-02)
            FlushLog();
            (Headline, Note, HeadlineState) = ("✖ The test stopped on an unexpected error", ex.Message, "error");
            Status = "Stopped on an unexpected error.";
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsBusy = false;
        }
    }

    /// <summary>The headline, what it means and its state class. Server acceptance is never presented as delivery.</summary>
    internal static (string Headline, string Note, string State) Outcome(SmtpTestReport r)
    {
        var time = string.Create(System.Globalization.CultureInfo.CurrentCulture, $" · {r.Elapsed.TotalSeconds:0.00} s");
        var what = r.Operation switch { SmtpOperation.Connection => "Connection test", SmtpOperation.Recipients => "Recipient test", _ => "Test email" };
        var dataNote = r.Operation != SmtpOperation.Send && r.DataSent ? "Message content was sent (DATA)." : "";
        if (r.Stages.FirstOrDefault(s => s.Outcome == StageOutcome.Cancelled) is { } c)
        {
            return ($"■ {what} cancelled during {Lower(SmtpText.StageName(c.Stage))}{time}", Join(dataNote, r.Operation == SmtpOperation.Send && !r.DataSent ? "Nothing was submitted." : ""), "warning");
        }

        if (r.Stages.FirstOrDefault(s => s.Outcome == StageOutcome.Failed) is { } f)
        {
            var refused = r.Recipients.Count(x => !x.Accepted);
            var head = f.Stage == SmtpStage.Recipients && refused > 0 ? $"✖ {refused} of {r.Recipients.Count} recipients rejected" : $"✖ {what} failed: {Lower(SmtpText.StageName(f.Stage))}";
            return (head + time, Join(dataNote, r.Operation == SmtpOperation.Send && !r.DataSent ? "Nothing was submitted." : ""), "error");
        }

        var warned = r.Stages.Any(s => s.Outcome == StageOutcome.Warning);
        var accepted = r.Recipients.Count(x => x.Accepted);
        var all = accepted == r.Recipients.Count;
        switch (r.Operation)
        {
            case SmtpOperation.Recipients:
                return ((all ? r.Recipients.Count == 1 ? "✔ Recipient accepted" : $"✔ All {r.Recipients.Count} recipients accepted" : $"⚠ {accepted} of {r.Recipients.Count} recipients accepted") + time,
                    Join(dataNote, "No message was sent. Acceptance at RCPT TO does not confirm that the mailbox exists or that mail will be delivered."), all && !warned ? "success" : "warning");
            case SmtpOperation.Send:
                return ((all ? "✔ Accepted by the server" : $"⚠ Accepted for {accepted} of {r.Recipients.Count} recipients") + time,
                    $"The server accepted the message for delivery{(r.QueueId is { } q ? $" (queue id {q})" : "")}. This does not confirm delivery to the mailbox.", all && !warned ? "success" : "warning");
            default:
                return ((warned ? "⚠ Connection test passed with warnings" : "✔ Connection test passed") + time, dataNote, warned ? "warning" : "success");
        }
    }

    /// <summary>Only the stages this run took part in: not-run stages and skipped ones are hidden, except a skipped TLS stage (an unencrypted session).</summary>
    internal static IEnumerable<SmtpStageRow> StageRows(SmtpTestReport r) =>
        r.Stages.Where(s => s.Outcome != StageOutcome.NotRun && (s.Outcome != StageOutcome.Skipped || s.Stage == SmtpStage.Tls)).Select(s => Row(s, r.Recipients.Count > 0));

    /// <param name="perRecipient">The recipients table explains each rejection, so the envelope stage does not repeat it.</param>
    private static SmtpStageRow Row(StageResult s, bool perRecipient)
    {
        var attention = s.Outcome is StageOutcome.Failed or StageOutcome.Warning or StageOutcome.Cancelled;
        var response = s.ServerResponse ?? "";
        var lines = new List<string>();
        if (attention)
        {
            lines.Add(s.Summary);
            if (s.Stage == SmtpStage.Recipients && perRecipient) response = "";
            else if (s.Explanation is { Length: > 0 } e && !lines.Contains(e)) lines.Add(e);
            if (response.Length > 0 && !s.Summary.Contains(response.Trim(), StringComparison.Ordinal)) lines.Add("Server reply: " + response.Trim());
        }

        return new SmtpStageRow(
            SmtpText.StageName(s.Stage),
            s.Outcome switch
            {
                StageOutcome.Success => "✔ Passed",
                StageOutcome.Warning => "⚠ Warning",
                StageOutcome.Failed => "✖ Failed",
                StageOutcome.Skipped => "– Skipped",
                StageOutcome.Cancelled => "■ Cancelled",
                _ => "· Not run",
            },
            ReplyCode(response),
            s.Duration is { } d ? string.Create(System.Globalization.CultureInfo.CurrentCulture, $"{d.TotalMilliseconds:0} ms") : "",
            string.Join(Environment.NewLine, lines.Where(l => l.Length > 0)),
            Join(s.Summary, s.Explanation ?? ""),
            s.Outcome);
    }

    internal static SmtpRecipientRow RecipientRow(RecipientResult r) => new(
        r.Address,
        r.Accepted ? "✔ Accepted" : "✖ Rejected",
        r.EnhancedCode is null ? r.Code.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"{r.Code} {r.EnhancedCode}",
        r.Accepted ? "" : string.Join(Environment.NewLine, new[] { "Server reply: " + r.Response, r.Explanation ?? "" }.Where(l => l.Length > 0)),
        r.Accepted);

    /// <summary>"550 5.7.1" from the first line of a server reply; empty when the stage has no reply.</summary>
    internal static string ReplyCode(string? response) =>
        response is null ? "" : ReplyCodeRegex().Match(response.TrimStart()) is { Success: true } m ? (m.Groups["c"].Value + " " + m.Groups["e"].Value).Trim() : "";

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?<c>[2-5]\d\d)(?:[ -](?<e>[245]\.\d{1,3}\.\d{1,3})\b)?")]
    private static partial System.Text.RegularExpressions.Regex ReplyCodeRegex();

    private static string Lower(string stage) => stage.StartsWith("DNS", StringComparison.Ordinal) || stage.StartsWith("TCP", StringComparison.Ordinal) || stage.StartsWith("TLS", StringComparison.Ordinal)
        ? stage
        : char.ToLowerInvariant(stage[0]) + stage[1..];

    private static string Join(params string[] parts) => string.Join(" ", parts.Where(p => p.Length > 0));

    // ---------------- profiles ----------------
    public ObservableCollection<string> ProfileNames { get; } = [];

    [ObservableProperty] public partial string? SelectedProfile { get; set; }
    [ObservableProperty] public partial bool SaveMessageWithProfile { get; set; }

    public void RefreshProfiles()
    {
        var keep = SelectedProfile;
        ProfileNames.Clear();
        foreach (var p in _main.Settings.Tools.SmtpProfiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)) ProfileNames.Add(p.Name);
        SelectedProfile = keep is not null && ProfileNames.Contains(keep) ? keep : null;
    }

    public void RefreshCredentials()
    {
        var keep = Credential?.Id;
        Credentials.Clear();
        Credentials.Add(new SmtpCredentialChoice(null, "Typed below (this session only, not saved)"));
        foreach (var c in _main.Settings.Credentials) Credentials.Add(new SmtpCredentialChoice(c.Id, $"Credential Manager: {c.Display}"));
        Credential = Credentials.FirstOrDefault(c => c.Id == keep) ?? Credentials[0];
    }

    public void LoadProfile(string name)
    {
        if (_main.Settings.Tools.SmtpProfiles.FirstOrDefault(p => p.Name == name) is not { } p) return;
        Server = p.Server;
        Port = p.Port;
        SecurityIndex = (int)p.Security;
        ConnectTimeout = p.ConnectTimeoutSeconds;
        OperationTimeout = p.OperationTimeoutSeconds;
        EhloName = p.EhloName;
        AuthIndex = (int)p.AuthMode;
        Password = "";
        RefreshCredentials();
        Credential = Credentials.FirstOrDefault(c => c.Id == p.CredentialId) ?? Credentials[0];
        UserName = p.UserName;
        MechanismIndex = Math.Max(0, SmtpText.Mechanisms.ToList().IndexOf(p.Mechanism));
        ValidateCertificate = p.ValidateCertificate;
        AllowPlaintextAuth = p.AllowPlaintextAuth;
        SaveMessageWithProfile = p.Message is not null;
        if (p.Message is { } m)
        {
            EnvelopeSender = m.EnvelopeSender;
            EnvelopeRecipients = m.EnvelopeRecipients;
            From = m.From;
            To = m.To;
            Cc = m.Cc;
            Bcc = m.Bcc;
            Subject = m.Subject;
            Body = m.Body;
            BodyFormatIndex = (int)m.BodyFormat;
            Attachments.Clear();
            foreach (var a in m.Attachments) Attachments.Add(a);
        }

        SelectedProfile = name;
        Status = $"Profile '{name}' loaded{(p.CredentialId is null && p.AuthMode == SmtpAuthMode.UsernamePassword ? "; type the password (passwords are never saved in profiles)" : "")}.";
    }

    /// <summary>Saves the current settings under a name (replacing a profile of that name). The password is never stored.</summary>
    public async Task SaveProfileAsync(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return;
        var profile = Connection() with { Name = name, Message = SaveMessageWithProfile ? Template() : null };
        await _main.UpdateSettingsAsync(s => s with
        {
            Tools = s.Tools with { SmtpProfiles = s.Tools.SmtpProfiles.Where(p => p.Name != name).Append(profile).ToList() },
        });
        RefreshProfiles();
        SelectedProfile = name;
        Status = $"Profile '{name}' saved{(TypedPassword ? " without the password (session only)" : "")}.";
    }

    public async Task<string?> RenameProfileAsync(string oldName, string newName)
    {
        newName = newName.Trim();
        if (newName.Length == 0 || newName == oldName) return null;
        if (_main.Settings.Tools.SmtpProfiles.Any(p => p.Name == newName)) return $"A profile named '{newName}' already exists.";
        await _main.UpdateSettingsAsync(s => s with
        {
            Tools = s.Tools with { SmtpProfiles = s.Tools.SmtpProfiles.Select(p => p.Name == oldName ? p with { Name = newName } : p).ToList() },
        });
        RefreshProfiles();
        SelectedProfile = newName;
        return null;
    }

    public async Task DeleteProfileAsync(string name)
    {
        await _main.UpdateSettingsAsync(s => s with { Tools = s.Tools with { SmtpProfiles = s.Tools.SmtpProfiles.Where(p => p.Name != name).ToList() } });
        RefreshProfiles();
        Status = $"Profile '{name}' deleted.";
    }

    /// <summary>Stores the typed password in the Credential Manager (encrypted by the vault) and selects it.</summary>
    public async Task<string?> SavePasswordToCredentialManagerAsync()
    {
        if (UserName.Trim().Length == 0 || Password.Length == 0) return "Enter the username and password first.";
        try
        {
            _main.EnsureVaultKey();
            var c = new StoredCredential
            {
                UserName = UserName.Trim(), Secret = _main.Vault.Protect(Password), Comment = $"SMTP {Server.Trim()}:{Port}",
            };
            await _main.SaveCredentialsAsync(_main.Settings.Credentials.Append(c).ToList());
            RefreshCredentials();
            Credential = Credentials.First(x => x.Id == c.Id);
            Password = "";
            Status = "Password stored in the Credential Manager (encrypted); profiles refer to it without containing it.";
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return "The Credential Manager cannot store secrets right now: " + ex.Message;
        }
    }

    public void Dispose()
    {
        _flush.Stop();
        _cts?.Cancel();
        Password = "";
    }
}
