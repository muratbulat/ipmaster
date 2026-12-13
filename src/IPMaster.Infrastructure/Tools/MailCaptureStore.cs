using System.Text.Json;
using IPMaster.Core.Tools;
using MimeKit;

namespace IPMaster.Infrastructure.Tools;

/// <summary>
/// The captured messages of one window (D-138): raw MIME bytes in memory, bounded by count and total size (oldest removed
/// first), and optionally mirrored to .eml files (with a small JSON file for the SMTP envelope) in a history folder pruned to
/// the same limits. Thread-safe: the SMTP server adds from its sessions, the window reads, deletes and clears.
/// </summary>
public sealed class MailCaptureStore
{
    private readonly object _gate = new();
    private readonly List<Entry> _items = [];
    private int _maxMessages = 500;
    private long _maxBytes = 256L * 1024 * 1024;

    private sealed record Entry(CapturedMail Mail, byte[] Raw, string? File);

    public MailCaptureStore(string historyDirectory)
    {
        HistoryDirectory = historyDirectory;
    }

    /// <summary>Where the history is kept when <see cref="KeepHistory"/> is on.</summary>
    public string HistoryDirectory { get; }

    public bool KeepHistory { get; private set; }

    /// <summary>Raised on the adding thread (an SMTP session); the window marshals to the UI thread.</summary>
    public event Action<CapturedMail>? Added;

    /// <summary>Raised for messages removed by a limit, a delete or a clear.</summary>
    public event Action<IReadOnlyList<Guid>>? Removed;

    public int Count
    {
        get
        {
            lock (_gate) return _items.Count;
        }
    }

    public long TotalBytes
    {
        get
        {
            lock (_gate) return _items.Sum(i => i.Raw.LongLength);
        }
    }

    /// <summary>Applies new limits (removing the oldest messages over them) and turns the history on or off; off keeps the files.</summary>
    public void Configure(int maxMessages, long maxBytes, bool keepHistory)
    {
        _maxMessages = Math.Max(1, maxMessages);
        _maxBytes = Math.Max(1, maxBytes);
        KeepHistory = keepHistory;
        try
        {
            if (keepHistory) Directory.CreateDirectory(HistoryDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            HistoryError = ex.Message; // messages are still captured in memory
        }

        Prune();
    }

    public IReadOnlyList<CapturedMail> Snapshot()
    {
        lock (_gate) return [.. _items.Select(i => i.Mail)];
    }

    public byte[]? Raw(Guid id)
    {
        lock (_gate) return _items.FirstOrDefault(i => i.Mail.Id == id)?.Raw;
    }

    /// <summary>Captures one message. A message MimeKit cannot parse is still kept (raw source), listed as unreadable.</summary>
    public CapturedMail Add(byte[] raw, string envelopeFrom, IReadOnlyList<string> envelopeTo, string client, bool secure, string authenticatedUser, DateTimeOffset received)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var mail = Summarize(Guid.NewGuid(), raw, envelopeFrom, envelopeTo, client, secure, authenticatedUser, received);
        string? file = null;
        if (KeepHistory)
        {
            try
            {
                file = Path.Combine(HistoryDirectory, $"{received.UtcDateTime:yyyyMMdd-HHmmssfff}-{mail.Id:N}.eml");
                File.WriteAllBytes(file, raw);
                File.WriteAllText(Path.ChangeExtension(file, ".json"), Envelope(mail));
                HistoryError = null; // writing works (again)
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                file = null; // the message is still captured in memory; the window reports the history problem
                HistoryError = ex.Message;
            }
        }

        lock (_gate) _items.Add(new Entry(mail, raw, file));
        Added?.Invoke(mail);
        Prune();
        return mail;
    }

    /// <summary>The last problem writing the history folder; null when there was none.</summary>
    public string? HistoryError { get; private set; }

    public void Delete(IReadOnlyCollection<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        List<Entry> gone;
        lock (_gate)
        {
            gone = [.. _items.Where(i => ids.Contains(i.Mail.Id))];
            _items.RemoveAll(gone.Contains);
        }

        Forget(gone);
    }

    public void Clear()
    {
        List<Entry> gone;
        lock (_gate)
        {
            gone = [.. _items];
            _items.Clear();
        }

        Forget(gone);
    }

