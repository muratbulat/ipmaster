using System.Text.RegularExpressions;

namespace IPMaster.Tests;

/// <summary>
/// IPM-REL: docs/QUALITY.md states the supply-chain safeguards as they are. Offline: only repository files are read (the release
/// workflow, the changelog and the document), never the published release.
/// </summary>
public class SupplyChainDocsTests
{
    [Fact]
    public void Quality_page_matches_the_release_workflow_and_keeps_provenance_apart_from_code_signing()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "IPMaster.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var workflow = File.ReadAllText(Path.Combine(root.FullName, ".github", "workflows", "release.yml"));
        var changelog = File.ReadAllText(Path.Combine(root.FullName, "CHANGELOG.md"));
        var quality = Regex.Replace(File.ReadAllText(Path.Combine(root.FullName, "docs", "QUALITY.md")), @"\s+", " ");

        Assert.Contains("attest-build-provenance", workflow, StringComparison.Ordinal);
        // "each of its files, the SBOM included, has an attestation": the SBOM is written into the folder the attestation covers
        var subject = Regex.Match(workflow, @"subject-path:\s*(\S+)/\*").Groups[1].Value;
        Assert.NotEmpty(subject);
        Assert.Matches(@"\$sbom = Join-Path " + Regex.Escape(subject) + " ", workflow);
        Assert.True(workflow.IndexOf("Generate the SBOM", StringComparison.Ordinal) < workflow.IndexOf("attest-build-provenance", StringComparison.Ordinal));
        Assert.Contains("gh attestation verify", quality, StringComparison.Ordinal);
        // once a release is listed, provenance is not "not generated yet" (0.11.0 was the first release with attestations)
        Assert.Matches(@"(?m)^## \[\d+\.\d+\.\d+\] - \d{4}-\d{2}-\d{2}", changelog);
        Assert.DoesNotContain("none generated yet", quality, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no release has been published with it", quality, StringComparison.OrdinalIgnoreCase);
        // build provenance proves where a file was built; it is not Authenticode or Apple code signing
        Assert.Contains("it is not code signing", quality, StringComparison.Ordinal);
        Assert.Contains("not code-signed", quality, StringComparison.Ordinal);
    }
}
