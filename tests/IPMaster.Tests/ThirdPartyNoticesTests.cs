using IPMaster.Cli;
using IPMaster.Core.Legal;
using IPMaster.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace IPMaster.Tests;

/// <summary>D-142: the packages hold only the program, so it must carry every notice the bundled licences require.</summary>
public class ThirdPartyNoticesTests
{
    private static string Repo([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    private static string Normal(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal);

    [Fact]
    public void The_text_holds_the_notices_file_and_every_licence_file_unchanged()
    {
        var text = ThirdPartyNotices.Text;
        Assert.Contains(Normal(File.ReadAllText(Path.Combine(Repo(), "THIRD-PARTY-NOTICES.md"))), text, StringComparison.Ordinal);
        var licences = Directory.GetFiles(Path.Combine(Repo(), "licenses"), "*.txt");
        Assert.NotEmpty(licences);
        foreach (var f in licences)
        {
            Assert.Contains($"==== {Path.GetFileName(f)} ====", text, StringComparison.Ordinal);
            Assert.Contains(Normal(File.ReadAllText(f)), text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_text_states_the_licence_and_where_the_source_is()
    {
        Assert.Contains("GPL-3.0-only", ThirdPartyNotices.Text, StringComparison.Ordinal);
        Assert.Contains(ThirdPartyNotices.LicenseUrl, ThirdPartyNotices.Text, StringComparison.Ordinal);
        Assert.Contains(ThirdPartyNotices.SourceUrl, ThirdPartyNotices.Text, StringComparison.Ordinal);
        Assert.Contains(Normal(File.ReadAllText(Path.Combine(Repo(), "LICENSE"))), ThirdPartyNotices.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_notices_switch_prints_them_and_exits_0()
    {
        var dir = Directory.CreateTempSubdirectory("ipm-notices-").FullName;
        try
        {
            await using var sp = new ServiceCollection().AddIPMaster(dir).BuildServiceProvider();
            var (o, e) = (new StringWriter(), new StringWriter());
            var code = await new CliApp(sp, o, e).RunAsync(["/notices"], TestContext.Current.CancellationToken);
            Assert.Equal(0, code);
            Assert.Contains(ThirdPartyNotices.Text, o.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
