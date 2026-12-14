using System.Diagnostics;
using System.Net;
using Avalonia.Controls;
using Avalonia.VisualTree;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;
using IPMaster.Desktop.Views;

namespace IPMaster.Tests;

/// <summary>
/// Synthetic DNS Benchmark results for renders (website gallery, design-system checks): documentation addresses and neutral names,
/// so no real provider is shown with made-up times. Test-only.
/// </summary>
internal static class DnsBenchmarkDemo
{
    public static readonly DnsBenchResolver[] Resolvers =
    [
        new() { Name = "Office resolver", Address = "192.0.2.53", Protocol = DnsBenchProtocol.Udp },
        new() { Name = "Office resolver", Address = "2001:db8::53", Protocol = DnsBenchProtocol.Udp },
        new() { Name = "Branch resolver", Address = "198.51.100.53", Protocol = DnsBenchProtocol.Tcp },
        new() { Name = "Secure resolver", Address = "203.0.113.10", Protocol = DnsBenchProtocol.Tls, TlsName = "dns.example.net" },
        new() { Name = "Secure resolver", Address = "203.0.113.10", Protocol = DnsBenchProtocol.Https, TlsName = "dns.example.net" },
        new() { Name = "Filtering resolver", Address = "203.0.113.20", Protocol = DnsBenchProtocol.Udp },
        new() { Name = "Old router", Address = "192.0.2.1", Protocol = DnsBenchProtocol.Udp },
        new() { Name = "Lab DoT", Address = "198.51.100.80", Protocol = DnsBenchProtocol.Tls, TlsName = "dot.lab.example" },
    ];

    // repeated, lookup, p95, valid of 60, rewritten negatives, TLS failure
    private static readonly (double Repeated, double Lookup, double P95, int Valid, int Rewritten, bool Tls)[] Values =
    [
        (0.9, 9.8, 24.1, 60, 0, false), (1.1, 11.2, 27.5, 60, 0, false), (3.4, 15.6, 31.9, 60, 0, false), (6.8, 13.9, 29.0, 60, 0, false), (7.9, 17.3, 36.2, 60, 0, false),
        (4.2, 12.4, 22.8, 60, 18, false), (2.1, 48.7, 160.4, 41, 0, false), (0, 0, 0, 0, 0, true),
    ];

    public static DnsBenchmarkViewModel ViewModel()
    {
        var vm = new DnsBenchmarkViewModel(new DnsBenchmarkSettings { Resolvers = Resolvers, Rounds = 20 }, systemServers: () => [IPAddress.Parse("10.20.0.2")]);
        Fill(vm);
        return vm;
    }

    /// <summary>DNS Tools on the Benchmark tab with the demo resolvers and a finished synthetic run (nothing is sent).</summary>
    public static DnsToolsWindow Window()
    {
        var w = new DnsToolsWindow(tab: DnsToolsWindow.BenchmarkTab);
        var vm = w.Benchmark;
        vm.Remove([.. vm.Rows.Where(r => !r.Resolver.IsSystem)]);
        vm.AddResolvers(Resolvers);
        Fill(vm);
        return w;
    }

