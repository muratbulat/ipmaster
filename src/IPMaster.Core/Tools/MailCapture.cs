using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace IPMaster.Core.Tools;

public enum MailCaptureSecurity
{
    None,

    /// <summary>Plain connection that offers STARTTLS.</summary>
    StartTls,

    /// <summary>TLS from the first byte (SMTPS).</summary>
    ImplicitTls,
}

public enum MailCaptureCertificate
{
    /// <summary>A self-signed certificate created in memory when the server starts, for this session only; never installed.</summary>
    Temporary,

    /// <summary>A PKCS #12 (.pfx/.p12) file chosen by the user; its password is typed per session, never saved.</summary>
    File,
}

/// <summary>
/// Tools → SMTP Tools → Server and mail capture (D-138). Persisted settings: no password is ever stored. The server never starts
/// by itself, never relays or forwards a message and listens on this computer only unless the user confirms another address.
/// </summary>
public sealed record MailCaptureSettings
{
    public const string DefaultAddress = "127.0.0.1";
    public const int DefaultPort = 2525;

    public string ListenAddress { get; set; } = DefaultAddress;

    public int Port { get; set; } = DefaultPort;

    public MailCaptureSecurity Security { get; set; }

    public MailCaptureCertificate Certificate { get; set; }

    public string CertificatePath { get; set; } = "";

    public bool RequireAuthentication { get; set; }

    public string UserName { get; set; } = "";

    /// <summary>Larger messages are refused (SIZE extension and a hard limit on DATA).</summary>
    public int MaxMessageMegabytes { get; set; } = 25;

    /// <summary>Concurrent SMTP sessions; further clients wait in the TCP queue until one ends.</summary>
    public int MaxConnections { get; set; } = 10;

    /// <summary>Messages kept in the window; the oldest are removed first.</summary>
    public int MaxMessages { get; set; } = 500;

    /// <summary>Total size of the messages kept in the window; the oldest are removed first.</summary>
    public int MaxStorageMegabytes { get; set; } = 256;

    /// <summary>Also keep the messages as .eml files in the history folder, pruned to the same limits.</summary>
    public bool KeepHistory { get; set; }
}

/// <summary>One captured message as listed. The raw MIME bytes are kept by the store, not here.</summary>
public sealed record CapturedMail(
    Guid Id,
    DateTimeOffset Received,
    string From,
    string To,
    string Subject,
    long Size,
    int Attachments,
    string EnvelopeFrom,
    IReadOnlyList<string> EnvelopeTo,
    string Client,
    bool Secure,
    string AuthenticatedUser);

/// <summary>Pure helpers of the mail capture: validation, limits, search, file names and the safe HTML preview.</summary>
public static partial class MailCapture
{
    public const int MaxMessageMegabytesLimit = 100;
    public const int MaxConnectionsLimit = 100;
    public const int MaxMessagesLimit = 10_000;
    public const int MaxStorageMegabytesLimit = 4096;

    /// <summary>The address to listen on, or null with the reason (an empty, unparsable or host-name address).</summary>
    public static IPAddress? ParseAddress(string text, out string error)
    {
        error = "";
        var t = (text ?? "").Trim().Trim('[', ']');
        if (IPAddress.TryParse(t, out var a)) return a;
        error = t.Length == 0 ? "Listen address: enter an IP address, such as 127.0.0.1." : $"Listen address: '{t}' is not an IP address of this computer.";
        return null;
    }

    /// <summary>Whether listening on <paramref name="address"/> lets other computers connect (anything but 127.0.0.0/8 and ::1).</summary>
    public static bool IsExposed(IPAddress address) => !IPAddress.IsLoopback(address);

    /// <summary>Actionable validation of the settings and the per-session secrets; empty = ready to start.</summary>
    public static IReadOnlyList<string> Validate(MailCaptureSettings s, bool hasPassword, bool hasCertificateFile)
    {
        ArgumentNullException.ThrowIfNull(s);
        var e = new List<string>();
        if (ParseAddress(s.ListenAddress, out var error) is null) e.Add(error);
        if (s.Port is < 1 or > 65535) e.Add("Port: enter a number from 1 to 65535.");
        if (s.MaxMessageMegabytes is < 1 or > MaxMessageMegabytesLimit) e.Add($"Maximum message size: 1 to {MaxMessageMegabytesLimit} MB.");
        if (s.MaxConnections is < 1 or > MaxConnectionsLimit) e.Add($"Maximum connections: 1 to {MaxConnectionsLimit}.");
        if (s.MaxMessages is < 1 or > MaxMessagesLimit) e.Add($"Maximum messages: 1 to {MaxMessagesLimit}.");
        if (s.MaxStorageMegabytes < s.MaxMessageMegabytes || s.MaxStorageMegabytes > MaxStorageMegabytesLimit)
        {
            e.Add($"Maximum storage: from the maximum message size to {MaxStorageMegabytesLimit} MB.");
        }

        if (s.Security != MailCaptureSecurity.None && s.Certificate == MailCaptureCertificate.File && !hasCertificateFile) e.Add("Certificate: choose a .pfx or .p12 file.");
        if (s.RequireAuthentication)
        {
            if (s.UserName.Trim().Length == 0) e.Add("Username: required when authentication is required.");
            if (!hasPassword) e.Add("Password: type the password clients must use (kept for this session only).");
        }

        return e;
    }

