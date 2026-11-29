using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using IPMaster.Core.Configuration;
using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Queries;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Desktop.ViewModels;

/// <summary>One line of the External Tools Manager list.</summary>
public sealed partial class ExternalToolRow : ObservableObject
{
    public ExternalToolRow(ExternalToolSpec spec)
    {
        Spec = spec;
        State = new(spec, ExternalToolStatus.Checking, "Not checked yet.");
    }

    public ExternalToolSpec Spec { get; }

    [ObservableProperty] public partial ExternalToolState State { get; set; }

    /// <summary>Install Missing queue state (pending, running, done, skipped, failed, cancelled); empty outside a run.</summary>
    [ObservableProperty] public partial string Queue { get; set; } = "";

    public string Tool => Spec.Name;

    public string Version => State.Version.Length > 0 ? State.Version : "—";

    public string Status => Queue.Length > 0 ? $"{State.StatusText} · {Queue}" : State.StatusText;

    public string Source => State.Source;

    partial void OnStateChanged(ExternalToolState value)
    {
        OnPropertyChanged(nameof(Version));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Source));
    }

    partial void OnQueueChanged(string value) => OnPropertyChanged(nameof(Status));
}

/// <summary>
/// Options → External Tools Manager (D-117). Detection runs off the UI thread and only on request (the window's opening, Check,
/// Check All); paths are saved in the settings features already read; installs go through <see cref="ExternalToolInstaller"/>
/// one at a time after the window's confirmation, and every install is checked again afterwards.
/// </summary>
public sealed partial class ExternalToolsViewModel : ObservableObject
{
    private const int MaxLog = 200_000;
    private readonly ExternalToolDetector _detector;
    private readonly ExternalToolInstaller _installer;
    private readonly Func<AppSettings> _settings;
    private readonly Func<Func<AppSettings, AppSettings>, Task> _update;
    private readonly Action<Action> _ui;
    private readonly StringBuilder _log = new();

    /// <param name="ui">Runs an action on the UI thread: installer progress lines arrive on a background thread; tests run it inline.
    /// Everything else continues on the caller's (UI) context.</param>
    public ExternalToolsViewModel(ExternalToolDetector detector, ExternalToolInstaller installer, Func<AppSettings> settings, Func<Func<AppSettings, AppSettings>, Task> update,
        Action<Action>? ui = null)
    {
        _detector = detector;
        _installer = installer;
        _settings = settings;
        _update = update;
        _ui = ui ?? (a => a());
        Rows = [.. ExternalTools.Catalog.Where(t => t.SupportedOn(IsWindows)).Select(t => new ExternalToolRow(t))];
    }

    public bool IsWindows => _detector.Environment.IsWindows;

    public IReadOnlyList<ExternalToolRow> Rows { get; }

    public ExternalToolRow Row(ExternalToolId id) => Rows.First(r => r.Spec.Id == id);

    public string LogText => _log.ToString();

    /// <summary>Raised with each new log line (on the UI thread).</summary>
    public event Action<string>? Logged;

    public void Log(string line)
    {
        if (_log.Length > MaxLog) _log.Remove(0, _log.Length - (MaxLog / 2));
        _log.AppendLine(line);
        Logged?.Invoke(line);
    }

    public bool WinGetReady => Rows.Any(r => r.Spec.Id == ExternalToolId.WinGet && r.State.Status == ExternalToolStatus.Ready);

    /// <summary>Checks one tool on the thread pool (file, registry and driver reads are synchronous) and shows the result.</summary>
    public async Task<ExternalToolState> CheckAsync(ExternalToolRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        var settings = _settings();
        var state = await Task.Run(() => _detector.DetectAsync(row.Spec.Id, settings, ct), ct);
        row.State = state;
        Log($"{row.Spec.Name}: {state.StatusText}{(state.Version.Length > 0 ? " " + state.Version : "")}{(state.Path.Length > 0 ? " — " + state.Path : "")}. {state.Reason}".TrimEnd());
        return state;
    }

