using IPMaster.Infrastructure.Queries;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (SEC-6): relative PATH entries resolve against the current directory and must never be searched.</summary>
public class PathLookupSafetyTests
{
    private static readonly string Rooted = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);

    [Fact]
    public void Relative_entries_are_dropped_and_rooted_ones_kept()
    {
        var sep = Path.PathSeparator;
        var path = $".{sep}bin{sep} {sep}\"{Rooted}\"{sep}..{Path.DirectorySeparatorChar}tools{sep}{Rooted}";
        Assert.Equal([Rooted, Rooted], ProcessRunner.PathDirectories(path));
        Assert.Equal(ProcessRunner.PathDirectories(path), ExternalToolEnvironment.Split(path)); // the External Tools Manager uses the same filter
    }

    [Fact]
    public void Winget_is_always_started_by_a_full_path()
    {
        // SEC-5: a bare "winget.exe" makes CreateProcess search the app folder and the current directory first.
        var root = Directory.CreateTempSubdirectory("ipm-winget-").FullName;
        try
        {
            var local = Path.Combine(root, "local");
            var onPath = Path.Combine(root, "bin");
            Directory.CreateDirectory(onPath);
            var alias = Path.Combine(local, "Microsoft", "WindowsApps", "winget.exe");

            var none = WinGetService.ResolveExe(local, onPath); // nothing installed: still rooted, so the start fails cleanly
            Assert.Equal(alias, none);

            File.WriteAllText(Path.Combine(onPath, OperatingSystem.IsWindows() ? "winget.exe" : "winget"), "");
            Assert.True(Path.IsPathFullyQualified(WinGetService.ResolveExe(local, onPath)));
            Assert.StartsWith(onPath, WinGetService.ResolveExe(local, onPath), StringComparison.OrdinalIgnoreCase);

            Directory.CreateDirectory(Path.GetDirectoryName(alias)!);
            File.WriteAllText(alias, "");
            Assert.Equal(alias, WinGetService.ResolveExe(local, onPath)); // the App Installer alias first
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_left_installer_output_is_drained_to_the_end_and_a_closed_pipe_is_not_an_error()
    {
        // RT-4: after the wait ends, nobody read the installer's stdout; a full pipe could block it for good
        var data = new MemoryStream(new byte[1024 * 1024]);
        using var big = new StreamReader(data);
        await WinGetService.DrainAsync(big).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(data.Length, data.Position); // read to the end

        var closed = new StreamReader(new MemoryStream([1, 2, 3]));
        closed.Dispose();
        await WinGetService.DrainAsync(closed).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); // swallowed
    }

    [Fact]
    public void A_tool_beside_the_current_directory_is_not_found_through_a_dot_entry()
    {
        var relative = "ipm-path-" + Guid.NewGuid().ToString("N")[..8]; // a folder in the current directory, named relatively
        var dir = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, relative)).FullName;
        try
        {
            var name = "ipm-fake-tool-" + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllText(Path.Combine(dir, OperatingSystem.IsWindows() ? name + ".exe" : name), "");
            Assert.Null(ProcessRunner.FindOnPath(name, relative)); // the same folder, reached only through a relative entry
            Assert.NotNull(ProcessRunner.FindOnPath(name, dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