    /// <summary>
    /// The messages to remove, oldest first, so that at most <paramref name="maxCount"/> messages and <paramref name="maxBytes"/>
    /// bytes remain. <paramref name="newestLast"/> is ordered oldest to newest; the newest message always stays.
    /// </summary>
    public static IReadOnlyList<CapturedMail> Overflow(IReadOnlyList<CapturedMail> newestLast, int maxCount, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(newestLast);
        var total = newestLast.Sum(m => m.Size);
        var remove = new List<CapturedMail>();
        for (var i = 0; i < newestLast.Count - 1 && (newestLast.Count - remove.Count > maxCount || total > maxBytes); i++)
        {
            remove.Add(newestLast[i]);
            total -= newestLast[i].Size;
        }

        return remove;
    }

    /// <summary>Case-insensitive search over From, To, Subject and the envelope; every word must match.</summary>
    public static bool Matches(CapturedMail m, string query)
    {
        ArgumentNullException.ThrowIfNull(m);
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return true;
        var text = string.Join('\n', m.From, m.To, m.Subject, m.EnvelopeFrom, string.Join(' ', m.EnvelopeTo));
        return words.All(w => text.Contains(w, StringComparison.CurrentCultureIgnoreCase));
    }

    /// <summary>The preview reads at most this much of an HTML part (the source view and the exported .eml keep it all).</summary>
    public const int MaxHtmlChars = 1_000_000;

    /// <summary>
    /// A file name from a message (attachment names are chosen by the sender): only the last path segment, without characters
    /// invalid on any platform or Unicode format characters (such as a right-to-left override hiding ".exe"); <paramref name="fallback"/> when nothing is left.
    /// </summary>
    public static string SafeFileName(string? name, string fallback)
    {
        var n = name ?? "";
        n = n[(n.LastIndexOfAny(['/', '\\']) + 1)..];
        n = new string([.. n.Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]);
        n = UnsafeFileChars().Replace(n, "_").Trim().TrimEnd('.');
        if (n.Length > 120)
        {
            var ext = Path.GetExtension(n);
            n = ext.Length is > 0 and <= 10 ? n[..(120 - ext.Length)].TrimEnd() + ext : n[..120].TrimEnd();
        }
        return n.Length == 0 || n == "." || n == ".." || IsReservedDeviceName(n) ? fallback : n;
    }

