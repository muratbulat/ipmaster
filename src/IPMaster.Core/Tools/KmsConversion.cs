using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace IPMaster.Core.Tools;

public enum ConversionKind
{
    /// <summary>Nothing to convert (already KMS, subscription, KMS host, unknown).</summary>
    None,

    /// <summary>Retail/OEM/MAK → KMS client: install the catalog GVLK through the licensing service (the existing InstallKey plan).</summary>
    InstallGvlk,

    /// <summary>Windows Server Evaluation → full edition with DISM /Set-Edition and the catalog GVLK (restart required).</summary>
    ServerEvaluation,

    /// <summary>Click-to-Run Office Retail → Volume: reinstall with the Office Deployment Tool and a generated configuration.</summary>
    OfficeDeploymentTool,
}

/// <summary>One possible licence conversion with the preview the user confirms; nothing is changed by building it.</summary>
public sealed record ConversionOption
{
    public ConversionKind Kind { get; init; }

    public string Product { get; init; } = "";

    public string From { get; init; } = "";

    public string To { get; init; } = "";

    /// <summary>Why the conversion is offered, or why it is not possible.</summary>
    public string Reason { get; init; } = "";

    /// <summary>Lines of the preview: every change the conversion makes.</summary>
    public IReadOnlyList<string> Changes { get; init; } = [];

    public GvlkEntry? Key { get; init; }

    /// <summary>The licensing product, for <see cref="ConversionKind.InstallGvlk"/>.</summary>
    public KmsProduct? Source { get; init; }

    /// <summary>DISM edition id (ServerStandard, ServerDatacenter), for <see cref="ConversionKind.ServerEvaluation"/>.</summary>
    public string TargetEdition { get; init; } = "";

    /// <summary>Click-to-Run products removed and added, for <see cref="ConversionKind.OfficeDeploymentTool"/>.</summary>
    public IReadOnlyList<(string Retail, string Volume, string Channel, GvlkEntry Key)> Office { get; init; } = [];

    public string OfficePlatform { get; init; } = "";

    public bool RequiresRestart { get; init; }

    public bool IsPossible => Kind != ConversionKind.None;
}

/// <summary>
/// License Conversion (KMS Activation Manager, D-123): only Microsoft's documented paths with official GVLKs — no activation
/// bypass of any kind. Every option needs the user's volume-licence entitlement confirmation, and the licence is read again
/// afterwards to verify the result.
/// </summary>
public static partial class KmsConversion
{
    public const string ServerConversionDoc = "https://learn.microsoft.com/en-us/windows-server/get-started/upgrade-conversion-options";
    public const string OfficeDeploymentToolDownload = "https://www.microsoft.com/en-us/download/details.aspx?id=49117";
    public const string OfficeLtscDeployDoc = "https://learn.microsoft.com/en-us/office/ltsc/2024/deploy";

    /// <summary>Evaluation editions Microsoft converts with DISM (Server 2016 and later); the target is the same edition.</summary>
    public static string? EvaluationTarget(string editionId) => editionId switch
    {
        _ when string.Equals(editionId, "ServerStandardEval", StringComparison.OrdinalIgnoreCase) => "ServerStandard",
        _ when string.Equals(editionId, "ServerDatacenterEval", StringComparison.OrdinalIgnoreCase) => "ServerDatacenter",
        _ => null,
    };

    /// <summary>All conversion options for the detected products, possible ones first.</summary>
    public static IReadOnlyList<ConversionOption> Options(IReadOnlyList<KmsProduct> products, ClickToRunInfo? c2r, bool isDomainController)
    {
        var list = new List<ConversionOption>();
        foreach (var p in products)
        {
            if (p.Family is KmsFamily.Windows or KmsFamily.WindowsServer)
            {
                list.Add(Windows(p, isDomainController));
            }
            else if (p.Channel is LicenseChannel.Retail or LicenseChannel.Oem && c2r is not null)
            {
                continue; // retail Click-to-Run Office is covered by the deployment option below
            }
            else
            {
                list.Add(Gvlk(p));
            }
        }

        if (c2r is not null) list.AddRange(OfficeOptions(c2r));
        return list.OrderByDescending(o => o.IsPossible).ToList();
    }

