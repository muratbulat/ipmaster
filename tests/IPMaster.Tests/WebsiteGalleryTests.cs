using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.VisualTree;
using IPMaster.Core.Configuration;
using IPMaster.Core.Network;
using IPMaster.Core.Scanning;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;
using IPMaster.Desktop.Views;
using IPMaster.Infrastructure;
using IPMaster.Infrastructure.Configuration;
using IPMaster.Infrastructure.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IPMaster.Tests;

/// <summary>
/// Website gallery (opt-in): the real application windows, rendered by the real styles, filled with synthetic murat.local demo
/// data — never this computer's adapters, packages, policies, licences or names. Set IPMASTER_WEBSITE_GALLERY to the output
/// folder (website/public/images/gallery); the test writes one PNG per window and gallery.json for the site.
/// </summary>
[Collection("Headless UI")] // runs alone: the demo resolvers and theme below are process-wide
public class WebsiteGalleryTests
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record Shot(string Title, string Category, string File, int Width, int Height);

    /// <summary>Demo hosts of murat.local: address, host name, MAC (locally administered, never a real vendor's), alive.</summary>
    private static readonly (string Ip, string Name, string Mac)[] Hosts =
    [
        ("10.20.0.1", "gw01.murat.local", "02-4D-55-00-00-01"),
        ("10.20.0.2", "dns01.murat.local", "02-4D-55-00-00-02"),
        ("10.20.0.3", "dns02.murat.local", "02-4D-55-00-00-03"),
        ("10.20.0.5", "dc01.murat.local", "02-4D-55-00-00-05"),
        ("10.20.0.10", "server01.murat.local", "02-4D-55-00-00-10"),
        ("10.20.0.11", "server02.murat.local", "02-4D-55-00-00-11"),
        ("10.20.0.12", "sql01.murat.local", "02-4D-55-00-00-12"),
        ("10.20.0.15", "files01.murat.local", "02-4D-55-00-00-15"),
        ("10.20.0.20", "nas01.murat.local", "02-4D-55-00-00-20"),
        ("10.20.0.25", "printer01.murat.local", "02-4D-55-00-00-25"),
        ("10.20.0.30", "ap01.murat.local", "02-4D-55-00-00-30"),
        ("10.20.0.31", "ap02.murat.local", "02-4D-55-00-00-31"),
        ("10.20.0.50", "client01.murat.local", "02-4D-55-00-00-50"),
        ("10.20.0.51", "client02.murat.local", "02-4D-55-00-00-51"),
        ("10.20.0.52", "client03.murat.local", "02-4D-55-00-00-52"),
        ("10.20.0.60", "camera01.murat.local", "02-4D-55-00-00-60"),
    ];

    private sealed class DemoArp : IArpProbe
    {
        public CapabilityStatus Capability => CapabilityStatus.Yes("SendARP is available.");

        public Task<ProbeReply> ArpAsync(IPAddress address, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var h = Hosts.FirstOrDefault(x => x.Ip == address.ToString());
            return Task.FromResult(h.Ip is null ? new ProbeReply(ObservationState.NoResponse) : new ProbeReply(ObservationState.Success, TimeSpan.FromMilliseconds(1), null, PhysicalAddress.Parse(h.Mac)));
        }
    }

    private sealed class DemoKms : IKmsService
    {
        public bool IsSupported => true;

        public Task<KmsDetectionResult> DetectAsync(CancellationToken ct) => Task.FromResult(new KmsDetectionResult(
            KmsDetection.Build(
            [
                new LicenseRecord { Id = "8f2a3c1e-5b6d-4e7f-9a0b-1c2d3e4f5a6b", ApplicationId = Kms.WindowsApplicationId, LicenseFamily = "Professional", ProductKeyChannel = "Retail", LicenseStatus = 1, PartialKey = "3V66T" },
                new LicenseRecord { Id = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d", ApplicationId = Kms.OfficeApplicationId, LicenseFamily = "Office24ProPlus2024VL_KMS_Client_AE", ProductKeyChannel = "Volume:GVLK", LicenseStatus = 1, GraceMinutes = 259_200, PartialKey = "GCVGB", KmsHost = "kms01.murat.local", KmsPort = 1688, UsedHost = "kms01.murat.local", UsedPort = 1688 },
                new LicenseRecord { Id = "2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e", ApplicationId = Kms.OfficeApplicationId, LicenseFamily = "Office24VisioPro2024VL_MAK_AE", ProductKeyChannel = "Volume:MAK", LicenseStatus = 1, PartialKey = "7RT4K" },
            ],
            new WindowsInfo("Professional", "Windows 10 Pro", 26100, "24H2", "Client", "X64"),
            new ClickToRunInfo(["ProPlus2024Volume", "VisioPro2024Volume"], "16.0.17932.20328", "x64"), "kms01.murat.local", 1688, DateTimeOffset.Now),
            "", new ClickToRunInfo(["ProPlus2024Volume", "VisioPro2024Volume", "ProjectPro2024Retail"], "16.0.17932.20328", "x64")));

        public Task<KmsApplyResult> ApplyAsync(KmsRequest request, CancellationToken ct) => Task.FromResult(new KmsApplyResult { Error = "Demo." });

        public Task<KmsEditionResult> ConvertEditionAsync(string targetEdition, string key, CancellationToken ct) => Task.FromResult(new KmsEditionResult(null, "Demo."));
    }

    private sealed class DemoGroupPolicy : IGroupPolicyService
    {
        private static string Demo(string xml) => xml.Replace("contoso.test", "murat.local", StringComparison.Ordinal).Replace("CONTOSO", "MURAT", StringComparison.Ordinal)
            .Replace("PC01", "CLIENT01", StringComparison.Ordinal).Replace("alice", "demo.user", StringComparison.Ordinal).Replace("Contoso", "Murat", StringComparison.Ordinal);

        public bool IsSupported => true;

        public Task<GpoResult> CollectAsync(CancellationToken ct) => Task.FromResult(new GpoResult(
            GroupPolicy.Combine(DateTimeOffset.Now, GroupPolicy.Parse(Demo(GroupPolicyParserTests.Computer)), GroupPolicy.Parse(Demo(GroupPolicyParserTests.User))), ""));

        public Task<string?> ExportNativeAsync(bool html, string path, CancellationToken ct) => Task.FromResult<string?>("Demo.");
    }

    private static ServiceProvider DemoServices(string dir)
    {
        // Windows-style hosts answer with TTL 128, the others with 64, so the device types differ as on a real network
        string[] windows = ["dc01", "server01", "server02", "sql01", "files01", "client01", "client02", "client03"];
        var icmp = new FakeIcmp
        {
            Override = a => Hosts.FirstOrDefault(h => h.Ip == a.ToString()) is { Ip: not null } h
                ? new ProbeReply(ObservationState.Success, TimeSpan.FromMilliseconds(1 + (a.GetAddressBytes()[3] % 4)), windows.Any(w => h.Name.StartsWith(w + ".", StringComparison.Ordinal)) ? 128 : 64)
                : null,
        };
        var dns = new FakeDns();
        foreach (var h in Hosts)
        {
            icmp.Alive.Add(h.Ip);
            dns.Names[h.Ip] = h.Name;
        }

        var adapter = new NetworkAdapterInfo("demo", "Ethernet", "Demo Ethernet Adapter", "Ethernet", "02-4D-55-00-00-99", [new AdapterAddress(IPAddress.Parse("10.20.0.99"), 24)], [IPAddress.Parse("10.20.0.1")], 1_000_000_000);
        return new ServiceCollection().AddLogging(b => b.SetMinimumLevel(LogLevel.Warning)).AddIPMaster(dir)
            .AddSingleton(new ScanProbes(icmp, new DemoArp(), dns))
            .AddSingleton<INetworkAdapterProvider>(new FakeAdapters(adapter))
            .AddSingleton<IPMaster.Core.Wifi.IWifiProvider>(new SyntheticWifi())
            .AddSingleton<IKmsService>(new DemoKms())
            .AddSingleton<IGroupPolicyService>(new DemoGroupPolicy())
            .AddSingleton<IWinGetService>(new FakeWinGet())
            .AddSingleton<MainWindowViewModel>()
            .BuildServiceProvider();
    }

    /// <summary>
    /// SYNTHETIC path to a branch office: a rate-limited ISP core router, two load-balanced routers and one route change, loaded
    /// as a saved session (nothing is probed and the host names come from a demo resolver).
    /// </summary>
    private static PathMonitorWindow DemoPathMonitor(MainWindowViewModel vm, ServiceProvider sp, string dir)
    {
        var dns = new FakeDns();
        foreach (var (ip, name) in new[]
                 {
                     ("10.20.0.1", "gw01.murat.local"), ("100.64.12.1", "cpe.isp.example"), ("192.0.2.17", "core1.isp.example"), ("198.51.100.33", "edge-a.isp.example"),
                     ("198.51.100.34", "edge-b.isp.example"), ("203.0.113.5", "transit1.isp.example"), ("203.0.113.9", "transit2.isp.example"),
                     ("172.16.40.1", "rtr-branch01.murat.local"), ("172.16.40.10", "branch01.murat.local"),
                 })
        {
            dns.Names[ip] = name;
        }

        var dest = IPAddress.Parse("172.16.40.10");
        var monitor = new PathMonitor("branch01.murat.local", dest);
        var rnd = new Random(7);
        var start = DateTimeOffset.Now.AddMinutes(-20);
        for (var r = 0; r < 600; r++)
        {
            string[] route = ["10.20.0.1", "100.64.12.1", "192.0.2.17", r % 2 == 0 ? "198.51.100.33" : "198.51.100.34", r < 420 ? "203.0.113.5" : "203.0.113.9", "172.16.40.1", "172.16.40.10"];
            var busy = r is > 250 and < 280 ? 25 : 0; // a short congestion period
            var hops = route.Select((ip, i) =>
            {
                var ttl = i + 1;
                var lost = (ttl == 3 && rnd.NextDouble() < 0.3) || (ttl == route.Length && rnd.NextDouble() < 0.005);
                return lost
                    ? new HopProbe(ttl, null, null, HopStatus.NoReply)
                    : new HopProbe(ttl, IPAddress.Parse(ip), 0.6 + ttl * 3.1 + (ttl >= 4 ? busy * rnd.NextDouble() : 0) + rnd.NextDouble() * 1.5,
                        ttl == route.Length ? HopStatus.Destination : HopStatus.TimeExceeded);
            }).ToList();
            monitor.Add(new PathRound(start.AddSeconds(r * 2), hops, hops[^1] with { Ttl = 0 }));
        }

        var w = new PathMonitorWindow(vm, sp.GetRequiredService<IPathProber>(), dns, dir, null) { Width = 1240, Height = 840 };
        w.ShowSnapshot(monitor.Snapshot());
        return w;
    }

    private static IPMaster.Core.Notifications.NotificationSettings DemoNotifications()
    {
        var ntfy = new IPMaster.Core.Notifications.NotificationProfile { Name = "ntfy-ops", Kind = IPMaster.Core.Notifications.NotificationProviderKind.Ntfy, Url = "https://ntfy.murat.local", Topic = "ipmaster-ops" };
        var hook = new IPMaster.Core.Notifications.NotificationProfile { Name = "ops-webhook", Kind = IPMaster.Core.Notifications.NotificationProviderKind.Webhook, Url = "https://hooks.murat.local/ipmaster" };
        return new()
        {
            Enabled = true,
            Profiles = [ntfy, hook],
            Rules =
            [
                new() { Name = "Servers down", EventTypes = [IPMaster.Core.Notifications.NotificationCatalog.HostDown], MinSeverity = IPMaster.Core.Notifications.NotificationSeverity.Error, ProfileIds = [ntfy.Id, hook.Id] },
                new() { Name = "New devices", EventTypes = [IPMaster.Core.Notifications.NotificationCatalog.DeviceJoined], MinSeverity = IPMaster.Core.Notifications.NotificationSeverity.Information, ProfileIds = [ntfy.Id] },
            ],
        };
    }

    /// <summary>Empty host and server fields get murat.local values (never password fields), as an administrator would type them.</summary>
    private static void FillDemoInputs(Window w)
    {
        foreach (var t in w.GetVisualDescendants().OfType<TextBox>())
        {
            var hint = (t.PlaceholderText ?? "").ToLowerInvariant();
            if (!string.IsNullOrEmpty(t.Text) || t.PasswordChar != default || !t.IsEnabled || hint.Contains("password", StringComparison.Ordinal) || hint.Contains("session only", StringComparison.Ordinal)) continue;
            t.Text = hint switch
            {
                _ when hint.Contains("domain controller", StringComparison.Ordinal) => "dc01.murat.local",
                _ when hint.Contains("mail.example", StringComparison.Ordinal) => "mail.murat.local",
                _ when hint.Contains("kms.example", StringComparison.Ordinal) => "kms01.murat.local",
                _ when hint.Contains("devices: 10.0.0.1", StringComparison.Ordinal) => "10.20.0.1, 10.20.0.30",
                _ when hint.Contains("https://host", StringComparison.Ordinal) => "https://server01.murat.local/api/health",
                _ when hint.Contains("host", StringComparison.Ordinal) || hint.Contains("server", StringComparison.Ordinal) => "server01.murat.local",
                _ => t.Text,
            };
        }
    }

    private static string Slug(string s) => System.Text.RegularExpressions.Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    [Fact]
    public Task Renders_the_website_gallery_with_demo_data() => HeadlessUi.RunAsync(async () =>
    {
        if (Environment.GetEnvironmentVariable("IPMASTER_WEBSITE_GALLERY") is not { Length: > 0 } outDir)
        {
            Assert.Skip("Set IPMASTER_WEBSITE_GALLERY to render the website gallery.");
            return;
        }

        DnsClient.SystemServersOverride = () => [IPAddress.Parse("10.20.0.2"), IPAddress.Parse("10.20.0.3")]; // dns01/dns02, never this computer's resolvers
        try
        {
            await RenderAsync(outDir);
        }
        finally
        {
            // a failure must not leave the demo resolvers or the dark theme to the tests that follow
            DnsClient.SystemServersOverride = null;
            HeadlessUi.SetTheme(ThemeVariant.Default);
        }
    });

    /// <summary>
    /// The website's WebP version of every PNG in a folder: name-720.webp (lossy, 720 px wide) for the gallery grid and small
    /// screens (srcset). Full-size images stay PNG: lossless WebP of these flat UI renders was about twice the PNG size.
    /// Set IPMASTER_WEBSITE_WEBP to a folder.
    /// </summary>
    [Fact]
    public void Writes_webp_versions_of_the_website_screenshots()
    {
        if (Environment.GetEnvironmentVariable("IPMASTER_WEBSITE_WEBP") is not { Length: > 0 } folders)
        {
            Assert.Skip("Set IPMASTER_WEBSITE_WEBP to one or more folders (separated by ;) of website screenshots.");
            return;
        }

        foreach (var dir in folders.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            WriteWebp(dir);
        }
    }

    internal static void WriteWebp(string dir)
    {
        foreach (var png in Directory.GetFiles(dir, "*.png"))
        {
            using var bitmap = SkiaSharp.SKBitmap.Decode(png) ?? throw new InvalidDataException(png);
            var stem = Path.Combine(dir, Path.GetFileNameWithoutExtension(png));
            var width = Math.Min(720, bitmap.Width);
            var height = (int)Math.Round(bitmap.Height * (width / (double)bitmap.Width));
            using var small = bitmap.Resize(new SkiaSharp.SKImageInfo(width, height), new SkiaSharp.SKSamplingOptions(SkiaSharp.SKCubicResampler.Mitchell));
            using var smallImage = SkiaSharp.SKImage.FromBitmap(small);
            using var thumb = smallImage.Encode(SkiaSharp.SKEncodedImageFormat.Webp, 82);
            File.WriteAllBytes(stem + "-720.webp", thumb.ToArray());
        }
    }

    private static async Task RenderAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var dir = Directory.CreateTempSubdirectory("ipm-gallery-").FullName;
        await new SettingsStore(dir).SaveAsync(new AppSettings
        {
            Ranges = [new RangeEntry { Target = "10.20.0.1-10.20.0.64", Comment = "murat.local servers and clients" }],
            Scan = new ScanSettings { PingTimeoutMs = 60, PingAttempts = 1, ResolveHostNames = true },
            Wol = new IPMaster.Core.Management.WolSettings
            {
                Targets =
                [
                    new() { Mac = "02-4D-55-00-00-50", Destination = "10.20.0.255", HostName = "client01.murat.local", FriendlyName = "Reception PC" },
                    new() { Mac = "02-4D-55-00-00-51", Destination = "10.20.0.255", HostName = "client02.murat.local", FriendlyName = "Finance PC" },
                    new() { Mac = "02-4D-55-00-00-10", Destination = "10.20.0.255", HostName = "server01.murat.local", FriendlyName = "Application server" },
                ],
            },
            Credentials =
            [
                new() { UserName = @"MURAT\svc-inventory", Comment = "WMI inventory (demo)", Tag = "wmi" },
                new() { UserName = "admin@murat.local", Comment = "SSH to Linux hosts (demo)", Tag = "ssh" },
                new() { UserName = "snmp-reader", Comment = "SNMPv3 read-only (demo)", Tag = "snmp" },
            ],
            Tools = new ToolSettings
            {
                KmsProfiles = [new KmsProfile { Name = "Head office", Server = "kms01.murat.local", Port = 1688, Description = "murat.local KMS host" }],
                SmtpProfiles = [new SmtpProfile { Name = "murat.local relay", Server = "mail.murat.local", Port = 587 }],
            },
            Notifications = DemoNotifications(),
        });
        await using var sp = DemoServices(dir);
        var vm = sp.GetRequiredService<MainWindowViewModel>();
        HeadlessUi.SetTheme(ThemeVariant.Dark);
        var shots = new List<Shot>();

        void Capture(Window w, string title, string category, double width = 0, double height = 0)
        {
            if (width > 0) w.Width = width;
            if (height > 0) w.Height = height;
            w.Show();
            for (var i = 0; i < 6; i++) UiDesignSystemTests.Dispatch();
            var file = Slug(title) + ".png";
            var frame = w.CaptureRenderedFrame();
#pragma warning disable CS0618 // a plain PNG is all the website needs
            frame?.Save(Path.Combine(outDir, file));
#pragma warning restore CS0618
            if (frame is not null) shots.Add(new Shot(title, category, file, frame.PixelSize.Width, frame.PixelSize.Height));
        }

        async Task Settle(Window w, int rounds = 40)
        {
            for (var i = 0; i < rounds; i++)
            {
                UiDesignSystemTests.Dispatch();
                await Task.Delay(25);
            }
        }

        // ---- main window: a finished scan of murat.local ----
        var main = new MainWindow { DataContext = vm, Width = 1440, Height = 860 };
        main.Show();
        await vm.StartStopCommand.ExecuteAsync(null);
        for (var i = 0; i < 400 && vm.IsScanning; i++)
        {
            UiDesignSystemTests.Dispatch();
            await Task.Delay(25);
        }

        await Settle(main);
        Capture(main, "Scan results", "Scanning");

        // ---- every tool window, opened as the Tools menu opens it ----
        foreach (var entry in MainWindow.ToolEntries)
        {
            var title = entry.Header.Replace("_", "", StringComparison.Ordinal).TrimEnd('…');
            if (title.StartsWith("iPerf", StringComparison.Ordinal)) continue; // no iperf on the rendering machine: the site keeps its recorded throughput shot
            var w = title.StartsWith("SMTP", StringComparison.Ordinal)
                ? new SmtpToolsWindow(vm, testerVm: new SmtpTesterViewModel(vm, sp.GetRequiredService<ISmtpTester>()) { DefaultEhlo = "client01.murat.local" })
                : title.StartsWith("Network Path", StringComparison.Ordinal) ? DemoPathMonitor(vm, sp, dir)
                : entry.Open(main, vm);
            if (w is KmsManagerWindow kms) kms.ComputerName = "CLIENT01"; // before Show: the report never names this computer
            w.Show();
            await Settle(w);
            FillDemoInputs(w);
            Capture(w, title, entry.Category);
            if (w is SmtpToolsWindow smtp)
            {
                // the capture tab with synthetic messages added straight to its store: no server is started for the picture
                var capture = smtp.Capture.ViewModel;
                foreach (var (from, to, subject, attach, minutes) in new[]
                         {
                             ("Build server <ci@murat.local>", "dev-team@murat.local", "Nightly build 2026.12.13 passed", 0, 42),
                             ("Helpdesk <helpdesk@murat.local>", "murat@murat.local", "Ticket #4182: printer on floor 2", 1, 17),
                             ("Monitoring <alerts@murat.local>", "noc@murat.local", "Disk space warning on fs01", 0, 5),
                         })
                {
                    var b = new MimeKit.BodyBuilder { TextBody = $"{subject}\n\nSynthetic demo message for the IPMaster website.", HtmlBody = $"<p><b>{subject}</b></p><p>Synthetic demo message.</p>" };
                    if (attach > 0) b.Attachments.Add("printer-log.txt", System.Text.Encoding.ASCII.GetBytes("demo"));
                    var m = new MimeKit.MimeMessage { Subject = subject, Body = b.ToMessageBody() };
                    m.From.Add(MimeKit.MailboxAddress.Parse(from));
                    m.To.Add(MimeKit.MailboxAddress.Parse(to));
                    using var ms = new MemoryStream();
                    m.WriteTo(ms);
                    capture.Store.Add(ms.ToArray(), m.From.Mailboxes.First().Address, [to], "192.0.2.25:51544", false, "", DateTimeOffset.Now.AddMinutes(-minutes));
                }

                smtp.Tabs.SelectedIndex = SmtpToolsWindow.CaptureTab;
                await Settle(w);
                capture.Selected = capture.Messages[1];
                await Settle(w);
                Capture(w, "SMTP Tools - Server & mail capture", entry.Category);
            }

            if (w is PathMonitorWindow path)
            {
                path.Tabs.SelectedIndex = 1; // the main capture is the trace (hops over the timelines); this one the route changes and alerts
                path.Refresh();
                await Settle(w);
                path.EpochGrid.SelectedIndex = 0; // the current route: its hops fill the list beside it
                await Settle(w);
                Capture(w, "Network Path & MTU Monitor - Route changes", entry.Category);
            }

            if (w is KmsManagerWindow)
            {
                var detected = await sp.GetRequiredService<IKmsService>().DetectAsync(CancellationToken.None);
                var conversion = new KmsConversionWindow(KmsConversion.Options(detected.Products, detected.ClickToRun, false), true);
                conversion.List.SelectedIndex = 0;
                Capture(conversion, "KMS License Conversion", entry.Category);
                conversion.Close();
            }

            w.Close();
        }

        // ---- windows outside the Tools menu ----
        // External Tools Manager on a scripted machine under a folder that names no user (ToolsLab: nothing is run or installed)
        var labRoot = Path.Combine(OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) : Path.GetTempPath(), "IPMaster-demo-" + Guid.NewGuid().ToString("N")[..8]);
        using var lab = new ToolsLab(labRoot);
        lab.PathDirs.Add(Path.GetDirectoryName(lab.File(@"Program Files\Nmap\nmap.exe", "Nmap version 7.95 ( https://nmap.org )"))!);
        lab.PathDirs.Add(Path.GetDirectoryName(lab.File(@"Program Files\Python313\python.exe", "Python 3.13.5"))!);
        lab.PathDirs.Add(Path.GetDirectoryName(lab.File(@"Tools\iperf3\iperf3.exe", "iperf 3.19.1 (cJSON 1.7.15)"))!);
        lab.File(@"System32\gpresult.exe", null);
        var tools = lab.Vm();
        await tools.CheckAllAsync(null, CancellationToken.None);
        // the Nmap page runs the real provider: point it at a demo path, so it never reports an Nmap installed on this computer
        await vm.SaveQueriesAsync(vm.Settings.Queries with { Nmap = vm.Settings.Queries.Nmap with { ExecutablePath = Path.Combine(labRoot, "Program Files", "Nmap-not-installed", "nmap.exe") } });
        var others = new (string Title, string Category, Func<Window> Open)[]
        {
            ("Options", "Settings", () => new OptionsWindow { DataContext = new OptionsViewModel(vm.SettingsForEditing(), vm.Probes) }),
            ("Device Inventory", "Monitoring", () => new InventoryWindow(vm)),
            ("Compare Columns", "Scanning", () => new CompareWindow(IPMaster.Core.Results.ColumnCatalog.All, vm.Format)),
            ("Credential Manager", "Remote Management", () => CredentialManagerWindow.Create(vm)), // Options since D-147; same picture and file
            ("Remote Query Manager: SNMP", "Remote Management", () => new QueryManagerWindow(vm, IPMaster.Core.Queries.QueryKind.Snmp)),
            ("Remote Query Manager: Scripting", "Remote Management", () => new QueryManagerWindow(vm, IPMaster.Core.Queries.QueryKind.Script)),
            ("Remote Query Manager: Nmap", "Remote Management", () => new QueryManagerWindow(vm, IPMaster.Core.Queries.QueryKind.Nmap)),
            ("DNS Tools: Bulk Audit", "Network Diagnostics", () => new DnsToolsWindow(tab: DnsToolsWindow.BulkAuditTab)),
            ("DNS Tools: Benchmark", "Network Diagnostics", DnsBenchmarkDemo.Window),
            ("SNMP Tools: Interface Monitor", "Network Services", () => new SnmpToolsWindow(vm, tab: SnmpToolsWindow.InterfaceMonitorTab)),
            ("External Tools Manager", "System Administration", () => new ExternalToolsWindow(tools, checkOnOpen: false)),
            ("WinGet: Install Packages", "System Administration", () => new WinGetInstallWindow(new FakeWinGet(), new Dictionary<string, string>(), _ => { })),
            ("Notification Center", "Monitoring", () => new NotificationCenterWindow(vm.Notifications, () => vm.Settings, _ => Task.CompletedTask)),
        };
        foreach (var (title, category, open) in others)
        {
            var w = open();
            w.Show();
            await Settle(w, 20);
            FillDemoInputs(w);
            Capture(w, title, category);
            w.Close();
        }

        main.Close();
        await File.WriteAllTextAsync(Path.Combine(outDir, "gallery.json"), JsonSerializer.Serialize(shots, Json));
        WriteWebp(outDir);
        Assert.True(shots.Count > 20, $"only {shots.Count} windows rendered");
    }
}
