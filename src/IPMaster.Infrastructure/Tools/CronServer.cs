using System.Diagnostics;
using System.Globalization;

namespace IPMaster.Infrastructure.Tools;

/// <summary>The repeat interval of a cron job.</summary>
public enum CronRepeat
{
    /// <summary>Run once at the start time, then stop.</summary>
    Once,

    /// <summary>Run every N seconds.</summary>
    EverySecond,

    /// <summary>Run every N minutes.</summary>
    EveryMinute,

    /// <summary>Run every N hours.</summary>
    EveryHour,

    /// <summary>Run every day at a time of day.</summary>
    Daily,
}

/// <summary>The configuration of one cron job.</summary>
public sealed record CronJobOptions
{
    public string Name { get; init; } = "";

    public CronRepeat Repeat { get; init; } = CronRepeat.Once;

    /// <summary>EverySecond/EveryMinute/EveryHour: the interval. Daily: the hour of day. Once: unused (run immediately).</summary>
    public int Interval { get; init; }

    /// <summary>Daily: the minute of the hour.</summary>
    public int Minute { get; init; }

    public string Command { get; init; } = "";
}

/// <summary>The state of one cron job.</summary>
public sealed record CronJobState(string Name, int Runs, DateTime? LastRunUtc, string LastOutput)
{
    public string LastRunText => LastRunUtc is { } t ? t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC" : "never";
}

/// <summary>
/// The Cron server (D-132): a minimal cron-like scheduler, like MobaXterm's Cron server. It holds a set of jobs (a repeat rule and a
/// command) and runs the commands when due: Once runs immediately, EverySecond/Minute/Hour run on an interval, Daily runs at a time of
/// day. Each run starts the command as a process and captures its output. Nothing runs until the server is started. Stopping cancels
/// the tick loop.
/// </summary>
public sealed class CronServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private readonly object _gate = new();
    private readonly List<(CronJobOptions Options, DateTime? NextUtc, int Runs, DateTime? LastRunUtc, string LastOutput)> _jobs = [];

    /// <summary>The state of every job (a snapshot).</summary>
    public IReadOnlyList<CronJobState> Jobs
    {
        get
        {
            lock (_gate) return _jobs.Select(j => new CronJobState(j.Options.Name, j.Runs, j.LastRunUtc, j.LastOutput)).ToArray();
        }
    }

    /// <summary>Starts the cron server and its tick loop. Jobs are added with <see cref="AddJob"/>.</summary>
    public static CronServer Start()
    {
        var s = new CronServer();
        s._loop = Task.Run(s.TickLoopAsync);
        return s;
    }

    private CronServer()
    {
    }

    /// <summary>Adds a job. Once jobs are scheduled to run on the next tick; the others get their first run time computed.</summary>
    public void AddJob(CronJobOptions o)
    {
        var next = ComputeNext(o, DateTime.UtcNow);
        lock (_gate) _jobs.Add((o, next, 0, null, ""));
    }

    private static DateTime? ComputeNext(CronJobOptions o, DateTime now) => o.Repeat switch
    {
        CronRepeat.Once => now, // run on the next tick
        CronRepeat.EverySecond => now.AddSeconds(o.Interval),
        CronRepeat.EveryMinute => now.AddMinutes(o.Interval),
        CronRepeat.EveryHour => now.AddHours(o.Interval),
        CronRepeat.Daily => DailyNext(o, now),
        _ => now,
    };

    private static DateTime DailyNext(CronJobOptions o, DateTime now)
    {
        var today = new DateTime(now.Year, now.Month, now.Day, o.Interval, o.Minute, 0, DateTimeKind.Utc);
        return today > now ? today : today.AddDays(1);
    }

    private async Task TickLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var now = DateTime.UtcNow;
            List<(CronJobOptions Options, DateTime? NextUtc, int Runs, DateTime? LastRunUtc, string LastOutput)> due;
            lock (_gate)
            {
                due = _jobs.Where(j => j.NextUtc is { } n && n <= now).Select(j => j).ToList();
            }

            foreach (var job in due)
            {
                var output = RunCommand(job.Options.Command);
                var next = job.Options.Repeat == CronRepeat.Once ? null : ComputeNext(job.Options, DateTime.UtcNow);
                lock (_gate)
                {
                    var i = _jobs.FindIndex(j => ReferenceEquals(j.Options, job.Options));
                    if (i >= 0)
                    {
                        var j = _jobs[i];
                        _jobs[i] = (j.Options, next, j.Runs + 1, DateTime.UtcNow, output);
                    }
                }
            }
        }
    }

    private static string RunCommand(string command)
    {
        if (command.Length == 0) return "(no command)";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                Arguments = "-c " + ShellQuote(command),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return "(failed to start)";
            // Read both streams concurrently so a command that fills the stderr pipe cannot deadlock against the stdout read.
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30000))
            {
                try { p.Kill(entireProcessTree: true); } catch (Exception) { }
                return "(timed out after 30s)";
            }
            var stdout = stdoutTask.GetAwaiter().GetResult();
            var stderr = stderrTask.GetAwaiter().GetResult();
            var text = stdout.Length > 0 ? stdout : stderr;
            return text.Length > 0 ? text.Trim() : "(no output, exit " + p.ExitCode + ")";
        }
        catch (Exception ex)
        {
            return "(error: " + ex.Message + ")";
        }
    }

    private static string ShellQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_loop is { } loop) await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _cts.Dispose();
    }
}