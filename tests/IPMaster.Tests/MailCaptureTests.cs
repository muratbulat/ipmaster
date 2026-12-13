using System.Net;
using System.Net.Sockets;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace IPMaster.Tests;

/// <summary>D-138: pure helpers of the SMTP mail capture (validation, limits, search, file names, safe HTML preview).</summary>
public class MailCaptureLogicTests
{
    private static CapturedMail Mail(string subject = "Hello", long size = 100, int minutes = 0) =>
        new(Guid.NewGuid(), new DateTimeOffset(2026, 12, 13, 15, 20, 27, TimeSpan.Zero).AddMinutes(minutes), "Alice <alice@lab.test>", "bob@lab.test", subject, size, 0,
            "alice@lab.test", ["bob@lab.test", "carol@lab.test"], "127.0.0.1:50000", false, "");

    [Fact]
    public void Defaults_listen_on_this_computer_only_and_need_no_secret()
    {
        var s = new MailCaptureSettings();
        Assert.Equal(("127.0.0.1", 2525, MailCaptureSecurity.None, false, false), (s.ListenAddress, s.Port, s.Security, s.RequireAuthentication, s.KeepHistory));
        Assert.Empty(MailCapture.Validate(s, hasPassword: false, hasCertificateFile: false));
        Assert.False(MailCapture.IsExposed(IPAddress.Loopback));
        Assert.False(MailCapture.IsExposed(IPAddress.IPv6Loopback));
        Assert.True(MailCapture.IsExposed(IPAddress.Any));
        Assert.True(MailCapture.IsExposed(IPAddress.Parse("192.0.2.10")));
    }

