using System.Text.RegularExpressions;

namespace IPMaster.Tests;

/// <summary>
/// IPM-TEXT-001/009: UI labels (buttons, check boxes, options, menus, tabs, tooltips, form labels, table headers) use sentence
/// case. A word after the first that starts with a capital is allowed only when it is an acronym, a product, protocol or
/// standard name, or part of a feature name (the window titles below); a justified exception carries "ux-exception:".
/// </summary>
public partial class UxWritingLintTests
{
    // label positions in the Desktop sources
    [GeneratedRegex(@"(?:Ui\.Button\(|ToolKit\.\w*Button\(|CopyButton\([^;\n]*?,\s*|ExportButton\([^;\n]*?""[^""]*"",\s*|Content=|Content = |\.(?:Add|AddPair)\(|(?<!x:)Header=|Header = |ToolTip\.Tip=|ToolTip\.SetTip\(\w+,\s*|ToolKit\.(?:Text|Number|Combo)\(|Ui\.Grid\([^;\n]*?\(|\),\s*\(|AddTabs\([^;\n]*?\()""(?<l>[^""{}\n]{2,})""")]
    private static partial Regex LabelRx();

    [GeneratedRegex(@"^[A-Z][a-z]")]
    private static partial Regex TitleWordRx();

    /// <summary>
    /// Single words that keep their capital: proper nouns, products, protocols and key names. Acronyms are caught by the
    /// pattern (no lowercase second letter). Generic words ("Address", "Name", "Server") are never here; when they are part of
    /// a feature name, the whole name is in <see cref="FeatureNames"/>.
    /// </summary>
    private static readonly HashSet<string> Names = new(StringComparer.Ordinal)
    {
        "IPMaster", "Windows", "Microsoft", "Office", "PowerShell", "Python", "Nmap", "Npcap", "WinGet", "NetBIOS", "Excel", "Redfish", "WinRM",
        "Kerberos", "Negotiate", "Basic", "Digest", "Bearer", "Linux", "macOS", "Gotify", "Ethernet", "Bluetooth", "Cisco", "Visio", "Project",
        "Mbit", "Gbit", "KiB", "MiB", "GiB", "TiB", "UTF", "BOM", "Ctrl", "Shift", "Alt", "Enter", "Esc", "Tab", "Home", "End", "Insert", "F1", "Monday",
        "Ubuntu", "Debian", "Fedora", "Unix", "Apple", "Google", "Cloudflare", "Quad9", "OpenDNS", "Azure", "AWS", "Gmail", "Outlook", "Exchange",
        "Hyper", "VMware", "VirtualBox", "Docker", "Raspberry", "Pi", "Mikrotik", "Ubiquiti", "Juniper", "Aruba", "Fortinet", "Palo", "Alto",
        "Mac", "iperf3", "iperf2", "OpenSSH", "Lextm", "SharpSnmpLib", "MailKit", "ntfy", "Slack", "Teams", "Discord", "Telegram", "Contoso", "Fabrikam",
        "RootDSE", "XPath", "JScript", "VBScript", "Retail", "Volume", "Evaluation", "Backspace", "Escape", "Delete", "DoT", "DoH",
    };

    /// <summary>Feature and product names of several words: they keep their capitals as a whole (IPM-TEXT-001 E2).</summary>
    private static readonly string[] FeatureNames =
    [
        "Remote Query Manager", "External Tools Manager", "Credential Manager", "Notification Center", "Device Inventory",
        "Group Policy Viewer", "License Conversion", "KMS Activation Manager", "Key Catalog", "Wake-on-LAN Manager", "Wake-On-LAN",
        "IP Calculator", "RAID Calculator", "SMTP Tools", "SMTP Client Tester", "Download Calculator", "Wi-Fi Analyzer", "Wi-Fi", "Active Directory", "Windows Script Host", "Remote Registry",
        "Remote Desktop", "Office Deployment Tool", "MSSQL Browser", "Windows Installer", "App Installer", "Page Up", "Page Down", "Up arrow", "Down arrow", "Office LTSC",
        "Professional Plus", "Click-to-Run", "Workstation tab", "Calculator tab", "Volume MAK", "Volume KMS", "Windows Update", "Task Manager", "Event Viewer", "Device Manager",
    ];

    /// <summary>Removes feature names, so their capitals are not reported.</summary>
    private static string WithoutFeatureNames(string label)
    {
        foreach (var f in FeatureNames) label = label.Replace(f, new string('x', f.Length), StringComparison.Ordinal);
        return label;
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPMaster.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_+']*")]
    private static partial Regex WordRx();

    /// <summary>Title Case words after the first; a word that starts a new sentence (after ". ", "? ", "! ") is not one, nor a key name (Ctrl+L).</summary>
    internal static IEnumerable<string> TitleCaseWords(string label)
    {
        label = WithoutFeatureNames(label.Replace("_", "", StringComparison.Ordinal));
        var first = true;
        foreach (Match m in WordRx().Matches(label))
        {
            var w = m.Value.Replace("_", "", StringComparison.Ordinal);
            var before = label[..m.Index].TrimEnd();
            var sentenceStart = first || before.EndsWith('.') || before.EndsWith('?') || before.EndsWith('!');
            first = false;
            if (sentenceStart || w.Contains('+', StringComparison.Ordinal) || !TitleWordRx().IsMatch(w) || Names.Contains(w)) continue;
            yield return w;
        }
    }

    [Fact]
    public void Ui_labels_use_sentence_case()
    {
        var views = Path.Combine(Root(), "src", "IPMaster.Desktop");
        var hits = new List<string>();
        foreach (var file in Directory.EnumerateFiles(views, "*.*", SearchOption.AllDirectories)
                     .Where(f => (f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".axaml", StringComparison.Ordinal))
                                 && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                                 && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("ux-exception:", StringComparison.Ordinal)) continue;
                foreach (Match m in LabelRx().Matches(lines[i]))
                {
                    var label = m.Groups["l"].Value;
                    if (label.Contains("://", StringComparison.Ordinal) || label.StartsWith('[') || !label.Contains(' ', StringComparison.Ordinal)) continue;
                    var bad = TitleCaseWords(label).ToList();
                    if (bad.Count > 0) hits.Add($"{Path.GetFileName(file)}:{i + 1}: \"{label}\" ({string.Join(", ", bad)})");
                }
            }
        }

        Assert.True(hits.Count == 0, $"{hits.Count} label(s) not in sentence case (docs/standards/UX-WRITING.md):\n" + string.Join('\n', hits));
    }

    [Theory]
    [InlineData("Test connection", 0)]
    [InlineData("Install KMS key…", 0)]
    [InlineData("Open Official Website", 2)]
    [InlineData("Send Test Email", 2)]
    [InlineData("Credential Manager…", 0)]
    [InlineData("IP Address", 1)]
    [InlineData("Up to Date", 1)]
    [InlineData("Open Remote Query Manager…", 0)]
    [InlineData("Key Catalog…", 0)]
    [InlineData("Item Name", 1)]
    public void The_check_finds_title_case_words(string label, int expected) => Assert.Equal(expected, TitleCaseWords(label).Count());
}
