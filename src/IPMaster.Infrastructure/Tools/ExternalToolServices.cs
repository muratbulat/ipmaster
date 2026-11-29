using System.Diagnostics;
using System.Runtime.Versioning;
using IPMaster.Core.Configuration;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Discovery;
using IPMaster.Infrastructure.Queries;

namespace IPMaster.Infrastructure.Tools;

/// <summary>What the Npcap check reads: the service key, the "administrators only" option, the files and a device listing.</summary>
public sealed record NpcapInfo(bool ServiceRegistered, bool AdminOnly, bool NpcapLibrary, bool LegacyWinPcap, string DriverVersion, bool Loaded, int Devices, string Error);

/// <summary>
/// Everything the detector reads from the machine, replaceable in tests (no process, registry or driver access then).
/// The defaults are the real system: process PATH, the PATH saved in the registry (tools installed after start-up), known
/// install folders, bounded version checks and file versions of OS components.
/// </summary>
public sealed class ExternalToolEnvironment
{
    public bool IsWindows { get; init; } = OperatingSystem.IsWindows();

    public Func<IReadOnlyList<string>> ProcessPath { get; init; } = () => Split(Environment.GetEnvironmentVariable("PATH"));

    /// <summary>Machine and user PATH as saved now (Windows registry); a directory only here was added after IPMaster started.</summary>
    public Func<IReadOnlyList<string>> SavedPath { get; init; } = () => OperatingSystem.IsWindows()
        ? [.. Split(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)), .. Split(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User))]
        : [];

    public Func<ExternalToolId, IEnumerable<string>> KnownLocations { get; init; } = DefaultKnownLocations;

    /// <summary>Runs a version check: argument list, 5-second limit, 16 KB of output at most. Null when it could not run or timed out.</summary>
    public Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult?>> Run { get; init; } = RunVersionAsync;

    public Func<string, bool> FileExists { get; init; } = File.Exists;

    /// <summary>Product version of an OS file, read from its version resource (the file is not run).</summary>
    public Func<string, string> FileVersion { get; init; } = path => FileVersionInfo.GetVersionInfo(path).ProductVersion?.Trim() ?? "";

    public string SystemDirectory { get; init; } = Environment.SystemDirectory;

    public Func<NpcapInfo> Npcap { get; init; } = () => new(false, false, false, false, "", false, 0, "No packet capture check is configured.");

    public Func<bool> IsElevated { get; init; } = () => OperatingSystem.IsWindows() && WindowsKmsService.IsElevated();

    /// <summary>Windows Script Host disabled by policy (Settings\Enabled = 0).</summary>
    public Func<bool> ScriptHostDisabled { get; init; } = ReadScriptHostDisabled;

    /// <summary>
    /// IPMaster's own tools folder (per user, no administrator rights, not on PATH): verified downloads live in
    /// <c>&lt;tool&gt;\</c> (programs) and <c>downloads\</c> (installers, deleted after they ran).
    /// </summary>
    public string ManagedDirectory { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IPMaster", "tools");

    /// <summary>The pinned official download of a tool (the catalog's; tests replace it with fixtures).</summary>
    public Func<ExternalToolId, ExternalDownload?> PinnedDownload { get; init; } = id => ExternalTools.Get(id).Download;

    /// <summary>
    /// Starts a verified official installer in its own window (the shell handles its administrator prompt) and completes with
    /// its exit code when it ends, however long that takes (never killed). Tests replace it: no installer ever runs there.
    /// </summary>
    public Func<string, Task<int>> RunInstaller { get; init; } = RunInstallerAsync;

    /// <summary>How long Install waits for an official installer before reporting it as still running (it is never stopped).</summary>
    public TimeSpan InstallerWait { get; init; } = TimeSpan.FromMinutes(60);

    /// <summary>The managed folder that holds a downloaded program of <paramref name="id"/>.</summary>
    public string ManagedFolder(ExternalToolId id) => Path.Combine(ManagedDirectory, id.ToString().ToLowerInvariant());

    /// <summary>Whether <paramref name="path"/> is inside IPMaster's tools folder.</summary>
    public bool IsManaged(string path) =>
        path.Length > 0 && Path.GetFullPath(path).StartsWith(Path.GetFullPath(ManagedDirectory) + Path.DirectorySeparatorChar,
            IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static async Task<int> RunInstallerAsync(string file)
    {
        // working directory: System32, not the download folder (no planted files next to the current directory)
        using var p = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, WorkingDirectory = Environment.SystemDirectory })
                      ?? throw new InvalidOperationException("The installer did not start.");
        await p.WaitForExitAsync().ConfigureAwait(false);
        return p.ExitCode;
    }

    /// <summary>The real machine, with the packet-capture check done by <paramref name="pcap"/>.</summary>
    public static ExternalToolEnvironment System(PcapLibrary pcap)
    {
        ArgumentNullException.ThrowIfNull(pcap);
        return new() { Npcap = () => ReadNpcap(pcap) };
    }

    public static IReadOnlyList<string> Split(string? path) => Queries.ProcessRunner.PathDirectories(path); // relative entries dropped (SEC-6)

    private static async Task<ProcessResult?> RunVersionAsync(string path, IReadOnlyList<string> args, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await ProcessRunner.RunAsync(path, args, cts.Token, maxOutput: 16 * 1024).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null; // timed out
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return null;
        }
    }

    private static readonly string[] UnixDirectories = ["/usr/bin", "/usr/local/bin", "/opt/homebrew/bin"];

    private static IEnumerable<string> DefaultKnownLocations(ExternalToolId id)
    {
        if (!OperatingSystem.IsWindows())
        {
            var names = ExternalTools.Get(id).Executables;
            return UnixDirectories.SelectMany(d => names.Select(n => Path.Combine(d, n)));
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return id switch
        {
            ExternalToolId.Nmap => [Path.Combine(pf86, "Nmap", "nmap.exe"), Path.Combine(pf, "Nmap", "nmap.exe")],
            // newest first: python.org installers (per user and machine-wide); never the WindowsApps placeholder
            ExternalToolId.Python => new[] { Path.Combine(local, "Programs", "Python"), pf }
                .Where(Directory.Exists)
                .SelectMany(d => SafeDirectories(d, "Python3*"))
                .OrderByDescending(d => d.Length).ThenByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                .Select(d => Path.Combine(d, "python.exe")),
            _ => [],
        };
    }

    private static IEnumerable<string> SafeDirectories(string dir, string pattern)
    {
        try
        {
            return Directory.EnumerateDirectories(dir, pattern).Take(32).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool ReadScriptHostDisabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows Script Host\Settings");
            return key?.GetValue("Enabled") is int enabled && enabled == 0;
        }
        catch (System.Security.SecurityException)
        {
            return false;
        }
    }

    private static NpcapInfo ReadNpcap(PcapLibrary pcap)
    {
        var (loaded, devices, error) = pcap.Probe();
        if (!OperatingSystem.IsWindows()) return new(false, false, loaded, false, "", loaded, devices, error);
        return ReadNpcapWindows(loaded, devices, error);
    }

    [SupportedOSPlatform("windows")]
    private static NpcapInfo ReadNpcapWindows(bool loaded, int devices, string error)
    {
        var sys = Environment.SystemDirectory;
        bool service = false, adminOnly = false;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\npcap");
            service = key is not null;
            using var parameters = key?.OpenSubKey("Parameters");
            adminOnly = parameters?.GetValue("AdminOnly") is int a && a != 0;
        }
        catch (System.Security.SecurityException)
        {
            // unreadable: reported through the library check
        }

        var driver = Path.Combine(sys, "drivers", "npcap.sys");
        var version = File.Exists(driver) ? FileVersionInfo.GetVersionInfo(driver).ProductVersion?.Trim() ?? "" : "";
        return new(service, adminOnly, File.Exists(Path.Combine(sys, "Npcap", "wpcap.dll")), File.Exists(Path.Combine(sys, "wpcap.dll")), version, loaded, devices, error);
    }
}

