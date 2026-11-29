using System.Globalization;
using System.Text.RegularExpressions;
using IPMaster.Core.Configuration;

namespace IPMaster.Core.Tools;

/// <summary>The external programs, drivers and OS components IPMaster really uses (audit in D-117, docs/EXTERNAL_TOOLS.md).</summary>
public enum ExternalToolId
{
    Nmap,
    Python,
    Iperf3,
    Iperf2,
    Npcap,
    WinGet,
    PowerShell,
    ScriptHost,
    GpResult,
    Netsh,
}

public enum ExternalToolCategory
{
    Program,
    Driver,
    PackageManager,
    OsComponent,
}

public enum ExternalToolStatus
{
    Checking,
    Ready,
    Incompatible,
    NotConfigured,
    NotInstalled,
    AdminRequired,
    InstallUnavailable,
    DetectionFailed,
    Unsupported,

    /// <summary>The last install attempt in this window did not leave a working copy (until the next check).</summary>
    InstallFailed,
}

/// <summary>Whether a working copy is the newest verified official release; kept apart from the installation status (D-118).</summary>
public enum ExternalToolCurrency
{
    Unknown,
    Current,
    UpdateAvailable,
}

/// <summary>
/// How a missing tool gets installed: an exact WinGet package, a pinned official download (D-118), by hand from the official
/// page, or not at all (part of the OS).
/// </summary>
public enum ExternalToolRoute
{
    Manual,
    WinGet,
    Download,
    Builtin,
}

/// <summary>
/// A pinned official release (D-118): HTTPS URL of the project, exact size and the SHA-256 the project publishes (checked against
/// the downloaded file before it is saved or run). <paramref name="RunsInstaller"/>: an installer that opens its own window
/// (never run silently); otherwise the file is the program, kept in IPMaster's own tools folder.
/// </summary>
public sealed record ExternalDownload(string Version, string Url, string FileName, long Size, string Sha256, bool RunsInstaller, string Released);

/// <summary>One catalog entry. Every URL is a constant HTTPS address of the official project (never read from configuration).</summary>
public sealed record ExternalToolSpec(
    ExternalToolId Id,
    string Name,
    ExternalToolCategory Category,
    string UsedBy,
    string Website,
    string ManualSteps,
    string Licence,
    bool Windows = true,
    bool Unix = true)
{
    /// <summary>Exact WinGet id in the "winget" source, checked with <c>winget show</c> (D-117); null = no verified package.</summary>
    public string? WinGetId { get; init; }

    public string Publisher { get; init; } = "";

    /// <summary>Administrator approval the installer is expected to ask for (shown before installing).</summary>
    public string AdminNote { get; init; } = "";

    /// <summary>Where the package's installer puts the tool by default (WinGet chooses; shown before installing).</summary>
    public string InstallLocation { get; init; } = "";

    /// <summary>The automatic install is expected to ask for administrator approval (the preflight lists it under "needs admin").</summary>
    public bool InstallNeedsAdmin { get; init; }

    /// <summary>Executable names searched on PATH and in known folders (without ".exe").</summary>
    public IReadOnlyList<string> Executables { get; init; } = [];

    /// <summary>The feature itself searches the known install folders (Nmap); otherwise a tool found only there needs its path saved.</summary>
    public bool FeatureSearchesKnownLocations { get; init; }

    /// <summary>The newest verified official Windows release, pinned in this build (D-118); null = none pinned.</summary>
    public ExternalDownload? Download { get; init; }

    /// <summary>The path can be chosen with Browse and is saved in the settings.</summary>
    public bool Configurable => Category == ExternalToolCategory.Program;

    public bool SupportedOn(bool windows) => windows ? Windows : Unix;

    /// <summary>The pinned official download comes first; WinGet is used for it only when its package is as new (decided when installing).</summary>
    public ExternalToolRoute Route(bool windows) =>
        Category == ExternalToolCategory.OsComponent && windows ? ExternalToolRoute.Builtin
        : windows && Download is not null ? ExternalToolRoute.Download
        : windows && WinGetId is not null ? ExternalToolRoute.WinGet
        : ExternalToolRoute.Manual;
}