    private static ConversionOption Windows(KmsProduct p, bool isDomainController)
    {
        if (p.IsServer && EvaluationTarget(p.Edition) is { } target)
        {
            var name = target == "ServerStandard" ? "Standard" : "Datacenter";
            var none = new ConversionOption { Product = p.Name, From = "Evaluation", To = $"{name} (Volume KMS)" };
            if (isDomainController) return none with { Reason = "A domain controller cannot be converted from an evaluation edition. Microsoft: demote it first, or install a new server." };
            if (!int.TryParse(p.Build, out var build) || build < 14393) return none with { Reason = "Evaluation conversion with DISM is documented for Windows Server 2016 and later." };
            var key = KmsCatalog.MatchWindows(target, build, true, p.Name);
            if (key is null) return none with { Reason = $"No official KMS client key for {name} on build {p.Build}." };
            return none with
            {
                Kind = ConversionKind.ServerEvaluation,
                Key = key,
                TargetEdition = target,
                RequiresRestart = true,
                Reason = "Microsoft-documented conversion of an evaluation edition to the full edition.",
                Changes =
                [
                    $"Edition:  {p.Edition} → {target}",
                    $"Key:      {key.Title} (official KMS client setup key)",
                    $"Command:  {DismCommand(target, key)}",
                    "Restart:  required; DISM restarts the server when it finishes",
                    "After:    activate against your KMS host, then Refresh to verify",
                ],
            };
        }

        return Gvlk(p);
    }

    private static ConversionOption Gvlk(KmsProduct p)
    {
        var plan = Kms.Plan(p);
        var o = new ConversionOption { Product = p.Name, From = Kms.ChannelText(p.Channel), To = "Volume KMS", Source = p, Reason = plan.Reason };
        if (plan.Action != KmsAction.InstallKey) return p.Channel == LicenseChannel.VolumeKmsClient ? o with { Reason = "Already a KMS client. Nothing to convert." } : o;
        return o with
        {
            Kind = ConversionKind.InstallGvlk,
            Key = p.Key,
            Changes =
            [
                $"Channel:  {Kms.ChannelText(p.Channel)} → Volume KMS",
                $"Key:      {p.Key!.Title} (official KMS client setup key, replaces *****-{(p.PartialKey.Length > 0 ? p.PartialKey : "?????")})",
                "After:    activation against the KMS server; the license is read again to verify",
            ],
        };
    }