/// <summary>
/// External Tools Manager detection (D-117). Programs: the saved path, then known install folders, then PATH (also the PATH
/// saved after start-up), then WinGet's list; each candidate is validated by a bounded version check, never by its file name.
/// OS components are read from their file version; Npcap from its service, files and a device listing. Nothing is installed,
/// changed or run beyond the version checks (no Python script, no pip).
/// </summary>
public sealed class ExternalToolDetector(IIperfService iperf, IWinGetService winget, ExternalToolEnvironment env)
{
    private const int MaxCandidates = 8;

    public ExternalToolEnvironment Environment => env;

    /// <summary>Detects the tool and classifies it: install route and version currency against the pinned official release.</summary>
    public async Task<ExternalToolState> DetectAsync(ExternalToolId id, AppSettings settings, CancellationToken ct) =>
        ExternalTools.Classify(await DetectCoreAsync(id, settings, ct).ConfigureAwait(false), env.IsWindows);

    private async Task<ExternalToolState> DetectCoreAsync(ExternalToolId id, AppSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var spec = ExternalTools.Get(id);
        if (!spec.SupportedOn(env.IsWindows)) return new(spec, ExternalToolStatus.Unsupported, "Not used on this operating system.");
        try
        {
            return id switch
            {
                ExternalToolId.Npcap => DetectNpcap(spec),
                ExternalToolId.WinGet => await DetectWinGetAsync(spec, ct).ConfigureAwait(false),
                _ when spec.Category == ExternalToolCategory.OsComponent && env.IsWindows => DetectOsComponent(spec),
                _ => await DetectProgramAsync(spec, settings, ct).ConfigureAwait(false),
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new(spec, ExternalToolStatus.DetectionFailed, "The check failed: " + ex.Message);
        }
    }

    /// <summary>Browse…: whether <paramref name="path"/> is this tool (by its version output). Nothing is saved here.</summary>
    public async Task<ExternalToolState> ValidateAsync(ExternalToolId id, string path, CancellationToken ct)
    {
        var spec = ExternalTools.Get(id);
        if (!spec.Configurable) return new(spec, ExternalToolStatus.Incompatible, "This component has no path to choose.");
        if (!env.FileExists(path)) return new(spec, ExternalToolStatus.NotInstalled, $"The file does not exist: {path}", Path: path, Source: "Chosen file");
        var (version, problem) = await CheckAsync(spec, path, ct).ConfigureAwait(false);
        return ExternalTools.Classify(version is { Compatible: true }
            ? new(spec, ExternalToolStatus.Ready, "", version.Version, path, "Chosen file")
            : new(spec, ExternalToolStatus.Incompatible, problem, version?.Version ?? "", path, "Chosen file"), env.IsWindows);
    }

    /// <summary>Version check of one candidate: the version, or null and the reason it is not usable.</summary>
    private async Task<(ExternalVersion? Version, string Problem)> CheckAsync(ExternalToolSpec spec, string path, CancellationToken ct)
    {
        if (spec.Id is ExternalToolId.Iperf3 or ExternalToolId.Iperf2)
        {
            // the same probe the iPerf window uses (D-108): -v, 10 s, bounded output
            var engine = await iperf.ProbeAsync(path, ct).ConfigureAwait(false);
            if (engine is null) return (null, $"{Path.GetFileName(path)} does not report an iperf version.");
            var kindOk = (engine.Kind == IperfEngineKind.Iperf3) == (spec.Id == ExternalToolId.Iperf3);
            return (new ExternalVersion(engine.VersionText, kindOk), kindOk ? "" : $"This is {engine.Name}, not {spec.Name}.");
        }

        var r = await env.Run(path, ExternalTools.VersionArguments(spec.Id), ct).ConfigureAwait(false);
        if (r is null) return (null, $"{Path.GetFileName(path)} did not answer the version check within 5 seconds.");
        var parsed = ExternalTools.ParseVersion(spec.Id, r.Output + "\n" + r.Error);
        if (parsed is null)
        {
            return (null, spec.Id == ExternalToolId.Python && ExternalTools.IsStoreAlias(path)
                ? "Only the Microsoft Store placeholder (App Execution Alias) was found; it is not a Python installation."
                : $"{Path.GetFileName(path)} is not {spec.Name}: its version check answered \"{FirstLine(r.Output, r.Error)}\".");
        }

        return (parsed, parsed.Note);
    }

    private async Task<ExternalToolState> DetectProgramAsync(ExternalToolSpec spec, AppSettings settings, CancellationToken ct)
    {
        var configured = spec.Id switch
        {
            // either saved iPerf path may hold either engine (older settings kept one path): each row takes the one of its kind
            ExternalToolId.Iperf3 or ExternalToolId.Iperf2 => new[] { settings.Tools.IperfExecutable, settings.Tools.Iperf2Executable },
            _ => [ExternalTools.ConfiguredPath(settings, spec.Id)],
        };
        configured = [.. configured.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        var isIperf = spec.Id is ExternalToolId.Iperf3 or ExternalToolId.Iperf2;

        foreach (var path in configured)
        {
            if (!env.FileExists(path))
            {
                if (isIperf && configured.Length > 1) continue;
                return new(spec, ExternalToolStatus.NotConfigured, $"The saved path no longer exists: {path}. Choose the program again with Browse, or Clear Path to search automatically.", Path: path, Source: "Saved path");
            }

            var (version, problem) = await CheckAsync(spec, path, ct).ConfigureAwait(false);
            if (version is { Compatible: true }) return new(spec, ExternalToolStatus.Ready, "Uses the saved path.", version.Version, path, "Saved path");
            if (isIperf && version is not null) continue; // the other engine's saved path
            return new(spec, version is null && problem.Contains("within 5 seconds", StringComparison.Ordinal) ? ExternalToolStatus.DetectionFailed : ExternalToolStatus.Incompatible,
                problem + " Features use the saved path: choose the right program with Browse, or Clear Path.", version?.Version ?? "", path, "Saved path");
        }

        var processPath = env.ProcessPath();
        var candidates = new List<(string Path, string Source)>();
        void Add(string path, string source)
        {
            if (candidates.Count < MaxCandidates && env.FileExists(path) && !candidates.Any(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase))) candidates.Add((path, source));
        }

        // The copy reported must be the copy the feature runs (audit ETM-2): Nmap queries and the Python engine look on PATH
        // before any known folder, taking the first PATH hit of each name in their name order (python3, python, py).
        if (spec.Id is ExternalToolId.Nmap or ExternalToolId.Python)
        {
            foreach (var n in spec.Executables)
            {
                if (OnPath(spec with { Executables = [n] }, processPath).FirstOrDefault(env.FileExists) is { } first) Add(first, "PATH");
            }
        }

        foreach (var p in env.KnownLocations(spec.Id)) Add(p, InDirectories(p, processPath) ? "PATH" : "Known location");
        foreach (var p in ManagedPrograms(spec.Id)) Add(p, ManagedSource);
        foreach (var p in OnPath(spec, processPath)) Add(p, "PATH");
        foreach (var p in OnPath(spec, env.SavedPath().Where(d => !processPath.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList())) Add(p, "PATH (added after start)");

        ExternalToolState? found = null, wrong = null;
        var others = new List<string>();
        foreach (var (path, source) in candidates)
        {
            var (version, problem) = await CheckAsync(spec, path, ct).ConfigureAwait(false);
            if (version is { Compatible: true })
            {
                if (found is null) found = new(spec, ExternalToolStatus.Ready, "", version.Version, path, source);
                else others.Add($"{version.Version} ({path})");
                continue;
            }

            if (isIperf && version is not null) continue; // e.g. iperf.exe that is the other engine
            wrong ??= new(spec, version is null && ExternalTools.IsStoreAlias(path) ? ExternalToolStatus.NotInstalled : ExternalToolStatus.Incompatible,
                problem, version?.Version ?? "", path, source);
        }

        if (found is not null)
        {
            found = found with { Others = others };
            var usable = found.Source == "PATH" || (spec.FeatureSearchesKnownLocations && found.Source == "Known location");
            if (usable) return found with { Reason = others.Count > 0 ? $"Uses the first one found; also installed: {string.Join(", ", others)}." : "Found automatically." };
            return found with
            {
                Status = ExternalToolStatus.NotConfigured,
                Reason = found.Source switch
                {
                    "Known location" => "Installed, but not on PATH, where the feature looks. Press Use This Path to save it.",
                    ManagedSource => "Downloaded by IPMaster (verified), but its path is not saved. Press Use This Path to use it.",
                    _ => "Installed after IPMaster started (PATH changed). Press Use This Path to use it now, or restart IPMaster.",
                },
            };
        }

        if (wrong is not null) return wrong;
        if (env.IsWindows && spec.WinGetId is not null && winget.IsSupported)
        {
            var listed = await winget.ReadBackAsync(new WinGetPackage { Id = spec.WinGetId, Source = "winget" }, ct).ConfigureAwait(false);
            if (listed is not null)
            {
                return new(spec, ExternalToolStatus.NotConfigured, $"WinGet lists {spec.Name} {listed.InstalledVersion} as installed, but its program was not found. Choose it with Browse.",
                    listed.InstalledVersion, "", "WinGet");
            }
        }

        return new(spec, ExternalToolStatus.NotInstalled, spec.Route(env.IsWindows) switch
        {
            ExternalToolRoute.Download => $"Not found. Install downloads the official {spec.Download!.FileName} ({spec.Download.Version}) and checks its SHA-256 first; or choose a copy with Browse.",
            ExternalToolRoute.WinGet => $"Not found. Install it with WinGet ({spec.WinGetId}), or choose it with Browse if it is installed elsewhere.",
            _ when spec.Id == ExternalToolId.Iperf3 && env.IsWindows =>
                "Not found. ESnet does not publish or support iperf3 for Windows, and IPMaster downloads no unofficial builds. Use iperf2 (supported on Windows), or choose an iperf3 you trust with Browse.",
            _ => "Not found. Install it from the official page, then choose it with Browse if it is not on PATH.",
        });
    }

    private const string ManagedSource = "IPMaster download";

    /// <summary>Programs in IPMaster's tools folder for this tool (the upstream file names, e.g. iperf-2.2.2-win64.exe), newest name first.</summary>
    private IEnumerable<string> ManagedPrograms(ExternalToolId id)
    {
        var dir = env.ManagedFolder(id);
        if (!Directory.Exists(dir)) return [];
        try
        {
            return Directory.EnumerateFiles(dir, env.IsWindows ? "*.exe" : "*").Where(f => !f.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).Take(MaxCandidates).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private IEnumerable<string> OnPath(ExternalToolSpec spec, IReadOnlyList<string> directories)
    {
        var ext = env.IsWindows ? ".exe" : "";
        foreach (var d in directories)
        {
            foreach (var n in spec.Executables)
            {
                string full;
                try
                {
                    full = Path.Combine(d, n + ext);
                }
                catch (ArgumentException)
                {
                    continue; // invalid PATH entry
                }

                yield return full;
            }
        }
    }

    private static bool InDirectories(string file, IReadOnlyList<string> dirs) =>
        Path.GetDirectoryName(file) is { } d && dirs.Any(x => string.Equals(x.TrimEnd('\\', '/'), d.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));

    private ExternalToolState DetectOsComponent(ExternalToolSpec spec)
    {
        var file = spec.Id switch
        {
            ExternalToolId.PowerShell => Path.Combine(env.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ExternalToolId.ScriptHost => Path.Combine(env.SystemDirectory, "cscript.exe"),
            ExternalToolId.GpResult => Path.Combine(env.SystemDirectory, "gpresult.exe"),
            _ => Path.Combine(env.SystemDirectory, "netsh.exe"),
        };
        if (!env.FileExists(file))
        {
            return new(spec, ExternalToolStatus.NotInstalled, $"{Path.GetFileName(file)} is missing from this Windows installation; {spec.ManualSteps}", Path: file, Source: "Windows");
        }

        var version = env.FileVersion(file);
        if (spec.Id == ExternalToolId.ScriptHost)
        {
            if (env.ScriptHostDisabled()) return new(spec, ExternalToolStatus.InstallUnavailable, "Windows Script Host is disabled by policy (Settings\\Enabled = 0); an administrator can enable it.", version, file, "Windows");
            if (!env.FileExists(Path.Combine(env.SystemDirectory, "vbscript.dll")))
            {
                return new(spec, ExternalToolStatus.Ready, "JScript only: the VBScript optional feature is not installed (Settings → System → Optional features → VBSCRIPT).", version, file, "Windows");
            }
        }

        return new(spec, ExternalToolStatus.Ready, "Part of Windows.", version, file, "Windows");
    }

    private async Task<ExternalToolState> DetectWinGetAsync(ExternalToolSpec spec, CancellationToken ct)
    {
        var info = await winget.DetectAsync(ct).ConfigureAwait(false);
        return info.Available
            ? new(spec, ExternalToolStatus.Ready, "Installs use exact package ids from the winget source.", info.Version.TrimStart('v'), "winget.exe", "App Installer")
            : new(spec, ExternalToolStatus.NotInstalled, info.Message.Length > 0 ? info.Message : "WinGet is not available.");
    }

    private ExternalToolState DetectNpcap(ExternalToolSpec spec)
    {
        var n = env.Npcap();
        if (!env.IsWindows)
        {
            return n.Loaded
                ? new(spec, ExternalToolStatus.Ready, n.Devices > 0 ? "libpcap is available. Capturing needs root or CAP_NET_RAW." : "libpcap loads but lists no devices: run with root or CAP_NET_RAW.", "", "libpcap", "System")
                : new(spec, ExternalToolStatus.NotInstalled, "libpcap was not found. " + spec.ManualSteps);
        }

        if (!n.ServiceRegistered && !n.NpcapLibrary)
        {
            return n.LegacyWinPcap
                ? new(spec, ExternalToolStatus.Incompatible, "Only WinPcap (no longer maintained) was found. Install Npcap from npcap.com; its installer handles WinPcap.")
                : new(spec, ExternalToolStatus.NotInstalled, "Npcap is not installed. Packet capture features stay unavailable until you install it from npcap.com.");
        }

        if (n.AdminOnly && !env.IsElevated())
        {
            return new(spec, ExternalToolStatus.AdminRequired,
                "Npcap was installed with \"Restrict Npcap driver's access to Administrators only\". Run IPMaster as administrator, or reinstall Npcap without that option.", n.DriverVersion, "npcap", "Driver");
        }

        if (!n.Loaded) return new(spec, ExternalToolStatus.DetectionFailed, "Npcap is registered but its library did not load: " + n.Error, n.DriverVersion, "npcap", "Driver");
        return n.Devices > 0
            ? new(spec, ExternalToolStatus.Ready, $"Driver and library work ({n.Devices} capture devices).", n.DriverVersion, "npcap", "Driver")
            : new(spec, ExternalToolStatus.DetectionFailed, "Npcap loads but lists no capture devices: the npcap service may be stopped (an administrator can start it, or reinstall Npcap).", n.DriverVersion, "npcap", "Driver");
    }

    private static string FirstLine(string output, string error) =>
        (output + "\n" + error).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) is { } l ? (l.Length > 80 ? l[..80] + "…" : l) : "no output";
}

/// <summary>
/// A verified install route for one tool — an exact WinGet package or a pinned official download — or why there is none
/// (shown before anything is installed). <paramref name="Note"/> explains the choice (for example, an outdated WinGet package).
/// </summary>
public sealed record ExternalToolOffer(ExternalToolSpec Spec, WinGetSearchHit? Package, string Problem, ExternalDownload? Download = null, string Note = "")
{
    public bool CanInstall => (Package is not null || Download is not null) && Problem.Length == 0;

    public string Version => Package?.Version ?? Download?.Version ?? "";

    /// <summary>The working copy is replaced or updated (the confirmation says so).</summary>
    public string Replaces { get; init; } = "";
}

/// <summary>
/// Downloads a pinned official file (D-118): HTTPS only, also after redirects; at most the pinned size; SHA-256 computed while
/// streaming and compared with the pinned value. Only a verified file gets its final name; anything else is deleted. Never runs it.
/// </summary>
public sealed class VerifiedDownloader(Func<Uri, CancellationToken, Task<Stream>>? open = null)
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 }) { Timeout = TimeSpan.FromMinutes(10) };

    /// <summary>Returns the verified file's path in <paramref name="directory"/>; throws <see cref="InvalidDataException"/> on a mismatch.</summary>
    public async Task<string> DownloadAsync(ExternalDownload download, string directory, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(download);
        var uri = new Uri(download.Url);
        if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("Only HTTPS downloads are allowed: " + download.Url);
        Directory.CreateDirectory(directory);
        var final = Path.Combine(directory, Path.GetFileName(download.FileName));
        var partial = final + ".partial";
        try
        {
            string hash;
            long total = 0;
            await using (var source = await (open ?? OpenAsync)(uri, ct).ConfigureAwait(false))
            await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > download.Size) throw new InvalidDataException($"{download.FileName} is larger than the published {download.Size:N0} bytes. It was deleted and not used.");
                    sha.AppendData(buffer, 0, n);
                    await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                }

                hash = Convert.ToHexString(sha.GetHashAndReset());
            }

