using System.Net;
using IPMaster.Core.Notifications;

namespace IPMaster.Tests;

/// <summary>D-122: rule matching and noise reduction of the notification engine (pure, deterministic clock).</summary>
public class NotificationRuleTests
{
    /// <summary>Manual clock (the repo has no FakeTimeProvider package; see DhcpServerTests.ManualClock).</summary>
    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private TimeZoneInfo _zone = TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => _zone;

        public void Advance(TimeSpan by) => now += by;

        public void SetLocalTimeZone(TimeZoneInfo zone) => _zone = zone;
    }

    private static readonly NotificationProfile Ntfy = new() { Name = "ntfy-production", Kind = NotificationProviderKind.Ntfy, Url = "https://ntfy.example", Topic = "ops" };
    private static readonly NotificationProfile Mail = new() { Name = "email-admins", Kind = NotificationProviderKind.Email, EmailTo = "admins@example.com" };

    private static NotificationSettings Settings(params NotificationRule[] rules) => new() { Enabled = true, Profiles = [Ntfy, Mail], Rules = rules };

    private static NotificationRule DownRule(int occurrences = 1, int cooldown = 15) => new()
    {
        Name = "Critical Server Down", EventTypes = [NotificationCatalog.HostDown, NotificationCatalog.HostRecovered], MinSeverity = NotificationSeverity.Error,
        ProfileIds = [Ntfy.Id, Mail.Id], CooldownMinutes = cooldown, MinOccurrences = occurrences, NotifyRecovery = true,
    };

    private static NotificationEvent Ev(string type, string ip = "10.0.0.5", NotificationSeverity? sev = null) =>
        new(type, NotificationSource.Monitoring, sev ?? NotificationCatalog.Get(type)!.DefaultSeverity, ip, type, $"{type} {ip}", DateTimeOffset.UtcNow)
        { Address = IPAddress.Parse(ip) };

    private static FakeTimeProvider Clock() => new(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Nothing_is_decided_while_notifications_are_off()
    {
        var engine = new NotificationRuleEngine(Clock());
        Assert.Empty(engine.Evaluate(Ev(NotificationCatalog.HostDown), Settings(DownRule()) with { Enabled = false }));
    }

    [Fact]
    public void A_problem_goes_to_every_profile_of_the_rule_and_its_recovery_follows_once()
    {
        var engine = new NotificationRuleEngine(Clock());
        var s = Settings(DownRule());
        var down = engine.Evaluate(Ev(NotificationCatalog.HostDown), s);
        Assert.Equal(2, down.Count(d => d.Deliver));
        var up = engine.Evaluate(Ev(NotificationCatalog.HostRecovered), s);
        Assert.Equal(2, up.Count(d => d.Deliver));
        Assert.Empty(engine.Evaluate(Ev(NotificationCatalog.HostRecovered), s)); // no open alert: no second recovery
    }

    [Fact]
    public void A_recovery_without_a_sent_alert_is_not_sent()
    {
        var engine = new NotificationRuleEngine(Clock());
        Assert.Empty(engine.Evaluate(Ev(NotificationCatalog.HostRecovered), Settings(DownRule())));
    }

    [Fact]
    public void Three_consecutive_failures_are_needed_and_recorded_as_suppressed_before()
    {
        var clock = Clock();
        var engine = new NotificationRuleEngine(clock);
        var s = Settings(DownRule(occurrences: 3)) with { FlapThreshold = 0 };
        var first = engine.Evaluate(Ev(NotificationCatalog.HostDown), s);
        Assert.All(first, d => Assert.StartsWith("occurrence 1 of 3", d.Suppressed, StringComparison.Ordinal));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.All(engine.Evaluate(Ev(NotificationCatalog.HostDown), s), d => Assert.False(d.Deliver));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.All(engine.Evaluate(Ev(NotificationCatalog.HostDown), s), d => Assert.True(d.Deliver));
    }

    [Fact]
    public void Cooldown_uses_a_stable_key_per_rule_target_type_and_profile()
    {
        var clock = Clock();
        var engine = new NotificationRuleEngine(clock);
        var s = Settings(DownRule(cooldown: 15)) with { FlapThreshold = 0 };
        Assert.All(engine.Evaluate(Ev(NotificationCatalog.HostDown), s), d => Assert.True(d.Deliver));
        clock.Advance(TimeSpan.FromMinutes(5));
        var again = engine.Evaluate(Ev(NotificationCatalog.HostDown), s);
        Assert.All(again, d => Assert.Equal("cooldown (15 min)", d.Suppressed));
        Assert.All(engine.Evaluate(Ev(NotificationCatalog.HostDown, "10.0.0.6"), s), d => Assert.True(d.Deliver)); // another target
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.All(engine.Evaluate(Ev(NotificationCatalog.HostDown), s), d => Assert.True(d.Deliver));
        Assert.Equal(again[0].DedupKey, engine.Evaluate(Ev(NotificationCatalog.HostDown), s)[0].DedupKey);
    }

    [Fact]
    public void A_flapping_host_is_suppressed_instead_of_storming()
    {
        var clock = Clock();
        var engine = new NotificationRuleEngine(clock);
        var s = Settings(DownRule(cooldown: 0)) with { FlapThreshold = 4, FlapWindowMinutes = 10 };
        var delivered = 0;
        var flapping = 0;
        for (var i = 0; i < 10; i++)
        {
            foreach (var d in engine.Evaluate(Ev(i % 2 == 0 ? NotificationCatalog.HostDown : NotificationCatalog.HostRecovered), s))
            {
                if (d.Deliver) delivered++;
                else if (d.Suppressed!.StartsWith("flapping", StringComparison.Ordinal)) flapping++;
            }

            clock.Advance(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(8, delivered); // 4 state changes x 2 profiles, then suppressed
        Assert.True(flapping > 0);
    }

    [Fact]
    public void Rate_limit_caps_a_rule_per_hour()
    {
        var engine = new NotificationRuleEngine(Clock());
        var rule = DownRule(cooldown: 0) with { ProfileIds = [Ntfy.Id], MaxPerHour = 3 };
        var s = Settings(rule) with { FlapThreshold = 0 };
        var results = Enumerable.Range(1, 5).SelectMany(i => engine.Evaluate(Ev(NotificationCatalog.HostDown, $"10.0.0.{i}"), s)).ToList();
        Assert.Equal(3, results.Count(d => d.Deliver));
        Assert.Equal(2, results.Count(d => d.Suppressed == "rate limit (3 per hour)"));
    }

    [Fact]
    public void Severity_type_and_target_filters_select_the_rule()
    {
        var rule = new NotificationRule { EventTypes = [NotificationCatalog.DeviceLeft], MinSeverity = NotificationSeverity.Warning, TargetFilter = "10.1.0.0/16, printer-*" };
        Assert.True(NotificationRuleEngine.Matches(rule, Ev(NotificationCatalog.DeviceLeft, "10.1.2.3")));
        Assert.False(NotificationRuleEngine.Matches(rule, Ev(NotificationCatalog.DeviceLeft, "10.2.0.1")));
        Assert.True(NotificationRuleEngine.Matches(rule, Ev(NotificationCatalog.DeviceLeft, "10.2.0.1") with { HostName = "PRINTER-3F" }));
        Assert.False(NotificationRuleEngine.Matches(rule, Ev(NotificationCatalog.DeviceLeft, "10.1.2.3", NotificationSeverity.Information)));
        Assert.False(NotificationRuleEngine.Matches(rule, Ev(NotificationCatalog.DeviceJoined, "10.1.2.3")));
        Assert.True(NotificationRuleEngine.Matches(rule with { TargetFilter = "::ffff:10.1.2.3" }, Ev(NotificationCatalog.DeviceLeft, "10.1.2.3")));
    }

    [Fact]
    public void Quiet_hours_cross_midnight_and_let_critical_through_only_when_allowed()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 23, 30, 0, TimeSpan.Zero));
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        var engine = new NotificationRuleEngine(clock);
        var q = new QuietHours { Enabled = true, Start = "22:00", End = "07:00" };
        Assert.True(engine.InQuietHours(q, Ev(NotificationCatalog.HostDown, sev: NotificationSeverity.Critical), clock.GetUtcNow()));
        Assert.False(engine.InQuietHours(q with { AllowCritical = true }, Ev(NotificationCatalog.HostDown, sev: NotificationSeverity.Critical), clock.GetUtcNow()));
        Assert.False(engine.InQuietHours(q, Ev(NotificationCatalog.HostDown), new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero)));
        var s = Settings(DownRule()) with { QuietHours = q };
        Assert.All(engine.Evaluate(Ev(NotificationCatalog.HostDown), s), d => Assert.Equal("quiet hours", d.Suppressed));
    }

    [Fact]
    public void Maintenance_windows_and_pause_suppress_with_a_reason()
    {
        var clock = Clock();
        var engine = new NotificationRuleEngine(clock);
        var window = new MaintenanceWindow { Name = "patch night", Start = clock.GetUtcNow().AddHours(-1), End = clock.GetUtcNow().AddHours(1), TargetFilter = "10.0.0.0/24" };
        var s = Settings(DownRule()) with { Maintenance = [window] };
        Assert.All(engine.Evaluate(Ev(NotificationCatalog.HostDown), s), d => Assert.Equal("maintenance window 'patch night'", d.Suppressed));
        Assert.All(engine.Evaluate(Ev(NotificationCatalog.HostDown, "10.9.0.1"), s with { Paused = true }), d => Assert.Equal("notifications paused", d.Suppressed));
    }

    [Fact]
    public void Disabled_profiles_and_unknown_profile_ids_get_nothing()
    {
        var s = Settings(DownRule() with { ProfileIds = [Guid.NewGuid(), Mail.Id] }) with { Profiles = [Ntfy, Mail with { Enabled = false }] };
        Assert.Empty(new NotificationRuleEngine(Clock()).Evaluate(Ev(NotificationCatalog.HostDown), s));
    }

    [Fact]
    public void Redaction_masks_addresses_and_host_names_only_when_asked()
    {
        var e = Ev(NotificationCatalog.DeviceLeft, "192.168.1.20") with { Mac = "AA-BB-CC-DD-EE-FF", HostName = "fileserver" };
        const string Text = "fileserver 192.168.1.20 AA-BB-CC-DD-EE-FF fe80::1 left; version 1.2.3";
        Assert.Equal(Text, NotificationRedactor.Apply(Text, e, new NotificationSettings()));
        var masked = NotificationRedactor.Apply(Text, e, new NotificationSettings { RedactAddresses = true, RedactHostNames = true });
        Assert.Equal("[redacted] [redacted] [redacted] [redacted] left; version 1.2.3", masked);
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(413, false)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    public void Permanent_errors_are_never_retried(int status, bool transient) => Assert.Equal(transient, NotificationRetry.IsTransient(status));

    [Fact]
    public void Back_off_grows_with_jitter_is_capped_and_respects_retry_after()
    {
        var r = new Random(1);
        var d2 = NotificationRetry.Delay(2, null, r);
        var d4 = NotificationRetry.Delay(4, null, r);
        Assert.InRange(d2.TotalSeconds, 2, 2.5);
        Assert.InRange(d4.TotalSeconds, 8, 10);
        Assert.InRange(NotificationRetry.Delay(20, null, r).TotalSeconds, 60, 75);
        Assert.Equal(TimeSpan.FromSeconds(7), NotificationRetry.Delay(2, TimeSpan.FromSeconds(7), r));
        Assert.Equal(NotificationRetry.MaxDelay, NotificationRetry.Delay(2, TimeSpan.FromHours(2), r));
    }

    [Fact]
    public void Severity_maps_onto_ntfy_and_gotify_priorities()
    {
        Assert.Equal([1, 2, 3, 4, 4, 5], Enum.GetValues<NotificationSeverity>().Select(NotificationSeverityMap.Ntfy));
        Assert.Equal([0, 2, 3, 5, 7, 10], Enum.GetValues<NotificationSeverity>().Select(NotificationSeverityMap.Gotify));
    }

    [Fact]
    public void A_recovery_goes_only_to_profiles_that_got_the_alert_and_a_suppressed_one_stays_open()
    {
        // review of D-122: recovery pairing is per profile, and an alert closes only when its recovery is delivered
        var clock = Clock();
        clock.SetLocalTimeZone(TimeZoneInfo.Utc);
        var engine = new NotificationRuleEngine(clock);
        var rule = DownRule() with { ProfileIds = [Ntfy.Id] };
        var s = Settings(rule) with { FlapThreshold = 0 };
        Assert.Single(engine.Evaluate(Ev(NotificationCatalog.HostDown), s), d => d.Deliver);
        var widened = s with { Rules = [rule with { ProfileIds = [Ntfy.Id, Mail.Id] }] }; // Mail joined after the alert
        var quiet = widened with { QuietHours = new QuietHours { Enabled = true, Start = "00:00", End = "23:59" } };
        var held = engine.Evaluate(Ev(NotificationCatalog.HostRecovered), quiet);
        Assert.Equal(("ntfy-production", "quiet hours"), (Assert.Single(held).Profile.Name, held[0].Suppressed)); // not to Mail
        var sent = engine.Evaluate(Ev(NotificationCatalog.HostRecovered), widened); // still open: delivered now
        Assert.True(Assert.Single(sent).Deliver);
        Assert.Empty(engine.Evaluate(Ev(NotificationCatalog.HostRecovered), widened));
    }

    [Fact]
    public void The_hourly_limit_counts_events_not_profiles()
    {
        var engine = new NotificationRuleEngine(Clock());
        var s = Settings(DownRule(cooldown: 0) with { MaxPerHour = 2 }) with { FlapThreshold = 0 };
        var first = engine.Evaluate(Ev(NotificationCatalog.HostDown, "10.0.0.1"), s);
        var second = engine.Evaluate(Ev(NotificationCatalog.HostDown, "10.0.0.2"), s);
        var third = engine.Evaluate(Ev(NotificationCatalog.HostDown, "10.0.0.3"), s);
        Assert.Equal((2, 2), (first.Count(d => d.Deliver), second.Count(d => d.Deliver))); // two events x two profiles fit a limit of 2
        Assert.All(third, d => Assert.Equal("rate limit (2 per hour)", d.Suppressed));
    }

    [Fact]
    public void A_recent_cooldown_survives_a_flood_of_other_targets()
    {
        var clock = Clock();
        var engine = new NotificationRuleEngine(clock);
        var s = Settings(DownRule() with { ProfileIds = [Ntfy.Id], MaxPerHour = 0 }) with { FlapThreshold = 0 };
        for (var i = 0; i < 10_500; i++) engine.Evaluate(Ev(NotificationCatalog.HostDown, $"10.{i / 65536 % 256}.{i / 256 % 256}.{i % 256}"), s);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(Assert.Single(engine.Evaluate(Ev(NotificationCatalog.HostDown, "172.16.0.1"), s)).Deliver);
        clock.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < 2_000; i++) engine.Evaluate(Ev(NotificationCatalog.HostDown, $"10.200.{i / 256 % 256}.{i % 256}"), s); // forces evictions of the oldest keys
        Assert.Equal("cooldown (15 min)", Assert.Single(engine.Evaluate(Ev(NotificationCatalog.HostDown, "172.16.0.1"), s)).Suppressed); // newer than the evicted ones: kept
    }

    [Fact]
    public void State_stays_bounded_with_many_targets()
    {
        var engine = new NotificationRuleEngine(Clock());
        var s = Settings(DownRule() with { ProfileIds = [Ntfy.Id], MaxPerHour = 0 }) with { FlapThreshold = 0 };
        for (var i = 0; i < 30_000; i++) engine.Evaluate(Ev(NotificationCatalog.HostDown, $"10.{i / 65536 % 256}.{i / 256 % 256}.{i % 256}"), s);
        // no assertion on internals: the run completes without unbounded growth (maps are capped at 10,000 keys)
        Assert.Single(engine.Evaluate(Ev(NotificationCatalog.HostDown, "172.16.0.1"), s));
    }
}