/// <summary>What detection found: the status with a short actionable reason, the version, path and where it was found.</summary>
public sealed record ExternalToolState(ExternalToolSpec Spec, ExternalToolStatus Status, string Reason, string Version = "", string Path = "", string Source = "")
{
    /// <summary>Other working copies found (several versions installed); the first one in the detection order is used.</summary>
    public IReadOnlyList<string> Others { get; init; } = [];

    /// <summary>How the tool can be installed on this machine (set by <see cref="ExternalTools.Classify"/>).</summary>
    public ExternalToolRoute Route { get; init; }

    /// <summary>Version currency of a working copy, separate from <see cref="Status"/>.</summary>
    public ExternalToolCurrency Currency { get; init; }

    /// <summary>The newest verified official release ("" = none pinned).</summary>
    public string Latest { get; init; } = "";

    public string StatusText => ExternalTools.StatusText(this);
}

/// <summary>A version check answer: the version, and whether IPMaster can use it.</summary>
public sealed record ExternalVersion(string Version, bool Compatible, string Note = "");

public enum ExternalPlanAction
{
    Install,
    Skip,
    Manual,
    Unavailable,

    /// <summary>Works, but a newer verified release exists: listed separately, never installed by Install Missing.</summary>
    Update,
}

/// <summary>One line of the Install Missing preflight.</summary>
public sealed record ExternalPlanItem(ExternalToolState Tool, ExternalPlanAction Action, string Reason, bool NeedsAdmin = false);

public enum ExternalQueueState
{
    Pending,
    Running,
    Done,
    Skipped,
    Failed,
    Cancelled,
}

/// <summary>
/// Interpretation of an installer exit code (before the tool is checked again). <paramref name="Placed"/>: the program file a
/// verified download saved (no installer ran), so its path can be saved.
/// </summary>
public sealed record ExternalInstallOutcome(bool Finished, string Message, bool RestartRequired = false, string Placed = "");

/// <summary>Install Missing result; <paramref name="Updates"/> are working tools with a newer release (not installed by Install Missing).</summary>
public sealed record ExternalQueueSummary(int Installed, int Failed, int Skipped, int Manual, int Cancelled, int Updates = 0)
{
    /// <summary>True only when nothing is left: no failure, no cancellation and no manual step.</summary>
    public bool Complete => Failed == 0 && Cancelled == 0 && Manual == 0;

    public string Text => (Complete ? "Install Missing finished. " : "Install Missing is not complete. ")
                          + string.Create(CultureInfo.CurrentCulture, $"Installed {Installed}, failed {Failed}, already present or not needed {Skipped}, manual {Manual}, cancelled {Cancelled}.")
                          + (Manual > 0 ? " Manual steps remain: see each tool's details." : "")
                          + (Updates > 0 ? string.Create(CultureInfo.CurrentCulture, $" Updates available: {Updates} (use Update in each tool's details).") : "");
}

