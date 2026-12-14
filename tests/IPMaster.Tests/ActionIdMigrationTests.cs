using System.Text.Json.Nodes;
using IPMaster.Core.Configuration;
using IPMaster.Infrastructure.Configuration;

namespace IPMaster.Tests;

/// <summary>D-128: stable action ids and the schema 1 → 2 migration of saved shortcuts and hidden toolbar buttons.</summary>
public class ActionIdMigrationTests
{
    private static ShortcutBinding B(string id, string g) => new() { CommandId = id, Gesture = g };

    [Fact]
    public void Every_legacy_id_has_one_distinct_stable_id_in_the_documented_form()
    {
        Assert.Equal(115, ActionIds.FromLegacy.Count); // 109 at schema 2, + tools.raid-calculator (D-136), + tools.smtp-tools.mail-capture (D-138), + two update commands (D-141), + help.third-party-notices (D-142), + tools.dns-tools.benchmark (D-148)
        Assert.Equal(ActionIds.FromLegacy.Count, ActionIds.All.Count); // no two commands share an id
        Assert.All(ActionIds.All, id => Assert.Matches(@"^[a-z0-9]+(\.[a-z0-9]+(-[a-z0-9]+)*)+$", id));
        Assert.All(Shortcuts.LegacyIds.Keys, old => Assert.NotNull(ActionIds.Resolve(old))); // D-111 renames still resolve
        Assert.All(ActionIds.ToolbarFromLegacy.Values, id => Assert.Contains(id, ActionIds.All));
    }

    [Fact]
    public void Schema1_shortcuts_move_to_stable_ids_with_their_keys_and_removals()
    {
        var m = ActionIds.MigrateShortcuts([B("File/Save Results", "Ctrl+Shift+S"), B("Help/Navigator", ""), B("StartStopItem", "F5"), B("Tools/DNS Tools/Bulk Audit", "F7")]);
        Assert.Equal([B("file.save-results", "Ctrl+Shift+S"), B("help.navigator", ""), B("actions.start-stop", "F5"), B("tools.dns-tools.bulk-audit", "F7")], m);
    }

    [Fact]
    public void The_most_direct_entry_wins_whatever_the_order_and_the_first_of_equals()
    {
        // stable beats schema 1 beats a D-111 rename
        Assert.Equal("F9", Assert.Single(ActionIds.MigrateShortcuts([B("Options/Remote Registry", "F8"), B("Tools/Remote Query Manager/Registry", "F7"), B("tools.remote-query-manager.registry", "F9")])).Gesture);
        Assert.Equal("F7", Assert.Single(ActionIds.MigrateShortcuts([B("Options/Remote Registry", "F8"), B("Tools/Remote Query Manager/Registry", "F7")])).Gesture);
        // two D-111 ids of the same command: the first saved one wins (unchanged since D-116)
        Assert.Equal("F5", Assert.Single(ActionIds.MigrateShortcuts([B("Tools/IP Address Tools", "F5"), B("Options/IP Address/Auto Detect Local IP Range", "F4")])).Gesture);
    }

    [Fact]
    public void Unknown_entries_are_kept_once_and_empty_ids_dropped()
    {
        var m = ActionIds.MigrateShortcuts([B("Plugin/Future Command", "Ctrl+Alt+P"), B("", "F3"), B("Plugin/Future Command", "Ctrl+Alt+Q"), B("File/Exit", "Alt+F4")]);
        Assert.Equal([B("file.exit", "Alt+F4"), B("Plugin/Future Command", "Ctrl+Alt+P")], m);
    }

    [Fact]
    public void Migrating_twice_changes_nothing()
    {
        IReadOnlyList<ShortcutBinding> saved = [B("File/Save Results", "Ctrl+Shift+S"), B("Options/Remote WMI", "F6"), B("Gone/Command", "F2"), B("view.find", "Ctrl+G")];
        var once = ActionIds.MigrateShortcuts(saved);
        Assert.Equal(once, ActionIds.MigrateShortcuts(once));
        IReadOnlyList<string> hidden = ["Find", "Wake-On-LAN manager", "Wake-on-LAN manager", "Removed button"];
        var tb = ActionIds.MigrateToolbar(hidden);
        Assert.Equal(["view.find", "tools.wake-on-lan-manager", "Removed button"], tb); // 0.10.0 and later spellings, de-duplicated
        Assert.Equal(tb, ActionIds.MigrateToolbar(tb));
    }

