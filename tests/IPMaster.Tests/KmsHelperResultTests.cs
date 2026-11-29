using System.Diagnostics;
using IPMaster.Infrastructure.Tools;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (N-2): the elevated KMS helper writes its result only into a plain folder, never through a link.</summary>
public class KmsHelperResultTests
{
    [Fact]
    public void The_result_is_written_into_a_plain_request_folder()
    {
        var dir = Directory.CreateTempSubdirectory("ipm-kmsres-").FullName;
        try
        {
            Assert.True(KmsHelper.WriteResult(dir, "{}"));
            Assert.Equal("{}", File.ReadAllText(Path.Combine(dir, KmsHelper.ResultFile)));
            Assert.False(KmsHelper.WriteResult(dir, "{\"x\":1}")); // never over an existing file (or a planted link)
            Assert.Equal("{}", File.ReadAllText(Path.Combine(dir, KmsHelper.ResultFile)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_planted_result_is_ignored_when_the_helper_could_not_write_its_own()
    {
        // review of D-121: exit 3 means "result not written"; a result.json there was put there by someone else
        var dir = Directory.CreateTempSubdirectory("ipm-kmsres-").FullName;
        try
        {
            var path = Path.Combine(dir, KmsHelper.ResultFile);
            File.WriteAllText(path, "{\"Error\":\"\",\"Steps\":[{\"Succeeded\":true}]}");
            var r = await WindowsKmsService.ReadHelperResultAsync(KmsHelper.ResultNotWritten, path);
            Assert.Contains("could not write its result", r.Error, StringComparison.Ordinal);
            Assert.Empty(r.Steps);

            var missing = await WindowsKmsService.ReadHelperResultAsync(0, Path.Combine(dir, "none.json"));
            Assert.Contains("no result", missing.Error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_request_folder_swapped_for_a_junction_is_refused()
    {
        if (!OperatingSystem.IsWindows()) return; // junctions are a Windows feature
        var root = Directory.CreateTempSubdirectory("ipm-kmsjct-").FullName;
        var link = Path.Combine(root, "ipmaster-kms-swapped");
        try
        {
            var target = Directory.CreateDirectory(Path.Combine(root, "protected")).FullName;
            using (var p = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", link, target }, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!)
            {
                p.WaitForExit(10_000);
            }

            Assert.True(Directory.Exists(link), "junction not created");
            Assert.False(KmsHelper.WriteResult(link, "{}"));
            Assert.False(File.Exists(Path.Combine(target, KmsHelper.ResultFile)));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link); // the junction itself (not recursive: never through it)
            Directory.Delete(root, recursive: true);
        }
    }
}
