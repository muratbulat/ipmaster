using System.Text.Json;
using IPMaster.Cli;
using IPMaster.Core.Configuration;
using IPMaster.Core.Network;
using IPMaster.Core.Notifications;
using IPMaster.Core.Scanning;
using IPMaster.Infrastructure;
using IPMaster.Infrastructure.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace IPMaster.Tests;

/// <summary>D-122: the /notify command-line switches against a scripted loopback ntfy server (no real service).</summary>
public class NotificationCliTests
{
    private static async Task<(int Code, string Out, string Err)> Run(NotificationSettings n, params string[] args)
    {
        var dir = Directory.CreateTempSubdirectory("ipm-notify-cli-").FullName;
        try
        {
            await new SettingsStore(dir).SaveAsync(new AppSettings { Notifications = n, Scan = new ScanSettings { PingTimeoutMs = 50, PingAttempts = 1, ResolveHostNames = false } });
            var services = new ServiceCollection().AddIPMaster(dir);
            var icmp = new FakeIcmp();
            icmp.Alive.Add("10.0.0.2");
            services.AddSingleton(new ScanProbes(icmp, new FakeArp(), new FakeDns()));
            services.AddSingleton<INetworkAdapterProvider>(new FakeAdapters());
            await using var sp = services.BuildServiceProvider();
            var (o, e) = (new StringWriter(), new StringWriter());
            var code = await new CliApp(sp, o, e).RunAsync(args, TestContext.Current.CancellationToken);
            return (code, o.ToString(), e.ToString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static NotificationSettings WithNtfy(string url, bool enabled = false) => new()
    {
        Enabled = enabled,
        Profiles = [new NotificationProfile { Name = "ntfy-lab", Kind = NotificationProviderKind.Ntfy, Url = url, Topic = "ipm-test", MaxAttempts = 1, TimeoutSeconds = 5 }],
    };

    [Fact]
    public async Task Status_is_readable_text_and_json_and_off_by_default()
    {
        var text = await Run(new NotificationSettings(), "/notify");
        Assert.Equal(ExitCodes.Ok, text.Code);
        Assert.Contains("Notifications: off", text.Out, StringComparison.Ordinal);
        var json = await Run(new NotificationSettings(), "/notify:status", "/json");
        using var doc = JsonDocument.Parse(json.Out);
        Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("pendingDeliveries").GetInt32());
    }

    [Fact]
    public async Task Providers_list_says_which_are_available_and_which_are_only_planned()
    {
        var (code, output, _) = await Run(new NotificationSettings(), "/notify:providers", "/json");
        Assert.Equal(ExitCodes.Ok, code);
        using var doc = JsonDocument.Parse(output);
        var providers = doc.RootElement.GetProperty("providers").EnumerateArray().ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("status").GetString());
        Assert.Equal("available", providers["ntfy"]);
        Assert.Equal("unavailable", providers["Desktop notification"]); // no desktop host in the CLI
        Assert.Equal("planned", providers["Telegram"]);
    }

    [Fact]
    public async Task Test_sends_to_the_named_profile_and_reports_delivery()
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(200, "OK", "{}", "application/json"));
        var (code, output, _) = await Run(WithNtfy(f.Base), "/notifytest:ntfy-lab");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("Delivered to 'ntfy-lab'", output, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(Assert.Single(f.Requests).Body);
        Assert.Equal("ipm-test", body.RootElement.GetProperty("topic").GetString());
    }

    [Fact]
    public async Task A_rejected_send_exits_7_and_bad_input_exits_with_usage_or_settings_codes()
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(401, "Unauthorized", "{\"error\":\"unauthorized\"}", "application/json"));
        var rejected = await Run(WithNtfy(f.Base), "/notifysend:ntfy-lab", "/title:Disk", "/message:Disk C: below 5 %");
        Assert.Equal(ExitCodes.NotifyFailed, rejected.Code);
        Assert.Contains("authentication failed", rejected.Err, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Settings, (await Run(WithNtfy(f.Base), "/notifytest:nope")).Code);
        Assert.Equal(ExitCodes.Usage, (await Run(WithNtfy(f.Base), "/notifysend:ntfy-lab")).Code); // no title/message
        Assert.Equal(ExitCodes.Usage, (await Run(WithNtfy(f.Base), "/notify:bogus")).Code);
    }

    [Fact]
    public async Task Profiles_show_endpoints_but_never_credentials()
    {
        var n = WithNtfy("https://ntfy.example") with { Profiles = [WithNtfy("https://ntfy.example").Profiles[0] with { Auth = NotificationAuth.Token, CredentialId = Guid.NewGuid() }] };
        var (code, output, _) = await Run(n, "/notify:profiles");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("https://ntfy.example/ipm…", output, StringComparison.Ordinal); // topic shortened (F-5)
        Assert.DoesNotContain("ipm-test", output, StringComparison.Ordinal);
        Assert.Contains("problem:", output, StringComparison.Ordinal); // the credential id points nowhere: reported, nothing printed
    }

    [Fact]
    public async Task Auto_with_notifyprofile_sends_the_scan_summary()
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(200, "OK", "{}", "application/json"));
        var (code, _, err) = await Run(WithNtfy(f.Base), "/auto", "/range:10.0.0.1-10.0.0.3", "/notifyprofile:ntfy-lab", "/quiet");
        Assert.Equal(ExitCodes.Ok, code);
        using var body = JsonDocument.Parse(Assert.Single(f.Requests).Body);
        Assert.Contains("completed: 3 address(es), 1 online", body.RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("warning", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auto_sends_no_completed_message_when_the_export_fails()
    {
        // review of D-122: "completed" used to go out before the export, so an export error followed a success message
        await using var f = new HttpFixture(_ => HttpFixture.Response(200, "OK", "{}", "application/json"));
        var blocker = Path.Combine(Path.GetTempPath(), "ipm-blocker-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(blocker, "a file where the export expects a folder");
        var bad = Path.Combine(blocker, "out.csv");
        var (code, _, _) = await Run(WithNtfy(f.Base), "/auto:" + bad, "/range:10.0.0.1-10.0.0.2", "/notifyprofile:ntfy-lab", "/quiet");
        File.Delete(blocker);
        Assert.Equal(ExitCodes.Output, code);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task Auto_publishes_to_rules_when_notifications_are_enabled()
    {
        await using var f = new HttpFixture(_ => HttpFixture.Response(200, "OK", "{}", "application/json"));
        var n = WithNtfy(f.Base, enabled: true);
        n = n with { Rules = [new NotificationRule { Name = "scans", EventTypes = [NotificationCatalog.ScanCompleted], MinSeverity = NotificationSeverity.Information, ProfileIds = [n.Profiles[0].Id] }] };
        var (code, _, _) = await Run(n, "/auto", "/range:10.0.0.1-10.0.0.2", "/quiet");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Single(f.Requests); // delivered before the process ended (drained at exit)
    }
}
