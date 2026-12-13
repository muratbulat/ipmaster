using System.Net;
using System.Security.Authentication;
using Avalonia.Controls;
using IPMaster.Core.Configuration;
using IPMaster.Core.Updates;
using IPMaster.Infrastructure.Configuration;
using IPMaster.Infrastructure.Updates;

namespace IPMaster.Tests;

/// <summary>Update check (D-141) with a scripted HTTP handler: GitHub is never contacted.</summary>
public class UpdateCheckerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private sealed class Scripted(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public int Calls;
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Requests.Add(request);
            return answer(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Release(string tag, bool draft = false, bool pre = false, string etag = "\"abc\"", string url = "")
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($$"""{"tag_name":"{{tag}}","html_url":"{{(url.Length > 0 ? url : "https://github.com/muratbulat/ipmaster/releases/tag/" + tag)}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(pre ? "true" : "false")}}}"""),
        };
        r.Headers.ETag = System.Net.Http.Headers.EntityTagHeaderValue.Parse(etag);
        return r;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("0.10.0", "v0.11.0", true)]
    [InlineData("0.10.0", "v0.10.1", true)]
    [InlineData("0.10.0", "v1.0", true)]
    [InlineData("0.10.0", "0.10.0+abcdef", false)] // build metadata ignored
    [InlineData("0.10.0+1a2b3c", "v0.10.0", false)]
    [InlineData("0.10.0", "v0.9.12", false)]
    [InlineData("0.9.0", "v0.10.0", true)] // numeric, not text, comparison
    [InlineData("0.10.0", "v0.11.0-beta.1", false)] // pre-release label: never offered
    [InlineData("0.10.0", "v0.11.0-dev", false)]
    [InlineData("0.10.0", "nightly", false)]
    public void Versions_compare_numerically_without_build_metadata_and_never_offer_prereleases(string current, string tag, bool offered)
    {
        var r = UpdateRules.Evaluate(current, tag, "", draft: false, prerelease: false, skipped: "", manual: false);
        Assert.Equal(offered, r.Outcome == UpdateOutcome.Available);
    }

    [Fact]
    public void Drafts_prereleases_and_skipped_versions_are_not_offered_automatically()
    {
        Assert.Equal(UpdateOutcome.UpToDate, UpdateRules.Evaluate("0.10.0", "v0.11.0", "", true, false, "", false).Outcome);
        Assert.Equal(UpdateOutcome.UpToDate, UpdateRules.Evaluate("0.10.0", "v0.11.0", "", false, true, "", false).Outcome);
        Assert.Equal(UpdateOutcome.UpToDate, UpdateRules.Evaluate("0.10.0", "v0.11.0", "", false, false, "0.11.0", false).Outcome);
        Assert.Equal(UpdateOutcome.Available, UpdateRules.Evaluate("0.10.0", "v0.11.0", "", false, false, "0.11.0", true).Outcome); // Help → Check shows it
        Assert.Equal(UpdateOutcome.Available, UpdateRules.Evaluate("0.10.0", "v0.12.0", "", false, false, "0.11.0", false).Outcome); // a newer one is offered again
    }

    [Theory]
    [InlineData("https://github.com/muratbulat/ipmaster/releases/tag/v0.11.0", true)]
    [InlineData("https://evil.example/muratbulat/ipmaster/releases/tag/v0.11.0", false)]
    [InlineData("http://github.com/muratbulat/ipmaster/releases/tag/v0.11.0", false)]
    [InlineData("https://github.com/someone/else/releases/tag/v0.11.0", false)]
    [InlineData("https://user@github.com/muratbulat/ipmaster/releases/tag/v0.11.0", false)]
    [InlineData("javascript:alert(1)", false)]
    public void Only_release_pages_of_this_repository_are_opened(string url, bool kept) =>
        Assert.Equal(kept ? url : UpdateRules.ReleasesPage, UpdateRules.SafeUrl(url));

    [Fact]
    public void Automatic_checks_run_at_most_once_a_day_and_only_when_on()
    {
        Assert.True(UpdateRules.Due(new UpdateSettings(), Now));
        Assert.False(UpdateRules.Due(new UpdateSettings { LastCheck = Now.AddHours(-23) }, Now));
        Assert.True(UpdateRules.Due(new UpdateSettings { LastCheck = Now.AddHours(-24) }, Now));
        Assert.True(UpdateRules.Due(new UpdateSettings { LastCheck = Now.AddDays(3) }, Now)); // clock moved back
        Assert.False(UpdateRules.Due(new UpdateSettings { AutoCheck = false }, Now));
    }

    [Fact]
    public async Task A_newer_release_is_offered_and_cached_with_its_etag_and_the_request_is_well_formed()
    {
        var http = new Scripted((_, _) => Task.FromResult(Release("v0.11.0")));
        using var checker = new UpdateChecker(http, "0.10.0");
        var (result, saved) = await checker.CheckAsync(new UpdateSettings(), false, Now, Ct);
        Assert.Equal(UpdateOutcome.Available, result.Outcome);
        Assert.Equal(("0.11.0", "https://github.com/muratbulat/ipmaster/releases/tag/v0.11.0"), (result.Offer!.Version, result.Offer.Url));
        Assert.Equal(("v0.11.0", "\"abc\"", Now), (saved.LatestTag, saved.ETag, saved.LastCheck!.Value));
        var request = Assert.Single(http.Requests);
        Assert.Equal(UpdateRules.LatestApi, request.RequestUri!.ToString());
        Assert.Contains("IPMaster/0.10.0", request.Headers.UserAgent.ToString(), StringComparison.Ordinal);
        Assert.Empty(request.Headers.IfNoneMatch);
    }

    [Fact]
    public async Task Within_a_day_no_request_is_made_and_afterwards_the_etag_is_sent_and_304_reuses_the_cache()
    {
        var http = new Scripted((r, _) => Task.FromResult(new HttpResponseMessage(r.Headers.IfNoneMatch.Count > 0 ? HttpStatusCode.NotModified : HttpStatusCode.OK)));
        using var checker = new UpdateChecker(http, "0.10.0");
        var cached = new UpdateSettings { LastCheck = Now.AddHours(-2), ETag = "\"abc\"", LatestTag = "v0.11.0", LatestUrl = "https://github.com/muratbulat/ipmaster/releases/tag/v0.11.0" };
        var (skipped, _) = await checker.CheckAsync(cached, false, Now, Ct);
        Assert.Equal((UpdateOutcome.NotChecked, 0), (skipped.Outcome, http.Calls));
        cached.LastCheck = Now.AddDays(-2);
        var (result, saved) = await checker.CheckAsync(cached, false, Now, Ct);
        Assert.Equal(1, http.Calls);
        Assert.Equal("\"abc\"", Assert.Single(http.Requests[0].Headers.IfNoneMatch).ToString());
        Assert.Equal(UpdateOutcome.Available, result.Outcome);
        Assert.Equal(Now, saved.LastCheck);
    }

    public static TheoryData<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>, string> Failures() => new()
    {
        { "offline", (_, _) => throw new HttpRequestException("No such host is known."), "could not be reached" },
        { "tls", (_, _) => throw new HttpRequestException("SSL", new AuthenticationException("bad certificate")), "could not be verified" },
        { "rate limit", (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)), "request limit" },
        { "too many", (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)), "request limit" },
        { "proxy", (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ProxyAuthenticationRequired)), "proxy" },
        { "unavailable", (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)), "unavailable" },
        { "garbage", (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>captive portal</html>") }), "could not be read" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Network_problems_are_typed_failures_never_exceptions_and_still_count_as_the_daily_check(
        string name, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer, string detail)
    {
        using var checker = new UpdateChecker(new Scripted(answer), "0.10.0");
        var (result, saved) = await checker.CheckAsync(new UpdateSettings(), false, Now, Ct);
        Assert.Equal(UpdateOutcome.Failed, result.Outcome);
        Assert.Contains(detail, result.Detail, StringComparison.Ordinal);
        Assert.Equal(Now, saved.LastCheck); // no retry at every start while offline
        Assert.NotNull(name);
    }

    [Fact]
    public async Task No_answer_within_5_seconds_is_a_timeout()
    {
        using var checker = new UpdateChecker(new Scripted(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }), "0.10.0");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (result, _) = await checker.CheckAsync(new UpdateSettings(), true, Now, Ct);
        Assert.Equal(UpdateOutcome.Failed, result.Outcome);
        Assert.Contains("within 5 seconds", result.Detail, StringComparison.Ordinal);
        Assert.InRange(sw.Elapsed.TotalSeconds, 4.5, 15);
    }

    [Fact]
    public async Task Cancelling_on_exit_records_nothing_and_concurrent_windows_share_one_request()
    {
        var gate = new TaskCompletionSource();
        var http = new Scripted(async (_, ct) =>
        {
            await gate.Task.WaitAsync(ct);
            return Release("v0.11.0");
        });
        using var checker = new UpdateChecker(http, "0.10.0");
        var settings = new UpdateSettings();
        var first = checker.CheckAsync(settings, false, Now, Ct);
        var second = checker.CheckAsync(settings, false, Now, Ct); // a second window's automatic check in this process
        var manual = checker.CheckAsync(settings, true, Now, Ct); // a manual check gets its own answer (a skipped version is shown)
        gate.SetResult();
        Assert.Equal(UpdateOutcome.Available, (await first).Result.Outcome);
        Assert.Equal(UpdateOutcome.Available, (await second).Result.Outcome);
        Assert.Equal(UpdateOutcome.Available, (await manual).Result.Outcome);
        Assert.Equal(2, http.Calls);

        using var exit = new CancellationTokenSource();
        var hanging = new UpdateChecker(new Scripted(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }), "0.10.0");
        using (hanging)
        {
            var pending = hanging.CheckAsync(settings, false, Now, exit.Token);
            await exit.CancelAsync();
            var (result, saved) = await pending;
            Assert.Equal(UpdateOutcome.NotChecked, result.Outcome);
            Assert.Same(settings, saved);
        }
    }

    [Fact]
    public async Task Settings_default_to_automatic_checks_survive_a_save_and_older_files_keep_working()
    {
        Assert.True(new AppSettings().Updates.AutoCheck);
        var dir = Directory.CreateTempSubdirectory("ipm-update-").FullName;
        try
        {
            var store = new SettingsStore(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, SettingsStore.FileName), """{"schemaVersion":2,"autoLoadSaveRecent":true}""", Ct);
            var old = store.Load();
            Assert.True(old.Settings.AutoLoadSaveRecent);
            Assert.True(old.Settings.Updates.AutoCheck); // a file without the section: on by default
            await store.SaveAsync(old.Settings with { Updates = new UpdateSettings { AutoCheck = false, SkippedVersion = "0.11.0", ETag = "\"x\"" } });
            var back = store.Load().Settings.Updates;
            Assert.Equal((false, "0.11.0", "\"x\""), (back.AutoCheck, back.SkippedVersion, back.ETag));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Development_builds_and_the_cli_never_check_automatically()
    {
        Assert.Equal("dev", IPMaster.Desktop.Views.MainWindow.UpdateChannel); // test builds are not release builds
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "IPMaster.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var cli = Directory.GetFiles(Path.Combine(root!.FullName, "src", "IPMaster.Cli"), "*.cs", SearchOption.AllDirectories);
        Assert.DoesNotContain(cli, f => File.ReadAllText(f).Contains("UpdateChecker", StringComparison.Ordinal));
    }
}

