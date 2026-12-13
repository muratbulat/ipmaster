using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text.Json;
using IPMaster.Core.Updates;

namespace IPMaster.Infrastructure.Updates;

/// <summary>
/// Asks GitHub for the latest stable release (D-141): one GET with a 5-second limit, If-None-Match with the cached ETag, the
/// system proxy and the operating system's certificate validation (never overridden). Every failure becomes a typed
/// <see cref="UpdateOutcome.Failed"/> result, never an exception. Concurrent callers (several windows) share one request.
/// Nothing is downloaded or run: the result only names the release page.
/// </summary>
public sealed class UpdateChecker(HttpMessageHandler? handler = null, string? currentVersion = null) : IDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const int MaxResponseBytes = 1024 * 1024;

    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan, // the per-request token carries the limit, so cancellation and timeout stay distinct
        MaxResponseContentBufferSize = MaxResponseBytes,
    };

    private readonly Lock _gate = new();
    private Task<(UpdateResult, UpdateSettings)>? _running;
    private bool _runningManual;

    /// <summary>The file in the settings folder that records the last automatic check for every IPMaster process (each window is one).</summary>
    public const string ClaimFile = "ipmaster.update-check";

    /// <summary>
    /// Claims today's automatic check across processes: false when another process checked less than a day ago or is checking now.
    /// The file holds only the time of the claim; an unreadable one is replaced.
    /// </summary>
    public static bool TryClaimAutomatic(string directory, DateTimeOffset now)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var f = new FileStream(Path.Combine(directory, ClaimFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var reader = new StreamReader(f, leaveOpen: true);
            if (DateTimeOffset.TryParse(reader.ReadToEnd().Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var last)
                && now - last < UpdateRules.Interval && last <= now + TimeSpan.FromMinutes(5))
            {
                return false;
            }

            f.SetLength(0);
            using var writer = new StreamWriter(f, leaveOpen: true);
            writer.Write(now.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            return true;
        }
        catch (IOException)
        {
            return false; // another process holds it: that one checks
        }
        catch (UnauthorizedAccessException)
        {
            return false; // a read-only folder: no automatic check rather than one at every start
        }
    }

    /// <summary>This build's version (informational version without the commit, e.g. "0.10.0").</summary>
    public string CurrentVersion { get; } = currentVersion ?? typeof(UpdateChecker).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>
    /// Checks unless an automatic check is not due. Returns the result and the settings to save (cache, ETag, last check);
    /// a cancelled check returns the settings unchanged. A call while another runs gets that call's task.
    /// </summary>
    public Task<(UpdateResult Result, UpdateSettings Settings)> CheckAsync(UpdateSettings settings, bool manual, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!manual && !UpdateRules.Due(settings, now)) return Task.FromResult((new UpdateResult(UpdateOutcome.NotChecked), settings));
        lock (_gate)
        {
            // a manual check never takes the automatic one's answer: that one hides a skipped version
            if (_running is { IsCompleted: false } running && _runningManual == manual) return running.WaitAsync(cancellationToken);
            _runningManual = manual;
            return _running = RunAsync(settings, manual, now, cancellationToken);
        }
    }

    private async Task<(UpdateResult, UpdateSettings)> RunAsync(UpdateSettings s, bool manual, DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        var next = Copy(s);
        next.LastCheck = now;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, UpdateRules.LatestApi);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("IPMaster", CurrentVersion)); // GitHub refuses requests without one
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            var cached = s.LatestTag.Length > 0 && s.ETag.Length > 0;
            if (cached && EntityTagHeaderValue.TryParse(s.ETag, out var etag)) request.Headers.IfNoneMatch.Add(etag);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && cached)
            {
                return (UpdateRules.Evaluate(CurrentVersion, s.LatestTag, s.LatestUrl, false, false, s.SkippedVersion, manual), next);
            }

            if (response.StatusCode == HttpStatusCode.NotFound) return (new UpdateResult(UpdateOutcome.UpToDate, Detail: "No stable release is published yet."), next);
            if (!response.IsSuccessStatusCode) return (Failed(Describe(response)), next);
            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            var url = root.TryGetProperty("html_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "";
            var draft = root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True;
            var pre = root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
            var result = UpdateRules.Evaluate(CurrentVersion, tag, url, draft, pre, s.SkippedVersion, manual);
            if (!draft && !pre && UpdateRules.Parse(tag, out var label) is not null && label.Length == 0)
            {
                next.LatestTag = tag;
                next.LatestUrl = UpdateRules.SafeUrl(url);
                next.ETag = response.Headers.ETag?.ToString() ?? "";
            }

            return (result, next);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (new UpdateResult(UpdateOutcome.NotChecked, Detail: "Cancelled."), s); // closing the application: nothing to record
        }
        catch (OperationCanceledException)
        {
            return (Failed($"GitHub did not answer within {Timeout.TotalSeconds:0} seconds."), next);
        }
        catch (HttpRequestException ex)
        {
            return (Failed(ex.InnerException is AuthenticationException
                ? "The secure connection to GitHub could not be verified (certificate or proxy). Nothing was downloaded."
                : "GitHub could not be reached: " + ex.Message), next);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            return (Failed("GitHub sent an answer that could not be read."), next);
        }
    }

    private static UpdateResult Failed(string detail) => new(UpdateOutcome.Failed, Detail: detail);

    private static string Describe(HttpResponseMessage r) => r.StatusCode switch
    {
        HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "GitHub's request limit for this network is reached; try again later.",
        HttpStatusCode.ProxyAuthenticationRequired => "The proxy server requires authentication.",
        >= HttpStatusCode.InternalServerError => "GitHub is unavailable at the moment; try again later.",
        _ => $"GitHub answered {(int)r.StatusCode} {r.ReasonPhrase}.",
    };

    private static UpdateSettings Copy(UpdateSettings s) => new()
    {
        AutoCheck = s.AutoCheck, SkippedVersion = s.SkippedVersion, LastCheck = s.LastCheck, ETag = s.ETag, LatestTag = s.LatestTag, LatestUrl = s.LatestUrl,
    };

    public void Dispose() => _http.Dispose();
}
