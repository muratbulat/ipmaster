using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using IPMaster.Core.Configuration;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;
using IPMaster.Desktop.Views;
using IPMaster.Infrastructure.Configuration;
using IPMaster.Infrastructure.Queries;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Tests;

/// <summary>WinGet stand-in for the External Tools Manager: catalog hits, list read-back and installs; never runs anything.</summary>
internal sealed class ToolsWinGet : IWinGetService
{
    public bool Available = true;
    public readonly Dictionary<string, string> Listed = new(StringComparer.OrdinalIgnoreCase);
    public readonly Dictionary<string, int> ExitCodes = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Installed = [];
    public readonly List<bool> Agreements = [];
    public Action<string>? OnInstall;

    public List<WinGetSearchHit> Hits { get; } =
        [new("Nmap", "Insecure.Nmap", "7.80", "", "winget"), new("Python 3.14", "Python.Python.3.14", "3.14.10", "", "winget"), new("Nmap (store)", "Insecure.Nmap", "1.0", "", "msstore")];

    public bool IsSupported => true;

    public bool InstallerRunning { get; set; }

    public Task<WinGetInfo> DetectAsync(CancellationToken ct) => Task.FromResult(Available ? new WinGetInfo(true, "v1.29.380", "") : new WinGetInfo(false, "", "winget.exe was not found."));

    public Task<WinGetInventory> ListAsync(CancellationToken ct) => Task.FromResult(new WinGetInventory([], ""));

    public Task<int?> UpgradeAsync(WinGetPackage package, bool acceptAgreements, Action<string> progress, CancellationToken ct) => throw new InvalidOperationException("not used");

    /// <summary>Like <see cref="WinGetService.OtherInstallerRunning"/>: an install is refused while the other installer is busy.</summary>
    public Func<bool>? OtherInstallerRunning { get; set; }

    public Task<int?> InstallAsync(WinGetSearchHit hit, bool acceptAgreements, Action<string> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (OtherInstallerRunning?.Invoke() == true) throw new InvalidOperationException(WinGet.StillRunning);
        Installed.Add($"{hit.Id}|{hit.Source}");
        Agreements.Add(acceptAgreements);
        progress("Starting package install...");
        var code = ExitCodes.GetValueOrDefault(hit.Id);
        if (code == 0) OnInstall?.Invoke(hit.Id);
        return Task.FromResult<int?>(code);
    }

    public Task<WinGetSearchResult> SearchAsync(string query, CancellationToken ct) => Task.FromResult(new WinGetSearchResult([.. Hits.Where(h => h.Id.Contains(query, StringComparison.OrdinalIgnoreCase))], ""));

    public Task<WinGetPackage?> ReadBackAsync(WinGetPackage package, CancellationToken ct) =>
        Task.FromResult(Listed.TryGetValue(package.Id, out var v) ? new WinGetPackage { Id = package.Id, Name = package.Id, InstalledVersion = v, Source = "winget" } : null);
}

/// <summary>iPerf probe stand-in: what each path answers to <c>-v</c>.</summary>
internal sealed class PathIperf : IIperfService
{
    public readonly Dictionary<string, IperfEngine> Engines = new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<IperfEngine>> DetectAsync(IEnumerable<string> configuredPaths, CancellationToken ct) => Task.FromResult<IReadOnlyList<IperfEngine>>([.. Engines.Values]);

    public Task<IperfEngine?> ProbeAsync(string path, CancellationToken ct) => Task.FromResult(Engines.GetValueOrDefault(path));

    public IIperfProcess Start(IperfEngine engine, IReadOnlyList<string> arguments, Action<string> stdout, Action<string> stderr) => throw new InvalidOperationException("not used");
}

/// <summary>A scratch machine: real (empty) files in a temporary folder, version checks answered from a table, no processes.</summary>
internal sealed class ToolsLab : IDisposable
{
    public readonly string Root;

    /// <summary>A lab in <paramref name="root"/> (created here; an existing folder is refused, so Dispose never deletes data it did not create).</summary>
    public ToolsLab(string? root = null)
    {
        if (root is not null && Directory.Exists(root)) throw new ArgumentException($"The lab folder already exists: {root}", nameof(root));
        Root = root is null ? Directory.CreateTempSubdirectory("ipm-tools-").FullName : Directory.CreateDirectory(root).FullName;
    }
    public readonly Dictionary<string, string?> Answers = new(StringComparer.OrdinalIgnoreCase); // null = timeout
    public readonly List<string> Ran = [];
    public readonly List<string> PathDirs = [];
    public readonly List<string> SavedPathDirs = [];
    public readonly Dictionary<ExternalToolId, List<string>> Known = [];
    public NpcapInfo Npcap = new(false, false, false, false, "", false, 0, "wpcap.dll not found");
    public bool Windows = true;
    public bool Elevated;
    public readonly ToolsWinGet WinGet = new();
    public readonly PathIperf Iperf = new();
    public AppSettings Settings = new();

    /// <summary>Fixture downloads: URL → bytes served; the pinned record (same version, fixture size and SHA-256) per tool.</summary>
    public readonly Dictionary<string, byte[]> Served = [];
    public readonly Dictionary<ExternalToolId, ExternalDownload> Pinned = [];
    public readonly List<string> Downloads = [];

    /// <summary>Official installers "run" here: recorded, never executed; the exit code and an optional effect are scripted.</summary>
    public readonly List<string> Installers = [];
    public int InstallerExit;
    public Action<string>? OnInstaller;

    /// <summary>When set, the "installer" runs until this completes (a slow installer).</summary>
    public TaskCompletionSource<int>? Pending;

    public TimeSpan InstallerWait = TimeSpan.FromMinutes(60);

    /// <summary>When set, the fixture download fails this way (for example, an HTTP timeout).</summary>
    public Exception? DownloadFault;

    public string Managed => Path.Combine(Root, "managed");

    /// <summary>Serves fixture bytes for the tool's real download URL and pins their SHA-256 (as the catalog pins the real file's).</summary>
    public byte[] Serve(ExternalToolId id)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("fixture download for " + id);
        var real = ExternalTools.Get(id).Download!;
        Pinned[id] = real with { Size = bytes.Length, Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) };
        Served[real.Url] = bytes;
        return bytes;
    }

    public VerifiedDownloader Downloader => new((uri, _) =>
    {
        Downloads.Add(uri.ToString());
        if (DownloadFault is not null) throw DownloadFault;
        return Served.TryGetValue(uri.ToString(), out var b) ? Task.FromResult<Stream>(new MemoryStream(b)) : throw new HttpRequestException("404 (fixture)");
    });

    public string File(string relative, string? answer)
    {
        var path = Path.Combine(Root, relative.Replace('\\', Path.DirectorySeparatorChar)); // the same layout on Linux CI
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, "");
        Answers[path] = answer;
        return path;
    }

    public ExternalToolEnvironment Env => new()
    {
        IsWindows = Windows,
        ProcessPath = () => PathDirs,
        SavedPath = () => SavedPathDirs,
        KnownLocations = id => Known.GetValueOrDefault(id) ?? [],
        Run = (path, args, _) =>
        {
            Ran.Add(Path.GetFileName(path) + " " + string.Join(' ', args));
            return Task.FromResult(Answers.TryGetValue(path, out var a) && a is not null ? new ProcessResult(0, a, "", false) : null);
        },
        FileExists = System.IO.File.Exists,
        FileVersion = _ => "10.0.26100.1",
        SystemDirectory = Path.Combine(Root, "System32"),
        Npcap = () => Npcap,
        IsElevated = () => Elevated,
        ScriptHostDisabled = () => false,
        ManagedDirectory = Managed,
        PinnedDownload = id => Pinned.GetValueOrDefault(id) ?? ExternalTools.Get(id).Download,
        RunInstaller = file =>
        {
            Installers.Add(Path.GetFileName(file));
            if (InstallerExit == 0) OnInstaller?.Invoke(file);
            return Pending?.Task ?? Task.FromResult(InstallerExit);
        },
        InstallerWait = InstallerWait,
    };

    public ExternalToolDetector Detector => new(Iperf, WinGet, Env);

    public ExternalToolInstaller Installer => new(WinGet, Env, Downloader);

    public Task<ExternalToolState> DetectAsync(ExternalToolId id) => Detector.DetectAsync(id, Settings, TestContext.Current.CancellationToken);

    public ExternalToolsViewModel Vm() => new(Detector, Installer, () => Settings, change =>
    {
        Settings = change(Settings);
        return Task.CompletedTask;
    });

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