    [Fact]
    public void Effective_applies_a_schema1_entry_to_the_stable_command()
    {
        ShortcutCommand save = new("file.save-results", "Save results", "File", "Ctrl+S");
        Assert.Equal("Ctrl+Shift+S", Shortcuts.Effective([save], [B("File/Save Results", "ctrl+shift+s")])[save.Id]);
        Assert.Empty(Shortcuts.Assign([B("File/Save Results", "Ctrl+Shift+S")], save, "Ctrl+S")); // back to the default: the old entry goes too
    }

    [Fact]
    public async Task A_schema1_settings_file_is_migrated_on_load_and_kept_as_a_backup()
    {
        var dir = Directory.CreateTempSubdirectory("ipm-schema1-").FullName;
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            var original = """
                {
                  "schemaVersion": 1,
                  "view": {
                    "shortcuts": [ { "commandId": "File/Save Results", "gesture": "Ctrl+Shift+S" }, { "commandId": "Options/Remote WMI", "gesture": "F6" },
                                   { "commandId": "Help/Navigator", "gesture": "" }, { "commandId": "Plugin/Unknown", "gesture": "F12" } ],
                    "hiddenToolbarButtons": [ "Find", "Wake-On-LAN manager" ]
                  },
                  "ranges": [ { "target": "192.0.2.0/24" } ]
                }
                """;
            await File.WriteAllTextAsync(path, original, TestContext.Current.CancellationToken);

            var store = new SettingsStore(dir);
            var r = store.Load();
            Assert.Equal(SettingsLoadStatus.Migrated, r.Status);
            Assert.Equal([B("file.save-results", "Ctrl+Shift+S"), B("tools.remote-query-manager", "F6"), B("help.navigator", ""), B("Plugin/Unknown", "F12")], r.Settings.View.Shortcuts);
            Assert.Equal(["view.find", "tools.wake-on-lan-manager"], r.Settings.View.HiddenToolbarButtons);
            Assert.Equal("192.0.2.0/24", Assert.Single(r.Settings.Ranges).Target); // other settings untouched

            var backup = path + ".schema1.bak";
            Assert.Equal(original, await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken));
            Assert.Equal(original, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)); // not rewritten until a save

            await File.WriteAllTextAsync(backup, "kept", TestContext.Current.CancellationToken);
            Assert.Equal(SettingsLoadStatus.Migrated, new SettingsStore(dir).Load().Status);
            Assert.Equal("kept", await File.ReadAllTextAsync(backup, TestContext.Current.CancellationToken)); // an existing copy is never overwritten
            Assert.Equal(original, await File.ReadAllTextAsync(path + ".schema1-2.bak", TestContext.Current.CancellationToken)); // the original is kept under the next name

            await store.SaveAsync(r.Settings, TestContext.Current.CancellationToken);
            var saved = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!;
            Assert.Equal(AppSettings.CurrentSchemaVersion, saved["schemaVersion"]!.GetValue<int>());
            var again = new SettingsStore(dir).Load();
            Assert.Equal(SettingsLoadStatus.Loaded, again.Status);
            Assert.Equal(r.Settings.View.Shortcuts, again.Settings.View.Shortcuts);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_0_11_path_monitor_interval_in_seconds_loads_as_milliseconds_and_is_not_written_back()
    {
        var dir = Directory.CreateTempSubdirectory("ipm-path-interval-").FullName;
        try
        {
            var path = Path.Combine(dir, SettingsStore.FileName);
            await File.WriteAllTextAsync(path, $$"""{ "schemaVersion": {{AppSettings.CurrentSchemaVersion}}, "tools": { "pathMonitor": { "intervalSeconds": 5, "maxHops": 20 } } }""",
                TestContext.Current.CancellationToken);
            var store = new SettingsStore(dir);
            var r = store.Load();
            Assert.Equal((5000, 20), (r.Settings.Tools.PathMonitor.IntervalMs, r.Settings.Tools.PathMonitor.MaxHops));
            await store.SaveAsync(r.Settings, TestContext.Current.CancellationToken);
            var saved = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("intervalSeconds", saved, StringComparison.Ordinal);
            Assert.Contains("\"intervalMs\": 5000", saved, StringComparison.Ordinal);
            Assert.Equal(5000, new SettingsStore(dir).Load().Settings.Tools.PathMonitor.IntervalMs);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}