    /// <summary>Applies one finished synthetic run to every enabled row.</summary>
    public static void Fill(DnsBenchmarkViewModel vm)
    {
        var tested = vm.Rows.Where(r => r.Enabled).ToList();
        var results = tested.Select((row, i) =>
        {
            var at = Array.FindIndex(Resolvers, d => d.Key == row.Resolver.Key);
            var (rep, look, p95, valid, rewritten, tls) = at >= 0 ? Values[at] : (1.4, 10.6, 25.3, 60, 0, false); // a system resolver
            DnsBenchStats S(double median, double p, int v, int planned) => tls ? DnsBenchStats.Empty with { Planned = planned, Completed = planned, Errors = planned }
                : new(planned, planned, v, planned - v, 0, median, p, median * 0.7, p * 1.4, median * 1.1, 0, 0, 0, 0);
            var stats = new Dictionary<DnsBenchKind, DnsBenchStats>
            {
                [DnsBenchKind.Repeated] = S(rep, rep * 2.2, valid / 3, 20),
                [DnsBenchKind.Lookup] = S(look, p95, valid / 3, 20),
                [DnsBenchKind.Negative] = S(look * 1.3, p95 * 1.2, valid / 3 - rewritten, 20) is var n && tls ? n : n with { Rewritten = rewritten, NxDomain = n.Valid },
            };
            var setUp = row.Resolver.Protocol is DnsBenchProtocol.Tls or DnsBenchProtocol.Https && !tls ? new DnsBenchStats(1, 1, 1, 0, 0, 38.2, 38.2, 38.2, 38.2, 38.2, 0, 0, 0, 0) : DnsBenchStats.Empty;
            return new DnsBenchResolverResult(i, row.Resolver, stats, setUp, tls ? DnsBenchVerdict.TlsFailed : DnsBenchVerdict.Testing, null,
                tls ? "TLS failed" : "", tls ? "TLS: The remote certificate is invalid according to the validation procedure." : "");
        }).ToList();
        var settings = vm.Settings with { Rounds = 20 };
        var snapshot = new DnsBenchSnapshot(settings, 314159, new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero), TimeSpan.FromSeconds(83), 480, 480, false, false,
            DnsBenchmark.Judge(results, running: false));
        vm.Apply(snapshot, tested);
        vm.Sort();
    }
}

