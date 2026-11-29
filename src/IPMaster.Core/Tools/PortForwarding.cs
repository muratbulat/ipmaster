using System.Globalization;
using System.Text;

namespace IPMaster.Core.Tools;

/// <summary>The kind of SSH tunnel (MobaXterm's port-forwarding tool offers all three).</summary>
public enum TunnelKind
{
    /// <summary>Local: a client on this computer connects to a local port and is forwarded to a remote host:port through the SSH server.</summary>
    Local,

    /// <summary>Remote: the SSH server listens on a port and forwards to a host:port on this computer (reverse tunnel).</summary>
    Remote,

    /// <summary>Dynamic: a SOCKS proxy on this computer; traffic through it is forwarded through the SSH server.</summary>
    Dynamic,
}

/// <summary>The configuration of one SSH tunnel.</summary>
public sealed record TunnelOptions
{
    public TunnelKind Kind { get; init; } = TunnelKind.Local;

    public string SshHost { get; init; } = "";

    public int SshPort { get; init; } = 22;

    public string User { get; init; } = "";

    public string IdentityFile { get; init; } = "";

    /// <summary>Local (and, for remote/dynamic, the server-side) port the tunnel listens on.</summary>
    public int LocalPort { get; init; } = 8080;

    /// <summary>Local: the remote destination host. Remote: the destination host on this computer. Dynamic: unused.</summary>
    public string DestHost { get; init; } = "";

    /// <summary>Local: the remote destination port. Remote: the destination port on this computer. Dynamic: unused.</summary>
    public int DestPort { get; init; }
}

/// <summary>The state of a running tunnel.</summary>
public enum TunnelState
{
    Idle,
    Starting,
    Running,
    Stopped,
    Failed,
}

/// <summary>
/// The port-forwarding tool (D-127): builds and runs SSH tunnels, like MobaXterm's MobaSSHTunnel. It configures the system "ssh"
/// command (OpenSSH) with -L (local), -R (remote) or -D (dynamic/SOCKS) and runs it; the tunnel lives while the ssh process runs.
/// Nothing is sent until the user starts the tunnel. The ssh arguments are built here (pure) so they are testable; the process is
/// started by the service.
/// </summary>
public static class PortForwarding
{
    public const string SshCommand = "ssh";

    /// <summary>The error messages for an invalid tunnel configuration.</summary>
    public static IReadOnlyList<string> Validate(TunnelOptions o)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(o.SshHost)) e.Add("SSH host: enter the SSH server's name or IP address.");
        if (o.SshPort is < 1 or > 65535) e.Add("SSH port: 1 to 65535.");
        if (o.LocalPort is < 1 or > 65535) e.Add("Local port: 1 to 65535.");
        if (o.Kind == TunnelKind.Local)
        {
            if (string.IsNullOrWhiteSpace(o.DestHost)) e.Add("Destination host: the host the SSH server forwards to.");
            if (o.DestPort is < 1 or > 65535) e.Add("Destination port: 1 to 65535.");
        }
        else if (o.Kind == TunnelKind.Remote)
        {
            if (string.IsNullOrWhiteSpace(o.DestHost)) e.Add("Destination host: the host on this computer the server forwards to.");
            if (o.DestPort is < 1 or > 65535) e.Add("Destination port: 1 to 65535.");
        }

        return e;
    }

    /// <summary>
    /// The ssh arguments for one tunnel (without the "ssh" program name). -N: no remote command (a pure tunnel). -o options keep the
    /// tunnel non-interactive and safe. Local: -L localport:desthost:destport. Remote: -R localport:desthost:destport. Dynamic:
    /// -D localport (SOCKS). The destination host is bracketed when it is an IPv6 literal.
    /// </summary>
    public static IReadOnlyList<string> Arguments(TunnelOptions o)
    {
        var inv = CultureInfo.InvariantCulture;
        var userHost = (o.User.Length > 0 ? o.User + "@" : "") + o.SshHost;
        var a = new List<string> { "-p", o.SshPort.ToString(inv), "-N", "-o", "BatchMode=no", "-o", "ConnectTimeout=15", "-o", "StrictHostKeyChecking=accept-new" };
        if (o.IdentityFile.Length > 0) a.AddRange(["-i", o.IdentityFile]);
        switch (o.Kind)
        {
            case TunnelKind.Local:
                a.AddRange(["-L", o.LocalPort.ToString(inv) + ":" + Host(o.DestHost) + ":" + o.DestPort.ToString(inv)]);
                break;
            case TunnelKind.Remote:
                a.AddRange(["-R", o.LocalPort.ToString(inv) + ":" + Host(o.DestHost) + ":" + o.DestPort.ToString(inv)]);
                break;
            case TunnelKind.Dynamic:
                a.AddRange(["-D", o.LocalPort.ToString(inv)]);
                break;
        }

        a.Add(userHost);
        return a;
    }

    /// <summary>The full command line (program + arguments) as it would be shown to the user.</summary>
    public static string CommandLine(TunnelOptions o)
    {
        var sb = new StringBuilder(SshCommand);
        foreach (var arg in Arguments(o))
        {
            sb.Append(' ');
            sb.Append(arg.Contains(' ', StringComparison.Ordinal) ? "\"" + arg + "\"" : arg);
        }

        return sb.ToString();
    }

    private static string Host(string h) => h.Contains(':', StringComparison.Ordinal) ? "[" + h + "]" : h;

    /// <summary>A short human description of a tunnel (for the UI list).</summary>
    public static string Describe(TunnelOptions o)
    {
        var inv = CultureInfo.InvariantCulture;
        return o.Kind switch
        {
            TunnelKind.Local => $"local {o.LocalPort} → {o.DestHost}:{o.DestPort} via {o.SshHost}:{o.SshPort}",
            TunnelKind.Remote => $"remote {o.LocalPort} → {o.DestHost}:{o.DestPort} via {o.SshHost}:{o.SshPort}",
            TunnelKind.Dynamic => $"SOCKS proxy on {o.LocalPort} via {o.SshHost}:{o.SshPort}",
            _ => o.SshHost + ":" + o.SshPort,
        };
    }
}