/// <summary>
/// External Tools Manager rules (D-117): the catalog, version parsing, the settings each tool's path lives in, the Install
/// Missing plan and the sequential install queue. Pure: processes, files and WinGet are in Infrastructure.
/// </summary>
public static partial class ExternalTools
{
    public static readonly IReadOnlyList<ExternalToolSpec> Catalog =
    [
        new(ExternalToolId.Nmap, "Nmap", ExternalToolCategory.Program, "Nmap queries (Remote Query Manager → Nmap) and their result columns.",
            "https://nmap.org/download.html", "Download the installer for your system from nmap.org and run it. On Linux and macOS use the package manager (for example 'sudo apt install nmap').",
            "Nmap Public Source License (WinGet lists it as Modified GNU GPLv2).")
        {
            WinGetId = "Insecure.Nmap", Publisher = "Nmap Project", Executables = ["nmap"], FeatureSearchesKnownLocations = true, InstallNeedsAdmin = true,
            InstallLocation = @"C:\Program Files (x86)\Nmap (installer default; you can change it in the installer)",
            AdminNote = "The official installer asks for administrator approval and opens its own window: choose the options there (silent installation is only for Nmap OEM). "
                        + "It offers Npcap as a separate component under the Npcap licence; IPMaster checks Npcap separately and never installs it. WinGet's package is used only when it is as new as the official release.",
            // nmap.org/dist, 2026-10-23; SHA-256 from nmap.org/dist/sigs/nmap-7.993-setup.exe.digest.txt (Authenticode: Nmap Software LLC)
            Download = new("7.993", "https://nmap.org/dist/nmap-7.993-setup.exe", "nmap-7.993-setup.exe", 37_920_816,
                "22E5928D1738A1B94FFD3643014F52CB87D467DBEC4CFF9E5F721FE0B3782F1B", RunsInstaller: true, "2026-10-23"),
        },
        new(ExternalToolId.Python, "Python 3", ExternalToolCategory.Program, "Python queries (Remote Query Manager → Python).",
            "https://www.python.org/downloads/", "Download Python 3 from python.org and run the installer. On Linux and macOS use the package manager (for example 'sudo apt install python3'). IPMaster never installs pip packages.",
            "PSF-2.0 (Python Software Foundation License).")
        {
            WinGetId = "Python.Python.3.14", Publisher = "Python Software Foundation", Executables = ["python3", "python", "py"],
            InstallLocation = @"%LOCALAPPDATA%\Programs\Python\Python314 (per-user default) or C:\Program Files\Python314",
            AdminNote = "Usually a per-user install without administrator approval; Windows asks for approval if WinGet chooses the machine-wide installer.",
        },
        new(ExternalToolId.Iperf3, "iperf3", ExternalToolCategory.Program, "iPerf Network Performance (iperf3 engine).",
            "https://software.es.net/iperf/", "Install iperf3 with your package manager (for example 'sudo apt install iperf3'). ESnet does not publish or support Windows builds of iperf3 and IPMaster offers no unofficial binaries; on Windows prefer iperf2, or choose an iperf3 you trust with Browse.",
            "BSD-3-Clause (ESnet).")
        {
            Executables = ["iperf3", "iperf"],
        },
        new(ExternalToolId.Iperf2, "iperf2", ExternalToolCategory.Program, "iPerf Network Performance (iperf2 engine, supported on Windows by its project).",
            "https://sourceforge.net/projects/iperf2/", "Use Install to download the official Windows build, or download it from the project's SourceForge page and choose it with Browse. On Linux use the package manager ('sudo apt install iperf').",
            "BSD-style licence (iperf2 project).")
        {
            Publisher = "iperf2 project (SourceForge)", Executables = ["iperf2", "iperf"],
            InstallLocation = @"%LOCALAPPDATA%\IPMaster\tools\iperf2 (managed by IPMaster)",
            AdminNote = "No administrator approval and no PATH change: IPMaster saves the verified file in its own tools folder and saves its path for the iPerf window.",
            // sourceforge.net/projects/iperf2, 2026-11-12; SHA-256 from the project's iperf-2.2.2-SHA256SUMS.txt (the file is not code-signed)
            Download = new("2.2.2", "https://sourceforge.net/projects/iperf2/files/iperf-2.2.2-win64.exe/download", "iperf-2.2.2-win64.exe", 565_760,
                "DE60D0116757DDE60E70D4F113C93A21DC48A36C0B30087551DAC11E8EAB8D1D", RunsInstaller: false, "2026-11-12"),
        },
        new(ExternalToolId.Npcap, "Npcap / libpcap", ExternalToolCategory.Driver, "Packet capture: Device IP Discovery (ARP, IPv4, IPv6 traffic), raw ARP sweeps and Find Duplicate IP Addresses.",
            "https://npcap.com/#download", "Download the Npcap installer from npcap.com and run it yourself (the default options work); Windows asks for administrator approval. Then press Check: IPMaster verifies the driver and library. IPMaster never bundles, redistributes or silently installs Npcap and never replaces a working installation. Installing Nmap does not install Npcap unless you choose it in Nmap's installer. On Linux and macOS install libpcap with the package manager.",
            "Npcap License: free edition terms on npcap.com; redistribution needs an OEM licence.")
        {
            Publisher = "Nmap Project", AdminNote = "Installing a driver always needs administrator approval.",
        },
        new(ExternalToolId.WinGet, "WinGet (App Installer)", ExternalToolCategory.PackageManager, "WinGet Manager and the Install buttons of this window.",
            "https://learn.microsoft.com/windows/package-manager/winget/", "Install or update App Installer from the Microsoft Store (it provides winget.exe).", "MIT (Microsoft).", Unix: false)
        {
            Publisher = "Microsoft",
        },
        new(ExternalToolId.PowerShell, "PowerShell", ExternalToolCategory.OsComponent, "PowerShell queries (WinRM) and local script runs in the query editor.",
            "https://learn.microsoft.com/powershell/scripting/install/installing-powershell", "Windows includes Windows PowerShell. On Linux and macOS install PowerShell 7 (pwsh) as described on Microsoft's page.", "MIT (PowerShell 7); Windows PowerShell is part of Windows.")
        {
            Executables = ["pwsh"],
        },
        new(ExternalToolId.ScriptHost, "Windows Script Host", ExternalToolCategory.OsComponent, "VBScript and JScript queries (cscript.exe).",
            "https://learn.microsoft.com/windows-server/administration/windows-commands/cscript", "Part of Windows. VBScript is an optional feature: Settings → System → Optional features → VBSCRIPT.", "Part of Windows.", Unix: false),
        new(ExternalToolId.GpResult, "gpresult", ExternalToolCategory.OsComponent, "Group Policy Viewer (local resultant set of policy).",
            "https://learn.microsoft.com/windows-server/administration/windows-commands/gpresult", "Part of Windows (System32\\gpresult.exe).", "Part of Windows.", Unix: false),
        new(ExternalToolId.Netsh, "netsh", ExternalToolCategory.OsComponent, "Wi-Fi link quality in continuous monitoring (netsh wlan show interfaces).",
            "https://learn.microsoft.com/windows-server/networking/technologies/netsh/netsh", "Part of Windows (System32\\netsh.exe).", "Part of Windows.", Unix: false),
    ];

