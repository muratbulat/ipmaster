using System.Globalization;

namespace IPMaster.Core.Updates;

/// <summary>Update check settings and cache (D-141). Persisted: set accessors (D-016); the defaults apply to older files.</summary>
public sealed class UpdateSettings
{
    /// <summary>Check GitHub for a newer stable release at most once a day, a few seconds after the main window opens.</summary>
    public bool AutoCheck { get; set; } = true;

    /// <summary>The version the user chose to skip ("Skip this version"): it is never offered automatically again.</summary>
    public string SkippedVersion { get; set; } = "";

    /// <summary>When the last check finished (any outcome but a cancellation); the 24-hour limit counts from here.</summary>
    public DateTimeOffset? LastCheck { get; set; }

    /// <summary>The ETag of the last successful answer, sent as If-None-Match; a 304 reuses the cached release.</summary>
    public string ETag { get; set; } = "";

    /// <summary>The newest stable release seen (tag as published, e.g. "v0.11.0") and its page, cached for the ETag.</summary>
    public string LatestTag { get; set; } = "";

    public string LatestUrl { get; set; } = "";
}

/// <summary>A stable release that is newer than this build.</summary>
public sealed record UpdateOffer(string Version, string Url);

public enum UpdateOutcome
{
    /// <summary>A newer stable release exists (<see cref="UpdateResult.Offer"/>).</summary>
    Available,

    UpToDate,

    /// <summary>Not checked: automatic checks are off, the last one was less than a day ago, or this build is not a stable one.</summary>
    NotChecked,

    /// <summary>No answer that could be used (offline, proxy, TLS, rate limit, service unavailable); <see cref="UpdateResult.Detail"/> says which.</summary>
    Failed,
}

public sealed record UpdateResult(UpdateOutcome Outcome, UpdateOffer? Offer = null, string Detail = "");

/// <summary>Pure version and scheduling rules of the update check (D-141).</summary>
public static class UpdateRules
{
    public const string Repository = "muratbulat/ipmaster";
    public const string LatestApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    public const string ReleasesPage = "https://github.com/" + Repository + "/releases/latest";
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>
    /// Parses "v1.2.3", "1.2", "1.2.3-beta.1" or "1.2.3+abc" (build metadata ignored). <paramref name="prerelease"/> is the
    /// label after '-', empty for a stable version. Null when it is not a version.
    /// </summary>
    public static Version? Parse(string? text, out string prerelease)
    {
        prerelease = "";
        var s = (text ?? "").Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            prerelease = s[(dash + 1)..];
            s = s[..dash];
            if (prerelease.Length == 0) return null;
        }

        var parts = s.Split('.');
        if (parts.Length is < 2 or > 3) return null;
        var n = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out n[i])) return null;
        }

        return new Version(n[0], n[1], n[2]);
    }

    /// <summary>
    /// The offer when <paramref name="latestTag"/> is a stable version newer than <paramref name="current"/>; drafts, pre-releases
    /// and tags with a pre-release label are never offered, and the skipped version only when <paramref name="manual"/>.
    /// </summary>
    public static UpdateResult Evaluate(string current, string latestTag, string url, bool draft, bool prerelease, string skipped, bool manual)
    {
        var mine = Parse(current, out _);
        var latest = Parse(latestTag, out var label);
        if (mine is null || latest is null) return new UpdateResult(UpdateOutcome.Failed, Detail: "The release has no version number that can be compared.");
        if (draft || prerelease || label.Length > 0 || latest <= mine) return new UpdateResult(UpdateOutcome.UpToDate);
        var version = latest.ToString(3);
        if (!manual && Parse(skipped, out _) is { } skip && skip == latest) return new UpdateResult(UpdateOutcome.UpToDate, Detail: $"Version {version} is skipped.");
        return new UpdateResult(UpdateOutcome.Available, new UpdateOffer(version, SafeUrl(url)));
    }

    /// <summary>Only a release page of this repository is opened; anything else falls back to the releases page.</summary>
    public static string SafeUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host == "github.com"
        && u.AbsolutePath.StartsWith("/" + Repository + "/releases/", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(u.UserInfo)
            ? u.ToString()
            : ReleasesPage;

    /// <summary>An automatic check is due when it is on and the last one finished at least a day ago (or in the future: a changed clock).</summary>
    public static bool Due(UpdateSettings s, DateTimeOffset now) =>
        s.AutoCheck && (s.LastCheck is not { } last || now - last >= Interval || last > now + TimeSpan.FromMinutes(5));
}