    [GeneratedRegex(@"^(?<p>ProPlus|Standard|ProjectPro|ProjectStd|VisioPro|VisioStd)(?<y>2019|2021|2024)Retail$", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex RetailId();

    /// <summary>Retail Click-to-Run products with a same-product Volume edition (2019, 2021, 2024), as one ODT run.</summary>
    public static IReadOnlyList<ConversionOption> OfficeOptions(ClickToRunInfo c2r)
    {
        var mapped = new List<(string, string, string, GvlkEntry)>();
        var skipped = new List<string>();
        foreach (var id in c2r.ProductReleaseIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (KmsDetection.IsSubscriptionId(id) || !id.EndsWith("Retail", StringComparison.OrdinalIgnoreCase)) continue;
            var m = RetailId().Match(id);
            var key = m.Success ? KmsCatalog.ByToken($"{m.Groups["p"].Value}:{m.Groups["y"].Value}") : null;
            if (key is null)
            {
                skipped.Add(id);
                continue;
            }

            var year = m.Groups["y"].Value;
            mapped.Add((id, $"{m.Groups["p"].Value}{year}Volume", "PerpetualVL" + year, key));
        }

        var list = new List<ConversionOption>();
        if (mapped.Count > 0)
        {
            var changes = new List<string>();
            foreach (var (r, v, ch, k) in mapped) changes.Add($"Replace:  {r} → {v} (channel {ch}, key {k.Edition})");
            changes.Add("Keeps:    installed languages (MatchInstalled); documents are not touched");
            changes.Add("Run:      setup.exe /configure configuration.xml (Office Deployment Tool, as administrator)");
            changes.Add("After:    Refresh; the products must show Volume KMS, then Activate");
            list.Add(new ConversionOption
            {
                Kind = ConversionKind.OfficeDeploymentTool, Product = string.Join(", ", mapped.Select(x => x.Item4.Edition)), From = "Retail (Click-to-Run)", To = "Volume KMS",
                Office = mapped, OfficePlatform = c2r.Platform, Changes = changes,
                Reason = "Office Retail cannot take a KMS key: the Volume edition is installed with the Office Deployment Tool (Microsoft's supported path).",
            });
        }

        foreach (var id in skipped)
        {
            list.Add(new ConversionOption { Product = id, From = "Retail (Click-to-Run)", To = "", Reason = "No volume-licensed edition of this product. Not converted." });
        }

        return list;
    }

    /// <summary>The DISM command line (shown in the preview; the elevated run uses the same arguments).</summary>
    public static string DismCommand(string targetEdition, GvlkEntry key) => "DISM " + string.Join(' ', DismArguments(targetEdition, key));

    public static IReadOnlyList<string> DismArguments(string targetEdition, GvlkEntry key) => ["/Online", $"/Set-Edition:{targetEdition}", $"/ProductKey:{key.Key}", "/AcceptEula"];

    /// <summary>Checks the DISM request again just before it runs: only the two documented targets and a catalog key for them.</summary>
    public static string? ValidateEdition(string targetEdition, string key) =>
        targetEdition is not ("ServerStandard" or "ServerDatacenter") ? "Only ServerStandard and ServerDatacenter are supported targets."
        : !KmsCatalog.All.Any(e => e.Family == KmsFamily.WindowsServer && e.Key == key && e.Match.Any(t => t.StartsWith(targetEdition + ":", StringComparison.Ordinal)))
            ? "Only the official KMS client setup key of the target edition can be used." : null;

    /// <summary>Office Deployment Tool configuration: remove the retail products, add their Volume editions with the GVLK.</summary>
    public static string OfficeConfiguration(ConversionOption o)
    {
        if (o.Kind != ConversionKind.OfficeDeploymentTool) throw new ArgumentException("Not an Office conversion.", nameof(o));
        var add = new List<XElement>();
        foreach (var group in o.Office.GroupBy(x => x.Channel))
        {
            var a = new XElement("Add", new XAttribute("Channel", group.Key));
            if (o.OfficePlatform is "x64" or "x86") a.Add(new XAttribute("OfficeClientEdition", o.OfficePlatform == "x64" ? "64" : "32"));
            foreach (var (retail, volume, _, key) in group)
            {
                a.Add(new XElement("Product", new XAttribute("ID", volume), new XAttribute("PIDKEY", key.Key),
                    new XElement("Language", new XAttribute("ID", "MatchInstalled"), new XAttribute("TargetProduct", retail))));
            }

            add.Add(a);
        }

        var doc = new XElement("Configuration",
            new XComment(" IPMaster License Conversion: Office Retail → Volume (KMS). Run: setup.exe /configure configuration.xml "),
            add,
            new XElement("Remove", new XAttribute("All", "FALSE"), o.Office.Select(x => new XElement("Product", new XAttribute("ID", x.Retail)))),
            new XElement("Property", new XAttribute("Name", "FORCEAPPSHUTDOWN"), new XAttribute("Value", "FALSE")),
            new XElement("Display", new XAttribute("Level", "Full"), new XAttribute("AcceptEULA", "FALSE")));
        var sb = new StringBuilder();
        using (var w = System.Xml.XmlWriter.Create(sb, new System.Xml.XmlWriterSettings { Indent = true, OmitXmlDeclaration = true })) doc.WriteTo(w);
        return sb.ToString();
    }

    /// <summary>Preview text of one option (the confirmation dialog and the report).</summary>
    public static string Preview(ConversionOption o)
    {
        var sb = new StringBuilder();
        sb.Append("Product:  ").AppendLine(o.Product).Append("Current:  ").AppendLine(o.From);
        if (o.To.Length > 0) sb.Append("Target:   ").AppendLine(o.To);
        foreach (var c in o.Changes) sb.AppendLine(c);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Verification from the licence read after the conversion: the converted product must now be a KMS client (activation is a
    /// separate step and is verified by <see cref="Kms.Verify"/>). Evaluation: the edition must no longer be an evaluation.
    /// </summary>
    public static bool Verified(ConversionOption o, IReadOnlyList<KmsProduct> after) => o.Kind switch
    {
        ConversionKind.ServerEvaluation => after.Any(p => p.IsServer && string.Equals(p.Edition, o.TargetEdition, StringComparison.OrdinalIgnoreCase)),
        ConversionKind.OfficeDeploymentTool => o.Office.All(x => after.Any(p => p.Key == x.Key && p.Channel == LicenseChannel.VolumeKmsClient)),
        ConversionKind.InstallGvlk => after.Any(p => p.Family == o.Source!.Family && p.Key == o.Key && p.Channel == LicenseChannel.VolumeKmsClient),
        _ => false,
    };
}