public class ExternalToolsCatalogTests
{
    [Fact]
    public void Versions_identify_the_tool_from_its_output_not_its_name()
    {
        Assert.Equal("7.95", ExternalTools.ParseVersion(ExternalToolId.Nmap, "Nmap version 7.95 ( https://nmap.org )\nPlatform: x86_64")!.Version);
        Assert.Null(ExternalTools.ParseVersion(ExternalToolId.Nmap, "hello"));
        Assert.True(ExternalTools.ParseVersion(ExternalToolId.Python, "Python 3.14.1")!.Compatible);
        var two = ExternalTools.ParseVersion(ExternalToolId.Python, "Python 2.7.18")!;
        Assert.False(two.Compatible);
        Assert.Contains("Python 3", two.Note, StringComparison.Ordinal);
        Assert.Null(ExternalTools.ParseVersion(ExternalToolId.Python, "Python was not found; run without arguments to install from the Microsoft Store"));
        Assert.True(ExternalTools.ParseVersion(ExternalToolId.Iperf3, "iperf 3.17.1 (cJSON 1.7.15)")!.Compatible);
        Assert.False(ExternalTools.ParseVersion(ExternalToolId.Iperf3, "iperf version 2.2.1 (22 Oct 2024) win64")!.Compatible); // iperf2 is not iperf3
        Assert.True(ExternalTools.ParseVersion(ExternalToolId.Iperf2, "iperf version 2.2.1 (22 Oct 2024) win64")!.Compatible);
        Assert.Equal("7.5.1", ExternalTools.ParseVersion(ExternalToolId.PowerShell, "PowerShell 7.5.1")!.Version);
        Assert.Equal(["-v"], ExternalTools.VersionArguments(ExternalToolId.Iperf2));
        Assert.Equal(["--version"], ExternalTools.VersionArguments(ExternalToolId.Python)); // never a script
        Assert.True(ExternalTools.IsStoreAlias(@"C:\Users\u\AppData\Local\Microsoft\WindowsApps\python.exe"));
    }

    [Fact]
    public void Catalog_lists_only_real_dependencies_with_https_official_pages_and_verified_winget_ids()
    {
        Assert.All(ExternalTools.Catalog, t => Assert.StartsWith("https://", t.Website, StringComparison.Ordinal));
        Assert.Equal(["Insecure.Nmap", "Python.Python.3.14"], ExternalTools.Catalog.Where(t => t.WinGetId is not null).Select(t => t.WinGetId));
        Assert.Equal(ExternalToolRoute.Manual, ExternalTools.Get(ExternalToolId.Npcap).Route(windows: true)); // licence: never automatic
        Assert.Equal(ExternalToolRoute.Manual, ExternalTools.Get(ExternalToolId.Iperf3).Route(windows: true)); // no supported Windows build
        Assert.Equal(ExternalToolRoute.Download, ExternalTools.Get(ExternalToolId.Iperf2).Route(windows: true)); // official SourceForge build, D-118
        Assert.Equal(ExternalToolRoute.Download, ExternalTools.Get(ExternalToolId.Nmap).Route(windows: true)); // WinGet's 7.80 is not chosen
        Assert.Equal(ExternalToolRoute.WinGet, ExternalTools.Get(ExternalToolId.Python).Route(windows: true));
        Assert.Equal(ExternalToolRoute.Builtin, ExternalTools.Get(ExternalToolId.GpResult).Route(windows: true));
        Assert.Equal(ExternalToolRoute.Manual, ExternalTools.Get(ExternalToolId.Nmap).Route(windows: false)); // WinGet is Windows only
        Assert.All(ExternalTools.Catalog.Where(t => t.Download is not null), t =>
        {
            Assert.StartsWith("https://", t.Download!.Url, StringComparison.Ordinal);
            Assert.Matches("^[0-9A-F]{64}$", t.Download.Sha256);
            Assert.True(t.Download.Size > 0);
        });
        Assert.Null(ExternalTools.Get(ExternalToolId.Iperf3).Download); // no unofficial Windows builds
        Assert.Null(ExternalTools.Get(ExternalToolId.Npcap).Download); // licence: never downloaded or installed by IPMaster
        Assert.DoesNotContain(ExternalTools.Catalog, t => t.Name.Contains("ncat", StringComparison.OrdinalIgnoreCase)); // not used by IPMaster
    }

    [Fact]
    public async Task Paths_are_saved_where_features_read_them_and_survive_a_reload()
    {
        var s = new AppSettings();
        foreach (var (id, path) in new[] { (ExternalToolId.Nmap, @"D:\n\nmap.exe"), (ExternalToolId.Python, @"D:\p\python.exe"), (ExternalToolId.Iperf3, @"D:\i\iperf3.exe"), (ExternalToolId.Iperf2, @"D:\i\iperf.exe") })
        {
            s = ExternalTools.WithPath(s, id, " " + path + " ");
            Assert.Equal(path, ExternalTools.ConfiguredPath(s, id));
        }

        Assert.Equal(@"D:\n\nmap.exe", s.Queries.Nmap.ExecutablePath);
        Assert.Equal(@"D:\p\python.exe", s.Queries.PythonPath);
        Assert.Equal(@"D:\i\iperf3.exe", s.Tools.IperfExecutable);
        Assert.Same(s, ExternalTools.WithPath(s, ExternalToolId.Npcap, "x")); // no path setting
        var store = new SettingsStore(Directory.CreateTempSubdirectory("ipm-cfg-").FullName);
        await store.SaveAsync(s, TestContext.Current.CancellationToken);
        var loaded = store.Load().Settings;
        Assert.Equal(@"D:\i\iperf.exe", loaded.Tools.Iperf2Executable);
        await File.WriteAllTextAsync(store.FilePath, """{ "schemaVersion": 1, "tools": { "iperfExecutable": "C:\\old\\iperf.exe" } }""", TestContext.Current.CancellationToken);
        var old = store.Load().Settings; // a file from before D-117
        Assert.Equal(@"C:\old\iperf.exe", old.Tools.IperfExecutable);
        Assert.Equal("", old.Tools.Iperf2Executable);
    }

    [Fact]
    public void Install_exit_codes_give_actionable_messages()
    {
        Assert.True(ExternalTools.InterpretInstall(0).Finished);
        Assert.False(ExternalTools.InterpretInstall(null).Finished);
        Assert.Contains("not stopped", ExternalTools.InterpretInstall(null).Message, StringComparison.Ordinal);
        Assert.True(ExternalTools.InterpretInstall(unchecked((int)0x8A150109)).RestartRequired);
        Assert.Contains("declined", ExternalTools.InterpretInstall(unchecked((int)0x8A15010C)).Message, StringComparison.Ordinal);
        Assert.Contains("Administrator approval", ExternalTools.InterpretInstall(unchecked((int)0x8A150019)).Message, StringComparison.Ordinal);
        Assert.Contains("agreement", ExternalTools.InterpretInstall(unchecked((int)0x8A150041)).Message, StringComparison.Ordinal);
        Assert.Contains("SHA-256", ExternalTools.InterpretInstall(unchecked((int)0x8A150011)).Message, StringComparison.Ordinal);
        Assert.StartsWith("Connection failed.", ExternalTools.InterpretInstall(unchecked((int)0x8A150107)).Message, StringComparison.Ordinal);
    }

