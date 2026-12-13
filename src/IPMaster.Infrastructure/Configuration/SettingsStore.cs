using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using IPMaster.Core.Configuration;
using IPMaster.Core.Results;

namespace IPMaster.Infrastructure.Configuration;

public enum SettingsLoadStatus
{
    Loaded,
    Defaults,
    Migrated,
    RecoveredFromCorruption,

    /// <summary>The file was written by a newer IPMaster; defaults are used and the file is never overwritten.</summary>
    NewerSchemaReadOnly,

    /// <summary>The file is encrypted with a master password (SEC-02); call <see cref="SettingsStore.Unlock"/>. Never overwritten while locked.</summary>
    PasswordRequired,

    /// <summary>The master password did not decrypt the file.</summary>
    WrongPassword,
}

public sealed record SettingsLoadResult(AppSettings Settings, SettingsLoadStatus Status, string? Message);

/// <summary>
/// Versioned JSON settings file with forward migrations and atomic saves (D-005). Portable-first: the file
/// lives next to the executables when that directory is writable, otherwise in the per-user config dir.
/// <c>IPMASTER_CONFIG_DIR</c> overrides the location.
/// </summary>
public sealed class SettingsStore
{
    public const string FileName = "ipmaster.settings.json";

    private static readonly Dictionary<int, Action<JsonObject>> Migrations = new Dictionary<int, Action<JsonObject>>
    {
        // v0 = files without "schemaVersion" (pre-release builds). Structure is identical to v1.
        [0] = _ => { },
        // v1 → v2 (D-128): saved shortcuts and hidden toolbar buttons move from label-derived keys to stable action ids
        [1] = MigrateActionIds,
    };

    /// <summary>Schema 1 → 2: shortcut command ids and hidden toolbar entries to stable action ids (idempotent; unknown entries kept).</summary>
    internal static void MigrateActionIds(JsonObject root)
    {
        if (root["view"] is not JsonObject view) return;
        if (view["shortcuts"] is JsonArray shortcuts)
        {
            var saved = shortcuts.OfType<JsonObject>()
                .Select(o => new ShortcutBinding { CommandId = o["commandId"]?.GetValue<string>() ?? "", Gesture = o["gesture"]?.GetValue<string>() ?? "" }).ToList();
            view["shortcuts"] = new JsonArray([.. ActionIds.MigrateShortcuts(saved).Select(b => (JsonNode)new JsonObject { ["commandId"] = b.CommandId, ["gesture"] = b.Gesture })]);
        }

        if (view["hiddenToolbarButtons"] is JsonArray hidden)
        {
            var names = hidden.Select(n => n?.GetValue<string>() ?? "").ToList();
            view["hiddenToolbarButtons"] = new JsonArray([.. ActionIds.MigrateToolbar(names).Select(n => (JsonNode)JsonValue.Create(n)!)]);
        }
    }

    private readonly object _lock = new();
    private int? _migratedFrom;

    /// <summary>The file as read, kept until a pre-migration backup of it exists; saving is refused while it is pending.</summary>
    private (int From, byte[] Bytes)? _pendingBackup;

    /// <summary>The master key the file on disk is encrypted with (null when it is not encrypted).</summary>
    private Security.CredentialVault.MasterKey? _diskKey;
    private bool _readOnly;
    private AppSettings? _base;
    private byte[] _diskHash = [];

    public SettingsStore(string? directory = null, Security.CredentialVault? vault = null)
    {
        Vault = vault ?? new Security.CredentialVault();
        Directory = directory ?? ResolveDefaultDirectory();
        FilePath = Path.Combine(Directory, FileName);
    }

    public string Directory { get; }

    public string FilePath { get; }

    public Security.CredentialVault Vault { get; }

    /// <summary>True while an encrypted file has not been unlocked.</summary>
    public bool IsLocked { get; private set; }

    /// <summary>Set when the last load or save could not create or protect a configuration backup; null when all is well.</summary>
    public string? BackupProblem { get; private set; }