/// <summary>The update notice in the main window (D-141), Light and Dark: visible text, named buttons, dismissible.</summary>
[Collection("Headless UI")]
public class UpdateNoticeTests
{
    [Fact]
    public Task The_notice_shows_the_version_and_named_actions_and_can_be_dismissed() => HeadlessUi.Run(() =>
    {
        foreach (var variant in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
        {
            HeadlessUi.SetTheme(variant);
            var w = new IPMaster.Desktop.Views.MainWindow { DataContext = HeadlessUi.Vm, Width = 1100, Height = 700 };
            w.Show();
            try
            {
                var banner = w.FindControl<Avalonia.Controls.Border>("UpdateBanner")!;
                Assert.False(banner.IsVisible); // nothing until a check finds a newer release
                w.ShowUpdate(new UpdateOffer("0.11.0", UpdateRules.ReleasesPage), "0.10.0");
                UiDesignSystemTests.Dispatch();
                Assert.True(banner.IsVisible);
                Assert.Equal("IPMaster 0.11.0 is available. This is version 0.10.0.", w.FindControl<Avalonia.Controls.TextBlock>("UpdateText")!.Text);
                var buttons = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(banner).OfType<Avalonia.Controls.Button>().ToList();
                Assert.Equal(["Download update", "Skip this version", "Dismiss the update notice"],
                    buttons.Select(b => Avalonia.Automation.AutomationProperties.GetName(b) is { Length: > 0 } n ? n : b.Content as string));
                HeadlessUi.Snapshot(w, $"Update notice - {variant}");
                buttons[2].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                Assert.False(banner.IsVisible);
            }
            finally
            {
                w.Close();
            }
        }

        HeadlessUi.SetTheme(Avalonia.Styling.ThemeVariant.Default);
    });
}
/// <summary>The automatic check path of the main window (D-141) with a scripted handler: never GitHub.</summary>
[Collection("Headless UI")]
public class AutomaticUpdateCheckTests
{
    private sealed class Counting : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"tag_name":"v99.0.0","html_url":"https://github.com/muratbulat/ipmaster/releases/tag/v99.0.0","draft":false,"prerelease":false}"""),
            });
        }
    }

    [Fact]
    public void Only_one_process_claims_the_daily_automatic_check()
    {
        var dir = Directory.CreateTempSubdirectory("ipm-claim-").FullName;
        try
        {
            var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
            Assert.True(UpdateChecker.TryClaimAutomatic(dir, now));
            Assert.False(UpdateChecker.TryClaimAutomatic(dir, now.AddHours(1))); // another window, same day
            Assert.True(UpdateChecker.TryClaimAutomatic(dir, now.AddHours(25)));
            using (new FileStream(Path.Combine(dir, UpdateChecker.ClaimFile), FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(UpdateChecker.TryClaimAutomatic(dir, now.AddDays(5))); // being checked right now by another process
            }

            File.WriteAllText(Path.Combine(dir, UpdateChecker.ClaimFile), "garbage");
            Assert.True(UpdateChecker.TryClaimAutomatic(dir, now.AddDays(5)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public Task The_automatic_check_runs_on_the_ui_thread_once_and_shows_the_notice() => HeadlessUi.RunAsync(async () =>
    {
        var vm = HeadlessUi.Vm;
        var claim = Path.Combine(vm.SettingsDirectory, UpdateChecker.ClaimFile);
        Directory.CreateDirectory(vm.SettingsDirectory); // the first UI test to run may find no settings folder yet
        File.Delete(claim);
        var keep = vm.Settings.Updates;
        await vm.UpdateSettingsAsync(x => x with { Updates = new UpdateSettings() });
        var handler = new Counting();
        using var checker = new UpdateChecker(handler, "0.10.0");
        var w = new IPMaster.Desktop.Views.MainWindow { DataContext = vm, CheckerOverride = checker };
        w.Show();
        try
        {
            var ct = TestContext.Current.CancellationToken;
            Assert.Equal(UpdateOutcome.NotChecked, (await w.RunAutomaticCheckAsync("dev", TimeSpan.Zero, ct)).Outcome);
            Assert.Equal(0, handler.Calls); // development builds never check on their own
            var result = await w.RunAutomaticCheckAsync("stable", TimeSpan.Zero, ct);
            Assert.Equal(UpdateOutcome.Available, result.Outcome);
            Assert.True(w.FindControl<Border>("UpdateBanner")!.IsVisible);
            Assert.NotNull(vm.Settings.Updates.LastCheck);
            Assert.Equal(UpdateOutcome.NotChecked, (await w.RunAutomaticCheckAsync("stable", TimeSpan.Zero, ct)).Outcome);
            Assert.Equal(1, handler.Calls); // once a day
            await vm.UpdateSettingsAsync(x => x with { Updates = new UpdateSettings { AutoCheck = false } });
            File.Delete(claim);
            Assert.Equal(UpdateOutcome.NotChecked, (await w.RunAutomaticCheckAsync("stable", TimeSpan.Zero, ct)).Outcome);
            Assert.Equal(1, handler.Calls); // switched off
        }
        finally
        {
            w.Close();
            File.Delete(claim);
            await vm.UpdateSettingsAsync(x => x with { Updates = keep });
        }
    });
}