    /// <summary>Checks every tool one after another (bounded: one version check at a time).</summary>
    public async Task CheckAllAsync(Action<int, int>? progress, CancellationToken ct)
    {
        for (var i = 0; i < Rows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(i, Rows.Count);
            await CheckAsync(Rows[i], ct);
        }

        progress?.Invoke(Rows.Count, Rows.Count);
    }

    /// <summary>Browse…: validates the file as this tool, then saves the path where the feature reads it (no restart, no PATH change).</summary>
    public async Task<string> UsePathAsync(ExternalToolRow row, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        var check = await Task.Run(() => _detector.ValidateAsync(row.Spec.Id, path, ct), ct);
        if (check.Status != ExternalToolStatus.Ready)
        {
            Log($"{row.Spec.Name}: {path} rejected. {check.Reason}");
            return "Not saved: " + check.Reason;
        }

        await SavePathAsync(row.Spec.Id, path);
        var state = await CheckAsync(row, ct);
        return $"Saved: {row.Spec.Name} {check.Version} ({path}). {state.StatusText}.";
    }

    public async Task<string> ClearPathAsync(ExternalToolRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        var settings = _settings();
        // either iPerf setting may hold this engine (older files kept one path): clear the one that holds it
        var ids = row.Spec.Id is ExternalToolId.Iperf3 or ExternalToolId.Iperf2 ? new[] { ExternalToolId.Iperf3, ExternalToolId.Iperf2 } : [row.Spec.Id];
        foreach (var id in ids.Where(id => id == row.Spec.Id || ExternalTools.ConfiguredPath(settings, id).Equals(row.State.Path, StringComparison.OrdinalIgnoreCase)))
        {
            await SavePathAsync(id, "");
        }

        var state = await CheckAsync(row, ct);
        return $"{row.Spec.Name}: saved path cleared. {state.StatusText}.";
    }

    private async Task SavePathAsync(ExternalToolId id, string path)
    {
        await _update(s => ExternalTools.WithPath(s, id, path));
        ResetFeatureCaches();
        if (path.Length > 0) Log($"Saved the {ExternalTools.Get(id).Name} path: {path}");
    }

    /// <summary>
    /// The query features cache what they found for a minute: after any install, removal or path change they must look again,
    /// or Nmap queries keep reporting "not found" right after the official installer (audit ETM-5).
    /// </summary>
    private static void ResetFeatureCaches()
    {
        PythonQueryProvider.ResetDetectionCache();
        NmapQueryProvider.ResetDetectionCache();
    }

    /// <summary>The tool uses a saved path (Clear Path is offered only then).</summary>
    public bool HasSavedPath(ExternalToolRow row) => row is not null && row.Spec.Configurable &&
        (row.State.Source == "Saved path" || (row.Spec.Id is not (ExternalToolId.Iperf3 or ExternalToolId.Iperf2) && ExternalTools.ConfiguredPath(_settings(), row.Spec.Id).Length > 0));

    public IReadOnlyList<ExternalPlanItem> Plan() => ExternalTools.PlanInstallMissing(Rows.Select(r => r.State), IsWindows, WinGetReady);

    public Task<ExternalToolOffer> PrepareAsync(ExternalToolRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        var current = row.State;
        return Task.Run(() => _installer.PrepareAsync(row.Spec, current, ct), ct);
    }

    public bool InstallerRunning => _installer.InstallerRunning;

