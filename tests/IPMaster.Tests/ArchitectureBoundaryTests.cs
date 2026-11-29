using IPMaster.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (ARC-3, ARC-4): module boundaries and the DI graph are checked by tests, not by convention.</summary>
public class ArchitectureBoundaryTests
{
    private static IReadOnlyList<string> References(Type inAssembly) =>
        inAssembly.Assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToList();

    [Fact]
    public void Core_references_neither_Infrastructure_nor_the_GUI()
    {
        var refs = References(typeof(IPMaster.Core.Targets.TargetParser));
        Assert.DoesNotContain(refs, r => r.StartsWith("IPMaster.", StringComparison.Ordinal)); // pure: no other IPMaster project
        Assert.DoesNotContain(refs, r => r.StartsWith("Avalonia", StringComparison.Ordinal));
    }

    [Fact]
    public void Infrastructure_and_the_CLI_never_reference_Avalonia_or_the_desktop()
    {
        foreach (var t in new[] { typeof(ServiceRegistration), typeof(IPMaster.Cli.CliApp) })
        {
            var refs = References(t);
            Assert.DoesNotContain(refs, r => r.StartsWith("Avalonia", StringComparison.Ordinal) || r.StartsWith("CommunityToolkit", StringComparison.Ordinal));
            Assert.DoesNotContain("IPMaster.Desktop", refs);
            Assert.DoesNotContain("IPMaster", refs); // the desktop executable's assembly name
        }
    }

    [Fact]
    public void Core_does_no_file_io_outside_its_documented_exporter_exception()
    {
        // ARC-1 (D-121): the result exporters' path overloads are the one accepted exception; nothing new may join them
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "IPMaster.slnx"))) root = Path.GetDirectoryName(root) ?? throw new DirectoryNotFoundException("repository root");
        var core = Path.Combine(root, "src", "IPMaster.Core");
        // any File./Directory. call (Copy, Exists, Enumerate… included) and path-taking stream/info types; comments are ignored
        var io = new System.Text.RegularExpressions.Regex(@"\bFile\.\w+\(|\bDirectory\.\w+\(|\bnew (FileStream|StreamWriter|StreamReader|FileInfo|DirectoryInfo)\(");
        var comment = new System.Text.RegularExpressions.Regex(@"^\s*///.*$|(?<!:)//.*$");
        var offenders = Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => !f.EndsWith(Path.Combine("Results", "Exporters.cs"), StringComparison.Ordinal))
            .Where(f => File.ReadLines(f).Any(line => io.IsMatch(comment.Replace(line, ""))))
            .Select(f => Path.GetRelativePath(core, f)).ToList();
        Assert.True(offenders.Count == 0, "File I/O in Core (move it to Infrastructure): " + string.Join(", ", offenders));
    }

    [Fact]
    public void Every_remote_family_is_generated_for_vbscript_and_jscript_and_resolves_to_a_query_kind()
    {
        // audit TST-8 (VBS-03): "all 12 Remote families generated" had no test; Remote.WMI alone ran through the bridge
        var families = IPMaster.Infrastructure.Queries.ScriptPreludes.RemoteFamilies;
        Assert.Equal(12, families.Length);
        Assert.Equal(families.Order(StringComparer.OrdinalIgnoreCase), IPMaster.Core.Queries.QueryColumns.RemoteFamilies.Keys.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var vbs = IPMaster.Infrastructure.Queries.ScriptPreludes.VbScript("00");
        var js = IPMaster.Infrastructure.Queries.ScriptPreludes.JScript("00");
        foreach (var f in families)
        {
            Assert.Contains($"Public Function {f}(n)", vbs, StringComparison.Ordinal);
            Assert.Contains($"\"{f}\"", js, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Every_registered_service_can_be_built()
    {
        var dir = Directory.CreateTempSubdirectory("ipm-di-").FullName;
        try
        {
            using var sp = new ServiceCollection().AddIPMaster(dir).BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            Assert.NotNull(sp.GetService<IPMaster.Infrastructure.Tools.ExternalToolInstaller>());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
