using System.Text;
using IPMaster.Core.Tools;
using MimeKit;

namespace IPMaster.Infrastructure.Tools;

public sealed record MailAttachment(int Index, string FileName, string ContentType, long Size);

/// <summary>
/// What the capture viewer shows of one message (D-138). Everything is text: the HTML body is reduced to its readable text by
/// <see cref="MailCapture.HtmlToText"/>, so no script runs and no remote resource is fetched; attachments are listed, never
/// opened, and are written out only by <see cref="SaveAttachment"/> when the user chooses a file.
/// </summary>
public sealed record MailCaptureContent(string Text, string HtmlText, string HtmlSource, int RemoteResources, string Headers, string Source, bool SourceTruncated,
    IReadOnlyList<MailAttachment> Attachments)
{
    /// <summary>The source view shows at most this many characters; exporting the .eml keeps everything.</summary>
    public const int MaxSourceChars = 2_000_000;

    public static MailCaptureContent Read(byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var source = Encoding.UTF8.GetString(raw, 0, Math.Min(raw.Length, MaxSourceChars));
        var truncated = raw.Length > MaxSourceChars;
        MimeMessage message;
        try
        {
            using var ms = new MemoryStream(raw, writable: false);
            message = MimeMessage.Load(ms);
        }
        catch (FormatException)
        {
            return new MailCaptureContent("", "", "", 0, "", source, truncated, []);
        }

        var html = message.HtmlBody ?? "";
        var remote = 0;
        var htmlText = html.Length > 0 ? MailCapture.HtmlToText(html, out remote) : "";
        var headers = string.Join(Environment.NewLine, message.Headers.Select(h => $"{h.Field}: {h.Value}"));
        var attachments = message.Attachments.Select((a, i) => new MailAttachment(i, FileName(a, i), a.ContentType.MimeType, Size(a))).ToList();
        return new MailCaptureContent(message.TextBody ?? "", htmlText, html, remote, headers, source, truncated, attachments);
    }

    /// <summary>Decodes attachment <paramref name="index"/> of the message into <paramref name="destination"/>; nothing is opened or run.</summary>
    public static void SaveAttachment(byte[] raw, int index, Stream destination)
    {
        ArgumentNullException.ThrowIfNull(raw);
        using var ms = new MemoryStream(raw, writable: false);
        var entity = MimeMessage.Load(ms).Attachments.ElementAt(index);
        if (entity is MessagePart { Message: { } inner }) inner.WriteTo(destination);
        else if (entity is MimePart { Content: { } content }) content.DecodeTo(destination);
    }

    private static string FileName(MimeEntity a, int index) => a switch
    {
        MimePart { FileName: { Length: > 0 } n } => MailCapture.SafeFileName(n, $"attachment-{index + 1}"), // never a path from the message
        MessagePart => $"attached-message-{index + 1}.eml",
        _ => $"attachment-{index + 1}",
    };

    private static long Size(MimeEntity a)
    {
        if (a is not MimePart { Content: { } c }) return 0;
        using var counter = new MimeKit.IO.MeasuringStream();
        c.DecodeTo(counter);
        return counter.Length;
    }
}