    /// <summary>
    /// Installs one confirmed offer, then checks the tool again. A verified program file (iperf2) gets its path saved. When the new
    /// copy is found but the feature would not see it (not on IPMaster's PATH yet), its path is saved so the feature uses it now;
    /// the log says so. Returns whether the tool works and is current; otherwise the row shows "Installation failed".
    /// </summary>
    public async Task<(bool Ok, string Message)> InstallAsync(ExternalToolRow row, ExternalToolOffer offer, bool acceptAgreements, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(offer);
        Log(offer.Package is { } p ? $"--- install {row.Spec.Name}: {p.Id} {p.Version} ({p.Source})" : $"--- install {row.Spec.Name}: {offer.Download?.Url} {offer.Version} (official download)");
        if (offer.Note.Length > 0) Log(offer.Note);
        var outcome = await Task.Run(() => _installer.InstallAsync(offer, acceptAgreements, line => _ui(() => Log(line)), ct), CancellationToken.None);
        Log(outcome.Message);
        ResetFeatureCaches(); // also when no path is saved (e.g. the official Nmap installer)
        if (outcome.Placed.Length > 0) await SavePathAsync(row.Spec.Id, outcome.Placed);
        var state = await CheckAsync(row, CancellationToken.None);
        if (state.Status == ExternalToolStatus.NotConfigured && state.Path.Length > 0 && state.Source != "Saved path")
        {
            await SavePathAsync(row.Spec.Id, state.Path);
            state = await CheckAsync(row, CancellationToken.None);
        }

        var ok = state.Status == ExternalToolStatus.Ready && state.Currency != ExternalToolCurrency.UpdateAvailable;
        if (!ok && state.Status is ExternalToolStatus.NotInstalled or ExternalToolStatus.Incompatible)
        {
            row.State = state = state with { Status = ExternalToolStatus.InstallFailed, Reason = outcome.Message + " " + state.Reason };
        }

        return (ok, outcome.Message + " " + (ok
            ? $"Verified: {row.Spec.Name} {state.Version} works."
            : $"Checked again: {state.StatusText}{(state.Version.Length > 0 ? " " + state.Version : "")}. {(state.Status == ExternalToolStatus.InstallFailed ? "" : state.Reason)}".TrimEnd()));
    }

    /// <summary>The tool's current copy lives in IPMaster's tools folder (Remove IPMaster Copy is offered only then).</summary>
    public bool IsManaged(ExternalToolRow row) => row is not null && _detector.Environment.IsManaged(row.State.Path);

    /// <summary>Deletes only the files IPMaster downloaded for this tool, clears a saved path that pointed there, and checks again.</summary>
    public async Task<string> RemoveManagedAsync(ExternalToolRow row, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(row);
        var message = await Task.Run(() => _installer.RemoveManaged(row.Spec.Id), ct);
        ResetFeatureCaches();
        if (_detector.Environment.IsManaged(ExternalTools.ConfiguredPath(_settings(), row.Spec.Id))) await SavePathAsync(row.Spec.Id, "");
        Log($"{row.Spec.Name}: {message}");
        var state = await CheckAsync(row, ct);
        return $"{message} {row.Spec.Name}: {state.StatusText}.";
    }

    /// <summary>The confirmed Install Missing queue (see <see cref="ExternalTools.RunQueueAsync"/>).</summary>
    public async Task<ExternalQueueSummary> InstallMissingAsync(IReadOnlyList<ExternalPlanItem> plan, bool acceptAgreements, Action<int, int>? progress, CancellationToken ct,
        IReadOnlyDictionary<ExternalToolId, ExternalToolOffer>? offers = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var total = plan.Count(p => p.Action == ExternalPlanAction.Install);
        var finished = 0;
        var summary = await ExternalTools.RunQueueAsync(plan, async (item, token) =>
        {
            var row = Row(item.Tool.Spec.Id);
            var offer = offers?.GetValueOrDefault(row.Spec.Id) ?? await PrepareAsync(row, token);
            token.ThrowIfCancellationRequested();
            if (!offer.CanInstall) return (false, offer.Problem);
            return await InstallAsync(row, offer, acceptAgreements, token);
        }, (i, state, message) =>
        {
            var row = Row(plan[i].Tool.Spec.Id);
            row.Queue = state.ToString().ToLowerInvariant();
            if (state is ExternalQueueState.Done or ExternalQueueState.Failed or ExternalQueueState.Cancelled && plan[i].Action == ExternalPlanAction.Install) progress?.Invoke(++finished, total);
            if (state != ExternalQueueState.Pending) Log($"{row.Spec.Name}: {state} — {message}");
        }, ct);
        Log(summary.Text);
        return summary;
    }

    public void ClearQueue()
    {
        foreach (var r in Rows) r.Queue = "";
    }
}
