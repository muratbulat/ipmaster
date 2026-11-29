using System.Diagnostics;
using System.Globalization;
using System.Text;
using IPMaster.Core.Tools;

namespace IPMaster.Infrastructure.Tools;

/// <summary>The state and output of one running SSH tunnel.</summary>
public sealed record TunnelStatus(TunnelState State, string Detail, DateTime? StartedUtc, DateTime? StoppedUtc);

/// <summary>
/// The port-forwarding service (D-127): starts and stops SSH tunnels by running the system "ssh" command. One tunnel at a time;
/// starting a new one stops the previous. The tunnel lives while the ssh process runs; stopping kills it. The service reports the
/// state and any stderr output. Nothing is sent until Start is called.
/// </summary>
public sealed class PortForwardingService : IAsyncDisposable
{
    private Process? _proc;
    private readonly object _gate = new();
    private readonly StringBuilder _stderr = new();

    public TunnelStatus Status
    {
        get
        {
            lock (_gate)
            {
                if (_proc is null) return new TunnelStatus(TunnelState.Idle, "", null, null);
                var exited = _proc.HasExited;
                return exited
                    ? new TunnelStatus(_proc.ExitCode == 0 ? TunnelState.Stopped : TunnelState.Failed, _stderr.Length > 0 ? _stderr.ToString() : "exit " + _proc.ExitCode, _started, DateTime.UtcNow)
                    : new TunnelStatus(TunnelState.Running, "ssh is running; the tunnel is live.", _started, null);
            }
        }
    }

    private DateTime? _started;

    /// <summary>Start a tunnel: stops any running one, then runs the system ssh command with the tunnel's arguments.</summary>
    public async Task<(bool Ok, string Detail)> StartAsync(TunnelOptions o)
    {
        Stop();
        _stderr.Clear();
        var si = new ProcessStartInfo
        {
            FileName = PortForwarding.SshCommand,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var arg in PortForwarding.Arguments(o)) si.ArgumentList.Add(arg);
        lock (_gate)
        {
            _proc = new Process
            {
                StartInfo = si,
                EnableRaisingEvents = true,
            };
            _proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null) lock (_gate) _stderr.AppendLine(e.Data);
            };
            _proc.Start();
            _proc.BeginErrorReadLine();
            _started = DateTime.UtcNow;
        }

        await Task.CompletedTask;
        var errors = PortForwarding.Validate(o);
        if (errors.Count > 0) return (false, string.Join(" ", errors));
        // the process may fail immediately (no ssh, bad host); give it a moment
        await Task.Delay(300);
        return (_proc is { HasExited: false }, "Tunnel started.");
    }

    /// <summary>Stop the running tunnel (kill the ssh process).</summary>
    public void Stop()
    {
        Process? p;
        lock (_gate)
        {
            p = _proc;
            _proc = null;
        }

        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(3000);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            p.Dispose();
        }
    }

    /// <summary>The ssh command line for one tunnel (for display).</summary>
    public static string Describe(TunnelOptions o) => PortForwarding.CommandLine(o);

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }
}