    /// <summary>Placed next to the executable by MSI packages up to 0.10 (D-105); still honoured for copies installed by them.</summary>
    public const string InstalledMarker = "ipmaster.installed";

    /// <summary>Written by the MSI from 0.11 (D-142): HKLM\SOFTWARE\IPMaster, InstallDir = the program folder. Only IPMaster.exe is installed.</summary>
    public const string InstallKey = @"SOFTWARE\IPMaster";

    public static string ResolveDefaultDirectory() =>
        ResolveDefaultDirectory(AppContext.BaseDirectory, Environment.GetEnvironmentVariable("IPMASTER_CONFIG_DIR"), InstalledDirectory());

    internal static string ResolveDefaultDirectory(string baseDir, string? env, string? installedDir = null)
    {
        if (!string.IsNullOrWhiteSpace(env)) return env;
        // an elevated run of an installed copy could write to Program Files; uninstall and upgrades must not touch user data
        if (!IsInstalled(baseDir, installedDir) && IsWritable(baseDir)) return baseDir;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IPMaster");
    }

    private static bool IsInstalled(string baseDir, string? installedDir) =>
        File.Exists(Path.Combine(baseDir, InstalledMarker))
        || (!string.IsNullOrWhiteSpace(installedDir) && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installedDir)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir)), StringComparison.OrdinalIgnoreCase));

    private static string? InstalledDirectory()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64).OpenSubKey(InstallKey);
            return key?.GetValue("InstallDir") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null; // unreadable: decided by the marker and the folder's write access, as before
        }
    }

    public SettingsLoadResult Load()
    {
        lock (_lock)
        {
            if (!File.Exists(FilePath)) return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Defaults, null);
            string text;
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(FilePath);
                _diskHash = Hash(bytes);
                text = Decode(bytes);
            }
            catch (IOException ex)
            {
                return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Defaults, $"Settings could not be read: {ex.Message}");
            }

            try
            {
                _diskKey = Vault.Master;
                return AfterParse(Parse(text), bytes);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                var backup = FilePath + $".corrupt-{DateTime.Now:yyyyMMddHHmmss}";
                try
                {
                    File.Copy(FilePath, backup, overwrite: true);
                }
                catch (IOException)
                {
                    // best effort
                }

                return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.RecoveredFromCorruption,
                    $"Settings file was invalid ({ex.Message}); a copy was kept at {backup} and defaults are used.");
            }
        }
    }

    /// <summary>Decrypts a master-password-protected settings file (SEC-02). Wrong password → <see cref="SettingsLoadStatus.WrongPassword"/>.</summary>
    public SettingsLoadResult Unlock(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        lock (_lock)
        {
            var bytes = File.ReadAllBytes(FilePath);
            var node = JsonNode.Parse(Decode(bytes)) as JsonObject ?? throw new JsonException("Root is not an object.");
            _diskHash = Hash(bytes);
            if (!Security.CredentialVault.IsEncryptedConfig(node)) return AfterParse(Parse(node.ToJsonString()), bytes);
            var (salt, iterations) = Security.CredentialVault.EnvelopeParameters(node);
            var key = Security.CredentialVault.Derive(password, salt, iterations);
            string json;
            try
            {
                json = Security.CredentialVault.DecryptConfig(key, node);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                IsLocked = true;
                return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.WrongPassword, "The master password is not correct.");
            }

            // a wrong password returned above: nothing was parsed, migrated or written
            Vault.UseMasterKey(key);
            _diskKey = key;
            return AfterParse(Parse(json), bytes);
        }
    }

    /// <summary>After a migration, keeps the file exactly as read (still encrypted if it was) before anything replaces it.</summary>
    private SettingsLoadResult AfterParse(SettingsLoadResult result, byte[] bytes)
    {
        _pendingBackup = result.Status == SettingsLoadStatus.Migrated && _migratedFrom is { } from ? (from, bytes) : null;
        if (_pendingBackup is null) return result;
        var problem = TryKeepPreMigrationCopy();
        return problem is null ? result : result with { Message = problem };
    }

    internal SettingsLoadResult Parse(string text) => Parse(text, attachVault: true);

    /// <param name="attachVault">False when reading another window's copy: its credentials and vault mode must not replace
    /// this instance's vault state (review C-01).</param>
    private SettingsLoadResult Parse(string text, bool attachVault)
    {
        var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                   as JsonObject ?? throw new JsonException("Root is not an object.");
        if (Security.CredentialVault.IsEncryptedConfig(node))
        {
            if (Vault.Master is not { } key)
            {
                IsLocked = true;
                return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.PasswordRequired, "The configuration is protected by a master password.");
            }

            try
            {
                return Parse(Security.CredentialVault.DecryptConfig(key, node), attachVault);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                IsLocked = true;
                return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.WrongPassword, "The master password is not correct.");
            }
        }

        var version = node["schemaVersion"]?.GetValue<int>() ?? 0;
        if (version > AppSettings.CurrentSchemaVersion)
        {
            _readOnly = true;
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.NewerSchemaReadOnly,
                $"Settings were written by a newer version (schema {version}); defaults are used and the file will not be modified.");
        }

        var migrated = false;
        _migratedFrom = version < AppSettings.CurrentSchemaVersion ? version : null;
        while (version < AppSettings.CurrentSchemaVersion)
        {
            Migrations[version](node);
            version++;
            migrated = true;
        }

        node["schemaVersion"] = AppSettings.CurrentSchemaVersion;
        var settings = node.Deserialize(SettingsJsonContext.Default.AppSettings) ?? new AppSettings();
        settings = settings with { Scan = settings.Scan.Normalize() };
        IsLocked = false;
        _base = settings;
        if (attachVault) Vault.Attach(settings);
        return new SettingsLoadResult(settings, migrated ? SettingsLoadStatus.Migrated : SettingsLoadStatus.Loaded, null);
    }

    /// <summary>
    /// Writes the pre-migration copy ("….schema1.bak") from the bytes that were read: encrypted files stay encrypted, and the
    /// copy gets the original file's permissions. Written to a temporary file and renamed without overwriting, so a reader
    /// never sees a partial copy and two windows migrating at once cannot clobber each other. An existing copy is never
    /// overwritten: if it holds something else, the next free name is used. Returns the problem, or null once a copy exists.
    /// </summary>
    private string? TryKeepPreMigrationCopy()
    {
        if (_pendingBackup is not { } pending) return null;
        var stem = FilePath + $".schema{pending.From.ToString(CultureInfo.InvariantCulture)}";
        try
        {
            for (var n = 1; n < 100; n++)
            {
                var copy = n == 1 ? stem + ".bak" : stem + $"-{n.ToString(CultureInfo.InvariantCulture)}.bak";
                if (File.Exists(copy))
                {
                    if (File.ReadAllBytes(copy).AsSpan().SequenceEqual(pending.Bytes)) break; // already kept (repeated load, other window)
                    continue;
                }

                if (WriteNew(copy, pending.Bytes)) break;
                n--; // another window created it in the meantime: compare again
            }

            _pendingBackup = null;
            BackupProblem = null;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BackupProblem = $"A backup of the settings could not be created ({ex.Message}); the file is not changed until one exists.";
            return BackupProblem;
        }
    }

    /// <summary>Creates <paramref name="path"/> atomically; false when it already exists. Permissions follow the settings file.</summary>
    private bool WriteNew(string path, byte[] bytes)
    {
        var tmp = Path.Combine(Directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var fs = new FileStream(tmp, CreateOptions(FileMode.CreateNew)))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(tmp, path, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(path))
            {
                return false;
            }
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>Replaces an existing backup atomically with the same permissions as the settings file.</summary>
    private void Replace(string path, byte[] bytes)
    {
        var tmp = Path.Combine(Directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var fs = new FileStream(tmp, CreateOptions(FileMode.CreateNew)))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private FileStreamOptions CreateOptions(FileMode mode)
    {
        var o = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None };
        // Windows: the copy inherits the folder's ACL like the settings file; Unix: never more readable than the settings file
        if (!OperatingSystem.IsWindows()) o.UnixCreateMode = File.Exists(FilePath) ? File.GetUnixFileMode(FilePath) : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return o;
    }

    /// <summary>
    /// Under a master password, configuration copies next to the settings file (pre-migration and corrupt-file copies) must not
    /// stay readable without it: plaintext copies are encrypted with the current key, and copies encrypted with the key the
    /// file had before (a password change) are re-encrypted. Contents are kept, never deleted. A copy encrypted with an even
    /// older password cannot be opened here and stays protected by that password. Returns the problem, or null.
    /// </summary>
    private string? ProtectBackups(Security.CredentialVault.MasterKey key, Security.CredentialVault.MasterKey? previous)
    {
        var failed = new List<string>();
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, FileName + ".*"))
        {
            var name = Path.GetFileName(path);
            if (!(name.EndsWith(".bak", StringComparison.Ordinal) || name.Contains(".corrupt-", StringComparison.Ordinal))) continue;
            try
            {
                var bytes = File.ReadAllBytes(path);
                JsonObject? envelope = null;
                try
                {
                    envelope = JsonNode.Parse(Decode(bytes)) as JsonObject;
                }
                catch (JsonException)
                {
                    // a corrupt copy: protected as opaque bytes
                }

                if (envelope is null || !Security.CredentialVault.IsEncryptedConfig(envelope))
                {
                    Replace(path, Security.CredentialVault.EncryptConfig(key, bytes));
                }
                else if (previous is not null && !ReferenceEquals(previous, key))
                {
                    string inner;
                    try
                    {
                        inner = Security.CredentialVault.DecryptConfig(previous, envelope);
                    }
                    catch (System.Security.Cryptography.CryptographicException)
                    {
                        continue; // another password: it stays protected by that one
                    }

                    Replace(path, Security.CredentialVault.EncryptConfig(key, System.Text.Encoding.UTF8.GetBytes(inner)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                failed.Add($"{name} ({ex.Message})");
            }
        }

        return failed.Count == 0 ? null : "Configuration backups could not be encrypted with the master password: " + string.Join(", ", failed) + ".";
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (_readOnly) throw new InvalidOperationException("The settings file belongs to a newer version and is not overwritten.");
        var json = JsonSerializer.SerializeToUtf8Bytes(settings with { SchemaVersion = AppSettings.CurrentSchemaVersion }, SettingsJsonContext.Default.AppSettings);
        if (IsLocked) throw new InvalidOperationException("The encrypted settings file has not been unlocked; it is not overwritten.");
        Security.CredentialVault.MasterKey? key = null;
        if (settings.Vault.Mode == Core.Security.VaultMode.MasterPassword)
        {
            key = Vault.Master ?? throw new InvalidOperationException("The master password is not available; settings are not saved unencrypted.");
            json = Security.CredentialVault.EncryptConfig(key, json);
        }

        System.IO.Directory.CreateDirectory(Directory); // first run: the folder may not exist yet (D-100)
        lock (_lock)
        {
            // the migrated file replaces the original only once the original is kept (D-134)
            if (TryKeepPreMigrationCopy() is { } problem) throw new IOException(problem);
        }

        await AtomicFile.WriteAsync(FilePath, s => s.WriteAsync(json, cancellationToken).AsTask(), cancellationToken).ConfigureAwait(false);
        _diskHash = Hash(json);
        _base = settings;
        var previous = _diskKey;
        _diskKey = key;
        if (key is not null) BackupProblem = ProtectBackups(key, previous);
    }

    /// <summary>
    /// Save for several windows (processes) sharing one configuration (UI-21, D-064): under a cross-process lock file,
    /// when another instance changed the file since this one last read or wrote it, its version is merged with ours
    /// property by property (ours wins only where this instance changed something since its base). Returns what was saved.
    /// </summary>
    public async Task<AppSettings> SaveSharedAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using var gate = await AcquireLockAsync(cancellationToken).ConfigureAwait(false);
        var merged = settings;
        if (_base is { } @base && File.Exists(FilePath))
        {
            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(FilePath, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                bytes = [];
            }

            if (bytes.Length > 0 && !Hash(bytes).AsSpan().SequenceEqual(_diskHash))
            {
                SettingsLoadResult? theirs = null;
                try
                {
                    lock (_lock) theirs = ParseOther(Decode(bytes));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
                {
                    // the other copy is unreadable: ours replaces it
                }

                if (theirs is { Status: SettingsLoadStatus.PasswordRequired or SettingsLoadStatus.WrongPassword })
                {
                    // Another window protected the file with a master password this one does not hold: writing our copy
                    // would silently store everything unencrypted again (review C-01).
                    throw new InvalidOperationException("Another IPMaster window protected the configuration with a master password. Restart IPMaster (or unlock) before changing settings here.");
                }

                if (theirs is { Status: SettingsLoadStatus.Loaded or SettingsLoadStatus.Migrated }) merged = Merge(@base, settings, theirs.Settings);
            }
        }

        await SaveAsync(merged, cancellationToken).ConfigureAwait(false);
        if (!ReferenceEquals(merged, settings)) Vault.Attach(merged);
        return merged;
    }

    /// <summary>Three-way merge on the JSON form: objects merge per property; other values (arrays included) are atomic.</summary>
    public static AppSettings Merge(AppSettings @base, AppSettings ours, AppSettings theirs)
    {
        ArgumentNullException.ThrowIfNull(@base);
        ArgumentNullException.ThrowIfNull(ours);
        ArgumentNullException.ThrowIfNull(theirs);
        static JsonObject Node(AppSettings s) => (JsonObject)JsonSerializer.SerializeToNode(s, SettingsJsonContext.Default.AppSettings)!;
        var result = MergeNode(Node(@base), Node(ours), Node(theirs));
        var merged = result.Deserialize(SettingsJsonContext.Default.AppSettings) ?? ours;
        return merged with { Scan = merged.Scan.Normalize() };
    }

    private static JsonNode? MergeNode(JsonNode? b, JsonNode? o, JsonNode? t)
    {
        if (JsonNode.DeepEquals(o, b)) return t?.DeepClone();
        if (JsonNode.DeepEquals(t, b)) return o?.DeepClone();
        if (o is JsonObject oo && t is JsonObject to && b is JsonObject bo)
        {
            var r = new JsonObject();
            foreach (var name in oo.Select(p => p.Key).Union(to.Select(p => p.Key)))
            {
                r[name] = MergeNode(bo[name], oo[name], to[name]);
            }

            return r;
        }

        return o?.DeepClone();
    }

    /// <summary>Parses another instance's copy without changing this store's read-only/locked state.</summary>
    private SettingsLoadResult ParseOther(string text)
    {
        // another window's copy must not change what this instance migrated (or the backup it still owes)
        var (readOnly, locked, @base, migratedFrom) = (_readOnly, IsLocked, _base, _migratedFrom);
        try
        {
            return Parse(text, attachVault: false);
        }
        finally
        {
            (_readOnly, IsLocked, _base, _migratedFrom) = (readOnly, locked, @base, migratedFrom);
        }
    }

    private static async Task<FileStream> AcquireLockAsync(string path, CancellationToken cancellationToken)
    {
        // a first run (e.g. %APPDATA%\IPMaster) has no folder yet: without it every save waited 5 s and failed (D-100)
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException ex) when (attempt < 100 && ex is not (DirectoryNotFoundException or PathTooLongException)) // only a held lock is worth waiting for
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private Task<FileStream> AcquireLockAsync(CancellationToken cancellationToken) => AcquireLockAsync(FilePath + ".lock", cancellationToken);

    private static byte[] Hash(ReadOnlySpan<byte> bytes) => System.Security.Cryptography.SHA256.HashData(bytes);

    private static string Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static bool IsWritable(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, $".ipmaster-write-test-{Environment.ProcessId}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