    [Fact]
    public void Validation_names_each_field_to_fix()
    {
        var s = new MailCaptureSettings
        {
            ListenAddress = "mail.lab.test", Port = 0, MaxMessageMegabytes = 500, MaxConnections = 0, Security = MailCaptureSecurity.StartTls,
            Certificate = MailCaptureCertificate.File, RequireAuthentication = true,
        };
        var e = MailCapture.Validate(s, false, false);
        foreach (var field in new[] { "Listen address", "Port", "Maximum message size", "Maximum connections", "Certificate", "Username", "Password" })
        {
            Assert.Contains(e, x => x.StartsWith(field, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Limits_remove_the_oldest_messages_first_and_keep_the_newest()
    {
        var list = Enumerable.Range(0, 5).Select(i => Mail(size: 100, minutes: i)).ToList();
        Assert.Equal(list.Take(2), MailCapture.Overflow(list, 3, long.MaxValue));
        Assert.Equal(list.Take(4), MailCapture.Overflow(list, 10, 150));
        Assert.Empty(MailCapture.Overflow([Mail(size: 1000)], 1, 10)); // a single message over the byte budget still stays
    }

    [Fact]
    public void Search_matches_every_word_in_any_field()
    {
        var m = Mail("Quarterly report");
        Assert.True(MailCapture.Matches(m, ""));
        Assert.True(MailCapture.Matches(m, "REPORT alice"));
        Assert.True(MailCapture.Matches(m, "carol")); // envelope recipient only
        Assert.False(MailCapture.Matches(m, "report dave"));
    }

    [Fact]
    public void Export_file_names_are_valid_everywhere()
    {
        var name = MailCapture.FileName(Mail("Re: a/b <c>?* \"d\"|e."));
        Assert.EndsWith(".eml", name, StringComparison.Ordinal);
        Assert.DoesNotContain(name[..^4], c => "\\/:*?\"<>|".Contains(c));
        Assert.Equal(".eml", MailCapture.FileName(Mail("")).Substring(MailCapture.FileName(Mail("")).Length - 4));
        Assert.EndsWith(" invoicegpj.eml", MailCapture.FileName(Mail("invoice‮gpj")), StringComparison.Ordinal); // no right-to-left override
    }

    [Fact]
    public void Html_preview_keeps_the_text_and_never_runs_or_fetches_anything()
    {
        const string html = """
            <html><head><title>T</title><style>p{color:red}</style><script>alert('x')</script><link rel="stylesheet" href="https://cdn.example.test/a.css"></head>
            <body onload="steal()"><p>Hello&nbsp;<b>Bob</b>,</p><!-- hidden -->
            <p>See <a href="https://example.test/offer">the offer</a> or <a href="javascript:evil()">this</a>.</p>
            <img src="https://track.example.test/pixel.gif" alt="Logo"><img src="cid:inline1">
            <ul><li>One</li><li>Two</li></ul><iframe src="https://example.test/frame"></iframe>
            <div style="background:url('https://example.test/bg.png')">Bye</div></body></html>
            """;
        var text = MailCapture.HtmlToText(html, out var remote);
        Assert.Equal(4, remote); // style sheet, tracking pixel, frame and background image; the cid: image is inline
        Assert.Contains("Hello Bob,", text, StringComparison.Ordinal);
        Assert.Contains("the offer (https://example.test/offer)", text, StringComparison.Ordinal);
        Assert.Contains("this.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("alert", text, StringComparison.Ordinal);
        Assert.DoesNotContain("color:red", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", text, StringComparison.Ordinal);
        Assert.Contains("[image: Logo]", text, StringComparison.Ordinal);
        Assert.Contains("• One", text, StringComparison.Ordinal);
        Assert.Contains("Bye", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<img alt=\"x\" ")] // unclosed tags: quadratic in a backtracking engine (review M1: 40 s at 100 KB)
    [InlineData("<script>x</a>")]
    [InlineData("<a href=\"https://x.test\">")]
    [InlineData("<!--")]
    public void Html_preview_of_a_hostile_message_finishes_quickly(string piece)
    {
        var html = string.Concat(Enumerable.Repeat(piece, 2_000_000 / piece.Length));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        MailCapture.HtmlToText(html, out _);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed} for {html.Length} characters");
    }

    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../evil.exe", "evil.exe")]
    [InlineData("..\\..\\evil.exe", "evil.exe")] // backslashes too, on every platform
    [InlineData("C:\\Windows\\x.dll", "x.dll")]
    [InlineData("invoice\u202Egpj.exe", "invoicegpj.exe")] // a right-to-left override cannot hide the extension
    [InlineData("folder/", "attachment-1")]
    [InlineData("..", "attachment-1")]
    [InlineData("a:b*c?.txt", "a_b_c_.txt")]
    [InlineData(null, "attachment-1")]
    [InlineData("CON", "attachment-1")] // Windows device names
    [InlineData("nul.txt", "attachment-1")]
    [InlineData("com1.tar.gz", "attachment-1")]
    [InlineData("console.txt", "console.txt")]
    public void Attachment_names_from_a_message_become_safe_file_names(string? name, string expected) =>
        Assert.Equal(expected, MailCapture.SafeFileName(name, "attachment-1"));

    [Fact]
    public void Long_attachment_names_are_shortened_and_keep_their_extension()
    {
        var name = MailCapture.SafeFileName(new string('a', 300) + ".pdf", "attachment-1");
        Assert.Equal(120, name.Length);
        Assert.EndsWith("a.pdf", name, StringComparison.Ordinal);
    }
}

/// <summary>D-138: the capture server on loopback, driven by a real SMTP client (MailKit). Nothing leaves this computer.</summary>
public class MailCaptureServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MailCaptureSettings Loopback(Action<MailCaptureSettings>? change = null)
    {
        var s = new MailCaptureSettings { Port = 0 };
        change?.Invoke(s);
        return s;
    }

    private static string TempDir() => Directory.CreateTempSubdirectory("ipm-mailcap-").FullName;

    private static MimeMessage Message(string subject = "Capture test", int attachmentBytes = 0)
    {
        var b = new BodyBuilder { TextBody = "Plain body", HtmlBody = "<p>Html <b>body</b></p>" };
        if (attachmentBytes > 0) b.Attachments.Add("report.bin", new byte[attachmentBytes], new ContentType("application", "octet-stream"));
        var m = new MimeMessage { Subject = subject, Body = b.ToMessageBody() };
        m.From.Add(new MailboxAddress("Alice", "alice@lab.test"));
        m.To.Add(new MailboxAddress("Bob", "bob@lab.test"));
        return m;
    }

    private static async Task SendAsync(IPEndPoint ep, MimeMessage m, SecureSocketOptions security = SecureSocketOptions.None, string? user = null, string password = "",
        IEnumerable<MailboxAddress>? envelopeTo = null, System.Security.Cryptography.X509Certificates.X509Certificate2? trust = null)
    {
        using var client = new SmtpClient { Timeout = 10_000 };
        // this client only, and exactly the capture server's temporary certificate
        client.ServerCertificateValidationCallback = (_, c, _, _) => trust is not null && c?.GetCertHashString() == trust.GetCertHashString();
        await client.ConnectAsync(ep.Address.ToString(), ep.Port, security, Ct);
        if (user is not null) await client.AuthenticateAsync(user, password, Ct);
        if (envelopeTo is null) await client.SendAsync(m, Ct);
        else await client.SendAsync(m, m.From.Mailboxes.First(), envelopeTo, Ct);
        await client.DisconnectAsync(true, Ct);
    }

    [Fact]
    public async Task Captures_a_message_with_its_envelope_and_never_delivers_it()
    {
        var store = new MailCaptureStore(TempDir());
        await using var server = await MailCaptureServer.StartAsync(Loopback(), null, null, false, store, cancellationToken: Ct);
        Assert.True(server.LocalEndPoint.Port > 0);
        Assert.True(IPAddress.IsLoopback(server.LocalEndPoint.Address));

        await SendAsync(server.LocalEndPoint, Message(attachmentBytes: 2048), envelopeTo: [new MailboxAddress("", "bob@lab.test"), new MailboxAddress("", "hidden@lab.test")]);
        var m = Assert.Single(store.Snapshot());
        Assert.Equal(("\"Alice\" <alice@lab.test>", "\"Bob\" <bob@lab.test>", "Capture test", 1), (m.From, m.To, m.Subject, m.Attachments));
        Assert.Equal("alice@lab.test", m.EnvelopeFrom);
        Assert.Equal(["bob@lab.test", "hidden@lab.test"], m.EnvelopeTo);
        Assert.False(m.Secure);
        Assert.StartsWith("127.0.0.1:", m.Client, StringComparison.Ordinal);
        using var raw = new MemoryStream(store.Raw(m.Id)!);
        Assert.Equal("Plain body", (await MimeMessage.LoadAsync(raw, Ct)).TextBody?.Trim());
        Assert.Equal(m.Size, store.Raw(m.Id)!.LongLength);
    }

    [Fact]
    public async Task Stop_releases_the_port_and_a_busy_port_is_reported()
    {
        var store = new MailCaptureStore(TempDir());
        var server = await MailCaptureServer.StartAsync(Loopback(), null, null, false, store, cancellationToken: Ct);
        var port = server.LocalEndPoint.Port;
        await Assert.ThrowsAnyAsync<SocketException>(() => MailCaptureServer.StartAsync(Loopback(s => s.Port = port), null, null, false, store, cancellationToken: Ct));
        await server.DisposeAsync();

        await using var again = await MailCaptureServer.StartAsync(Loopback(s => s.Port = port), null, null, false, store, cancellationToken: Ct);
        Assert.Equal(port, again.LocalEndPoint.Port);
    }

    [Fact]
    public async Task Messages_over_the_size_limit_are_refused_and_the_server_keeps_working()
    {
        var store = new MailCaptureStore(TempDir());
        await using var server = await MailCaptureServer.StartAsync(Loopback(s => s.MaxMessageMegabytes = 1), null, null, false, store, cancellationToken: Ct);
        await Assert.ThrowsAnyAsync<Exception>(() => SendAsync(server.LocalEndPoint, Message(attachmentBytes: 2 * 1024 * 1024)));
        Assert.Empty(store.Snapshot());
        await SendAsync(server.LocalEndPoint, Message("small"));
        Assert.Equal("small", Assert.Single(store.Snapshot()).Subject);
    }

    [Fact]
    public async Task Authentication_when_required()
    {
        var store = new MailCaptureStore(TempDir());
        var settings = Loopback(s =>
        {
            s.RequireAuthentication = true;
            s.UserName = "tester";
        });
        await using var server = await MailCaptureServer.StartAsync(settings, "Lab-Pa55", null, false, store, cancellationToken: Ct);
        await Assert.ThrowsAsync<AuthenticationException>(() => SendAsync(server.LocalEndPoint, Message(), user: "tester", password: "wrong"));
        await Assert.ThrowsAsync<MailKit.ServiceNotAuthenticatedException>(() => SendAsync(server.LocalEndPoint, Message())); // 530 to MAIL FROM without AUTH
        Assert.Empty(store.Snapshot());
        await SendAsync(server.LocalEndPoint, Message(), user: "tester", password: "Lab-Pa55");
        Assert.Equal("tester", Assert.Single(store.Snapshot()).AuthenticatedUser);
    }

    [Theory]
    [InlineData(MailCaptureSecurity.StartTls, SecureSocketOptions.StartTls)]
    [InlineData(MailCaptureSecurity.ImplicitTls, SecureSocketOptions.SslOnConnect)]
    public async Task Tls_with_a_temporary_certificate(MailCaptureSecurity security, SecureSocketOptions client)
    {
        var store = new MailCaptureStore(TempDir());
        var cert = MailCaptureCertificates.CreateTemporary();
        Assert.True(cert.HasPrivateKey);
        await using var server = await MailCaptureServer.StartAsync(Loopback(s => s.Security = security), null, cert, true, store, cancellationToken: Ct);
        await SendAsync(server.LocalEndPoint, Message(), client, trust: cert);
        Assert.True(Assert.Single(store.Snapshot()).Secure);
    }

    [Fact]
    public async Task Sessions_over_the_connection_limit_wait_for_a_free_slot()
    {
        var store = new MailCaptureStore(TempDir());
        await using var server = await MailCaptureServer.StartAsync(Loopback(s => s.MaxConnections = 1), null, null, false, store, cancellationToken: Ct);
        using var first = new SmtpClient();
        await first.ConnectAsync("127.0.0.1", server.LocalEndPoint.Port, SecureSocketOptions.None, Ct);

        using var second = new TcpClient();
        await second.ConnectAsync(IPAddress.Loopback, server.LocalEndPoint.Port, Ct); // queued by the OS, not served
        var stream = second.GetStream();
        var buffer = new byte[256];
        var read = stream.ReadAsync(buffer, Ct).AsTask();
        Assert.NotSame(read, await Task.WhenAny(read, Task.Delay(700, Ct)));

        await first.DisconnectAsync(true, Ct);
        Assert.Same(read, await Task.WhenAny(read, Task.Delay(10_000, Ct)));
        Assert.StartsWith("220 ", System.Text.Encoding.ASCII.GetString(buffer, 0, await read), StringComparison.Ordinal);
    }

    [Fact]
    public async Task History_survives_a_restart_within_its_limits()
    {
        var dir = TempDir();
        var store = new MailCaptureStore(dir);
        store.Configure(3, long.MaxValue, keepHistory: true);
        await using (var server = await MailCaptureServer.StartAsync(Loopback(), null, null, false, store, cancellationToken: Ct))
        {
            for (var i = 1; i <= 4; i++) await SendAsync(server.LocalEndPoint, Message($"m{i}"));
        }

        Assert.Equal(["m2", "m3", "m4"], store.Snapshot().Select(m => m.Subject));
        Assert.Equal(3, Directory.GetFiles(dir, "*.eml").Length);
        Assert.Equal(3, Directory.GetFiles(dir, "*.json").Length);

        var reloaded = new MailCaptureStore(dir);
        reloaded.Configure(2, long.MaxValue, keepHistory: true);
        Assert.Equal(2, reloaded.LoadHistory());
        Assert.Equal(["m3", "m4"], reloaded.Snapshot().Select(m => m.Subject));
        Assert.Equal(["bob@lab.test"], reloaded.Snapshot()[0].EnvelopeTo);
        Assert.Equal(2, Directory.GetFiles(dir, "*.eml").Length); // the oldest file was pruned too

        reloaded.Delete([reloaded.Snapshot()[0].Id]);
        Assert.Single(Directory.GetFiles(dir, "*.eml"));
        reloaded.Clear();
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public void The_viewer_shows_text_only_and_saves_attachments_on_request()
    {
        var b = new BodyBuilder { TextBody = "Plain", HtmlBody = "<p>Hi</p><img src=\"https://track.example.test/p.gif\"><script>x()</script>" };
        b.Attachments.Add("..\\..\\evil.exe", [1, 2, 3, 4], new ContentType("application", "octet-stream"));
        var m = new MimeMessage { Subject = "s", Body = b.ToMessageBody() };
        using var ms = new MemoryStream();
        m.WriteTo(ms);
        var c = MailCaptureContent.Read(ms.ToArray());
        Assert.Equal(("Plain", "Hi\n[image]", 1), (c.Text.Trim(), c.HtmlText, c.RemoteResources));
        Assert.Contains("Subject: s", c.Headers, StringComparison.Ordinal);
        var a = Assert.Single(c.Attachments);
        Assert.Equal(("evil.exe", 4L), (a.FileName, a.Size)); // never a path from the message
        using var saved = new MemoryStream();
        MailCaptureContent.SaveAttachment(ms.ToArray(), a.Index, saved);
        Assert.Equal([1, 2, 3, 4], saved.ToArray());
    }

    [Fact]
    public void An_unreadable_message_is_still_kept_with_its_source()
    {
        var store = new MailCaptureStore(TempDir());
        var raw = System.Text.Encoding.ASCII.GetBytes("this is not a MIME message\r\n");
        var m = store.Add(raw, "a@lab.test", ["b@lab.test"], "127.0.0.1:1", false, "", DateTimeOffset.UnixEpoch);
        Assert.Equal(raw, store.Raw(m.Id));
        Assert.Equal(raw.LongLength, m.Size);
    }
}