            if (total != download.Size || !string.Equals(hash, download.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"{download.FileName} did not match the published checksum (expected SHA-256 {download.Sha256}, {download.Size:N0} bytes; got {hash}, {total:N0} bytes). It was deleted and not used.");
            }

            File.Move(partial, final, overwrite: true);
            return final;
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    private static async Task<Stream> OpenAsync(Uri uri, CancellationToken ct)
    {
        var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        try
        {
            response.EnsureSuccessStatusCode();
            // .NET never follows https -> http; checked again so a mirror can only serve over HTTPS
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("The download was redirected away from HTTPS.");
            return await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Installs a catalog tool (D-117, D-118). WinGet route: exact id, "winget" source only, <c>--disable-interactivity</c>, agreements only
/// when ticked (WinGet checks the installer's SHA-256). Pinned official download: preferred when WinGet's package is older; downloaded
/// over HTTPS and verified against the published SHA-256 before it is saved or run. An official installer runs in its own window
/// (never silently, never killed); a program file (iperf2) is kept in IPMaster's tools folder. One installer at a time; never a
/// downgrade or a silent replacement of a working copy.
/// </summary>
public sealed class ExternalToolInstaller(IWinGetService winget, ExternalToolEnvironment env, VerifiedDownloader? downloader = null)
{
    private readonly VerifiedDownloader _downloader = downloader ?? new VerifiedDownloader();
    private volatile bool _running;
    private int _installing; // 1 from the start of a download until InstallAsync returns: one install at a time, download included

    public bool InstallerRunning => winget.InstallerRunning || OwnInstallRunning;

    private bool OwnInstallRunning => _running || Volatile.Read(ref _installing) == 1;

    /// <summary>True while this installer's own download or official installer runs (not a WinGet install it handed over).</summary>
    public Func<bool> Gate => () => OwnInstallRunning;

    /// <summary>Lets the WinGet service (WinGet Manager, package installs) see this installer's download and official installer.</summary>
    public ExternalToolInstaller ShareGateWith(WinGetService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        service.OtherInstallerRunning = Gate;
        return this;
    }

    /// <summary>
    /// Chooses the route (read-only) so the confirmation can show the real version and source. <paramref name="current"/> is the
    /// tool's state: a working copy that is as new as the offer is never reinstalled or downgraded.
    /// </summary>
    public async Task<ExternalToolOffer> PrepareAsync(ExternalToolSpec spec, ExternalToolState? current, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var route = spec.Route(env.IsWindows);
        if (route is not (ExternalToolRoute.WinGet or ExternalToolRoute.Download)) return new(spec, null, "No verified automatic install: use the official page.");
        if (InstallerRunning) return new(spec, null, WinGet.StillRunning);
        var working = current is { Status: ExternalToolStatus.Ready, Version.Length: > 0 } ? current.Version : "";
        string NotNewer(string offered) => working.Length > 0 && ExternalTools.CompareVersions(spec.Id, offered, working) is <= 0
            ? $"{spec.Name} {working} already works; the offered {offered} is not newer, so nothing is installed (never a downgrade)." : "";

        WinGetSearchHit? hit = null;
        var wingetProblem = "";
        if (spec.WinGetId is not null && winget.IsSupported)
        {
            var info = await winget.DetectAsync(ct).ConfigureAwait(false);
            if (!info.Available) wingetProblem = "WinGet is not available: " + info.Message;
            else
            {
                var found = await winget.SearchAsync(spec.WinGetId, ct).ConfigureAwait(false);
                hit = found.Hits.FirstOrDefault(h => string.Equals(h.Id, spec.WinGetId, StringComparison.OrdinalIgnoreCase) && string.Equals(h.Source, "winget", StringComparison.OrdinalIgnoreCase));
                if (hit is null) wingetProblem = found.Error.Length > 0 && found.Hits.Count == 0 ? "The WinGet catalog could not be searched: " + found.Error : $"The package {spec.WinGetId} was not found in the winget source.";
            }
        }
        else if (spec.WinGetId is not null) wingetProblem = "WinGet is not available on this system.";

        var replaces = working.Length > 0 ? $"{spec.Name} {working}{(current!.Path.Length > 0 ? $" ({current.Path})" : "")}" : "";
        if (route == ExternalToolRoute.Download && env.PinnedDownload(spec.Id) is { } pinned)
        {
            // WinGet only when its package is at least the verified official release; an older manifest is never chosen
            if (hit is not null && ExternalTools.CompareVersions(spec.Id, hit.Version, pinned.Version) is >= 0)
            {
                return new(spec, hit with { Id = spec.WinGetId!, Source = "winget" }, NotNewer(hit.Version)) { Replaces = replaces };
            }

            var note = hit is not null ? $"WinGet's {spec.WinGetId} is {hit.Version}, older than the official {pinned.Version} ({pinned.Released}): the official download is used instead." : "";
            return new(spec, null, NotNewer(pinned.Version), pinned, note) { Replaces = replaces };
        }

        if (hit is null) return new(spec, null, wingetProblem);
        return new(spec, hit with { Id = spec.WinGetId!, Source = "winget" }, NotNewer(hit.Version)) { Replaces = replaces };
    }

    /// <summary>Runs the chosen route; the result is only the installer's view — the caller checks the tool again afterwards.</summary>
    public async Task<ExternalInstallOutcome> InstallAsync(ExternalToolOffer offer, bool acceptAgreements, Action<string> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(progress);
        if (!offer.CanInstall) return new(false, offer.Problem);
        if (offer.Package is not null)
        {
            // WinGet's own gate covers this route; claiming ours too would make WinGet see "another installer" (review of D-120)
            if (InstallerRunning) return new(false, WinGet.StillRunning);
            return ExternalTools.InterpretInstall(await winget.InstallAsync(offer.Package, acceptAgreements, progress, ct).ConfigureAwait(false));
        }

        // check, then claim. Claiming first would make the shared gate see our own claim through winget.InstallerRunning.
        // Residual (accepted, review of D-121): a WinGet start in the same microseconds between the two is not excluded.
        if (InstallerRunning || Interlocked.CompareExchange(ref _installing, 1, 0) != 0) return new(false, WinGet.StillRunning);
        try
        {
            return await DownloadAndInstallAsync(offer, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _installing, 0); // an installer still running after the wait is covered by _running
        }
    }

    private async Task<ExternalInstallOutcome> DownloadAndInstallAsync(ExternalToolOffer offer, Action<string> progress, CancellationToken ct)
    {
        var d = offer.Download!;
        var folder = d.RunsInstaller ? Path.Combine(env.ManagedDirectory, "downloads") : env.ManagedFolder(offer.Spec.Id);
        string file;
        progress($"Downloading {d.Url}");
        try
        {
            file = await _downloader.DownloadAsync(d, folder, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, "Download failed: the server did not finish sending the file in time. Nothing was run.");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or HttpRequestException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(false, "Download failed: " + ex.Message + " Nothing was run.");
        }

        progress($"Verified: SHA-256 {d.Sha256}, {d.Size:N0} bytes ({file}).");
        if (!d.RunsInstaller)
        {
            try
            {
                await File.WriteAllTextAsync(file + ".sha256", d.Sha256, CancellationToken.None).ConfigureAwait(false); // marks the file as IPMaster's
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(file);
                return new(false, $"The verified file could not be kept in {folder}: {ex.Message}");
            }

            return new(true, $"Saved {d.FileName} {d.Version} in {folder} (managed by IPMaster; PATH is not changed).", Placed: file);
        }

        return await RunVerifiedInstallerAsync(file, d, progress).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a verified installer. The file stays open without write or delete sharing from the second check until the installer
    /// ends, so nothing can replace it between the hash check and the start. Waits <see cref="ExternalToolEnvironment.InstallerWait"/>;
    /// an installer still running then is left alone and blocks other installs only until it ends.
    /// </summary>
    private async Task<ExternalInstallOutcome> RunVerifiedInstallerAsync(string file, ExternalDownload d, Action<string> progress)
    {
        FileStream hold;
        try
        {
            hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, "The verified installer could not be opened: " + ex.Message + " Nothing was run.");
        }

        if (!string.Equals(Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(hold).ConfigureAwait(false)), d.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            await hold.DisposeAsync().ConfigureAwait(false);
            TryDelete(file);
            return new(false, $"{d.FileName} changed after it was verified. It was deleted and not run.");
        }

        progress("Starting the official installer. It opens its own window: choose the options there and approve the Windows prompt.");
        _running = true;
        Task<int> run;
        try
        {
            run = env.RunInstaller(file);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            run = Task.FromException<int>(ex);
        }

        void Finish()
        {
            hold.Dispose();
            _running = false;
            TryDelete(file);
        }

        if (await Task.WhenAny(run, Task.Delay(env.InstallerWait)).ConfigureAwait(false) != run)
        {
            _ = run.ContinueWith(_ => Finish(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return ExternalTools.InterpretInstaller(null);
        }

        Finish();
        try
        {
            return ExternalTools.InterpretInstaller(await run.ConfigureAwait(false));
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return ExternalTools.InterpretInstaller(1223); // the administrator prompt was declined
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new(false, "The installer could not start: " + ex.Message);
        }
    }

    /// <summary>
    /// Deletes the program copies IPMaster downloaded for this tool: only files in its managed folder whose SHA-256 still matches the
    /// value recorded at download. Nothing outside that folder is touched.
    /// </summary>
    public string RemoveManaged(ExternalToolId id)
    {
        var dir = env.ManagedFolder(id);
        int removed = 0, changed = 0, busy = 0;
        try
        {
            if (!Directory.Exists(dir)) return "Nothing to remove: IPMaster keeps no copy of this tool.";
            foreach (var marker in Directory.EnumerateFiles(dir, "*.sha256").ToList())
            {
                var file = marker[..^".sha256".Length];
                try
                {
                    if (!File.Exists(file))
                    {
                        TryDelete(marker);
                        continue;
                    }

                    string hash;
                    using (var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s));
                    }

                    if (!string.Equals(hash, File.ReadAllText(marker).Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        changed++;
                        continue;
                    }

                    File.Delete(file);
                    TryDelete(marker);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    busy++; // for example, the iPerf window is running it
                }
            }

            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"Removed {removed} file(s); the tools folder could not be read: {ex.Message}";
        }

        return removed == 0 && changed == 0 && busy == 0 ? "Nothing to remove: IPMaster keeps no copy of this tool."
            : $"Removed {removed} file(s) downloaded by IPMaster."
              + (changed > 0 ? $" Kept {changed} file(s) that changed after the download." : "")
              + (busy > 0 ? $" Kept {busy} file(s) that are in use or locked: close the program using it, then try again." : "");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // an installer may still hold it; the next download overwrites it
        }
    }
}
