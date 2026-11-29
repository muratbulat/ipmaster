using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPMaster.Core.Monitoring;
using IPMaster.Core.Notifications;
using IPMaster.Core.Security;
using IPMaster.Infrastructure.Monitoring;

namespace IPMaster.Infrastructure.Notifications;

/// <summary>What a provider sends: already redacted text, the event's severity and the event itself (for structured payloads).</summary>
public sealed record NotificationMessage(string Title, string Body, NotificationSeverity Severity, NotificationEvent Event);

/// <summary>One delivery attempt. <see cref="Permanent"/> failures are never retried; <see cref="RetryAfter"/> comes from the server.</summary>
public sealed record NotificationDeliveryResult(bool Success, bool Permanent, string Message, int? Status = null, TimeSpan? RetryAfter = null)
{
    public static NotificationDeliveryResult Ok(string message = "Delivered.", int? status = null) => new(true, false, message, status);

    public static NotificationDeliveryResult Fail(string message, bool permanent, int? status = null, TimeSpan? retryAfter = null) => new(false, permanent, message, status, retryAfter);
}

/// <summary>A provider's availability in this process, with the reason when it cannot be used (never shown as available then).</summary>
public sealed record NotificationProviderCapabilities(NotificationProviderKind Kind, string Name, bool Available, string Reason, bool UsesHttp);

/// <summary>A notification delivery channel (D-122).</summary>
public interface INotificationProvider
{
    NotificationProviderKind Kind { get; }

    NotificationProviderCapabilities Capabilities { get; }

    /// <summary>A configuration problem in plain words, or null when the profile can be used.</summary>
    string? Validate(NotificationProfile profile);

    Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct);
}

/// <summary>
/// How a profile's endpoint is shown in the window and the command line: scheme, host and port only. A URL path or query often
/// carries a token, and an ntfy topic is the password of a public topic, so neither is printed (security review of D-122, F-5).
/// </summary>
public static class NotificationEndpoints
{
    public static string Display(NotificationProfile p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return p.Kind switch
        {
            NotificationProviderKind.Email => p.EmailTo,
            NotificationProviderKind.Desktop => "(desktop app)",
            NotificationProviderKind.Ntfy => Host(p.Url) + (p.Topic.Length > 0 ? "/" + (p.Topic.Length > 3 ? p.Topic[..3] + "…" : p.Topic) : ""),
            _ => Host(p.Url) + (Uri.TryCreate(p.Url, UriKind.Absolute, out var u) && (u.AbsolutePath.Length > 1 || u.Query.Length > 0) ? "/…" : ""),
        };
    }

    /// <summary>scheme://host[:port] only — never the user info of a hand-edited URL (GetLeftPart(Authority) would keep it).</summary>
    private static string Host(string url) => Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)
        ? u.Scheme + "://" + (u.HostNameType == UriHostNameType.IPv6 ? "[" + u.DnsSafeHost + "]" : u.Host) + (u.IsDefaultPort ? "" : ":" + u.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))
        : "(invalid URL)";
}

/// <summary>Providers that are not in this build (D-122): listed so the UI and CLI say "planned" instead of offering them.</summary>
public static class PlannedNotificationProviders
{
    public static readonly IReadOnlyList<string> Names = ["Apprise API", "Telegram", "Microsoft Teams", "Discord", "Slack", "Pushover", "MQTT", "Syslog"];
}

/// <summary>
/// HTTP for the providers (D-122): one pooled client, the system proxy, certificate validation on, and never a redirect:
/// a 3xx is reported, so an Authorization header can never be forwarded to another host.
/// </summary>
internal static partial class NotificationHttp
{
    public static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        UseCookies = false,
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Checks a provider URL: absolute http(s), no user info (credentials belong in the Credential Manager), and credentials
    /// over plain HTTP only to a loopback or private IP address.</summary>
    public static string? ValidateUrl(string url, bool sendsCredentials, string what)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
        {
            return $"{what}: enter an http or https URL.";
        }

        if (u.UserInfo.Length > 0) return $"{what}: remove the user name and password from the URL; choose a credential instead.";
        if (sendsCredentials && u.Scheme == Uri.UriSchemeHttp && !IsLocal(u))
        {
            return $"{what}: credentials are only sent over HTTPS (plain HTTP only to a loopback or private IP address).";
        }

        // clear-text credentials must not travel through a proxy either (security review of D-122, F-4)
        if (sendsCredentials && u.Scheme == Uri.UriSchemeHttp && HttpClient.DefaultProxy.GetProxy(u) is { } proxy && proxy != u)
        {
            return $"{what}: the system proxy ({proxy.Host}) would carry this address; credentials are not sent over plain HTTP through a proxy. Use HTTPS or add a proxy bypass.";
        }

