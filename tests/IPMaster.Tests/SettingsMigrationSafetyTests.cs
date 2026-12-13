using System.Text;
using System.Text.Json.Nodes;
using IPMaster.Core.Configuration;
using IPMaster.Infrastructure.Configuration;
using IPMaster.Infrastructure.Security;

namespace IPMaster.Tests;

/// <summary>
/// D-134: a settings migration never replaces the original file before an exact copy of it exists (encrypted files stay
/// encrypted), a wrong password changes nothing, and under a master password configuration copies are encrypted too.
/// </summary>
public class SettingsMigrationSafetyTests : IDisposable
{
    private const string Schema1 = """
        {
          "schemaVersion": 1,
          "view": { "shortcuts": [ { "commandId": "File/Save Results", "gesture": "Ctrl+Shift+S" } ] },
          "ranges": [ { "target": "192.0.2.0/24" } ]
        }
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("ipm-migsafe-").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string SettingsPath => Path.Combine(_dir, SettingsStore.FileName);
    private string Backup => SettingsPath + ".schema1.bak";
    private string[] Backups() => [.. Directory.GetFiles(_dir, SettingsStore.FileName + ".schema1*.bak").Select(Path.GetFileName).Order(StringComparer.Ordinal)!];

    public void Dispose()
    {
        Directory.Delete(_dir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private static bool IsEncrypted(byte[] bytes) => JsonNode.Parse(bytes) is JsonObject o && CredentialVault.IsEncryptedConfig(o);

    private static string Open(CredentialVault.MasterKey key, byte[] bytes) => CredentialVault.DecryptConfig(key, (JsonObject)JsonNode.Parse(bytes)!);

    /// <summary>A schema-1 file encrypted with a master password, as an earlier version wrote it.</summary>
    private async Task<byte[]> WriteEncryptedSchema1Async(string password)
    {
        var writer = new SettingsStore(_dir);
        var settings = writer.Vault.SetMasterPassword(new AppSettings { Ranges = [new RangeEntry { Target = "192.0.2.0/24" }] }, password, 100_000);
        var node = (JsonObject)System.Text.Json.JsonSerializer.SerializeToNode(settings, SettingsJsonContext.Default.AppSettings)!;
        node["schemaVersion"] = 1;
        node["view"]!["shortcuts"] = new JsonArray(new JsonObject { ["commandId"] = "File/Save Results", ["gesture"] = "Ctrl+Shift+S" });
        var bytes = CredentialVault.EncryptConfig(writer.Vault.Master!, Encoding.UTF8.GetBytes(node.ToJsonString()));
        await File.WriteAllBytesAsync(SettingsPath, bytes, Ct);
        return bytes;
    }

    [Fact]
    public async Task Unencrypted_schema1_is_kept_byte_for_byte_before_the_first_save()
    {
        await File.WriteAllTextAsync(SettingsPath, Schema1, Ct);
        var store = new SettingsStore(_dir);
        var r = store.Load();
        Assert.Equal(SettingsLoadStatus.Migrated, r.Status);
        Assert.Null(r.Message);
        Assert.Equal(Schema1, await File.ReadAllTextAsync(Backup, Ct));
        await store.SaveAsync(r.Settings, Ct);
        Assert.Equal(AppSettings.CurrentSchemaVersion, JsonNode.Parse(await File.ReadAllTextAsync(SettingsPath, Ct))!["schemaVersion"]!.GetValue<int>());
        Assert.Equal(Schema1, await File.ReadAllTextAsync(Backup, Ct));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories)); // no temporary files left behind
    }

    [Fact]
    public async Task Encrypted_schema1_backup_stays_encrypted_and_a_wrong_password_changes_nothing()
    {
        var original = await WriteEncryptedSchema1Async("correct horse");

        var store = new SettingsStore(_dir);
        Assert.Equal(SettingsLoadStatus.PasswordRequired, store.Load().Status);
        Assert.Equal(SettingsLoadStatus.WrongPassword, store.Unlock("wrong horse").Status);
        Assert.Empty(Backups());
        Assert.Equal(original, await File.ReadAllBytesAsync(SettingsPath, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(new AppSettings(), Ct));
        Assert.Equal(original, await File.ReadAllBytesAsync(SettingsPath, Ct));

        var r = store.Unlock("correct horse");
        Assert.Equal(SettingsLoadStatus.Migrated, r.Status);
        Assert.Equal("file.save-results", Assert.Single(r.Settings.View.Shortcuts).CommandId);
        var backup = await File.ReadAllBytesAsync(Backup, Ct);
        Assert.Equal(original, backup); // the encrypted original, not a decrypted copy
        Assert.DoesNotContain("192.0.2.0", Encoding.UTF8.GetString(backup), StringComparison.Ordinal);

        await store.SaveAsync(r.Settings, Ct);
        var saved = await File.ReadAllBytesAsync(SettingsPath, Ct);
        Assert.True(IsEncrypted(saved));
        Assert.Contains("\"schemaVersion\": " + AppSettings.CurrentSchemaVersion, Open(store.Vault.Master!, saved), StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllBytesAsync(Backup, Ct));
    }

    [Fact]
    public async Task When_the_backup_cannot_be_created_the_original_is_never_overwritten()
    {
        await File.WriteAllTextAsync(SettingsPath, Schema1, Ct);
        Directory.CreateDirectory(Backup); // the backup name is taken by a folder: creating the copy fails

        var store = new SettingsStore(_dir);
        var r = store.Load();
        Assert.Equal(SettingsLoadStatus.Migrated, r.Status);
        Assert.Contains("backup", r.Message, StringComparison.OrdinalIgnoreCase); // reported, not claimed
        Assert.NotNull(store.BackupProblem);

        await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(r.Settings, Ct));
        await Assert.ThrowsAsync<IOException>(() => store.SaveSharedAsync(r.Settings, Ct));
        Assert.Equal(Schema1, await File.ReadAllTextAsync(SettingsPath, Ct));

        Directory.Delete(Backup);
        await store.SaveAsync(r.Settings, Ct); // the copy is made first, then the file is replaced
        Assert.Equal(Schema1, await File.ReadAllTextAsync(Backup, Ct));
        Assert.Null(store.BackupProblem);
        Assert.Equal(SettingsLoadStatus.Loaded, new SettingsStore(_dir).Load().Status);
    }

    [Fact]
    public async Task An_existing_backup_is_never_overwritten_and_an_identical_one_is_reused()
    {
        await File.WriteAllTextAsync(SettingsPath, Schema1, Ct);
        await File.WriteAllTextAsync(Backup, "from an earlier migration", Ct);

        new SettingsStore(_dir).Load();
        Assert.Equal("from an earlier migration", await File.ReadAllTextAsync(Backup, Ct));
        Assert.Equal(Schema1, await File.ReadAllTextAsync(SettingsPath + ".schema1-2.bak", Ct)); // the current original is kept too

        new SettingsStore(_dir).Load();
        Assert.Equal([SettingsStore.FileName + ".schema1-2.bak", SettingsStore.FileName + ".schema1.bak"], Backups());
    }

    [Fact]
    public async Task Repeated_loads_and_saves_migrate_once_and_keep_one_copy()
    {
        await File.WriteAllTextAsync(SettingsPath, Schema1, Ct);
        for (var i = 0; i < 3; i++) Assert.Equal(SettingsLoadStatus.Migrated, new SettingsStore(_dir).Load().Status);
        var store = new SettingsStore(_dir);
        var r = store.Load();
        await store.SaveAsync(r.Settings, Ct);
        await store.SaveAsync(r.Settings, Ct);
        var again = new SettingsStore(_dir).Load();
        Assert.Equal(SettingsLoadStatus.Loaded, again.Status);
        Assert.Equal(r.Settings.View.Shortcuts, again.Settings.View.Shortcuts);
        Assert.Equal([SettingsStore.FileName + ".schema1.bak"], Backups());
    }

    [Fact]
    public async Task Windows_migrating_and_saving_at_the_same_time_keep_exactly_one_intact_copy()
    {
        await File.WriteAllTextAsync(SettingsPath, Schema1, Ct);
        var stores = Enumerable.Range(0, 8).Select(_ => new SettingsStore(_dir)).ToArray();
        var loads = await Task.WhenAll(stores.Select(s => Task.Run(s.Load, Ct)));
        Assert.All(loads, l => Assert.Equal(SettingsLoadStatus.Migrated, l.Status));
        Assert.All(loads, l => Assert.Null(l.Message));
        Assert.Equal([SettingsStore.FileName + ".schema1.bak"], Backups());
        Assert.Equal(Schema1, await File.ReadAllTextAsync(Backup, Ct));

        await Task.WhenAll(stores.Select((s, i) => Task.Run(() => s.SaveSharedAsync(loads[i].Settings with { View = loads[i].Settings.View with { DarkMode = i % 2 == 0 } }, Ct), Ct)));
        Assert.Equal(SettingsLoadStatus.Loaded, new SettingsStore(_dir).Load().Status);
        Assert.Equal([SettingsStore.FileName + ".schema1.bak"], Backups());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public async Task Another_windows_older_copy_does_not_change_this_stores_migration_state()
    {
        var store = new SettingsStore(_dir);
        await store.SaveAsync(new AppSettings(), Ct); // schema 2, nothing to migrate
        Assert.Equal(SettingsLoadStatus.Loaded, store.Load().Status);
        await File.WriteAllTextAsync(SettingsPath, Schema1, Ct); // an older window wrote its copy
        var saved = await store.SaveSharedAsync(new AppSettings { View = new ViewSettings { DarkMode = true } }, Ct);
        Assert.True(saved.View.DarkMode);
        Assert.Equal("file.save-results", Assert.Single(saved.View.Shortcuts).CommandId); // its change is merged, migrated
        Assert.Empty(Backups()); // a copy merged by SaveShared is not this store's pre-migration file
    }

    [Fact]
    public async Task Master_password_encrypts_existing_backups_and_follows_a_password_change()
    {
        await File.WriteAllTextAsync(SettingsPath, Schema1, Ct);
        var corrupt = SettingsPath + ".corrupt-20261201000000";
        await File.WriteAllTextAsync(corrupt, "{ \"ranges\": [ { \"target\": \"198.51.100.0/24\" ", Ct);
        var store = new SettingsStore(_dir);
        var r = store.Load();
        Assert.Contains("192.0.2.0", await File.ReadAllTextAsync(Backup, Ct), StringComparison.Ordinal); // same protection as the original

        var withPassword = store.Vault.SetMasterPassword(r.Settings, "first password", 100_000);
        await store.SaveAsync(withPassword, Ct);
        Assert.Null(store.BackupProblem);
        var first = store.Vault.Master!;
        foreach (var path in new[] { Backup, corrupt })
        {
            var bytes = await File.ReadAllBytesAsync(path, Ct);
            Assert.True(IsEncrypted(bytes), path);
            Assert.DoesNotContain("0.2.0", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
            Assert.DoesNotContain("100.0", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        }

        Assert.Equal(Schema1, Open(first, await File.ReadAllBytesAsync(Backup, Ct))); // contents kept, recoverable with the password

        var changed = store.Vault.SetMasterPassword(withPassword, "second password", 100_000);
        await store.SaveAsync(changed, Ct);
        var second = store.Vault.Master!;
        var rewrapped = await File.ReadAllBytesAsync(Backup, Ct);
        Assert.Equal(Schema1, Open(second, rewrapped)); // the old password no longer opens it
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => Open(first, rewrapped));

        var fresh = new SettingsStore(_dir);
        Assert.Equal(SettingsLoadStatus.PasswordRequired, fresh.Load().Status);
        Assert.Equal(SettingsLoadStatus.WrongPassword, fresh.Unlock("first password").Status);
        Assert.Equal(SettingsLoadStatus.Loaded, fresh.Unlock("second password").Status);

        await store.SaveAsync(store.Vault.RemoveMasterPassword(changed), Ct);
        Assert.False(IsEncrypted(await File.ReadAllBytesAsync(SettingsPath, Ct)));
        Assert.True(IsEncrypted(await File.ReadAllBytesAsync(Backup, Ct))); // never decrypted back to plaintext
    }

    [Fact]
    public async Task Backup_is_never_more_readable_than_the_settings_file_on_unix()
    {
        if (OperatingSystem.IsWindows()) return; // Windows: the copy inherits the folder ACL like the settings file
        await File.WriteAllTextAsync(SettingsPath, Schema1, Ct);
        File.SetUnixFileMode(SettingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        new SettingsStore(_dir).Load();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Backup));
    }
}