    public static ExternalToolSpec Get(ExternalToolId id) => Catalog.First(t => t.Id == id);

    public static string StatusText(ExternalToolStatus s) => s switch
    {
        ExternalToolStatus.Checking => "Checking…",
        ExternalToolStatus.Ready => "Ready",
        ExternalToolStatus.Incompatible => "Incompatible",
        ExternalToolStatus.NotConfigured => "Not configured",
        ExternalToolStatus.NotInstalled => "Not installed",
        ExternalToolStatus.AdminRequired => "Admin required",
        ExternalToolStatus.InstallUnavailable => "Install unavailable",
        ExternalToolStatus.DetectionFailed => "Detection failed",
        ExternalToolStatus.InstallFailed => "Installation failed",
        _ => "Unsupported platform",
    };

    /// <summary>The status shown for a tool: installation status, then version currency ("Update available" is never "Ready").</summary>
    public static string StatusText(ExternalToolState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return s.Status switch
        {
            ExternalToolStatus.Ready when s.Currency == ExternalToolCurrency.UpdateAvailable => "Update available",
            ExternalToolStatus.NotInstalled => s.Route switch
            {
                ExternalToolRoute.WinGet or ExternalToolRoute.Download => "Installation available",
                ExternalToolRoute.Manual => "Manual installation required",
                _ => "Not installed",
            },
            _ => StatusText(s.Status),
        };
    }

    /// <summary>Adds the install route and the version currency of a working copy against the pinned official release.</summary>
    public static ExternalToolState Classify(ExternalToolState s, bool windows)
    {
        ArgumentNullException.ThrowIfNull(s);
        var latest = s.Spec.Download?.Version ?? "";
        var currency = s.Status != ExternalToolStatus.Ready || latest.Length == 0 ? ExternalToolCurrency.Unknown
            : CompareVersions(s.Spec.Id, s.Version, latest) switch
            {
                null => ExternalToolCurrency.Unknown,
                < 0 => ExternalToolCurrency.UpdateAvailable,
                _ => ExternalToolCurrency.Current,
            };
        return s with { Route = s.Spec.Route(windows), Latest = latest, Currency = currency };
    }