    // Windows device names (CON, NUL.txt, COM1…) cannot be file names, with or without an extension
    private static bool IsReservedDeviceName(string name)
    {
        var stem = name.Split('.')[0].TrimEnd();
        return stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '0' and <= '9' or '¹' or '²' or '³');
    }

    /// <summary>A file name for exporting a message: "2026-12-13 152027 Subject.eml", without characters that are invalid on any platform.</summary>
    public static string FileName(CapturedMail m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var subject = new string([.. m.Subject.Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]);
        subject = UnsafeFileChars().Replace(subject, " ").Trim().TrimEnd('.');
        if (subject.Length > 60) subject = subject[..60].TrimEnd();
        return $"{m.Received.ToLocalTime():yyyy-MM-dd HHmmss}{(subject.Length > 0 ? " " + subject : "")}.eml";
    }

    /// <summary>
    /// The readable text of an HTML body, for a preview that cannot run anything: scripts, styles, forms and comments are
    /// dropped, links keep their text and show the address, images are never loaded (their alt text is shown) and
    /// <paramref name="remoteResources"/> counts the images, frames and style sheets a mail client would have fetched.
    /// </summary>
    public static string HtmlToText(string html, out int remoteResources)
    {
        html ??= "";
        if (html.Length > MaxHtmlChars) html = html[..MaxHtmlChars];
        remoteResources = RemoteResource().Count(html);
        string t;
        try
        {
            t = Structure(html);
        }
        catch (RegexMatchTimeoutException)
        {
            t = html; // a hostile or huge body: plain tag stripping below (still text only, nothing runs or loads)
        }

        t = Tags().Replace(t, "");
        t = WebUtility.HtmlDecode(t);
        var lines = t.Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(l => Spaces().Replace(l, " ").Trim());
        var sb = new StringBuilder();
        var blank = 0;
        foreach (var l in lines)
        {
            blank = l.Length == 0 ? blank + 1 : 0;
            if (blank > 1 || (blank == 1 && sb.Length == 0)) continue;
            sb.Append(l).Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Drops non-text blocks and keeps image alt text, link targets, line breaks and list bullets.</summary>
    private static string Structure(string html)
    {
        var t = DropBlocks(html);
        t = Comments().Replace(t, " ");
        t = Images().Replace(t, m => m.Groups["alt"].Success && m.Groups["alt"].Value.Trim().Length > 0 ? $"[image: {m.Groups["alt"].Value.Trim()}]" : "[image]");
        t = Links().Replace(t, m =>
        {
            var href = WebUtility.HtmlDecode(m.Groups["href"].Value).Trim();
            var inner = m.Groups["text"].Value;
            return href.StartsWith("http", StringComparison.OrdinalIgnoreCase) || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                ? $"{inner} ({href})"
                : inner;
        });
        t = LineBreaks().Replace(t, "\n");
        return ListItems().Replace(t, "\n• ");
    }

    /// <summary>Untrusted HTML runs only through the non-backtracking engine: linear time, whatever a sender puts in a message.</summary>
    private const RegexOptions Linear = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;

    private const int StructureTimeoutMs = 500;

    [GeneratedRegex(@"[\\/:*?""<>|\x00-\x1F]+")]
    private static partial Regex UnsafeFileChars();

    private static readonly string[] DroppedElements = ["script", "style", "head", "title", "noscript", "template", "object", "embed", "iframe", "frame", "svg", "math", "form", "select", "textarea", "button"];

    /// <summary>
    /// Removes script, style, form and similar elements with their content, in linear time: an element is cut only when its
    /// closing tag follows (known from the last closing tag of each name), so an unclosed opener never scans ahead. A lone
    /// opener is removed later as a tag; its text stays plain text.
    /// </summary>
    private static string DropBlocks(string html)
    {
        var lastClose = DroppedElements.ToDictionary(e => e, e => html.LastIndexOf("</" + e, StringComparison.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder(html.Length);
        var i = 0;
        for (var lt = html.IndexOf('<', i); lt >= 0; lt = html.IndexOf('<', i))
        {
            var n = lt + 1;
            while (n < html.Length && char.IsAsciiLetterOrDigit(html[n])) n++;
            if (lastClose.TryGetValue(html[(lt + 1)..n], out var last) && last > lt)
            {
                var close = html.IndexOf("</" + html[(lt + 1)..n], n, StringComparison.OrdinalIgnoreCase);
                var gt = html.IndexOf('>', close);
                sb.Append(html, i, lt - i).Append(' ');
                i = gt < 0 ? html.Length : gt + 1;
            }
            else
            {
                sb.Append(html, i, n - i);
                i = n;
            }
        }

        return sb.Append(html, i, html.Length - i).ToString();
    }

    [GeneratedRegex(@"<!--.*?-->", Linear | RegexOptions.Singleline, StructureTimeoutMs)]
    private static partial Regex Comments();

    [GeneratedRegex(@"<img\b(?:[^>]*?\balt\s*=\s*(?:""(?<alt>[^""]*)""|'(?<alt>[^']*)'))?[^>]*>", Linear | RegexOptions.IgnoreCase, StructureTimeoutMs)]
    private static partial Regex Images();

    [GeneratedRegex(@"<a\b[^>]*?\bhref\s*=\s*(?:""(?<href>[^""]*)""|'(?<href>[^']*)'|(?<href>[^\s>]+))[^>]*>(?<text>.*?)</a\s*>", Linear | RegexOptions.IgnoreCase | RegexOptions.Singleline, StructureTimeoutMs)]
    private static partial Regex Links();

    [GeneratedRegex(@"<br\s*/?>|</(p|div|tr|h[1-6]|table|blockquote|pre|ul|ol)\s*>|<(p|div|tr|h[1-6]|table|blockquote|pre|hr)\b[^>]*>", Linear | RegexOptions.IgnoreCase)]
    private static partial Regex LineBreaks();

    [GeneratedRegex(@"<li\b[^>]*>", Linear | RegexOptions.IgnoreCase)]
    private static partial Regex ListItems();

    [GeneratedRegex(@"<[^>]*>", Linear | RegexOptions.Singleline)]
    private static partial Regex Tags();

    [GeneratedRegex(@"[ \t ]+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"<(?:img|iframe|frame|embed|object|video|audio|source|link|script)\b[^>]*\b(?:src|href|data)\s*=\s*[""']?\s*(?:https?:)?//|url\(\s*[""']?\s*(?:https?:)?//", Linear | RegexOptions.IgnoreCase)]
    private static partial Regex RemoteResource();
}