        return null;
    }

    private static bool IsLocal(Uri u)
    {
        if (u.IsLoopback) return true;
        if (!IPAddress.TryParse(u.Host.Trim('[', ']'), out var a)) return false;
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        var b = a.GetAddressBytes();
        return a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
            : a.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
    }

    /// <summary>The Authorization value for Basic or Token auth, or a problem. CR/LF in a stored value is refused (header injection).</summary>
    public static (string? Value, string? Problem) Authorization(NotificationProfile p, ISecretSource secrets, string tokenScheme = "Bearer")
    {
        if (p.Auth == NotificationAuth.None) return (null, null);
        if (p.CredentialId is not { } id) return (null, "Choose the credential that holds the user name and password or token.");
        ResolvedCredential? c;
        try
        {
            c = secrets.Credential(id);
        }
        catch (InvalidOperationException ex)
        {
            return (null, "The credential is not available: " + ex.Message);
        }

        if (c is null) return (null, "The credential was deleted from the Credential Manager.");
        if ((c.UserName + c.Password).AsSpan().IndexOfAny('\r', '\n') >= 0) return (null, "The credential contains a line break, which is not allowed in an HTTP header.");
        return p.Auth == NotificationAuth.Basic
            ? ("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{c.UserName}:{c.Password}")), null)
            : ($"{tokenScheme} {c.Password}", null);
    }

    public static async Task<NotificationDeliveryResult> SendAsync(HttpRequestMessage request, NotificationProfile p, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(p.TimeoutSeconds, 1, 300)));
        try
        {
            using var resp = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (resp.IsSuccessStatusCode) return NotificationDeliveryResult.Ok($"Delivered (HTTP {status}).", status);
            if (status is >= 300 and < 400)
            {
                return NotificationDeliveryResult.Fail($"HTTP {status}: the server redirects to {resp.Headers.Location?.GetLeftPart(UriPartial.Authority) ?? "another address"}. Redirects are not followed, so credentials never reach another host: enter the final URL.", permanent: true, status);
            }

            var detail = await ErrorText(resp, timeout.Token).ConfigureAwait(false);
            var what = status switch
            {
                400 => "the request was refused as invalid",
                401 => "authentication failed: check the credential",
                403 => "not authorized (check the token's access to this topic or application)",
                404 => "the endpoint was not found: check the URL and topic",
                413 => "the message is too large",
                429 => "rate limited by the server",
                >= 500 => "temporary server error",
                _ => "the request failed",
            };
            return NotificationDeliveryResult.Fail($"HTTP {status}: {what}{(detail.Length > 0 ? " — " + detail : "")}.", !NotificationRetry.IsTransient(status), status, RetryAfter(resp));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return NotificationDeliveryResult.Fail($"No answer within {Math.Clamp(p.TimeoutSeconds, 1, 300)} s.", permanent: false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException)
        {
            return NotificationDeliveryResult.Fail("TLS certificate check failed: " + ex.InnerException.Message + " Certificate checks are never turned off.", permanent: true);
        }
        catch (HttpRequestException ex)
        {
            return NotificationDeliveryResult.Fail("Could not reach the server: " + ex.Message, permanent: false);
        }
    }

    /// <summary>A short, single-line server error (ntfy's JSON "error" field when present) — never the request or its headers.</summary>
    private static async Task<string> ErrorText(HttpResponseMessage resp, CancellationToken ct)
    {
        var text = await Management.Bounded.ReadAsync(resp, 4096, ct).ConfigureAwait(false);
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) text = e.GetString() ?? "";
        }
        catch (JsonException)
        {
            // plain-text body
        }

        text = LineBreaks().Replace(text, " ").Trim();
        return text.Length > 200 ? text[..200] + "…" : text;
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage resp) => resp.Headers.RetryAfter switch
    {
        { Delta: { } d } => d,
        { Date: { } at } => at - DateTimeOffset.UtcNow,
        _ => null,
    };

    /// <summary>Cuts UTF-8 text to at most <paramref name="maxBytes"/> without splitting a character.</summary>
    public static string Utf8Limit(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        var cut = text;
        while (cut.Length > 0 && Encoding.UTF8.GetByteCount(cut) > maxBytes - 3) cut = cut[..^Math.Max(1, cut.Length / 16)];
        if (cut.Length > 0 && char.IsHighSurrogate(cut[^1])) cut = cut[..^1];
        return cut + "…";
    }

    public static StringContent Json(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }

        var content = new StringContent(Encoding.UTF8.GetString(ms.ToArray()), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    [GeneratedRegex(@"[\r\n\t]+")]
    private static partial Regex LineBreaks();
}

