using IPMaster.Core.Tools;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Tests;

public class PortForwardingArgumentTests
{
    private static int At(IReadOnlyList<string> args, string token) => args.ToList().IndexOf(token);

    [Fact]
    public void Local_tunnel_builds_L_flag_with_destination()
    {
        var o = new TunnelOptions { Kind = TunnelKind.Local, SshHost = "ssh.example.com", SshPort = 22, User = "alice", LocalPort = 8080, DestHost = "10.0.0.5", DestPort = 443 };
        var args = PortForwarding.Arguments(o);
        Assert.Contains("-L", args);
        var i = At(args, "-L");
        Assert.Equal("8080:10.0.0.5:443", args[i + 1]);
        Assert.Equal("alice@ssh.example.com", args[^1]);
        Assert.Contains("-N", args);
    }

    [Fact]
    public void Remote_tunnel_builds_R_flag()
    {
        var o = new TunnelOptions { Kind = TunnelKind.Remote, SshHost = "h", LocalPort = 9000, DestHost = "127.0.0.1", DestPort = 5432 };
        var args = PortForwarding.Arguments(o);
        var i = At(args, "-R");
        Assert.Equal("9000:127.0.0.1:5432", args[i + 1]);
    }

    [Fact]
    public void Dynamic_tunnel_builds_D_flag_with_no_destination()
    {
        var o = new TunnelOptions { Kind = TunnelKind.Dynamic, SshHost = "h", LocalPort = 1080 };
        var args = PortForwarding.Arguments(o);
        var i = At(args, "-D");
        Assert.Equal("1080", args[i + 1]);
        Assert.DoesNotContain("-L", args);
        Assert.DoesNotContain("-R", args);
    }

    [Fact]
    public void Identity_file_is_included_when_set()
    {
        var o = new TunnelOptions { Kind = TunnelKind.Local, SshHost = "h", LocalPort = 1, DestHost = "d", DestPort = 2, IdentityFile = "~/.ssh/id_ed25519" };
        var args = PortForwarding.Arguments(o);
        var i = At(args, "-i");
        Assert.Equal("~/.ssh/id_ed25519", args[i + 1]);
    }

    [Fact]
    public void Ipv6_destination_host_is_bracketed()
    {
        var o = new TunnelOptions { Kind = TunnelKind.Local, SshHost = "h", LocalPort = 1, DestHost = "2001:db8::1", DestPort = 80 };
        var args = PortForwarding.Arguments(o);
        var i = At(args, "-L");
        Assert.Equal("1:[2001:db8::1]:80", args[i + 1]);
    }

    [Fact]
    public void Missing_ssh_host_and_bad_ports_are_rejected()
    {
        var o = new TunnelOptions { Kind = TunnelKind.Local, SshHost = "", SshPort = 0, LocalPort = 70000, DestHost = "", DestPort = 0 };
        var errors = PortForwarding.Validate(o);
        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.StartsWith("SSH host", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("SSH port", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Local port", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Destination host", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Destination port", StringComparison.Ordinal));
    }

    [Fact]
    public void A_valid_local_config_has_no_errors()
    {
        var o = new TunnelOptions { Kind = TunnelKind.Local, SshHost = "h", SshPort = 22, LocalPort = 8080, DestHost = "d", DestPort = 443 };
        Assert.Empty(PortForwarding.Validate(o));
    }

    [Fact]
    public void Command_line_joins_program_and_arguments()
    {
        var o = new TunnelOptions { Kind = TunnelKind.Dynamic, SshHost = "h", LocalPort = 1080 };
        var line = PortForwarding.CommandLine(o);
        Assert.StartsWith("ssh ", line, StringComparison.Ordinal);
        Assert.Contains("-D 1080", line);
        Assert.EndsWith(" h", line, StringComparison.Ordinal);
    }
}

public class FtpClientListLineTests
{
    [Fact]
    public void A_regular_file_row_is_parsed()
    {
        var e = FtpClient.ParseListLine("-rw-r--r--   1 user     user        1234 Jan  1 00:00 report.txt");
        Assert.NotNull(e);
        Assert.Equal("report.txt", e!.Name);
        Assert.False(e.IsDirectory);
        Assert.Equal(1234, e.Size);
        Assert.Equal("Jan 1 00:00", e.Modified);
    }

    [Fact]
    public void A_directory_row_is_parsed()
    {
        var e = FtpClient.ParseListLine("drwxr-xr-x   2 user     user         4096 Jan  1 00:00 inbox");
        Assert.NotNull(e);
        Assert.True(e!.IsDirectory);
        Assert.Equal("inbox", e.Name);
    }

    [Fact]
    public void A_symlink_row_is_not_a_directory()
    {
        var e = FtpClient.ParseListLine("lrwxrwxrwx   1 user     user           7 Jan  1 00:00 link -> target");
        Assert.NotNull(e);
        Assert.False(e!.IsDirectory);
        Assert.Equal("link -> target", e.Name);
    }

    [Fact]
    public void A_name_with_spaces_is_kept_whole()
    {
        var e = FtpClient.ParseListLine("-rw-r--r--   1 user     user           0 Jan  1 00:00 my report file.txt");
        Assert.NotNull(e);
        Assert.Equal("my report file.txt", e!.Name);
    }

    [Fact]
    public void An_empty_row_returns_null()
    {
        Assert.Null(FtpClient.ParseListLine(""));
        Assert.Null(FtpClient.ParseListLine("   "));
    }

    [Fact]
    public void A_malformed_row_is_kept_as_a_bare_name()
    {
        var e = FtpClient.ParseListLine("something-without-enough-fields");
        Assert.NotNull(e);
        Assert.Equal("something-without-enough-fields", e!.Name);
    }
}

public class CronServerSchedulingTests
{
    [Fact]
    public async Task A_once_job_is_registered_and_starts_unrun()
    {
        await using var s = CronServer.Start();
        s.AddJob(new CronJobOptions { Name = "once", Repeat = CronRepeat.Once, Command = "true" });
        var jobs = s.Jobs;
        Assert.Single(jobs);
        Assert.Equal("once", jobs[0].Name);
        Assert.Equal(0, jobs[0].Runs);
        Assert.Equal("never", jobs[0].LastRunText);
    }
}

public class HttpBuildResponseCrlfTests
{
    [Fact]
    public void Header_lines_use_exactly_one_crlf_not_double()
    {
        var response = HttpFileServer.BuildResponse(new HttpFileResponse(
            200, "OK",
            [("Content-Type", "text/plain; charset=utf-8"), ("Content-Length", "2")],
            System.Text.Encoding.ASCII.GetBytes("hi")));
        var text = System.Text.Encoding.ASCII.GetString(response);
        // Every line must end with a single CRLF; the old AppendLine("\r") produced "\r\r\n" on Windows.
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/plain; charset=utf-8\r\nContent-Length: 2\r\n\r\nhi", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\r\n", text.Replace("\r\n\r\nhi", ""), StringComparison.Ordinal); // no doubled carriage return
    }

    [Fact]
    public void A_405_response_carries_the_allow_header()
    {
        var response = HttpFileServer.BuildResponse(new HttpFileResponse(
            405, "Method Not Allowed",
            [("Content-Type", "text/plain; charset=utf-8"), ("Allow", "GET, HEAD"), ("Content-Length", "0")],
            []));
        var text = System.Text.Encoding.ASCII.GetString(response);
        Assert.StartsWith("HTTP/1.1 405 Method Not Allowed\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Allow: GET, HEAD\r\n", text, StringComparison.Ordinal);
    }
}