    /// <summary>Loads the history folder (oldest first, within the limits) into an empty store; returns the number loaded.</summary>
    public int LoadHistory()
    {
        List<FileInfo> files;
        try
        {
            if (!Directory.Exists(HistoryDirectory)) return 0;
            // newest first within the limits, judged from the file list: files over the limits are deleted unread
            files = [.. new DirectoryInfo(HistoryDirectory).EnumerateFiles("*.eml").OrderByDescending(f => f.Name, StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            HistoryError = ex.Message;
            return 0;
        }

        var keep = new List<FileInfo>();
        long bytes = 0;
        foreach (var f in files)
        {
            if (keep.Count > 0 && (keep.Count >= _maxMessages || bytes + f.Length > _maxBytes)) break; // the newest always stays, as in Overflow
            keep.Add(f);
            bytes += f.Length;
        }

        foreach (var f in files.Skip(keep.Count)) DeleteFiles(f.FullName);
        var loaded = 0;
        foreach (var file in keep.Select(f => f.FullName).Order(StringComparer.Ordinal))
        {
            try
            {
                var raw = File.ReadAllBytes(file);
                var meta = Path.ChangeExtension(file, ".json");
                using var doc = File.Exists(meta) ? JsonDocument.Parse(File.ReadAllText(meta)) : null;
                var root = doc?.RootElement;
                string S(string name) => root is { } r && r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var to = root is { } r2 && r2.TryGetProperty("envelopeTo", out var t) && t.ValueKind == JsonValueKind.Array
                    ? t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList()
                    : [];
                var received = DateTimeOffset.TryParse(S("received"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) ? at : File.GetLastWriteTimeUtc(file);
                var mail = Summarize(Guid.TryParse(S("id"), out var id) ? id : Guid.NewGuid(), raw, S("envelopeFrom"), to, S("client"), S("secure") == "true", S("user"), received);
                lock (_gate) _items.Add(new Entry(mail, raw, file));
                loaded++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                HistoryError = ex.Message;
            }
        }

        Prune();
        return Math.Min(loaded, Count);
    }

    internal static CapturedMail Summarize(Guid id, byte[] raw, string envelopeFrom, IReadOnlyList<string> envelopeTo, string client, bool secure, string user, DateTimeOffset received)
    {
        try
        {
            using var ms = new MemoryStream(raw, writable: false);
            var m = MimeMessage.Load(ms);
            return new CapturedMail(id, received, m.From.ToString(), string.Join(", ", m.To.Concat(m.Cc).Select(a => a.ToString())), m.Subject ?? "", raw.LongLength,
                m.Attachments.Count(), envelopeFrom, envelopeTo, client, secure, user);
        }
        catch (FormatException)
        {
            return new CapturedMail(id, received, envelopeFrom, string.Join(", ", envelopeTo), "(unreadable message)", raw.LongLength, 0, envelopeFrom, envelopeTo, client, secure, user);
        }
    }

    private static string Envelope(CapturedMail m)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("id", m.Id.ToString());
            w.WriteString("received", m.Received.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            w.WriteString("envelopeFrom", m.EnvelopeFrom);
            w.WriteStartArray("envelopeTo");
            foreach (var t in m.EnvelopeTo) w.WriteStringValue(t);
            w.WriteEndArray();
            w.WriteString("client", m.Client);
            w.WriteString("secure", m.Secure ? "true" : "false");
            w.WriteString("user", m.AuthenticatedUser);
            w.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private void Prune()
    {
        List<Entry> gone;
        lock (_gate)
        {
            var over = MailCapture.Overflow([.. _items.Select(i => i.Mail)], _maxMessages, _maxBytes).Select(m => m.Id).ToHashSet();
            if (over.Count == 0) return;
            gone = [.. _items.Where(i => over.Contains(i.Mail.Id))];
            _items.RemoveAll(gone.Contains);
        }

        Forget(gone);
    }

    private void Forget(List<Entry> gone)
    {
        if (gone.Count == 0) return;
        foreach (var e in gone.Where(e => e.File is not null)) DeleteFiles(e.File!);
        Removed?.Invoke([.. gone.Select(e => e.Mail.Id)]);
    }

    private void DeleteFiles(string eml)
    {
        try
        {
            File.Delete(eml);
            File.Delete(Path.ChangeExtension(eml, ".json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            HistoryError = ex.Message;
        }
    }
}