/// <summary>
/// ntfy (D-122, docs.ntfy.sh/publish): JSON published to the server root (public ntfy.sh or self-hosted), Basic auth or an access
/// token, priority 1-5, tags, click URL. Messages above 4,096 bytes are cut (ntfy would turn them into attachments).
/// </summary>
public sealed partial class NtfyProvider(ISecretSource secrets) : INotificationProvider
{
    public const int MaxMessageBytes = 4096;

    public NotificationProviderKind Kind => NotificationProviderKind.Ntfy;

    public NotificationProviderCapabilities Capabilities { get; } = new(NotificationProviderKind.Ntfy, "ntfy", true, "", UsesHttp: true);

    public string? Validate(NotificationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (NotificationHttp.ValidateUrl(profile.Url, profile.Auth != NotificationAuth.None, "Server") is { } u) return u;
        if (!Topic().IsMatch(profile.Topic)) return "Topic: 1-64 letters, digits, '-' or '_' (ntfy topic rules).";
        if (profile.ClickUrl.Length > 0 && !Uri.TryCreate(profile.ClickUrl, UriKind.Absolute, out _)) return "Click URL: enter an absolute URL or leave it empty.";
        return NotificationHttp.Authorization(profile, secrets).Problem; // the credential must exist (and be readable) now, not at the first alert
    }

    public async Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(profile);
        if (Validate(profile) is { } problem) return NotificationDeliveryResult.Fail(problem, permanent: true);
        var (auth, authProblem) = NotificationHttp.Authorization(profile, secrets);
        if (authProblem is not null) return NotificationDeliveryResult.Fail(authProblem, permanent: true);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(profile.Url.Trim().TrimEnd('/') + "/"))
        {
            Content = NotificationHttp.Json(w =>
            {
                w.WriteString("topic", profile.Topic);
                w.WriteString("title", NotificationHttp.Utf8Limit(message.Title, 250));
                w.WriteString("message", NotificationHttp.Utf8Limit(message.Body, MaxMessageBytes));
                w.WriteNumber("priority", NotificationSeverityMap.Ntfy(message.Severity));
                w.WriteStartArray("tags");
                w.WriteStringValue(NotificationSeverityMap.Tag(message.Severity));
                foreach (var t in profile.Tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(10)) w.WriteStringValue(t);
                w.WriteEndArray();
                if (profile.ClickUrl.Length > 0) w.WriteString("click", profile.ClickUrl);
            }),
        };
        if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
        return await NotificationHttp.SendAsync(request, profile, ct).ConfigureAwait(false);
    }

    [GeneratedRegex(@"^[-_A-Za-z0-9]{1,64}$")]
    private static partial Regex Topic();
}

/// <summary>Generic webhook (D-122): one JSON POST with the event fields; optional Basic or Bearer auth.</summary>
public sealed class WebhookProvider(ISecretSource secrets) : INotificationProvider
{
    public NotificationProviderKind Kind => NotificationProviderKind.Webhook;

    public NotificationProviderCapabilities Capabilities { get; } = new(NotificationProviderKind.Webhook, "Webhook (JSON)", true, "", UsesHttp: true);

    public string? Validate(NotificationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return NotificationHttp.ValidateUrl(profile.Url, profile.Auth != NotificationAuth.None, "Webhook URL") ?? NotificationHttp.Authorization(profile, secrets).Problem;
    }

    public async Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(profile);
        if (Validate(profile) is { } problem) return NotificationDeliveryResult.Fail(problem, permanent: true);
        var (auth, authProblem) = NotificationHttp.Authorization(profile, secrets);
        if (authProblem is not null) return NotificationDeliveryResult.Fail(authProblem, permanent: true);
        var e = message.Event;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(profile.Url.Trim()))
        {
            Content = NotificationHttp.Json(w =>
            {
                w.WriteString("source", e.Source.ToString());
                w.WriteString("type", e.Type);
                w.WriteString("severity", message.Severity.ToString());
                w.WriteString("title", message.Title);
                w.WriteString("message", message.Body);
                w.WriteString("timestamp", e.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                w.WriteString("application", "IPMaster");
            }),
        };
        if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
        return await NotificationHttp.SendAsync(request, profile, ct).ConfigureAwait(false);
    }
}

/// <summary>Gotify (D-122, gotify.net/docs/pushmsg): POST /message with the application token in X-Gotify-Key.</summary>
public sealed class GotifyProvider(ISecretSource secrets) : INotificationProvider
{
    public NotificationProviderKind Kind => NotificationProviderKind.Gotify;

