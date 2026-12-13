using System.Reflection;
using System.Text;

namespace IPMaster.Core.Legal;

/// <summary>
/// The third-party notices and licence texts embedded in the executable (D-142). The release packages contain only the program;
/// these are the notices the bundled components' licences require with every copy, and IPMaster's own licence (GPL-3.0-only)
/// text; the source is on GitHub.
/// </summary>
public static class ThirdPartyNotices
{
    public const string SourceUrl = "https://github.com/muratbulat/ipmaster";
    public const string LicenseUrl = "https://github.com/muratbulat/ipmaster/blob/main/LICENSE";

    /// <summary>The GPL statement, the notices file, every third-party licence text and the GPL text, as plain text.</summary>
    public static string Text { get; } = Build();

    private static string Build()
    {
        var asm = typeof(ThirdPartyNotices).Assembly;
        var sb = new StringBuilder();
        // the informational version ends in +<commit> (Directory.Build.props): the exact source of this build
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = info.IndexOf('+', StringComparison.Ordinal);
        var commit = plus >= 0 ? info[(plus + 1)..] : "";
        sb.Append("IPMaster ").Append(plus >= 0 ? info[..plus] : info)
          .Append(" is free software under the GNU General Public License version 3 only (GPL-3.0-only).\n")
          .Append("Licence: ").Append(LicenseUrl).Append("\nSource: ").Append(SourceUrl)
          .Append(commit.Length >= 7 && commit.All(char.IsAsciiHexDigit) ? "/tree/" + commit : "").Append("\n\n");
        Append(asm, "notices/THIRD-PARTY-NOTICES.md", sb);
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("notices/licenses/", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            sb.Append("\n\n==== ").Append(name["notices/licenses/".Length..]).Append(" ====\n\n");
            Append(asm, name, sb);
        }

        // GPLv3 section 4: a copy of the licence with every copy of the program
        sb.Append("\n\n==== IPMaster licence: GNU General Public License version 3 ====\n\n");
        Append(asm, "notices/LICENSE", sb);
        return sb.ToString();
    }

    private static void Append(Assembly asm, string name, StringBuilder sb)
    {
        // an embedded resource of this assembly, not file I/O (ARC-1)
        using var s = asm.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"missing embedded notice {name}");
        using var m = new MemoryStream();
        s.CopyTo(m);
        sb.Append(Encoding.UTF8.GetString(m.GetBuffer(), 0, (int)m.Length).TrimStart((char)0xFEFF).Replace("\r\n", "\n", StringComparison.Ordinal));
    }
}