    private static ExternalToolState S(ExternalToolId id, ExternalToolStatus status) => new(ExternalTools.Get(id), status, "");

    [Fact]
    public void Install_missing_plan_skips_working_tools_and_keeps_licence_restricted_ones_manual()
    {
        var plan = ExternalTools.PlanInstallMissing([S(ExternalToolId.Nmap, ExternalToolStatus.NotInstalled), S(ExternalToolId.Python, ExternalToolStatus.Ready),
            S(ExternalToolId.Npcap, ExternalToolStatus.NotInstalled), S(ExternalToolId.Iperf3, ExternalToolStatus.NotInstalled), S(ExternalToolId.GpResult, ExternalToolStatus.NotInstalled),
            S(ExternalToolId.Iperf2, ExternalToolStatus.NotConfigured), S(ExternalToolId.ScriptHost, ExternalToolStatus.DetectionFailed)], windows: true, wingetAvailable: true);
        var by = plan.ToDictionary(p => p.Tool.Spec.Id);
        Assert.Equal(ExternalPlanAction.Install, by[ExternalToolId.Nmap].Action);
        Assert.True(by[ExternalToolId.Nmap].NeedsAdmin);
        Assert.Equal(ExternalPlanAction.Skip, by[ExternalToolId.Python].Action);
        Assert.Equal(ExternalPlanAction.Manual, by[ExternalToolId.Npcap].Action);
        Assert.Equal(ExternalPlanAction.Skip, by[ExternalToolId.Iperf3].Action); // optional on Windows: iperf2 covers it
        Assert.Contains("ESnet", by[ExternalToolId.Iperf3].Reason, StringComparison.Ordinal);
        Assert.Equal(ExternalPlanAction.Manual, by[ExternalToolId.GpResult].Action);
        Assert.Equal(ExternalPlanAction.Skip, by[ExternalToolId.Iperf2].Action); // installed: save the path, do not reinstall
        Assert.Equal(ExternalPlanAction.Manual, by[ExternalToolId.ScriptHost].Action);

        var noWinGet = ExternalTools.PlanInstallMissing([S(ExternalToolId.Python, ExternalToolStatus.Incompatible)], windows: true, wingetAvailable: false);
        Assert.Equal(ExternalPlanAction.Unavailable, noWinGet[0].Action);
        var linux = ExternalTools.PlanInstallMissing([S(ExternalToolId.Nmap, ExternalToolStatus.NotInstalled)], windows: false, wingetAvailable: false);
        Assert.Equal(ExternalPlanAction.Manual, linux[0].Action);
    }

    [Fact]
    public async Task Queue_runs_in_order_continues_after_a_failure_and_stops_before_the_next_item_when_cancelled()
    {
        var plan = new[]
        {
            new ExternalPlanItem(S(ExternalToolId.Nmap, ExternalToolStatus.NotInstalled), ExternalPlanAction.Install, ""),
            new ExternalPlanItem(S(ExternalToolId.Npcap, ExternalToolStatus.NotInstalled), ExternalPlanAction.Manual, "manual"),
            new ExternalPlanItem(S(ExternalToolId.Python, ExternalToolStatus.NotInstalled), ExternalPlanAction.Install, ""),
        };
        var log = new List<string>();
        var order = new List<ExternalToolId>();
        var summary = await ExternalTools.RunQueueAsync(plan, (i, _) =>
        {
            order.Add(i.Tool.Spec.Id);
            return Task.FromResult(i.Tool.Spec.Id == ExternalToolId.Python ? (true, "ok") : (false, "failed"));
        }, (i, s, _) => log.Add($"{i}:{s}"), CancellationToken.None);
        Assert.Equal([ExternalToolId.Nmap, ExternalToolId.Python], order);
        Assert.Equal(["0:Pending", "1:Skipped", "2:Pending", "0:Running", "0:Failed", "2:Running", "2:Done"], log);
        Assert.Equal((1, 1, 0, 1, 0), (summary.Installed, summary.Failed, summary.Skipped, summary.Manual, summary.Cancelled));
        Assert.False(summary.Complete);
        Assert.StartsWith("Install Missing is not complete.", summary.Text, StringComparison.Ordinal);

        using var cts = new CancellationTokenSource();
        var started = new List<ExternalToolId>();
        var cancelled = await ExternalTools.RunQueueAsync(plan, (i, _) =>
        {
            started.Add(i.Tool.Spec.Id);
            cts.Cancel(); // the user cancels while the first installer runs: it finishes, the next one never starts
            return Task.FromResult((true, "ok"));
        }, (_, _, _) => { }, cts.Token);
        Assert.Equal([ExternalToolId.Nmap], started);
        Assert.Equal((1, 1), (cancelled.Installed, cancelled.Cancelled));
        Assert.False(cancelled.Complete);
    }
}

public class ExternalToolDetectorTests
{
    [Fact]
    public async Task Program_on_path_and_saved_path_are_validated_by_a_version_check()
    {
        using var lab = new ToolsLab();
        var nmap = lab.File(@"bin\nmap.exe", "Nmap version 7.95 ( https://nmap.org )");
        lab.PathDirs.Add(Path.GetDirectoryName(nmap)!);
        var s = await lab.DetectAsync(ExternalToolId.Nmap);
        Assert.Equal((ExternalToolStatus.Ready, "7.95", nmap, "PATH"), (s.Status, s.Version, s.Path, s.Source));
        Assert.Contains("nmap.exe --version", lab.Ran);

        var other = lab.File(@"tools\nmap\nmap.exe", "Nmap version 7.97 ( https://nmap.org )");
        lab.Settings = ExternalTools.WithPath(lab.Settings, ExternalToolId.Nmap, other);
        s = await lab.DetectAsync(ExternalToolId.Nmap);
        Assert.Equal((ExternalToolStatus.Ready, "7.97", "Saved path"), (s.Status, s.Version, s.Source));
    }