/// <summary>DNS Benchmark view model and view (D-148): in-place updates, sorting, persistence, Start/Stop and closing during a run.</summary>
[Collection("Headless UI")]
public class DnsBenchmarkUiTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static byte[]? Lab(ushort id, string n, ushort t, bool tcp) =>
        n.StartsWith("ipm-", StringComparison.Ordinal) ? DnsFixture.Reply(id, n, t, 3, false) : DnsFixture.Reply(id, n, t, 0, false, (1, 60, [192, 0, 2, 7]));

    private static DnsBenchmarkSettings Lab(params DnsFixture[] f) => new()
    {
        Rounds = 3, TimeoutMs = 500, QueriesPerSecond = 200, RepeatedName = "www.lab.test", NegativeDomain = "lab.test", Domains = ["a.lab.test", "b.lab.test"],
        Resolvers = [.. f.Select((x, i) => new DnsBenchResolver { Name = "lab" + i, Address = "127.0.0.1", Port = x.EndPoint.Port })],
    };

    [Fact]
    public void Updates_keep_the_order_and_sorting_is_numeric_with_pinned_rows_first()
    {
        var vm = DnsBenchmarkDemo.ViewModel();
        var order = vm.Rows.ToList();
        vm.Apply(vm.Last!, [.. vm.Rows.Where(r => r.Enabled)]); // a second update of the same rows: nothing moves without a sort
        Assert.Equal(order, vm.Rows);
        Assert.Equal("System", vm.Rows.Single(r => r.Resolver.IsSystem).Title); // a detected resolver of this computer, marked

        vm.SortBy("lookup");
        var lookups = vm.Rows.Select(r => r.LookupMs).ToList();
        Assert.Equal(lookups.Where(v => v is not null).Order(), lookups.Where(v => v is not null)); // 9.8 before 11.2 before 48.7 (not as text)
        Assert.True(lookups.SkipWhile(v => v is not null).All(v => v is null)); // no value: last
        vm.SortBy("lookup");
        Assert.True(vm.SortDescending);
        Assert.Equal(lookups.Where(v => v is not null).OrderDescending(), vm.Rows.Select(r => r.LookupMs).Where(v => v is not null));
        Assert.Null(vm.Rows[^1].LookupMs); // still last when descending

        var slow = vm.Rows.Single(r => r.Resolver.Name == "Old router");
        vm.TogglePin([slow]);
        Assert.Same(slow, vm.Rows[0]);
        Assert.StartsWith("★ ", slow.Title, StringComparison.Ordinal);

        vm.SortBy("status");
        var ranked = vm.Rows.Skip(1).TakeWhile(r => r.Rank is not null).Select(r => r.Rank!.Value).ToList(); // after the pinned row
        Assert.True(ranked.Count >= 4);
        Assert.Equal(ranked.Order(), ranked);
        Assert.Contains(vm.Rows, r => r.Status == "Rewrites NXDOMAIN" && r.Rank is null);
        Assert.Contains(vm.Rows, r => r.Status.StartsWith("TLS failed", StringComparison.Ordinal) && r.Rank is null);
        Assert.Contains(vm.Rows, r => r.Status == "Unreliable" && r.Rank is null);
        Assert.Equal(new[] { 50.0 }, vm.Rows.Select(r => r.Scale).Distinct()); // one shared scale: 1, 2 or 5 × 10ⁿ at or above the largest median (48.7)
    }

    [Fact]
    public void The_list_and_preferences_are_saved_without_this_computers_resolvers()
    {
        DnsBenchmarkSettings? saved = null;
        var vm = new DnsBenchmarkViewModel(new DnsBenchmarkSettings { Resolvers = DnsBenchmarkDemo.Resolvers[..2] }, s =>
        {
            saved = s;
            return Task.CompletedTask;
        }, () => [IPAddress.Parse("10.20.0.2")]);
        Assert.Equal(3, vm.Rows.Count);
        var system = vm.Rows[0];
        vm.TogglePin([system]);
        system.Enabled = false;
        Assert.Equal(1, vm.AddResolvers([new DnsBenchResolver { Address = "192.0.2.99" }, new DnsBenchResolver { Address = "192.0.2.53" }])); // the second is already listed
        Assert.NotNull(saved);
        Assert.Equal(3, saved.Resolvers!.Count); // the system resolver is detected again next time, never saved as a list entry
        Assert.DoesNotContain(saved.Resolvers, r => r.Address == "10.20.0.2");
        Assert.Equal([system.Resolver.Key], saved.PinnedSystem);
        Assert.Equal([system.Resolver.Key], saved.DisabledSystem);
        var again = new DnsBenchmarkViewModel(saved, systemServers: () => [IPAddress.Parse("10.20.0.2")]);
        Assert.True(again.Rows[0].Resolver.Pinned);
        Assert.False(again.Rows[0].Enabled);
        Assert.Equal(1 + 3, again.Rows.Count);

        vm.UpdateSettings(vm.Settings.WithProfile(DnsBenchProfile.Thorough));
        Assert.Equal(60, saved.Rounds);
        Assert.Equal("1 resolver added, 1 already listed; 1 line skipped (Line 3: 'tcp' has no address.)", vm.Import("192.0.2.98\n192.0.2.99\ntcp"));
    }

    [Fact]
    public void A_saved_resolver_that_is_also_a_system_resolver_stays_in_the_list()
    {
        DnsBenchmarkSettings? saved = null;
        var listed = DnsBenchmarkDemo.Resolvers[0]; // UDP 192.0.2.53, also this computer's DNS server here
        var vm = new DnsBenchmarkViewModel(new DnsBenchmarkSettings { Resolvers = [listed] }, s =>
        {
            saved = s;
            return Task.CompletedTask;
        }, () => [IPAddress.Parse(listed.Address)]);
        var row = Assert.Single(vm.Rows);
        Assert.True(row.Resolver.IsSystem);
        Assert.EndsWith("(System)", row.Title, StringComparison.Ordinal);
        row.Enabled = false;
        Assert.Equal(listed.Key, Assert.Single(saved!.Resolvers!).Key); // still a list entry; on another network it is an ordinary row
        Assert.False(saved.Resolvers![0].Enabled);
        Assert.Empty(saved.DisabledSystem);
        Assert.Contains(listed.Address, vm.ExportList(), StringComparison.Ordinal);
        Assert.Single(new DnsBenchmarkViewModel(saved, systemServers: () => []).Rows);
    }

    [Fact]
    public void Toggling_several_rows_saves_once()
    {
        var saves = 0;
        var vm = new DnsBenchmarkViewModel(new DnsBenchmarkSettings { Resolvers = DnsBenchmarkDemo.Resolvers }, _ =>
        {
            saves++;
            return Task.CompletedTask;
        }, () => []);
        vm.SetEnabled(vm.Rows, false);
        Assert.Equal(1, saves);
        Assert.All(vm.Rows, r => Assert.False(r.Enabled));
        vm.Rows[0].Enabled = true; // a single checkbox still saves on its own
        Assert.Equal(2, saves);
    }

    [Fact]
    public void Damaged_saved_entries_are_dropped_and_the_list_is_capped()
    {
        var bad = new List<DnsBenchResolver> { new() { Address = "dns.example" }, new() { Address = "192.0.2.1", Port = 70000 } };
        bad.AddRange(Enumerable.Range(1, 150).Select(i => new DnsBenchResolver { Address = $"198.51.100.{i}" }));
        var vm = new DnsBenchmarkViewModel(new DnsBenchmarkSettings { Resolvers = bad }, systemServers: () => []);
        Assert.Equal(DnsBenchmarkSettings.MaxResolvers, vm.Rows.Count);
        Assert.All(vm.Rows, r => Assert.Empty(r.Resolver.Validate()));
    }

    [Fact]
    public Task Start_runs_against_loopback_and_repeated_start_stop_leaves_nothing_running() => HeadlessUi.RunAsync(async () =>
    {
        await using var f = new DnsFixture(Lab);
        var vm = new DnsBenchmarkViewModel(Lab(f), systemServers: () => []);
        var none = new DnsBenchmarkViewModel(Lab(f) with { Udp = false }, systemServers: () => []);
        await none.StartAsync();
        Assert.Equal("No enabled resolver matches the protocol and address filters.", none.Status);
        Assert.Equal(0, f.UdpQueries); // nothing was sent

        await vm.StartAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.False(vm.IsRunning);
        Assert.Equal(1, vm.Rows[0].Rank);
        Assert.StartsWith("Done. Fastest lookup: lab0 (UDP)", vm.Status, StringComparison.Ordinal);
        Assert.Contains("seed ", vm.Footer, StringComparison.Ordinal);
        Assert.Equal(100, vm.Progress);
        Assert.Contains("lab0", vm.Csv(), StringComparison.Ordinal);

        for (var i = 0; i < 3; i++)
        {
            var run = vm.StartAsync();
            await Task.Delay(30, Ct);
            vm.Stop();
            await run.WaitAsync(TimeSpan.FromSeconds(2), Ct);
            Assert.False(vm.IsRunning);
        }

        var after = f.UdpQueries;
        await Task.Delay(300, Ct);
        Assert.Equal(after, f.UdpQueries); // idle: nothing polls and nothing is sent
    });

    [Fact]
    public Task Closing_the_window_during_a_run_stops_it_promptly_and_disposes_it() => HeadlessUi.RunAsync(async () =>
    {
        await using var f = new DnsFixture(Lab) { DelayMs = 20 };
        var vm = new DnsBenchmarkViewModel(Lab(f) with { Rounds = 200, QueriesPerSecond = 20 }, systemServers: () => []);
        var view = new DnsBenchmarkView(vm);
        var w = new Window { Width = 900, Height = 500, Content = view };
        w.Show();
        try
        {
            var run = vm.StartAsync();
            for (var i = 0; i < 40 && f.UdpQueries < 3; i++) await Task.Delay(50, Ct);
            Assert.True(vm.IsRunning);
            Assert.False(view.StartButton.IsEnabled);
            Assert.True(view.StopButton.IsEnabled);
            Assert.False(view.ResolversButton.IsEnabled);
            var sw = Stopwatch.StartNew();
            view.Dispose(); // what the tool window does when it closes
            await run.WaitAsync(TimeSpan.FromSeconds(3), Ct);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"stopped in {sw.Elapsed.TotalMilliseconds:0} ms");
            var sent = f.UdpQueries;
            await Task.Delay(300, Ct);
            Assert.Equal(sent, f.UdpQueries);
            Assert.True(vm.Last!.Cancelled);
            Assert.StartsWith("Stopped.", vm.Status, StringComparison.Ordinal);
        }
        finally
        {
            w.Close();
        }
    });

    [Fact]
    public Task The_view_shows_bars_on_one_scale_details_and_sorts_by_header() => HeadlessUi.Run(() =>
    {
        var vm = DnsBenchmarkDemo.ViewModel();
        var view = new DnsBenchmarkView(vm);
        var w = new Window { Width = 1100, Height = 600, Content = view };
        w.Show();
        try
        {
            UiDesignSystemTests.Dispatch();
            var bars = view.Grid.GetVisualDescendants().OfType<BenchBar>().ToList();
            Assert.NotEmpty(bars);
            Assert.All(bars, b => Assert.Equal(50, b.Scale));
            Assert.Contains(bars, b => b.Value is > 9 and < 10);
            Assert.Equal(["", "Resolver", "Address", "Protocol", "Repeated (ms)", "Lookup (ms)", "95th (ms)", "Success", "Status ▲"], view.Grid.Columns.Select(c => (string)c.Header!));

            var row = vm.Rows.First(r => r.Rank == 1);
            view.Grid.SelectedItem = row;
            view.DetailsToggle.IsChecked = true;
            UiDesignSystemTests.Dispatch();
            Assert.True(view.Details.IsVisible);
            Assert.Contains("Negative", view.Details.Text, StringComparison.Ordinal);
            Assert.Contains("Set-up", vm.Details(vm.Rows.First(r => r.Resolver.Protocol == DnsBenchProtocol.Https)), StringComparison.Ordinal);

            // the header sorts; the selected row stays selected after it moves
            vm.SortBy("lookup");
            UiDesignSystemTests.Dispatch();
            Assert.Same(row, view.Grid.SelectedItem);
            // what is drawn is the view model's order (rows top to bottom)
            var shown = view.Grid.GetVisualDescendants().OfType<DataGridRow>().Where(r => r.IsVisible).OrderBy(r => r.Bounds.Y).Select(r => r.DataContext).ToList();
            Assert.Equal(vm.Rows.Take(shown.Count).Cast<object>(), shown);
            Assert.True(view.ExportButton.IsEnabled);
            Assert.Equal("seed 314159", vm.Footer[(vm.Footer.LastIndexOf("seed", StringComparison.Ordinal))..]);
        }
        finally
        {
            w.Close();
        }
    });

    [Fact]
    public Task The_settings_dialog_applies_profiles_and_reports_invalid_values_inline() => HeadlessUi.Run(() =>
    {
        var w = new DnsBenchmarkSettingsWindow(new DnsBenchmarkSettings());
        w.Show();
        try
        {
            w.Profile.SelectedIndex = (int)DnsBenchProfile.Thorough;
            Assert.Equal(60, w.Rounds.Value);
            w.Rounds.Value = 33;
            Assert.Equal((int)DnsBenchProfile.Custom, w.Profile.SelectedIndex);
            var errors = new DnsBenchmarkSettings { Domains = ["not a name"], Udp = false, Tcp = false, Tls = false, Https = false }.Validate();
            Assert.Contains("Protocols: choose at least one.", errors);
            Assert.Contains("Lookup names: 'not a name' is not a DNS name.", errors);
        }
        finally
        {
            w.Close();
        }
    });

    [Fact]
    public Task The_add_dialog_takes_a_doh_url_and_validates_inline() => HeadlessUi.Run(() =>
    {
        var w = new DnsResolverWindow();
        w.Show();
        try
        {
            w.Protocol.SelectedIndex = 3;
            w.Address.Text = "192.0.2.10";
            w.TlsName.Text = "https://doh.lab.test/resolve";
            var r = w.Build();
            Assert.Equal((DnsBenchProtocol.Https, "doh.lab.test", "/resolve", 443), (r.Protocol, r.TlsName, r.EffectivePath, r.EffectivePort));
            w.Address.Text = "not-an-ip";
            Assert.Contains("Address: an IPv4 or IPv6 address.", w.Build().Validate());
        }
        finally
        {
            w.Close();
        }
    });
}
