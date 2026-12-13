using System.Reflection;
using Avalonia.Interactivity;
using IPMaster.Core.Updates;
using IPMaster.Infrastructure.Management;
using IPMaster.Infrastructure.Updates;
using Microsoft.Extensions.DependencyInjection;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Update check (D-141): automatic once a day, 3 seconds after the window opens, only in builds published as stable releases;
/// Help → Check for updates any time. A newer stable release shows a non-modal notice that opens the release page in the browser.
/// Nothing is downloaded, run or installed. The CLI never gets here (it does not open this window).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "The update token source has no timer; it is cancelled when the window closes.")]
public partial class MainWindow
{
    public static readonly TimeSpan UpdateDelay = TimeSpan.FromSeconds(3);

    /// <summary>"stable" in release builds (publish.ps1 -Channel stable), "dev" otherwise.</summary>
    public static string UpdateChannel { get; } =
        typeof(MainWindow).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "IPMaster.UpdateChannel")?.Value ?? "dev";

    private readonly CancellationTokenSource _updateCts = new();
    private UpdateOffer? _offer;

    /// <summary>Tests set a checker with a scripted handler; the application uses the shared one.</summary>
    internal UpdateChecker? CheckerOverride { get; set; }

    private UpdateChecker? Checker => CheckerOverride ?? Vm?.Services.GetService<UpdateChecker>();

    private void StartAutomaticUpdateCheck()
    {
        Closed += (_, _) => _updateCts.Cancel(); // not disposed: a check finishing late may still read the token
        _ = RunAutomaticCheckAsync(UpdateChannel, UpdateDelay, _updateCts.Token);
    }

    /// <summary>
    /// The automatic check, on the UI thread throughout (the view model is read here; the request itself is asynchronous). Skipped in
    /// non-stable builds, when turned off, when the settings cannot be saved (locked or a newer version's file: it would repeat at
    /// every start), and when another IPMaster process checked in the last day or is checking now.
    /// </summary>
    internal async Task<UpdateResult> RunAutomaticCheckAsync(string channel, TimeSpan delay, CancellationToken ct)
    {
        try
        {
            if (channel != "stable") return new UpdateResult(UpdateOutcome.NotChecked);
            await Task.Delay(delay, ct);
            if (Vm is not { CanSaveSettings: true } vm || !UpdateRules.Due(vm.Settings.Updates, DateTimeOffset.UtcNow)) return new UpdateResult(UpdateOutcome.NotChecked);
            var dir = vm.SettingsDirectory;
            if (!await Task.Run(() => UpdateChecker.TryClaimAutomatic(dir, DateTimeOffset.UtcNow), ct)) return new UpdateResult(UpdateOutcome.NotChecked);
            return await CheckForUpdatesAsync(manual: false, ct);
        }
        catch (OperationCanceledException)
        {
            return new UpdateResult(UpdateOutcome.NotChecked); // the window closed first
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new UpdateResult(UpdateOutcome.Failed, Detail: ex.Message); // never an unobserved fault from a background check
        }
    }

    /// <summary>Runs one check and saves the cache; shows the notice for an offer. Called on the UI thread; never throws for network problems.</summary>
    internal async Task<UpdateResult> CheckForUpdatesAsync(bool manual, CancellationToken ct)
    {
        if (Vm is not { } vm || Checker is not { } checker) return new UpdateResult(UpdateOutcome.NotChecked);
        var before = vm.Settings.Updates;
        var (result, settings) = await checker.CheckAsync(before, manual, DateTimeOffset.UtcNow, ct); // resumes on the UI thread
        if (!ReferenceEquals(settings, before))
        {
            await vm.UpdateSettingsAsync(x => x with
            {
                Updates = new UpdateSettings
                {
                    AutoCheck = x.Updates.AutoCheck, SkippedVersion = x.Updates.SkippedVersion, // the user may have changed these meanwhile
                    LastCheck = settings.LastCheck, ETag = settings.ETag, LatestTag = settings.LatestTag, LatestUrl = settings.LatestUrl,
                },
            });
        }

        if (result.Offer is { } offer) ShowUpdate(offer, checker.CurrentVersion);
        return result;
    }
    internal void ShowUpdate(UpdateOffer offer, string current)
    {
        _offer = offer;
        UpdateText.Text = $"IPMaster {offer.Version} is available. This is version {current}.";
        UpdateBanner.IsVisible = true;
    }

    private async void OnCheckForUpdates(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        Vm.StatusText = "Checking for updates…";
        var result = await CheckForUpdatesAsync(manual: true, _updateCts.Token);
        var current = Checker?.CurrentVersion ?? "";
        Vm.StatusText = "";
        switch (result.Outcome)
        {
            case UpdateOutcome.Available:
                Vm.StatusText = $"IPMaster {result.Offer!.Version} is available.";
                break;
            case UpdateOutcome.UpToDate:
                await ShowMessageAsync("Check for updates", result.Detail.Length > 0 && result.Detail.StartsWith("No stable", StringComparison.Ordinal)
                    ? result.Detail
                    : $"IPMaster {current} is the latest stable version.");
                break;
            case UpdateOutcome.Failed:
                await ShowMessageAsync("Check for updates", $"The update check did not finish. {result.Detail}\n\nReleases: {UpdateRules.ReleasesPage}");
                break;
            default:
                break; // closing
        }
    }

    private async void OnToggleAutoUpdate(object? sender, RoutedEventArgs e)
    {
        if (Vm is null) return;
        var on = !Vm.Settings.Updates.AutoCheck;
        await Vm.UpdateSettingsAsync(x => x with { Updates = Copy(x.Updates, autoCheck: on) });
        AutoUpdateItem.IsChecked = Vm.Settings.Updates.AutoCheck;
    }

    private void OnDownloadUpdate(object? sender, RoutedEventArgs e)
    {
        if (_offer is null || Vm is null) return;
        Vm.StatusText = Shell.OpenUrl(UpdateRules.SafeUrl(_offer.Url)).Message; // the release page on github.com; nothing is downloaded here
        UpdateBanner.IsVisible = false;
    }

    private async void OnSkipUpdate(object? sender, RoutedEventArgs e)
    {
        if (_offer is not { } offer || Vm is null) return;
        UpdateBanner.IsVisible = false;
        await Vm.UpdateSettingsAsync(x => x with { Updates = Copy(x.Updates, skipped: offer.Version) });
        Vm.StatusText = $"Version {offer.Version} will not be offered again. Help → Check for updates still shows it.";
    }

    private void OnDismissUpdate(object? sender, RoutedEventArgs e) => UpdateBanner.IsVisible = false;

    private static UpdateSettings Copy(UpdateSettings s, bool? autoCheck = null, string? skipped = null) => new()
    {
        AutoCheck = autoCheck ?? s.AutoCheck, SkippedVersion = skipped ?? s.SkippedVersion, LastCheck = s.LastCheck, ETag = s.ETag, LatestTag = s.LatestTag, LatestUrl = s.LatestUrl,
    };
}