    /// <summary>
    /// Compares two versions of a tool (negative: <paramref name="a"/> is older); null when either cannot be read. Nmap numbers are
    /// decimals (7.993 follows 7.99 and 7.80); other tools use dotted numbers (2.2.2 follows 2.1.9). Suffixes are ignored.
    /// </summary>
    public static int? CompareVersions(ExternalToolId id, string a, string b)
    {
        var x = LeadingVersion().Match(a ?? "");
        var y = LeadingVersion().Match(b ?? "");
        if (!x.Success || !y.Success) return null;
        if (id == ExternalToolId.Nmap)
        {
            return decimal.TryParse(x.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dx)
                   && decimal.TryParse(y.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dy)
                ? dx.CompareTo(dy) : null;
        }

        return Version.TryParse(x.Value, out var vx) && Version.TryParse(y.Value, out var vy) ? vx.CompareTo(vy) : null;
    }

    [GeneratedRegex(@"(\d+\.\d+)(?:\.\d+){0,2}", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingVersion();

    // ---------------- settings ----------------

    /// <summary>The saved path a feature already reads for this tool ("" = automatic).</summary>
    public static string ConfiguredPath(AppSettings settings, ExternalToolId id)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return id switch
        {
            ExternalToolId.Nmap => settings.Queries.Nmap.ExecutablePath,
            ExternalToolId.Python => settings.Queries.PythonPath,
            ExternalToolId.Iperf3 => settings.Tools.IperfExecutable,
            ExternalToolId.Iperf2 => settings.Tools.Iperf2Executable,
            _ => "",
        };
    }

    /// <summary>The settings with this tool's path replaced ("" clears it). Tools without a path setting are returned unchanged.</summary>
    public static AppSettings WithPath(AppSettings settings, ExternalToolId id, string path)
    {
        ArgumentNullException.ThrowIfNull(settings);
        path = path.Trim();
        return id switch
        {
            ExternalToolId.Nmap => settings with { Queries = settings.Queries with { Nmap = settings.Queries.Nmap with { ExecutablePath = path } } },
            ExternalToolId.Python => settings with { Queries = settings.Queries with { PythonPath = path } },
            ExternalToolId.Iperf3 => settings with { Tools = settings.Tools with { IperfExecutable = path } },
            ExternalToolId.Iperf2 => settings with { Tools = settings.Tools with { Iperf2Executable = path } },
            _ => settings,
        };
    }

    // ---------------- version checks ----------------

    /// <summary>The arguments of the harmless version check (never a script, never an install).</summary>
    public static IReadOnlyList<string> VersionArguments(ExternalToolId id) => id switch
    {
        ExternalToolId.Iperf3 or ExternalToolId.Iperf2 => ["-v"],
        _ => ["--version"],
    };

    /// <summary>Reads the version check output; null when the program is not this tool (identity comes from the output, not the file name).</summary>
    public static ExternalVersion? ParseVersion(ExternalToolId id, string output)
    {
        output ??= "";
        switch (id)
        {
            case ExternalToolId.Nmap:
                return NmapVersion().Match(output) is { Success: true } n ? new(n.Groups[1].Value, true) : null;
            case ExternalToolId.Python:
                var p = PythonVersion().Match(output);
                if (!p.Success) return null;
                return p.Groups[1].Value.StartsWith("3.", StringComparison.Ordinal)
                    ? new(p.Groups[1].Value, true)
                    : new(p.Groups[1].Value, false, $"Python {p.Groups[1].Value} is not Python 3; Python queries need Python 3.");
            case ExternalToolId.PowerShell:
                return PwshVersion().Match(output) is { Success: true } w ? new(w.Groups[1].Value, true) : null;
            case ExternalToolId.Iperf3 or ExternalToolId.Iperf2:
                if (Iperf.ParseVersion("", output) is not { } e) return null;
                var want = id == ExternalToolId.Iperf3 ? IperfEngineKind.Iperf3 : IperfEngineKind.Iperf2;
                return e.Kind == want ? new(e.VersionText, true) : new(e.VersionText, false, $"This is {e.Name}, not {(want == IperfEngineKind.Iperf3 ? "iperf3" : "iperf2")}.");
            default:
                return null;
        }
    }

    [GeneratedRegex(@"Nmap version (\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex NmapVersion();

    [GeneratedRegex(@"^\s*Python (\d+\.\d+(?:\.\d+)?\S*)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex PythonVersion();

    [GeneratedRegex(@"^\s*PowerShell (\d+\.\d+\S*)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex PwshVersion();

    /// <summary>The Microsoft Store "python.exe" placeholder (App Execution Alias) lives here; it is not an installation.</summary>
    public static bool IsStoreAlias(string path) =>
        path.Replace('/', '\\').Contains(@"\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase);

    // ---------------- installing ----------------

    /// <summary>What an installer exit code means; null = the installer outlived the wait and still runs (it is never killed).</summary>
    public static ExternalInstallOutcome InterpretInstall(int? exitCode) => exitCode switch
    {
        null => new(false, "The installer is still running after 60 minutes. It was not stopped; check again when it has finished."),
        0 => new(true, "The installer finished."),
        _ when WinGet.IsRestartCode(exitCode.Value) => new(true, "The installer finished; restart Windows to complete it.", RestartRequired: true),
        _ => unchecked((uint)exitCode.Value) switch
        {
            0x8A150019 or 0x80073D28 => new(false, "Administrator approval is required. Run the install again and approve the Windows prompt."),
            0x8A15010C => new(false, "The installation was cancelled (for example, the administrator prompt was declined). Nothing was installed."),
            0x8A150041 or 0x8A150046 => new(false, "The package or source agreement was not accepted. Read it, then tick 'Accept the agreements' to continue."),
            0x8A150011 => new(false, "The downloaded installer did not match its published SHA-256 hash, so WinGet did not run it."),
            _ => new(false, WinGet.ExitText(exitCode.Value).Replace("Update failed.", "Install failed.", StringComparison.Ordinal)),
        },
    };

    /// <summary>Exit code of an official installer that IPMaster started (NSIS); null = still running after the wait (never killed).</summary>
    public static ExternalInstallOutcome InterpretInstaller(int? exitCode) => exitCode switch
    {
        null => InterpretInstall(null),
        0 => new(true, "The installer finished."),
        1 => new(false, "The installer was cancelled."),
        1223 => new(false, "Administrator approval was declined, so the installer did not start."),
        _ => new(false, string.Create(CultureInfo.InvariantCulture, $"The installer ended with code {exitCode}. Read its messages, then press Check.")),
    };

    /// <summary>
    /// The Install Missing preflight: working tools are skipped and working-but-outdated ones are listed as updates (never installed
    /// here). Tools with a pinned official download or a verified WinGet package are installed; the rest (Npcap, OS components,
    /// unclear detections) are manual. iperf3 is optional on Windows when iperf2 works or can be installed (ESnet does not support
    /// Windows). A tool that is installed but not configured is skipped: saving its path is enough. Never replaces a working installation.
    /// </summary>
    public static IReadOnlyList<ExternalPlanItem> PlanInstallMissing(IEnumerable<ExternalToolState> states, bool windows, bool wingetAvailable)
    {
        ArgumentNullException.ThrowIfNull(states);
        var list = states.ToList();
        // iperf2 works, or is simply missing and this run installs it (not after a failed install or an unclear detection)
        var iperf2Covers = windows && list.Any(s => s.Spec.Id == ExternalToolId.Iperf2
            && (s.Status is ExternalToolStatus.Ready or ExternalToolStatus.NotConfigured
                || (s.Status is ExternalToolStatus.NotInstalled or ExternalToolStatus.Incompatible && s.Spec.Route(windows) == ExternalToolRoute.Download)));
        var plan = new List<ExternalPlanItem>();
        foreach (var s in list)
        {
            var route = s.Spec.Route(windows);
            var missing = s.Status is ExternalToolStatus.NotInstalled or ExternalToolStatus.Incompatible or ExternalToolStatus.InstallFailed;
            plan.Add(s.Status switch
            {
                ExternalToolStatus.Ready when s.Currency == ExternalToolCurrency.UpdateAvailable =>
                    new(s, ExternalPlanAction.Update, $"Works ({s.Version}); {s.Latest} is available. Use Update in its details."),
                ExternalToolStatus.Ready => new(s, ExternalPlanAction.Skip, "Already working."),
                ExternalToolStatus.Unsupported => new(s, ExternalPlanAction.Skip, "Not used on this operating system."),
                ExternalToolStatus.NotConfigured => new(s, ExternalPlanAction.Skip, "Installed: save its path in the details instead of installing again."),
                ExternalToolStatus.Checking => new(s, ExternalPlanAction.Skip, "Not checked yet: press Check All first."),
                _ when route == ExternalToolRoute.Builtin => new(s, ExternalPlanAction.Manual, "Part of Windows (never installed by IPMaster): " + s.Spec.ManualSteps),
                _ when s.Spec.Id == ExternalToolId.Iperf3 && iperf2Covers =>
                    new(s, ExternalPlanAction.Skip, "Optional on Windows: ESnet does not support iperf3 there, so IPMaster uses iperf2."),
                _ when route == ExternalToolRoute.Manual => new(s, ExternalPlanAction.Manual, "No verified automatic install: use the official page."),
                _ when missing && route == ExternalToolRoute.Download =>
                    new(s, ExternalPlanAction.Install, $"Official {s.Spec.Download!.FileName} ({s.Spec.Publisher}); SHA-256 checked before use.", s.Spec.InstallNeedsAdmin),
                _ when missing && !wingetAvailable =>
                    new(s, ExternalPlanAction.Unavailable, "WinGet is not available, so nothing can be installed automatically."),
                _ when missing => new(s, ExternalPlanAction.Install, $"WinGet package {s.Spec.WinGetId} ({s.Spec.Publisher}).", s.Spec.InstallNeedsAdmin),
                _ => new(s, ExternalPlanAction.Manual, s.Reason),
            });
        }

        return plan;
    }

    /// <summary>
    /// Runs the planned installs one at a time. Items that are not installs are reported Skipped at once. Cancelling stops before
    /// the next item (a running installer is never interrupted); a failure does not stop the independent items after it.
    /// <paramref name="install"/> returns whether the tool works afterwards and a message.
    /// </summary>
    public static async Task<ExternalQueueSummary> RunQueueAsync(IReadOnlyList<ExternalPlanItem> items, Func<ExternalPlanItem, CancellationToken, Task<(bool Ok, string Message)>> install,
        Action<int, ExternalQueueState, string> report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(install);
        ArgumentNullException.ThrowIfNull(report);
        int done = 0, failed = 0, skipped = 0, manual = 0, cancelled = 0, updates = 0;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Action == ExternalPlanAction.Install)
            {
                report(i, ExternalQueueState.Pending, "Waiting.");
                continue;
            }

            if (items[i].Action == ExternalPlanAction.Skip) skipped++;
            else if (items[i].Action == ExternalPlanAction.Update) updates++;
            else manual++;
            report(i, ExternalQueueState.Skipped, items[i].Reason);
        }

        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Action != ExternalPlanAction.Install) continue;
            if (ct.IsCancellationRequested)
            {
                cancelled++;
                report(i, ExternalQueueState.Cancelled, "Cancelled before it started.");
                continue;
            }

            report(i, ExternalQueueState.Running, "Installing…");
            try
            {
                var (ok, message) = await install(items[i], ct); // no ConfigureAwait(false): report() runs in the caller's (UI) context
                if (ok) done++;
                else failed++;
                report(i, ok ? ExternalQueueState.Done : ExternalQueueState.Failed, message);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled++;
                report(i, ExternalQueueState.Cancelled, "Cancelled before the installer started.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
            {
                failed++;
                report(i, ExternalQueueState.Failed, ex.Message);
            }
        }

        return new(done, failed, skipped, manual, cancelled, updates);
    }
}