    [Fact]
    public async Task Several_versions_use_the_first_in_detection_order_and_list_the_others()
    {
        using var lab = new ToolsLab();
        var known = lab.File(@"Nmap\nmap.exe", "Nmap version 7.80 ( https://nmap.org )");
        lab.Known[ExternalToolId.Nmap] = [known];
        var onPath = lab.File(@"bin\nmap.exe", "Nmap version 7.95 ( https://nmap.org )");
        lab.PathDirs.Add(Path.GetDirectoryName(onPath)!);
        var s = await lab.DetectAsync(ExternalToolId.Nmap);
        // audit ETM-2: the copy reported is the one Nmap queries run — NmapQueryProvider.Find looks on PATH before known folders
        Assert.Equal((ExternalToolStatus.Ready, "7.95", onPath, "PATH"), (s.Status, s.Version, s.Path, s.Source));
        Assert.Equal([$"7.80 ({known})"], s.Others);
        Assert.Contains("also installed", s.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Python_is_reported_in_the_order_the_script_engine_uses()
    {
        // audit ETM-2: the Python engine takes python3, then python, then py (first PATH hit of each), whatever the folder order
        using var lab = new ToolsLab();
        var python = lab.File(@"a\python.exe", "Python 3.14.10");
        var python3 = lab.File(@"b\python3.exe", "Python 3.11.9");
        lab.PathDirs.Add(Path.GetDirectoryName(python)!);
        lab.PathDirs.Add(Path.GetDirectoryName(python3)!);
        var s = await lab.DetectAsync(ExternalToolId.Python);
        Assert.Equal((ExternalToolStatus.Ready, "3.11.9", python3), (s.Status, s.Version, s.Path));
        Assert.Equal([$"3.14.10 ({python})"], s.Others);
    }

    [Fact]
    public async Task Missing_wrong_executable_timeout_and_vanished_saved_path_each_have_their_status()
    {
        using var lab = new ToolsLab();
        var missing = await lab.DetectAsync(ExternalToolId.Nmap);
        Assert.Equal(ExternalToolStatus.NotInstalled, missing.Status);
        Assert.Contains("nmap-7.993-setup.exe", missing.Reason, StringComparison.Ordinal);
        Assert.Equal("Installation available", missing.StatusText);

        var wrong = lab.File(@"x\nmap.exe", "hello from something else");
        lab.Settings = ExternalTools.WithPath(lab.Settings, ExternalToolId.Nmap, wrong);
        var s = await lab.DetectAsync(ExternalToolId.Nmap);
        Assert.Equal(ExternalToolStatus.Incompatible, s.Status); // named nmap.exe, answered as something else
        Assert.Contains("is not Nmap", s.Reason, StringComparison.Ordinal);

        var slow = lab.File(@"y\nmap.exe", null);
        lab.Settings = ExternalTools.WithPath(lab.Settings, ExternalToolId.Nmap, slow);
        Assert.Equal(ExternalToolStatus.DetectionFailed, (await lab.DetectAsync(ExternalToolId.Nmap)).Status);

        lab.Settings = ExternalTools.WithPath(lab.Settings, ExternalToolId.Nmap, Path.Combine(lab.Root, "gone", "nmap.exe"));
        var gone = await lab.DetectAsync(ExternalToolId.Nmap);
        Assert.Equal(ExternalToolStatus.NotConfigured, gone.Status);
        Assert.Contains("no longer exists", gone.Reason, StringComparison.Ordinal);

        lab.Settings = new AppSettings();
        lab.WinGet.Listed["Insecure.Nmap"] = "7.80";
        var listed = await lab.DetectAsync(ExternalToolId.Nmap);
        Assert.Equal((ExternalToolStatus.NotConfigured, "WinGet"), (listed.Status, listed.Source)); // package manager step
    }

    [Fact]
    public async Task Store_placeholder_python_and_python2_are_not_working_installs()
    {
        using var lab = new ToolsLab();
        var alias = lab.File(@"Microsoft\WindowsApps\python.exe", "Python was not found; run without arguments to install from the Microsoft Store");
        lab.PathDirs.Add(Path.GetDirectoryName(alias)!);
        var s = await lab.DetectAsync(ExternalToolId.Python);
        Assert.Equal(ExternalToolStatus.NotInstalled, s.Status);
        Assert.Contains("Store placeholder", s.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(lab.Ran, r => r.Contains("-c", StringComparison.Ordinal)); // only --version, no script

        var py2 = lab.File(@"py2\python.exe", "Python 2.7.18");
        lab.Settings = ExternalTools.WithPath(lab.Settings, ExternalToolId.Python, py2);
        Assert.Equal(ExternalToolStatus.Incompatible, (await lab.DetectAsync(ExternalToolId.Python)).Status);
    }

    [Fact]
    public async Task A_tool_found_where_its_feature_does_not_look_is_not_configured()
    {
        using var lab = new ToolsLab();
        var py = lab.File(@"Programs\Python\Python314\python.exe", "Python 3.14.10");
        lab.Known[ExternalToolId.Python] = [py];
        var s = await lab.DetectAsync(ExternalToolId.Python);
        Assert.Equal((ExternalToolStatus.NotConfigured, py, "Known location"), (s.Status, s.Path, s.Source));
        Assert.Contains("Use This Path", s.Reason, StringComparison.Ordinal);

        lab.Known.Clear();
        lab.SavedPathDirs.Add(Path.GetDirectoryName(py)!); // installed after start-up: on the saved PATH only
        s = await lab.DetectAsync(ExternalToolId.Python);
        Assert.Equal((ExternalToolStatus.NotConfigured, "PATH (added after start)"), (s.Status, s.Source));
    }

    [Fact]
    public async Task Iperf2_and_iperf3_stay_distinct_and_an_old_single_saved_path_still_works()
    {
        using var lab = new ToolsLab();
        var two = lab.File(@"iperf2\iperf.exe", null);
        lab.Iperf.Engines[two] = new IperfEngine(IperfEngineKind.Iperf2, two, new Version(2, 2, 1), "2.2.1");
        lab.Settings = lab.Settings with { Tools = lab.Settings.Tools with { IperfExecutable = two } }; // pre-D-117 file
        Assert.Equal((ExternalToolStatus.Ready, "Saved path"), ((await lab.DetectAsync(ExternalToolId.Iperf2)).Status, (await lab.DetectAsync(ExternalToolId.Iperf2)).Source));
        Assert.Equal(ExternalToolStatus.NotInstalled, (await lab.DetectAsync(ExternalToolId.Iperf3)).Status); // the iperf2 file is not iperf3

        var three = lab.File(@"iperf3\iperf3.exe", null);
        lab.Iperf.Engines[three] = new IperfEngine(IperfEngineKind.Iperf3, three, new Version(3, 17, 1), "3.17.1");
        var validated = await lab.Detector.ValidateAsync(ExternalToolId.Iperf2, three, CancellationToken.None);
        Assert.Equal(ExternalToolStatus.Incompatible, validated.Status);
        Assert.Contains("not iperf2", validated.Reason, StringComparison.Ordinal);
        lab.PathDirs.Add(Path.GetDirectoryName(three)!);
        var s3 = await lab.DetectAsync(ExternalToolId.Iperf3);
        Assert.Equal((ExternalToolStatus.Ready, "3.17.1"), (s3.Status, s3.Version));
    }

    [Fact]
    public async Task Unsupported_os_hides_windows_components_and_reports_libpcap()
    {
        using var lab = new ToolsLab { Windows = false };
        Assert.Equal(ExternalToolStatus.Unsupported, (await lab.DetectAsync(ExternalToolId.WinGet)).Status);
        Assert.Equal(ExternalToolStatus.Unsupported, (await lab.DetectAsync(ExternalToolId.Netsh)).Status);
        Assert.Equal(ExternalToolStatus.NotInstalled, (await lab.DetectAsync(ExternalToolId.Npcap)).Status);
        lab.Npcap = new(false, false, true, false, "", true, 3, "");
        Assert.Equal(ExternalToolStatus.Ready, (await lab.DetectAsync(ExternalToolId.Npcap)).Status);
        Assert.DoesNotContain(lab.Vm().Rows, r => r.Spec.Id is ExternalToolId.WinGet or ExternalToolId.GpResult or ExternalToolId.Netsh or ExternalToolId.ScriptHost);
    }

    [Fact]
    public async Task Npcap_driver_and_library_states_are_told_apart()
    {
        using var lab = new ToolsLab();
        Assert.Equal(ExternalToolStatus.NotInstalled, (await lab.DetectAsync(ExternalToolId.Npcap)).Status);
        lab.Npcap = new(false, false, false, true, "", false, 0, "");
        Assert.Equal(ExternalToolStatus.Incompatible, (await lab.DetectAsync(ExternalToolId.Npcap)).Status); // WinPcap only
        lab.Npcap = new(true, false, true, false, "1.80", true, 4, "");
        var ok = await lab.DetectAsync(ExternalToolId.Npcap);
        Assert.Equal((ExternalToolStatus.Ready, "1.80"), (ok.Status, ok.Version));
        lab.Npcap = new(true, true, true, false, "1.80", true, 0, "");
        Assert.Equal(ExternalToolStatus.AdminRequired, (await lab.DetectAsync(ExternalToolId.Npcap)).Status);
        lab.Elevated = true;
        Assert.Equal(ExternalToolStatus.DetectionFailed, (await lab.DetectAsync(ExternalToolId.Npcap)).Status); // loads, no devices: driver stopped
    }

    [Fact]
    public async Task Windows_components_are_read_from_file_versions_without_running_them()
    {
        using var lab = new ToolsLab();
        lab.File(@"System32\gpresult.exe", null);
        lab.File(@"System32\cscript.exe", null);
        var gp = await lab.DetectAsync(ExternalToolId.GpResult);
        Assert.Equal((ExternalToolStatus.Ready, "10.0.26100.1"), (gp.Status, gp.Version));
        var wsh = await lab.DetectAsync(ExternalToolId.ScriptHost);
        Assert.Equal(ExternalToolStatus.Ready, wsh.Status);
        Assert.Contains("VBScript optional feature is not installed", wsh.Reason, StringComparison.Ordinal);
        Assert.Equal(ExternalToolStatus.NotInstalled, (await lab.DetectAsync(ExternalToolId.Netsh)).Status);
        Assert.Empty(lab.Ran);
        Assert.Equal(ExternalToolStatus.Ready, (await lab.DetectAsync(ExternalToolId.WinGet)).Status);
        lab.WinGet.Available = false;
        Assert.Equal(ExternalToolStatus.NotInstalled, (await lab.DetectAsync(ExternalToolId.WinGet)).Status);
    }
}

public class ExternalToolsViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A WinGet install that "puts" the tool in a known folder so the re-check finds it.</summary>
    private static void InstallsInto(ToolsLab lab, string id, ExternalToolId tool, string relative, string answer) =>
        lab.WinGet.OnInstall = installed =>
        {
            if (installed != id) return;
            lab.Known[tool] = [lab.File(relative, answer)];
        };

    [Fact]
    public async Task Browse_saves_only_a_validated_path_and_features_read_it_without_restart()
    {
        using var lab = new ToolsLab();
        var vm = lab.Vm();
        var row = vm.Row(ExternalToolId.Python);
        var notPython = lab.File(@"x\python.exe", "hello");
        Assert.StartsWith("Not saved", await vm.UsePathAsync(row, notPython, Ct), StringComparison.Ordinal);
        Assert.Equal("", lab.Settings.Queries.PythonPath);

        var py = lab.File(@"Python314\python.exe", "Python 3.14.10");
        Assert.StartsWith("Saved: Python 3 3.14.10", await vm.UsePathAsync(row, py, Ct), StringComparison.Ordinal);
        Assert.Equal(py, lab.Settings.Queries.PythonPath);
        Assert.Equal(ExternalToolStatus.Ready, row.State.Status);
        Assert.True(vm.HasSavedPath(row));
        await vm.ClearPathAsync(row, Ct);
        Assert.Equal("", lab.Settings.Queries.PythonPath);
        Assert.Contains("Saved the Python 3 path", vm.LogText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Per_tool_install_uses_the_exact_package_then_verifies_and_saves_the_new_path()
    {
        using var lab = new ToolsLab();
        var vm = lab.Vm();
        await vm.CheckAllAsync(null, Ct);
        var row = vm.Row(ExternalToolId.Python);
        Assert.Equal(ExternalToolStatus.NotInstalled, row.State.Status);
        InstallsInto(lab, "Python.Python.3.14", ExternalToolId.Python, @"Programs\Python\Python314\python.exe", "Python 3.14.10");
        var offer = await vm.PrepareAsync(row, Ct);
        Assert.True(offer.CanInstall);
        Assert.Equal(("Python.Python.3.14", "winget", "3.14.10"), (offer.Package!.Id, offer.Package.Source, offer.Package.Version)); // never the msstore hit
        var (ok, message) = await vm.InstallAsync(row, offer, acceptAgreements: false, Ct);
        Assert.True(ok, message);
        Assert.Contains("Verified: Python 3 3.14.10 works.", message, StringComparison.Ordinal);
        Assert.Equal(["Python.Python.3.14|winget"], lab.WinGet.Installed);
        Assert.Equal([false], lab.WinGet.Agreements); // agreements only when ticked
        Assert.EndsWith(Path.Combine("Python314", "python.exe"), lab.Settings.Queries.PythonPath, StringComparison.Ordinal); // not on PATH yet: saved
        Assert.Equal(ExternalToolStatus.Ready, row.State.Status);
    }

    [Theory]
    [InlineData(0x8A150011u, "SHA-256")] // download / installer failure
    [InlineData(0x8A15010Cu, "declined")] // elevation denied
    [InlineData(0x8A150107u, "Connection failed")]
    public async Task Installer_failures_are_reported_and_the_tool_is_checked_again(uint code, string text)
    {
        using var lab = new ToolsLab();
        lab.WinGet.ExitCodes["Python.Python.3.14"] = unchecked((int)code);
        var vm = lab.Vm();
        var row = vm.Row(ExternalToolId.Python);
        await vm.CheckAsync(row, Ct);
        var (ok, message) = await vm.InstallAsync(row, await vm.PrepareAsync(row, Ct), acceptAgreements: false, Ct);
        Assert.False(ok);
        Assert.Contains(text, message, StringComparison.Ordinal);
        Assert.Contains("Checked again: Installation failed", message, StringComparison.Ordinal);
        Assert.Equal(ExternalToolStatus.InstallFailed, row.State.Status);
        Assert.Equal("Installation failed", row.State.StatusText);
    }

    [Fact]
    public async Task No_route_when_winget_is_missing_or_an_installer_still_runs()
    {
        using var lab = new ToolsLab();
        var vm = lab.Vm();
        lab.WinGet.Available = false;
        Assert.Contains("WinGet is not available", (await vm.PrepareAsync(vm.Row(ExternalToolId.Python), Ct)).Problem, StringComparison.Ordinal);
        var nmap = await vm.PrepareAsync(vm.Row(ExternalToolId.Nmap), Ct); // no WinGet needed for the official download
        Assert.True(nmap.CanInstall);
        Assert.Equal("7.993", nmap.Version);
        lab.WinGet.Available = true;
        lab.WinGet.InstallerRunning = true;
        Assert.False((await vm.PrepareAsync(vm.Row(ExternalToolId.Nmap), Ct)).CanInstall);
        lab.WinGet.InstallerRunning = false;
        Assert.Contains("No verified automatic install", (await vm.PrepareAsync(vm.Row(ExternalToolId.Npcap), Ct)).Problem, StringComparison.Ordinal);
        Assert.Empty(lab.WinGet.Installed);
        Assert.Empty(lab.Downloads);
    }

    // ---------------- D-118: version currency, official downloads, iperf2, mixed Install Missing ----------------

    [Fact]
    public void Nmap_versions_compare_as_decimals_and_iperf_as_dotted_numbers()
    {
        Assert.True(ExternalTools.CompareVersions(ExternalToolId.Nmap, "7.80", "7.993") < 0); // the WinGet manifest vs nmap.org
        Assert.True(ExternalTools.CompareVersions(ExternalToolId.Nmap, "7.99", "7.993") < 0);
        Assert.True(ExternalTools.CompareVersions(ExternalToolId.Nmap, "7.95", "7.993") < 0);
        Assert.Equal(0, ExternalTools.CompareVersions(ExternalToolId.Nmap, "7.993", "7.993"));
        Assert.True(ExternalTools.CompareVersions(ExternalToolId.Nmap, "8.0", "7.993") > 0);
        Assert.True(ExternalTools.CompareVersions(ExternalToolId.Nmap, "7.95SVN", "7.94") > 0); // suffix ignored
        Assert.True(ExternalTools.CompareVersions(ExternalToolId.Iperf2, "2.1.9", "2.2.2") < 0);
        Assert.True(ExternalTools.CompareVersions(ExternalToolId.Iperf2, "2.2.10", "2.2.2") > 0);
        Assert.Null(ExternalTools.CompareVersions(ExternalToolId.Nmap, "", "7.993"));
        Assert.Null(ExternalTools.CompareVersions(ExternalToolId.Python, "unknown", "3.14"));
    }

    [Fact]
    public async Task An_outdated_working_copy_is_update_available_not_ready()
    {
        using var lab = new ToolsLab();
        var old = lab.File(@"Nmap\nmap.exe", "Nmap version 7.80 ( https://nmap.org )");
        lab.Known[ExternalToolId.Nmap] = [old];
        var s = await lab.DetectAsync(ExternalToolId.Nmap);
        Assert.Equal(ExternalToolStatus.Ready, s.Status); // installation status: it works
        Assert.Equal(ExternalToolCurrency.UpdateAvailable, s.Currency); // version currency: kept apart
        Assert.Equal(("Update available", "7.993"), (s.StatusText, s.Latest));

        lab.Answers[old] = "Nmap version 7.993 ( https://nmap.org )";
        var current = await lab.DetectAsync(ExternalToolId.Nmap);
        Assert.Equal((ExternalToolCurrency.Current, "Ready"), (current.Currency, current.StatusText));
        var python = lab.File(@"bin\python.exe", "Python 3.13.17");
        lab.PathDirs.Add(Path.GetDirectoryName(python)!);
        Assert.Equal(ExternalToolCurrency.Unknown, (await lab.DetectAsync(ExternalToolId.Python)).Currency); // no pinned release
    }

    [Fact]
    public async Task Outdated_winget_manifest_is_not_chosen_and_the_verified_official_installer_runs_interactively()
    {
        using var lab = new ToolsLab();
        lab.Serve(ExternalToolId.Nmap);
        lab.OnInstaller = _ => lab.Known[ExternalToolId.Nmap] = [lab.File(@"Nmap\nmap.exe", "Nmap version 7.993 ( https://nmap.org )")];
        var vm = lab.Vm();
        var row = vm.Row(ExternalToolId.Nmap);
        await vm.CheckAsync(row, Ct);
        var offer = await vm.PrepareAsync(row, Ct);
        Assert.True(offer.CanInstall, offer.Problem);
        Assert.Null(offer.Package); // WinGet lists Insecure.Nmap 7.80
        Assert.Equal("7.993", offer.Version);
        Assert.Contains("older than the official 7.993", offer.Note, StringComparison.Ordinal);

        var (ok, message) = await vm.InstallAsync(row, offer, acceptAgreements: false, Ct);
        Assert.True(ok, message);
        Assert.Equal(["nmap-7.993-setup.exe"], lab.Installers); // run only after the SHA-256 matched
        Assert.Empty(lab.WinGet.Installed);
        Assert.Equal((ExternalToolStatus.Ready, ExternalToolCurrency.Current), (row.State.Status, row.State.Currency));
        Assert.False(File.Exists(Path.Combine(lab.Managed, "downloads", "nmap-7.993-setup.exe"))); // the installer is deleted after it ran
        Assert.Contains("Verified: SHA-256", vm.LogText, StringComparison.Ordinal);

        lab.WinGet.Hits[0] = lab.WinGet.Hits[0] with { Version = "7.993" }; // a current manifest is used again
        var viaWinGet = await lab.Installer.PrepareAsync(row.Spec, null, Ct);
        Assert.Equal(("Insecure.Nmap", "winget"), (viaWinGet.Package!.Id, viaWinGet.Package.Source));
    }

    [Fact]
    public async Task A_download_that_does_not_match_its_published_sha256_is_deleted_and_never_run()
    {
        using var lab = new ToolsLab();
        lab.Serve(ExternalToolId.Nmap);
        lab.Served[ExternalTools.Get(ExternalToolId.Nmap).Download!.Url] = System.Text.Encoding.UTF8.GetBytes("short"); // other content, other size
        var vm = lab.Vm();
        var row = vm.Row(ExternalToolId.Nmap);
        await vm.CheckAsync(row, Ct);
        var (ok, message) = await vm.InstallAsync(row, await vm.PrepareAsync(row, Ct), acceptAgreements: false, Ct);
        Assert.False(ok);
        Assert.Contains("did not match the published checksum", message, StringComparison.Ordinal);
        Assert.Contains("Nothing was run", message, StringComparison.Ordinal);
        Assert.Empty(lab.Installers);
        Assert.Empty(Directory.Exists(lab.Managed) ? Directory.EnumerateFiles(lab.Managed, "*", SearchOption.AllDirectories) : []);
        Assert.Equal(ExternalToolStatus.InstallFailed, row.State.Status);

        // same size but other bytes: the hash alone rejects it
        var good = lab.Serve(ExternalToolId.Nmap);
        var forged = (byte[])good.Clone();
        forged[0] ^= 0xFF;
        lab.Served[ExternalTools.Get(ExternalToolId.Nmap).Download!.Url] = forged;
        await Assert.ThrowsAsync<InvalidDataException>(() => lab.Downloader.DownloadAsync(lab.Pinned[ExternalToolId.Nmap], lab.Managed, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => lab.Downloader.DownloadAsync(lab.Pinned[ExternalToolId.Nmap] with { Url = "http://nmap.org/dist/x.exe" }, lab.Managed, Ct));
    }

    [Fact]
    public async Task A_working_copy_is_never_downgraded_or_reinstalled()
    {
        using var lab = new ToolsLab();
        lab.Known[ExternalToolId.Nmap] = [lab.File(@"Nmap\nmap.exe", "Nmap version 8.0 ( https://nmap.org )")];
        var vm = lab.Vm();
        var row = vm.Row(ExternalToolId.Nmap);
        await vm.CheckAsync(row, Ct);
        var offer = await vm.PrepareAsync(row, Ct);
        Assert.False(offer.CanInstall);
        Assert.Contains("never a downgrade", offer.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Iperf2_is_downloaded_verified_kept_in_the_managed_folder_detected_and_removable()
    {
        using var lab = new ToolsLab();
        lab.Serve(ExternalToolId.Iperf2);
        var exe = Path.Combine(lab.Managed, "iperf2", "iperf-2.2.2-win64.exe");
        lab.Iperf.Engines[exe] = new IperfEngine(IperfEngineKind.Iperf2, exe, new Version(2, 2, 2), "2.2.2");
        var vm = lab.Vm();
        var row = vm.Row(ExternalToolId.Iperf2);
        await vm.CheckAsync(row, Ct);
        Assert.Equal("Installation available", row.State.StatusText);
        var offer = await vm.PrepareAsync(row, Ct);
        Assert.Equal(("iperf-2.2.2-win64.exe", false), (offer.Download!.FileName, offer.Download.RunsInstaller));

        var (ok, message) = await vm.InstallAsync(row, offer, acceptAgreements: false, Ct);
        Assert.True(ok, message);
        Assert.Empty(lab.Installers); // a program file, not an installer: nothing is run but the -v probe
        Assert.Equal(exe, lab.Settings.Tools.Iperf2Executable); // upstream file name, path saved for the iPerf window
        Assert.Equal(("Saved path", ExternalToolCurrency.Current), (row.State.Source, row.State.Currency));
        Assert.True(vm.IsManaged(row));

        var outside = lab.File(@"other\iperf.exe", "");
        var message2 = await vm.RemoveManagedAsync(row, Ct);
        Assert.Contains("Removed 1 file", message2, StringComparison.Ordinal);
        Assert.False(File.Exists(exe));
        Assert.True(File.Exists(outside)); // only IPMaster's own files
        Assert.Equal("", lab.Settings.Tools.Iperf2Executable);
    }

    [Fact]
    public async Task A_managed_file_that_changed_after_download_is_not_removed()
    {
        using var lab = new ToolsLab();
        lab.Serve(ExternalToolId.Iperf2);
        var installer = lab.Installer;
        var offer = await installer.PrepareAsync(ExternalTools.Get(ExternalToolId.Iperf2), null, Ct);
        var outcome = await installer.InstallAsync(offer, false, _ => { }, Ct);
        await File.AppendAllTextAsync(outcome.Placed, "changed", Ct);
        Assert.Contains("Kept 1 file", installer.RemoveManaged(ExternalToolId.Iperf2), StringComparison.Ordinal);
        Assert.True(File.Exists(outcome.Placed));
    }

    [Fact]
    public async Task Npcap_is_manual_with_the_official_link_and_is_verified_after_the_user_installs_it()
    {
        using var lab = new ToolsLab();
        var vm = lab.Vm();
        var row = vm.Row(ExternalToolId.Npcap);
        await vm.CheckAsync(row, Ct);
        Assert.Equal("Manual installation required", row.State.StatusText);
        Assert.Equal("https://npcap.com/#download", row.Spec.Website);
        Assert.Contains("administrator approval", row.Spec.ManualSteps, StringComparison.Ordinal);
        Assert.Contains("never bundles, redistributes or silently installs", row.Spec.ManualSteps, StringComparison.Ordinal);
        Assert.False((await vm.PrepareAsync(row, Ct)).CanInstall);

        lab.Npcap = new(true, false, true, false, "1.83", true, 3, ""); // the user ran the Npcap installer; Check again
        await vm.CheckAsync(row, Ct);
        Assert.Equal(ExternalToolStatus.Ready, row.State.Status);
        Assert.Empty(lab.Installers);
        Assert.Empty(lab.Downloads);
    }

    [Fact]
    public async Task Iperf3_on_windows_explains_the_platform_limit_and_keeps_a_chosen_build()
    {
        using var lab = new ToolsLab();
        var vm = lab.Vm();
        var row = vm.Row(ExternalToolId.Iperf3);
        await vm.CheckAsync(row, Ct);
        Assert.Equal("Manual installation required", row.State.StatusText);
        Assert.Contains("ESnet does not publish or support iperf3 for Windows", row.State.Reason, StringComparison.Ordinal);
        Assert.False((await vm.PrepareAsync(row, Ct)).CanInstall);
        var chosen = lab.File(@"mine\iperf3.exe", "");
        lab.Iperf.Engines[chosen] = new IperfEngine(IperfEngineKind.Iperf3, chosen, new Version(3, 18), "3.18");
        Assert.StartsWith("Saved", await vm.UsePathAsync(row, chosen, Ct), StringComparison.Ordinal);
        Assert.Equal(ExternalToolStatus.Ready, row.State.Status);
    }

    [Fact]
    public async Task The_verified_installer_cannot_be_replaced_while_it_runs()
    {
        using var lab = new ToolsLab();
        lab.Serve(ExternalToolId.Nmap);
        Exception? swap = null;
        lab.OnInstaller = file =>
        {
            try
            {
                File.WriteAllText(file, "replaced"); // another process tries to swap the checked file
            }
            catch (IOException ex)
            {
                swap = ex;
            }
        };
        var installer = lab.Installer;
        var offer = await installer.PrepareAsync(ExternalTools.Get(ExternalToolId.Nmap), null, Ct);
        var outcome = await installer.InstallAsync(offer, false, _ => { }, Ct);
        Assert.True(outcome.Finished, outcome.Message);
        if (OperatingSystem.IsWindows()) Assert.NotNull(swap); // held open without write sharing from the second hash check until the installer ended (Unix locks are advisory)
    }

    [Fact]
    public async Task A_slow_installer_is_left_running_and_unblocks_installs_when_it_ends()
    {
        using var lab = new ToolsLab { InstallerWait = TimeSpan.FromMilliseconds(50), Pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously) };
        lab.Serve(ExternalToolId.Nmap);
        var installer = lab.Installer;
        var offer = await installer.PrepareAsync(ExternalTools.Get(ExternalToolId.Nmap), null, Ct);
        var outcome = await installer.InstallAsync(offer, false, _ => { }, Ct);
        Assert.False(outcome.Finished);
        Assert.Contains("still running", outcome.Message, StringComparison.Ordinal);
        Assert.True(installer.InstallerRunning);
        Assert.False((await installer.PrepareAsync(ExternalTools.Get(ExternalToolId.Python), null, Ct)).CanInstall); // one installer at a time

        lab.Pending.SetResult(0); // the user finishes the installer
        var until = DateTime.UtcNow.AddSeconds(10);
        while (installer.InstallerRunning && DateTime.UtcNow < until) await Task.Delay(10, Ct);
        Assert.False(installer.InstallerRunning);
    }

    [Fact]
    public async Task A_second_install_is_refused_while_the_first_is_still_downloading()
    {
        // Audit 2026-11-29 (ETM-1): the gate used to close only once the installer started, after a download of minutes.
        using var lab = new ToolsLab();
        var bytes = lab.Serve(ExternalToolId.Nmap);
        lab.Serve(ExternalToolId.Iperf2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installer = new ExternalToolInstaller(lab.WinGet, lab.Env, new VerifiedDownloader(async (uri, _) =>
        {
            if (uri.ToString() == ExternalTools.Get(ExternalToolId.Nmap).Download!.Url) await release.Task; // a slow download
            return new MemoryStream(lab.Served[uri.ToString()]);
        }));
        var nmap = await installer.PrepareAsync(ExternalTools.Get(ExternalToolId.Nmap), null, Ct);
        var iperf = await installer.PrepareAsync(ExternalTools.Get(ExternalToolId.Iperf2), null, Ct);
        var first = installer.InstallAsync(nmap, false, _ => { }, Ct);
        try
        {
            Assert.True(installer.InstallerRunning);
            var second = await installer.InstallAsync(iperf, false, _ => { }, Ct);
            Assert.False(second.Finished);
            Assert.Equal(WinGet.StillRunning, second.Message);
        }
        finally
        {
            release.SetResult();
        }

        Assert.True((await first).Finished);
        Assert.False(installer.InstallerRunning);
        Assert.NotEmpty(bytes);
    }

    [Fact]
    public async Task A_winget_route_install_is_not_refused_by_its_own_shared_gate()
    {
        // review of D-120: the installer claimed its gate before handing the install to WinGet, which then saw "another installer"
        using var lab = new ToolsLab();
        var installer = lab.Installer;
        lab.WinGet.OtherInstallerRunning = installer.Gate; // wired as ServiceRegistration does for the real WinGetService
        var offer = await installer.PrepareAsync(ExternalTools.Get(ExternalToolId.Python), null, Ct);
        Assert.NotNull(offer.Package); // Python is always the WinGet route
        var outcome = await installer.InstallAsync(offer, false, _ => { }, Ct);
        Assert.True(outcome.Finished, outcome.Message);
        Assert.Single(lab.WinGet.Installed);
    }

    [Fact]
    public async Task WinGet_installs_see_the_external_tools_download_through_the_shared_gate()
    {
        // Review of D-119: WinGet Manager checks only WinGetService; it must also see the External Tools Manager's install.
        using var lab = new ToolsLab();
        lab.Serve(ExternalToolId.Nmap);
        var service = new WinGetService();
        Assert.False(service.InstallerRunning);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installer = new ExternalToolInstaller(service, lab.Env, new VerifiedDownloader(async (uri, _) =>
        {
            await release.Task;
            return new MemoryStream(lab.Served[uri.ToString()]);
        })).ShareGateWith(service);
        // the download route directly (no PrepareAsync, which would query the real winget)
        var offer = new ExternalToolOffer(ExternalTools.Get(ExternalToolId.Nmap), null, "", lab.Pinned[ExternalToolId.Nmap], "");
        var run = installer.InstallAsync(offer, false, _ => { }, Ct);
        try
        {
            Assert.True(service.InstallerRunning);
        }
        finally
        {
            release.SetResult();
        }

        Assert.True((await run).Finished);
        Assert.False(service.InstallerRunning);
    }

    [Fact]
    public async Task An_installer_the_user_cancels_is_reported_and_the_tool_is_checked_again()
    {
        using var lab = new ToolsLab { InstallerExit = 1 };
        lab.Serve(ExternalToolId.Nmap);
        var vm = lab.Vm();
        var row = vm.Row(ExternalToolId.Nmap);
        await vm.CheckAsync(row, Ct);
        var (ok, message) = await vm.InstallAsync(row, await vm.PrepareAsync(row, Ct), acceptAgreements: false, Ct);
        Assert.False(ok);
        Assert.Contains("The installer was cancelled.", message, StringComparison.Ordinal);
        Assert.Equal(["nmap-7.993-setup.exe"], lab.Installers);
        Assert.Equal(ExternalToolStatus.InstallFailed, row.State.Status);
        Assert.False(File.Exists(Path.Combine(lab.Managed, "downloads", "nmap-7.993-setup.exe")));
        Assert.Contains("declined", ExternalTools.InterpretInstaller(1223).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Download_timeouts_are_failures_not_cancellations()
    {
        using var lab = new ToolsLab { DownloadFault = new TaskCanceledException("HttpClient timeout") };
        var installer = lab.Installer;
        var offer = await installer.PrepareAsync(ExternalTools.Get(ExternalToolId.Iperf2), null, Ct);
        var outcome = await installer.InstallAsync(offer, false, _ => { }, Ct);
        Assert.False(outcome.Finished);
        Assert.Contains("did not finish sending the file in time", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Removing_a_copy_that_is_in_use_reports_it_instead_of_failing()
    {
        using var lab = new ToolsLab();
        lab.Serve(ExternalToolId.Iperf2);
        var installer = lab.Installer;
        var outcome = await installer.InstallAsync(await installer.PrepareAsync(ExternalTools.Get(ExternalToolId.Iperf2), null, Ct), false, _ => { }, Ct);
        string message;
        using (new FileStream(outcome.Placed, FileMode.Open, FileAccess.Read, FileShare.Read)) // a running iperf2 (no delete sharing)
        {
            message = installer.RemoveManaged(ExternalToolId.Iperf2);
        }

        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("in use or locked", message, StringComparison.Ordinal);
            Assert.True(File.Exists(outcome.Placed));
            Assert.Contains("Removed 1 file", installer.RemoveManaged(ExternalToolId.Iperf2), StringComparison.Ordinal); // closed: removable
        }
        else
        {
            Assert.Contains("Removed 1 file", message, StringComparison.Ordinal); // Unix unlinks open files
        }
    }

    [Fact]
    public void Iperf3_is_not_optional_when_the_iperf2_install_failed()
    {
        var failed = ExternalTools.PlanInstallMissing([S(ExternalToolId.Iperf2, ExternalToolStatus.InstallFailed), S(ExternalToolId.Iperf3, ExternalToolStatus.NotInstalled)], windows: true, wingetAvailable: true);
        Assert.Equal(ExternalPlanAction.Manual, failed.Single(p => p.Tool.Spec.Id == ExternalToolId.Iperf3).Action);
        var missing = ExternalTools.PlanInstallMissing([S(ExternalToolId.Iperf2, ExternalToolStatus.NotInstalled), S(ExternalToolId.Iperf3, ExternalToolStatus.NotInstalled)], windows: true, wingetAvailable: true);
        Assert.Equal(ExternalPlanAction.Skip, missing.Single(p => p.Tool.Spec.Id == ExternalToolId.Iperf3).Action);
    }

    private static ExternalToolState S(ExternalToolId id, ExternalToolStatus status) => new(ExternalTools.Get(id), status, "");

    /// <summary>The field run of 2026-11-29: Python and OS parts present, Nmap 7.80 via WinGet, Npcap missing, iperf2/iperf3 missing.</summary>
    [Fact]
    public async Task Mixed_install_missing_installs_what_it_can_lists_updates_and_manual_steps_and_is_not_complete()
    {
        using var lab = new ToolsLab();
        var py = lab.File(@"bin\python.exe", "Python 3.13.17");
        lab.PathDirs.Add(Path.GetDirectoryName(py)!);
        foreach (var f in new[] { @"WindowsPowerShell\v1.0\powershell.exe", "cscript.exe", "vbscript.dll", "gpresult.exe", "netsh.exe" }) lab.File(Path.Combine("System32", f), "");
        lab.Known[ExternalToolId.Nmap] = [lab.File(@"Nmap\nmap.exe", "Nmap version 7.80 ( https://nmap.org )")];
        lab.Serve(ExternalToolId.Iperf2);
        var exe = Path.Combine(lab.Managed, "iperf2", "iperf-2.2.2-win64.exe");
        lab.Iperf.Engines[exe] = new IperfEngine(IperfEngineKind.Iperf2, exe, new Version(2, 2, 2), "2.2.2");
        var vm = lab.Vm();
        await vm.CheckAllAsync(null, Ct);
        var plan = vm.Plan().ToDictionary(p => p.Tool.Spec.Id);
        Assert.Equal(ExternalPlanAction.Update, plan[ExternalToolId.Nmap].Action); // offered separately
        Assert.Equal(ExternalPlanAction.Install, plan[ExternalToolId.Iperf2].Action);
        Assert.Equal(ExternalPlanAction.Skip, plan[ExternalToolId.Iperf3].Action);
        Assert.Equal(ExternalPlanAction.Manual, plan[ExternalToolId.Npcap].Action);
        Assert.All(new[] { ExternalToolId.PowerShell, ExternalToolId.ScriptHost, ExternalToolId.GpResult, ExternalToolId.Netsh, ExternalToolId.Python, ExternalToolId.WinGet },
            id => Assert.Equal(ExternalPlanAction.Skip, plan[id].Action)); // built-ins and working tools: no install attempt

        var summary = await vm.InstallMissingAsync(vm.Plan(), acceptAgreements: false, null, Ct);
        Assert.Equal((1, 0, 1, 1), (summary.Installed, summary.Failed, summary.Manual, summary.Updates));
        Assert.False(summary.Complete); // Npcap remains
        Assert.Contains("Install Missing is not complete", summary.Text, StringComparison.Ordinal);
        Assert.Contains("Updates available: 1", summary.Text, StringComparison.Ordinal);
        Assert.Empty(lab.Installers); // the Nmap update was not run by Install Missing
        Assert.Empty(lab.WinGet.Installed);
        Assert.Equal("Update available", vm.Row(ExternalToolId.Nmap).State.StatusText);
        Assert.Equal(ExternalToolStatus.Ready, vm.Row(ExternalToolId.Iperf2).State.Status);
    }
}

[Collection("Headless UI")]
public class ExternalToolsWindowTests
{
    [Fact]
    public Task Manager_renders_in_both_themes_at_its_minimum_size_with_details_and_actions() => HeadlessUi.RunAsync(async () =>
    {
        using var lab = new ToolsLab();
        lab.File(@"System32\gpresult.exe", null);
        var vm = lab.Vm();
        await vm.CheckAllAsync(null, TestContext.Current.CancellationToken);
        foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            HeadlessUi.SetTheme(variant);
            var w = new ExternalToolsWindow(vm, ExternalToolId.Nmap, checkOnOpen: false);
            w.Show();
            try
            {
                UiDesignSystemTests.Dispatch();
                HeadlessUi.Snapshot(w, $"External Tools Manager - {variant}");
                var buttons = w.GetLogicalDescendants().OfType<Button>().Select(b => b.Content as string).ToList();
                Assert.Contains("Install…", buttons);
                Assert.Contains("Browse…", buttons);
                Assert.Contains("Open Official Website", buttons);
                Assert.Contains("Install Missing…", buttons);
                w.Width = w.MinWidth;
                w.Height = w.MinHeight;
                UiDesignSystemTests.Dispatch();
                HeadlessUi.Snapshot(w, $"External Tools Manager - {variant} - minimum size");
                UiDesignSystemTests.AssertNoActionCutOff(w, "External Tools Manager");
            }
            finally
            {
                w.Close();
            }
        }

        HeadlessUi.SetTheme(ThemeVariant.Default);
    });
}
