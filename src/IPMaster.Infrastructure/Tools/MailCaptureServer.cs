using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using IPMaster.Core.Tools;
using SmtpServer;
using SmtpServer.Authentication;
using SmtpServer.IO;
using SmtpServer.Net;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace IPMaster.Infrastructure.Tools;

/// <summary>
/// A local SMTP server that captures every message it receives (D-138), built on the SmtpServer library (MIT). It never relays
/// or forwards a message and never opens a connection of its own; it only stores what clients submit, within the message
/// size, connection and storage limits of <see cref="MailCaptureSettings"/>. Started only by the user; Stop or disposing
/// closes the listener and every session.
/// </summary>
public sealed class MailCaptureServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts;
    private readonly SmtpServer.SmtpServer _server;
    private readonly Task _run;
    private readonly Counters _counters;
    private readonly X509Certificate2? _ownedCertificate;

    private MailCaptureServer(SmtpServer.SmtpServer server, Task run, CancellationTokenSource cts, IPEndPoint local, Counters counters, X509Certificate2? ownedCertificate)
    {
        _server = server;
        _run = run;
        _cts = cts;
        LocalEndPoint = local;
        _counters = counters;
        _ownedCertificate = ownedCertificate;
    }

    /// <summary>The bound address and port (the port the system chose when the settings asked for 0, as the tests do).</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>Connections holding one of the limited slots.</summary>
    public int ActiveSessions => _counters.Active;

    public int TotalSessions => Volatile.Read(ref _counters.Sessions);

    /// <summary>Sessions that ended on an error, such as a message over the size limit or a failed TLS handshake.</summary>
    public int FaultedSessions => Volatile.Read(ref _counters.Faulted);

    /// <summary>
    /// Starts listening. <paramref name="certificate"/> is required for STARTTLS and implicit TLS (see <see cref="MailCaptureCertificates"/>);
    /// the server disposes it when it stops if <paramref name="ownsCertificate"/> is true. Throws <see cref="System.Net.Sockets.SocketException"/>
    /// when the address is not on this computer or the port is in use.
    /// </summary>
    public static async Task<MailCaptureServer> StartAsync(MailCaptureSettings settings, string? password, X509Certificate2? certificate, bool ownsCertificate,
        MailCaptureStore store, TimeProvider? time = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(store);
        var address = MailCapture.ParseAddress(settings.ListenAddress, out var error) ?? throw new ArgumentException(error, nameof(settings));
        if (settings.Security != MailCaptureSecurity.None && certificate is null) throw new ArgumentException("TLS needs a certificate.", nameof(certificate));
        time ??= TimeProvider.System;

        var limit = new SemaphoreSlim(settings.MaxConnections, settings.MaxConnections);
        var factory = new LimitedListenerFactory(limit);
        var started = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.EndpointStarted += (_, e) => started.TrySetResult((IPEndPoint)e.LocalEndPoint);

        var options = new SmtpServerOptionsBuilder()
            .ServerName("IPMaster mail capture")
            .MaxMessageSize(settings.MaxMessageMegabytes * 1024 * 1024, MaxMessageSizeHandling.Strict)
            .MaxAuthenticationAttempts(3)
            .MaxRetryCount(5)
            .CommandWaitTimeout(TimeSpan.FromMinutes(2))
            .Endpoint(b =>
            {
                b.Endpoint(new IPEndPoint(address, settings.Port)).SessionTimeout(TimeSpan.FromMinutes(5));
                if (certificate is not null) b.Certificate(certificate);
                if (settings.Security == MailCaptureSecurity.ImplicitTls) b.IsSecure(true);
                if (settings.RequireAuthentication) b.AuthenticationRequired(true).AllowUnsecureAuthentication(settings.Security == MailCaptureSecurity.None);
            })
            .Build();

        var services = new SmtpServer.ComponentModel.ServiceProvider();
        services.Add(factory);
        services.Add(new CaptureStore(store, time));
        if (settings.RequireAuthentication) services.Add(new FixedUser(settings.UserName.Trim(), password ?? ""));
        var server = new SmtpServer.SmtpServer(options, services);

        // subscribed before listening, so no session can end unseen; a session releases its slot only if it holds one
        var counters = new Counters(limit, settings.MaxConnections);
        server.SessionCreated += (_, _) => Interlocked.Increment(ref counters.Sessions);
        server.SessionCompleted += (_, e) => LimitedListenerFactory.ReleaseSlot(e.Context, limit);
        server.SessionCancelled += (_, e) => LimitedListenerFactory.ReleaseSlot(e.Context, limit);
        server.SessionFaulted += (_, e) =>
        {
            Interlocked.Increment(ref counters.Faulted);
            LimitedListenerFactory.ReleaseSlot(e.Context, limit);
        };

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var run = server.StartAsync(cts.Token);
        var first = await Task.WhenAny(started.Task, run).ConfigureAwait(false);
        if (first == run)
        {
            using (cts)
            {
                await run.ConfigureAwait(false); // the bind failed: rethrows the socket error
            }

            throw new InvalidOperationException("The SMTP server stopped before it started listening.");
        }

        return new MailCaptureServer(server, run, cts, await started.Task.ConfigureAwait(false), counters, ownsCertificate ? certificate : null);
    }

    /// <summary>Stops listening and ends every session. Never throws: an error of the stopped server is not the caller's problem.</summary>
    public async Task StopAsync()
    {
        if (!_cts.IsCancellationRequested) await _cts.CancelAsync().ConfigureAwait(false);
        _server.Shutdown();
        // sessions may still be closing after 5 s; the listener itself is already closed by the cancellation
        await Task.WhenAny(_run, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        _ = _run.Exception; // observed, so a faulted run never surfaces as an unobserved exception
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _ownedCertificate?.Dispose();
            _cts.Dispose();
        }
    }

    private sealed class Counters(SemaphoreSlim limit, int max)
    {
        public int Sessions;
        public int Faulted;

        public int Active => max - limit.CurrentCount;
    }

    /// <summary>Stores each message; accepts every sender and recipient because nothing is ever delivered anywhere.</summary>
    private sealed class CaptureStore(MailCaptureStore store, TimeProvider time) : MessageStore
    {
        public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
        {
            var client = context.Properties.TryGetValue(EndpointListener.RemoteEndPointKey, out var ep) ? ep?.ToString() ?? "" : "";
            var from = transaction.From is { } f ? $"{f.User}@{f.Host}".Trim('@') : "";
            var to = transaction.To.Select(t => $"{t.User}@{t.Host}".Trim('@')).ToList();
            store.Add(buffer.ToArray(), from, to, client, context.Pipe.IsSecure, context.Authentication.User ?? "", time.GetUtcNow());
            return Task.FromResult(new SmtpResponse(SmtpReplyCode.Ok, "Captured by IPMaster; not delivered"));
        }
    }

    /// <summary>One username and password, compared in constant time.</summary>
    private sealed class FixedUser(string user, string password) : UserAuthenticator
    {
        private readonly byte[] _expected = Hash(user, password);

        public override Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken) =>
            Task.FromResult(CryptographicOperations.FixedTimeEquals(_expected, Hash(user, password)));

        private static byte[] Hash(string user, string password) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(user + "\0" + password));
    }

    /// <summary>At most N sessions at a time: the accept loop waits for a free slot, so further clients queue in the TCP backlog.</summary>
    private sealed class LimitedListenerFactory(SemaphoreSlim limit) : EndpointListenerFactory
    {
        private const string SlotKey = "IPMaster.ConnectionSlot";

        public override IEndpointListener CreateListener(IEndpointDefinition endpointDefinition) => new Limited(base.CreateListener(endpointDefinition), limit);

        /// <summary>Releases the session's slot exactly once, whichever end events fire (SmtpServer may raise Faulted for a failed accept).</summary>
        public static void ReleaseSlot(ISessionContext context, SemaphoreSlim limit)
        {
            if (context.Properties.Remove(SlotKey)) limit.Release();
        }

        private sealed class Limited(IEndpointListener inner, SemaphoreSlim limit) : IEndpointListener
        {
            public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
            {
                await limit.WaitAsync(cancellationToken).ConfigureAwait(false);
                context.Properties[SlotKey] = true;
                try
                {
                    return await inner.GetPipeAsync(context, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    ReleaseSlot(context, limit); // the session event that may follow finds no slot to release
                    throw;
                }
            }

            public void Dispose() => inner.Dispose();
        }
    }
}

/// <summary>Certificates for the capture server's TLS. Nothing here touches the system's certificate stores or validation.</summary>
public static class MailCaptureCertificates
{
    /// <summary>A self-signed certificate for localhost, created in memory for this session (one day); clients must not validate it.</summary>
    public static X509Certificate2 CreateTemporary(TimeProvider? time = null)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=IPMaster mail capture (temporary)", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server authentication
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
        // a PKCS #12 round trip gives SslStream a private key it can use on every platform
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>A PKCS #12 file with its private key; throws <see cref="CryptographicException"/> for a wrong password or a file without a key.</summary>
    public static X509Certificate2 Load(string path, string? password)
    {
        var cert = X509CertificateLoader.LoadPkcs12FromFile(path, password);
        if (cert.HasPrivateKey) return cert;
        cert.Dispose();
        throw new CryptographicException("The certificate file has no private key.");
    }
}