    public NotificationProviderCapabilities Capabilities { get; } = new(NotificationProviderKind.Gotify, "Gotify", true, "", UsesHttp: true);

    public string? Validate(NotificationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Auth != NotificationAuth.Token) return "Gotify needs its application token: choose Token and the credential that holds it.";
        return NotificationHttp.ValidateUrl(profile.Url, sendsCredentials: true, "Server") ?? NotificationHttp.Authorization(profile, secrets, tokenScheme: "").Problem;
    }

    public async Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(profile);
        if (Validate(profile) is { } problem) return NotificationDeliveryResult.Fail(problem, permanent: true);
        var (auth, authProblem) = NotificationHttp.Authorization(profile, secrets, tokenScheme: "");
        if (authProblem is not null) return NotificationDeliveryResult.Fail(authProblem, permanent: true);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(profile.Url.Trim().TrimEnd('/') + "/message"))
        {
            Content = NotificationHttp.Json(w =>
            {
                w.WriteString("title", message.Title);
                w.WriteString("message", message.Body);
                w.WriteNumber("priority", NotificationSeverityMap.Gotify(message.Severity));
            }),
        };
        request.Headers.TryAddWithoutValidation("X-Gotify-Key", auth!.Trim());
        return await NotificationHttp.SendAsync(request, profile, ct).ConfigureAwait(false);
    }
}

/// <summary>E-mail (D-122): the existing MailKit sender and the SMTP server of the background scan panel (Events… → E-mail Settings…) (certificates checked).</summary>
public sealed class EmailNotificationProvider(NotificationDispatcher mail, Func<SmtpSettings> smtp) : INotificationProvider
{
    public NotificationProviderKind Kind => NotificationProviderKind.Email;

    public NotificationProviderCapabilities Capabilities { get; } = new(NotificationProviderKind.Email, "E-mail (SMTP)", true, "", UsesHttp: false);

    public string? Validate(NotificationProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.EmailTo)) return "Enter at least one recipient.";
        if (string.IsNullOrWhiteSpace(smtp().Host)) return "Set up the SMTP server first (background scan panel: Events… → E-mail Settings…).";
        foreach (var a in profile.EmailTo.Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!MimeKit.MailboxAddress.TryParse(a, out _)) return $"'{a}' is not an e-mail address.";
        }

        return null;
    }

    public async Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(profile);
        if (Validate(profile) is { } problem) return NotificationDeliveryResult.Fail(problem, permanent: true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(profile.TimeoutSeconds, 5, 300)));
        try
        {
            await mail.SendMailAsync(smtp(), profile.EmailTo, message.Title, message.Body, timeout.Token).ConfigureAwait(false);
            return NotificationDeliveryResult.Ok("Sent.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return NotificationDeliveryResult.Fail("The SMTP server did not answer in time.", permanent: false);
        }
        catch (MailKit.Security.AuthenticationException ex)
        {
            return NotificationDeliveryResult.Fail("SMTP authentication failed: " + ex.Message, permanent: true);
        }
        catch (InvalidOperationException ex)
        {
            return NotificationDeliveryResult.Fail(ex.Message, permanent: true);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or MailKit.ProtocolException or MailKit.Net.Smtp.SmtpCommandException)
        {
            var permanent = ex is MailKit.Net.Smtp.SmtpCommandException { StatusCode: >= (MailKit.Net.Smtp.SmtpStatusCode)500 };
            return NotificationDeliveryResult.Fail("SMTP: " + ex.Message, permanent);
        }
    }
}

/// <summary>
/// Desktop notification (D-122): the notification-area message of the desktop app (Windows shows it as a system notification).
/// Unavailable in the command line and while no desktop host is attached.
/// </summary>
public sealed class DesktopNotificationProvider : INotificationProvider
{
    /// <summary>Set by the desktop app (title, message); null in the command line.</summary>
    public Action<string, string>? Show { get; set; }

    public NotificationProviderKind Kind => NotificationProviderKind.Desktop;

    public NotificationProviderCapabilities Capabilities => Show is null
        ? new(NotificationProviderKind.Desktop, "Desktop notification", false, "Only in the desktop app (the command line shows no notifications).", UsesHttp: false)
        : new(NotificationProviderKind.Desktop, "Desktop notification", true, "", UsesHttp: false);

    public string? Validate(NotificationProfile profile) => Show is null ? Capabilities.Reason : null;

    public Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Show is not { } show) return Task.FromResult(NotificationDeliveryResult.Fail(Capabilities.Reason, permanent: true));
        show(message.Title, message.Body);
        return Task.FromResult(NotificationDeliveryResult.Ok("Shown."));
    }
}
