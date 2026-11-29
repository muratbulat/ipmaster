using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using IPMaster.Core.Configuration;
using IPMaster.Core.Monitoring;
using IPMaster.Core.Notifications;
using IPMaster.Core.Scanning;
using IPMaster.Core.Security;
using IPMaster.Core.Targets;
using IPMaster.Infrastructure.Notifications;

namespace IPMaster.Tests;

/// <summary>Credentials for provider tests: never a real vault, never a real service.</summary>
internal sealed class FixedSecrets : ISecretSource
{
    public readonly Dictionary<Guid, ResolvedCredential> Entries = [];

    public bool CanReveal => true;

    public ResolvedCredential? Credential(Guid id) => Entries.GetValueOrDefault(id);

    public string Reveal(string protectedText) => protectedText;

    public Guid Add(string user, string password)
    {
        var id = Guid.NewGuid();
        Entries[id] = new ResolvedCredential(user, password);
        return id;
    }
}

/// <summary>D-122: ntfy, Gotify and webhook providers against the scripted loopback HTTP server (no real service is contacted).</summary>
public class NotificationProviderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NotificationMessage Msg(string title = "IPMaster: 10.0.0.5 is down", string body = "Sunucu yanıt vermiyor — İstanbul ofisi ğüşiöç ✓", NotificationSeverity sev = NotificationSeverity.Critical) =>
        new(title, body, sev, new NotificationEvent(NotificationCatalog.HostDown, NotificationSource.Monitoring, sev, "10.0.0.5", title, body, DateTimeOffset.UtcNow));

    [Fact]
    public async Task Ntfy_publishes_utf8_json_to_the_server_root_with_a_bearer_token()
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(200, "OK", "{\"id\":\"x\"}", "application/json"));
        var secrets = new FixedSecrets();
        var p = new NotificationProfile { Kind = NotificationProviderKind.Ntfy, Url = f.Base, Topic = "ipmaster_ops-1", Auth = NotificationAuth.Token, CredentialId = secrets.Add("", "tk_testtokentesttokentesttoken12"), Tags = "lan, office", ClickUrl = "https://intranet.example/x" };
        var r = await new NtfyProvider(secrets).SendAsync(Msg(), p, Ct);
        Assert.True(r.Success, r.Message);
        var seen = Assert.Single(f.Requests);
        Assert.Equal(("POST", "/"), (seen.Method, seen.Target));
        Assert.Equal("Bearer tk_testtokentesttokentesttoken12", seen.Headers["Authorization"]);
        Assert.StartsWith("application/json", seen.Headers["Content-Type"], StringComparison.Ordinal);
        using var json = JsonDocument.Parse(seen.Body);
        var root = json.RootElement;
        Assert.Equal("ipmaster_ops-1", root.GetProperty("topic").GetString());
        Assert.Equal("Sunucu yanıt vermiyor — İstanbul ofisi ğüşiöç ✓", root.GetProperty("message").GetString());
        Assert.Equal(5, root.GetProperty("priority").GetInt32());
        Assert.Equal(["rotating_light", "lan", "office"], root.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal("https://intranet.example/x", root.GetProperty("click").GetString());
    }

    [Fact]
    public async Task Ntfy_basic_auth_and_a_long_message_cut_to_4096_bytes()
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(200, "OK"));
        var secrets = new FixedSecrets();
        var p = new NotificationProfile { Kind = NotificationProviderKind.Ntfy, Url = f.Base + "/", Topic = "t", Auth = NotificationAuth.Basic, CredentialId = secrets.Add("phil", "şifre") };
        Assert.True((await new NtfyProvider(secrets).SendAsync(Msg(body: new string('ğ', 5000)), p, Ct)).Success);
        var seen = Assert.Single(f.Requests);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("phil:şifre")), seen.Headers["Authorization"]);
        using var json = JsonDocument.Parse(seen.Body);
        Assert.InRange(Encoding.UTF8.GetByteCount(json.RootElement.GetProperty("message").GetString()!), 1, NtfyProvider.MaxMessageBytes);
    }

    [Theory]
    [InlineData(400, "Bad Request", true)]
    [InlineData(401, "Unauthorized", true)]
    [InlineData(403, "Forbidden", true)]
    [InlineData(404, "Not Found", true)]
    [InlineData(413, "Request Entity Too Large", true)]
    [InlineData(500, "Internal Server Error", false)]
    [InlineData(503, "Service Unavailable", false)]
    public async Task Http_errors_are_classified_and_the_server_text_is_shown_on_one_line(int status, string reason, bool permanent)
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(status, reason, "{\"code\":40101,\"http\":401,\"error\":\"unauthorized\r\nsecond line\"}", "application/json"));
        var r = await new NtfyProvider(new FixedSecrets()).SendAsync(Msg(), new NotificationProfile { Url = f.Base, Topic = "t" }, Ct);
        Assert.False(r.Success);
        Assert.Equal((permanent, status), (r.Permanent, r.Status));
        Assert.Contains("unauthorized second line", r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_redirect_is_not_followed_so_credentials_stay_with_the_configured_host()
    {
        await using var other = new HttpFixture(_ => HttpFixture.Response(200, "OK"));
        await using var f = new HttpFixture(_ => HttpFixture.Response(302, "Found", "", "text/plain", $"Location: {other.Base}/steal"));
        var secrets = new FixedSecrets();
        var p = new NotificationProfile { Url = f.Base, Topic = "t", Auth = NotificationAuth.Token, CredentialId = secrets.Add("", "tk_secret") };
        var r = await new NtfyProvider(secrets).SendAsync(Msg(), p, Ct);
        Assert.False(r.Success);
        Assert.True(r.Permanent);
        Assert.Contains("Redirects are not followed", r.Message, StringComparison.Ordinal);
        Assert.Empty(other.Requests); // the token never reached the redirect target
        Assert.DoesNotContain("tk_secret", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rate_limit_returns_retry_after_and_a_closed_port_or_unknown_host_is_temporary()
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(429, "Too Many Requests", "", "text/plain", "Retry-After: 3"));
        var limited = await new NtfyProvider(new FixedSecrets()).SendAsync(Msg(), new NotificationProfile { Url = f.Base, Topic = "t" }, Ct);
        Assert.Equal((false, false, TimeSpan.FromSeconds(3)), (limited.Success, limited.Permanent, limited.RetryAfter));

        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var refused = await new NtfyProvider(new FixedSecrets()).SendAsync(Msg(), new NotificationProfile { Url = $"http://127.0.0.1:{port}", Topic = "t" }, Ct);
        Assert.Equal((false, false), (refused.Success, refused.Permanent));
        var unknown = await new NtfyProvider(new FixedSecrets()).SendAsync(Msg(), new NotificationProfile { Url = "https://ntfy.invalid", Topic = "t", TimeoutSeconds = 10 }, Ct);
        Assert.Equal((false, false), (unknown.Success, unknown.Permanent));
        Assert.Contains("Could not reach", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_that_never_answers_times_out()
    {
        await using var f = new HttpFixture(_ => null); // holds the connection open
        var r = await new NtfyProvider(new FixedSecrets()).SendAsync(Msg(), new NotificationProfile { Url = f.Base, Topic = "t", TimeoutSeconds = 1 }, Ct);
        Assert.Equal((false, false), (r.Success, r.Permanent));
        Assert.Contains("No answer within 1 s", r.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ftp://ntfy.example", "t", NotificationAuth.None, "http or https")]
    [InlineData("https://user:pw@ntfy.example", "t", NotificationAuth.None, "remove the user name")]
    [InlineData("http://ntfy.example", "t", NotificationAuth.Token, "only sent over HTTPS")]
    [InlineData("https://ntfy.example", "bad topic!", NotificationAuth.None, "Topic")]
    [InlineData("https://ntfy.example", "", NotificationAuth.None, "Topic")]
    public void Ntfy_profiles_are_validated_before_anything_is_sent(string url, string topic, NotificationAuth auth, string problem)
    {
        var p = new NotificationProfile { Url = url, Topic = topic, Auth = auth, CredentialId = Guid.NewGuid() };
        Assert.Contains(problem, new NtfyProvider(new FixedSecrets()).Validate(p), StringComparison.Ordinal);
    }

    [Fact]
    public void Credentials_over_plain_http_are_allowed_only_to_loopback_or_private_addresses()
    {
        var secrets = new FixedSecrets();
        var id = secrets.Add("u", "p");
        var ntfy = new NtfyProvider(secrets);
        foreach (var ok in new[] { "http://127.0.0.1:8080", "http://10.1.2.3", "http://192.168.1.10", "http://172.20.0.5", "http://localhost" })
        {
            Assert.Null(ntfy.Validate(new NotificationProfile { Url = ok, Topic = "t", Auth = NotificationAuth.Basic, CredentialId = id }));
        }

        Assert.NotNull(ntfy.Validate(new NotificationProfile { Url = "http://8.8.8.8", Topic = "t", Auth = NotificationAuth.Basic, CredentialId = id }));
        Assert.Contains("Choose the credential", ntfy.Validate(new NotificationProfile { Url = "https://ntfy.example", Topic = "t", Auth = NotificationAuth.Basic }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_credential_with_a_line_break_is_refused_header_injection()
    {
        var secrets = new FixedSecrets();
        var p = new NotificationProfile { Url = "https://ntfy.example", Topic = "t", Auth = NotificationAuth.Token, CredentialId = secrets.Add("", "tk_x\r\nX-Evil: 1") };
        var r = await new NtfyProvider(secrets).SendAsync(Msg(), p, Ct);
        Assert.True(r.Permanent);
        Assert.Contains("line break", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gotify_posts_to_message_with_the_application_token_header()
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(200, "OK", "{}", "application/json"));
        var secrets = new FixedSecrets();
        var p = new NotificationProfile { Kind = NotificationProviderKind.Gotify, Url = f.Base, Auth = NotificationAuth.Token, CredentialId = secrets.Add("", "AppTok3n") };
        Assert.True((await new GotifyProvider(secrets).SendAsync(Msg(sev: NotificationSeverity.Warning), p, Ct)).Success);
        var seen = Assert.Single(f.Requests);
        Assert.Equal("/message", seen.Target);
        Assert.Equal("AppTok3n", seen.Headers["X-Gotify-Key"]);
        Assert.False(seen.Headers.ContainsKey("Authorization"));
        using var json = JsonDocument.Parse(seen.Body);
        Assert.Equal(5, json.RootElement.GetProperty("priority").GetInt32());
        Assert.Contains("Gotify needs its application token", new GotifyProvider(secrets).Validate(p with { Auth = NotificationAuth.None }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Webhook_posts_the_event_as_json()
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(204, "No Content"));
        Assert.True((await new WebhookProvider(new FixedSecrets()).SendAsync(Msg(), new NotificationProfile { Kind = NotificationProviderKind.Webhook, Url = f.Base + "/hook" }, Ct)).Success);
        using var json = JsonDocument.Parse(Assert.Single(f.Requests).Body);
        Assert.Equal(NotificationCatalog.HostDown, json.RootElement.GetProperty("type").GetString());
        Assert.Equal("Critical", json.RootElement.GetProperty("severity").GetString());
    }

    [Fact]
    public async Task Desktop_notifications_are_unavailable_without_the_desktop_app()
    {
        var desktop = new DesktopNotificationProvider();
        Assert.False(desktop.Capabilities.Available);
        Assert.True((await desktop.SendAsync(Msg(), new NotificationProfile(), Ct)).Permanent);
        (string, string)? shown = null;
        desktop.Show = (t, m) => shown = (t, m);
        Assert.True(desktop.Capabilities.Available);
        Assert.True((await desktop.SendAsync(Msg(), new NotificationProfile(), Ct)).Success);
        Assert.Equal("IPMaster: 10.0.0.5 is down", shown!.Value.Item1);
    }
}

/// <summary>D-122: queue, retries, history, shutdown and the monitoring bridge of the notification service.</summary>
public class NotificationServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A scripted provider: answers from a queue of results (default success), optionally waiting on a gate.</summary>
    private sealed class ScriptedProvider(NotificationProviderKind kind = NotificationProviderKind.Webhook) : INotificationProvider
    {
        public readonly ConcurrentQueue<NotificationDeliveryResult> Script = new();
        public readonly ConcurrentQueue<NotificationMessage> Sent = new();
        public TaskCompletionSource? Gate;

        public NotificationProviderKind Kind => kind;

        public NotificationProviderCapabilities Capabilities => new(kind, "scripted", true, "", false);

        public string? Validate(NotificationProfile profile) => null;

        public async Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct)
        {
            if (Gate is { } g) await g.Task.WaitAsync(ct);
            Sent.Enqueue(message);
            return Script.TryDequeue(out var r) ? r : NotificationDeliveryResult.Ok();
        }
    }

    private static readonly NotificationProfile Hook = new() { Name = "hook", Kind = NotificationProviderKind.Webhook, MaxAttempts = 3 };

    private static AppSettings Settings(Action<NotificationSettings>? change = null)
    {
        var n = new NotificationSettings
        {
            Enabled = true, Profiles = [Hook],
            Rules = [new NotificationRule { Name = "down", EventTypes = [NotificationCatalog.HostDown, NotificationCatalog.HostRecovered], MinSeverity = NotificationSeverity.Warning, ProfileIds = [Hook.Id], CooldownMinutes = 0, MaxPerHour = 0 }],
            FlapThreshold = 0,
        };
        change?.Invoke(n);
        return new AppSettings { Notifications = n };
    }

    /// <summary>Settings built once: rule and profile ids must stay stable across evaluations, as they do in a saved file.</summary>
    private static Func<AppSettings> Fixed(AppSettings s) => () => s;

    private static NotificationEvent Down(string ip = "10.0.0.5") =>
        new(NotificationCatalog.HostDown, NotificationSource.Monitoring, NotificationSeverity.Error, ip, $"{ip} is down", $"{ip} did not answer", DateTimeOffset.UtcNow) { Address = IPAddress.Parse(ip) };

    private static Task Until(Func<bool> condition, string what) => Until(condition, () => what);

    private static async Task Until(Func<bool> condition, Func<string> what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException(what());
            await Task.Delay(20, Ct);
        }
    }

    [Fact]
    public async Task A_published_event_is_delivered_by_a_worker_and_recorded()
    {
        var provider = new ScriptedProvider();
        await using var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings()) };
        Assert.True(svc.Publish(Down()));
        await Until(() => svc.History.Items.Any(r => r.Status == NotificationStatus.Delivered), "delivered");
        var r = svc.History.Items.Single();
        Assert.Equal(("down", "hook", 1, "10.0.0.5"), (r.Rule, r.Profile, r.Attempts, r.Target));
        Assert.Equal(1, svc.Status().Delivered);
    }

    [Fact]
    public async Task Nothing_is_queued_while_notifications_are_off_or_after_stop()
    {
        var provider = new ScriptedProvider();
        var settings = Settings(n => n.Enabled = false);
        var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = () => settings };
        Assert.False(svc.Publish(Down()));
        settings = Settings();
        Assert.True(svc.Publish(Down()));
        await svc.StopAsync();
        Assert.False(svc.Publish(Down("10.0.0.6"))); // stop is final: shutdown never restarts the queue
        Assert.Single(provider.Sent);
        svc.Reopen(); // the user cancelled closing the window (review of D-122)
        Assert.True(svc.Publish(Down("10.0.0.7")));
        await Until(() => provider.Sent.Count == 2, "delivered after reopen");
        await svc.StopAsync();
    }

    [Fact]
    public async Task Drops_after_the_last_event_are_recorded_at_stop()
    {
        var provider = new ScriptedProvider { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings(n => { n.QueueCapacity = 10; n.MaxConcurrency = 1; })), DrainTime = TimeSpan.FromMilliseconds(200) };
        for (var i = 0; i < 200; i++) svc.Publish(Down($"10.1.0.{i}"));
        var dropped = svc.Status().Dropped;
        Assert.True(dropped > 0);
        await svc.StopAsync();
        var reported = svc.History.Items.Where(r => r.Status == NotificationStatus.Dropped).Sum(r => long.Parse(r.Detail.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(dropped, reported); // every drop is in the history, including those after the last event
    }

    [Fact]
    public async Task Temporary_failures_are_retried_and_permanent_ones_are_not()
    {
        var provider = new ScriptedProvider();
        provider.Script.Enqueue(NotificationDeliveryResult.Fail("HTTP 503", permanent: false, 503, TimeSpan.Zero));
        provider.Script.Enqueue(NotificationDeliveryResult.Fail("HTTP 429", permanent: false, 429, TimeSpan.FromMilliseconds(10)));
        await using var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings()) };
        svc.Publish(Down());
        await Until(() => svc.History.Items.Count == 1, "first");
        Assert.Equal((NotificationStatus.Delivered, 3), (svc.History.Items[0].Status, svc.History.Items[0].Attempts));

        provider.Script.Enqueue(NotificationDeliveryResult.Fail("HTTP 401: authentication failed", permanent: true, 401));
        svc.Publish(Down("10.0.0.7"));
        await Until(() => svc.History.Items.Count == 2, "second");
        Assert.Equal((NotificationStatus.Failed, 1), (svc.History.Items[1].Status, svc.History.Items[1].Attempts));
        Assert.Equal(4, provider.Sent.Count);
    }

    private sealed class ThrowingProvider : INotificationProvider
    {
        public int Calls;

        public NotificationProviderKind Kind => NotificationProviderKind.Webhook;

        public NotificationProviderCapabilities Capabilities => new(Kind, "throwing", true, "", false);

        public string? Validate(NotificationProfile profile) => null;

        public Task<NotificationDeliveryResult> SendAsync(NotificationMessage message, NotificationProfile profile, CancellationToken ct) =>
            Interlocked.Increment(ref Calls) <= 5 ? throw new FormatException("Invalid addr-spec token") : Task.FromResult(NotificationDeliveryResult.Ok());
    }

    [Fact]
    public async Task An_unexpected_provider_exception_is_a_recorded_failure_and_workers_keep_running()
    {
        // security review F-1: an uncaught exception used to end a worker; with all workers gone, deliveries stopped for good
        var provider = new ThrowingProvider();
        await using var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings(n => n.MaxConcurrency = 1)) };
        for (var i = 1; i <= 5; i++) svc.Publish(Down($"10.0.0.{i}"));
        await Until(() => svc.History.Items.Count(r => r.Status == NotificationStatus.Failed) == 5, "five failures");
        Assert.All(svc.History.Items, r => Assert.Contains("Invalid addr-spec token", r.Detail, StringComparison.Ordinal));
        svc.Publish(Down("10.0.0.99"));
        await Until(() => svc.History.Items.Any(r => r.Status == NotificationStatus.Delivered), "the same worker delivers the next one");
    }

    [Fact]
    public async Task A_hostile_host_name_cannot_stall_rule_matching()
    {
        // security review F-2: a device-controlled name against a wildcard filter used to hit a regex timeout and end the evaluator
        var provider = new ScriptedProvider();
        var settings = Settings(n => n.Rules = [n.Rules[0] with { TargetFilter = "*-*-*-*-*-*-*.corp" }]);
        await using var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(settings) };
        var evil = Down("10.0.0.5") with { HostName = string.Concat(Enumerable.Repeat("a-", 2000)) };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(NotificationRuleEngine.TargetMatches("*-*-*-*-*-*-*.corp", evil));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"matching took {sw.Elapsed}");
        svc.Publish(evil);
        svc.Publish(Down("10.0.0.6") with { HostName = "db-01-a-b-c-d-e.corp" }); // six hyphens: matches
        await Until(() => provider.Sent.Count == 1, "the evaluator still runs after the hostile name");
    }

    [Fact]
    public async Task Suppressions_are_recorded_not_silent()
    {
        var provider = new ScriptedProvider();
        await using var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings(n => n.Paused = true)) };
        svc.Publish(Down());
        await Until(() => svc.History.Items.Count == 1, "recorded");
        Assert.Equal((NotificationStatus.Suppressed, "notifications paused"), (svc.History.Items[0].Status, svc.History.Items[0].Detail));
        Assert.Empty(provider.Sent);
    }

    [Fact]
    public async Task A_full_queue_drops_events_counted_and_recorded_and_stays_bounded()
    {
        var provider = new ScriptedProvider { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings(n => { n.QueueCapacity = 10; n.MaxConcurrency = 1; })), DrainTime = TimeSpan.FromSeconds(2) };
        var accepted = 0;
        for (var i = 0; i < 1000; i++)
        {
            if (svc.Publish(Down($"10.0.{i / 256}.{i % 256}"))) accepted++;
        }

        Assert.InRange(accepted, 10, 40); // event queue + delivery queue + one in the worker, never 1,000
        Assert.Equal(1000 - accepted, svc.Status().Dropped);
        provider.Gate.SetResult();
        await Until(() => svc.Status() is { QueuedEvents: 0, PendingDeliveries: 0 }, "drained");
        svc.Publish(Down("10.9.9.9")); // the next event reports the drops in the history
        // drops are reported whenever the evaluator runs, so a report can land mid-loop: the lines together cover every drop
        static int Reported(NotificationService s) => s.History.Items.Where(r => r.Status == NotificationStatus.Dropped)
            .Sum(r => int.Parse(r.Detail.AsSpan(0, r.Detail.IndexOf(' ', StringComparison.Ordinal)), System.Globalization.CultureInfo.InvariantCulture));
        await Until(() => Reported(svc) == 1000 - accepted, "drop lines");
        Assert.All(svc.History.Items.Where(r => r.Status == NotificationStatus.Dropped), r => Assert.Contains(" event(s) were not queued", r.Detail, StringComparison.Ordinal));
        await svc.StopAsync();
    }

    [Fact]
    public async Task Stop_drains_for_a_while_then_cancels_and_records_the_rest()
    {
        var provider = new ScriptedProvider { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings(n => n.MaxConcurrency = 1)), DrainTime = TimeSpan.FromMilliseconds(300) };
        for (var i = 1; i <= 5; i++) svc.Publish(Down($"10.0.0.{i}"));
        await Until(() => svc.Status().PendingDeliveries > 0, "queued");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await svc.StopAsync();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"stop took {sw.Elapsed}");
        Assert.Equal(5, svc.History.Items.Count(r => r.Status == NotificationStatus.Cancelled));
        Assert.Empty(provider.Sent);
    }

    [Fact]
    public async Task Test_and_retry_send_now_and_are_recorded()
    {
        var provider = new ScriptedProvider();
        provider.Script.Enqueue(NotificationDeliveryResult.Fail("HTTP 503", permanent: false, 503));
        await using var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings()) };
        var test = await svc.SendTestAsync(Hook, Ct);
        Assert.False(test.Success); // one attempt only for a test
        var failed = Assert.Single(svc.History.Items);
        Assert.Equal((NotificationStatus.Failed, NotificationCatalog.Test), (failed.Status, failed.Type));
        Assert.True((await svc.RetryAsync(failed, Ct)).Success);
        Assert.Contains("Ğüşiöç", provider.Sent.Last().Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Redaction_applies_to_sent_text_and_history()
    {
        var provider = new ScriptedProvider();
        await using var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings(n => n.RedactAddresses = true)) };
        svc.Publish(Down("192.168.7.9"));
        await Until(() => svc.History.Items.Count == 1, "delivered");
        Assert.DoesNotContain("192.168.7.9", provider.Sent.Single().Title + provider.Sent.Single().Body, StringComparison.Ordinal);
        var r = svc.History.Items.Single();
        Assert.DoesNotContain("192.168.7.9", r.Title + r.Message + r.Target, StringComparison.Ordinal);
    }

    [Fact]
    public void History_survives_a_restart_skips_a_damaged_line_and_keeps_its_limits()
    {
        var dir = Directory.CreateTempSubdirectory("ipm-nhist-").FullName;
        try
        {
            var h = new NotificationHistory(dir) { MaxEntries = 100 };
            for (var i = 0; i < 250; i++) h.Add(new NotificationRecord { At = DateTimeOffset.UtcNow, Type = "t", Target = i.ToString(System.Globalization.CultureInfo.InvariantCulture), Status = NotificationStatus.Delivered });
            h.Add(new NotificationRecord { At = DateTimeOffset.UtcNow.AddDays(-90), Type = "old" });
            File.AppendAllText(Path.Combine(dir, NotificationHistory.FileName), "{not json\n");
            var reloaded = new NotificationHistory(dir) { MaxEntries = 100 };
            Assert.InRange(reloaded.Items.Count, 100, 5000);
            Assert.Equal("249", reloaded.Items.Last(i => i.Type == "t").Target);
            Assert.DoesNotContain(reloaded.Items, i => i.Type == "old"); // beyond the 30-day retention
            reloaded.Clear();
            Assert.Empty(new NotificationHistory(dir).Items);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_desktop_app_and_the_cli_sharing_a_history_file_keep_each_others_lines()
    {
        // security review F-3: a rewrite by one process used to replace the file with its own snapshot
        var dir = Directory.CreateTempSubdirectory("ipm-nhist2-").FullName;
        try
        {
            var desktop = new NotificationHistory(dir) { MaxEntries = 100 };
            var cli = new NotificationHistory(dir) { MaxEntries = 100 };
            var later = DateTimeOffset.UtcNow.AddMinutes(30); // newest, so the trim to 100 keeps them
            for (var i = 0; i < 5; i++) cli.Add(new NotificationRecord { At = later.AddSeconds(i), Type = "cli", Target = $"c{i}" });
            for (var i = 0; i < 205; i++) desktop.Add(new NotificationRecord { At = DateTimeOffset.UtcNow, Type = "desktop", Target = $"d{i}" }); // passes 2 x limit: rewrite
            var after = new NotificationHistory(dir) { MaxEntries = 100_000 }.Items;
            Assert.Equal(5, after.Count(r => r.Type == "cli"));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Endpoints_are_shown_without_url_tokens_or_the_full_topic()
    {
        Assert.Equal("https://hooks.example.com/…", NotificationEndpoints.Display(new NotificationProfile { Kind = NotificationProviderKind.Webhook, Url = "https://hooks.example.com/services/T0/B0/SeCrEt?token=abc" }));
        Assert.Equal("https://ntfy.sh/ipm…", NotificationEndpoints.Display(new NotificationProfile { Kind = NotificationProviderKind.Ntfy, Url = "https://ntfy.sh/", Topic = "ipmaster-9f3k2-secret" }));
        Assert.Equal("http://192.168.1.5:8080", NotificationEndpoints.Display(new NotificationProfile { Kind = NotificationProviderKind.Gotify, Url = "http://192.168.1.5:8080" }));
        // a hand-edited settings file may still hold user info: never displayed (commit security review)
        var shown = NotificationEndpoints.Display(new NotificationProfile { Kind = NotificationProviderKind.Webhook, Url = "https://admin:S3cret@hooks.example.com:8443/x" });
        Assert.Equal("https://hooks.example.com:8443/…", shown);
        Assert.Equal("http://[fe80::1]:81", NotificationEndpoints.Display(new NotificationProfile { Kind = NotificationProviderKind.Gotify, Url = "http://u:p@[fe80::1]:81" }));
    }

    [Fact]
    public void Host_name_redaction_covers_the_named_targets_of_a_scan()
    {
        // commit security review: a scan's target text carries host names that are not the event's HostName
        var summary = new IPMaster.Core.Scanning.ScanSummary(IPMaster.Core.Scanning.ScanState.Completed, 256, 12, TimeSpan.FromSeconds(3), null);
        var e = ScanNotifications.From(summary, "10.0.0.0/24, fileserver.corp.local, 10.0.1.1-10.0.1.9, nas01")!;
        Assert.Equal(["fileserver.corp.local", "nas01"], e.HostNames);
        var masked = NotificationRedactor.Apply(e.Message, e, new NotificationSettings { RedactHostNames = true, RedactAddresses = true });
        Assert.DoesNotContain("fileserver", masked, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nas01", masked, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10.0.", masked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Monitoring_transitions_become_down_and_recovered_notifications_and_stop_ends_them()
    {
        var up = true;
        var icmp = new FakeIcmp { Override = _ => Volatile.Read(ref up) ? new ProbeReply(ObservationState.Success, TimeSpan.FromMilliseconds(1), 64) : new ProbeReply(ObservationState.NoResponse) };
        using var monitor = new LiveMonitor(icmp) { Settings = new MonitoringSettings { IntervalMs = 50, PingTimeoutMs = 50, DownAfterLost = 2, WindowSamples = 5 } };
        var provider = new ScriptedProvider();
        await using var svc = new NotificationService([provider], new NotificationHistory(null)) { Settings = Fixed(Settings()) };
        using var bridge = new MonitorNotificationBridge(monitor, svc);
        var key = AddressKey.From(IPAddress.Parse("10.0.0.5"));
        monitor.Start(key);
        await Task.Delay(400, Ct); // baseline: up, no event
        Assert.Empty(provider.Sent);
        Volatile.Write(ref up, false);
        await Until(() => provider.Sent.Any(m => m.Event.Type == NotificationCatalog.HostDown), "down");
        Volatile.Write(ref up, true);
        await Until(() => provider.Sent.Any(m => m.Event.Type == NotificationCatalog.HostRecovered), () => "recovered; sent: " + string.Join(",", provider.Sent.Select(m => m.Event.Type)) + "; history: " + string.Join(" | ", svc.History.Items.Select(r => r.Type + " " + r.Status + " " + r.Detail)) + "; samples: " + string.Join(",", monitor.Series(key)!.Last(8).Select(x => x.Lost ? "L" : "R")) + " errors=" + monitor.Series(key)!.ProbeErrors + " bridge=" + bridge.LastError);
        Assert.Equal(1, provider.Sent.Count(m => m.Event.Type == NotificationCatalog.HostDown)); // a transition, not one per lost ping

        await monitor.StopAllAsync();
        var count = provider.Sent.Count;
        Volatile.Write(ref up, false);
        await Task.Delay(500, Ct);
        Assert.Equal(count, provider.Sent.Count); // stopped monitoring publishes nothing
        Assert.Empty(monitor.Active); // and the bridge did not restart it
    }
}
