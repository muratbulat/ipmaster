namespace IPMaster.Core.Configuration;

/// <summary>
/// Stable action identifiers (D-128, IPM-UI-020). Every menu command, tool command and toolbar button has an id such as
/// <c>file.save-results</c> that never depends on its label, language, capitalisation or position. Saved keyboard shortcuts
/// and hidden toolbar buttons are keyed by these ids. Never change or reuse an id: add a new one and map the old one here.
/// Up to settings schema 1 the ids were derived from the menu text ("File/Save Results") and toolbar buttons were keyed by
/// their tooltip; <see cref="MigrateShortcuts"/> and <see cref="MigrateToolbar"/> convert those, idempotently.
/// </summary>
public static class ActionIds
{
    /// <summary>Command id up to settings schema 1 (menu path, x:Name or tool path) → stable id.</summary>
    public static readonly IReadOnlyDictionary<string, string> FromLegacy = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["File/New Window"] = "file.new-window",
        ["File/Load Results"] = "file.load-results",
        ["File/Save Results"] = "file.save-results",
        ["AutoLoadSaveItem"] = "file.auto-load-save",
        ["File/Import IP/Host Name List"] = "file.import-list",
        ["File/Import from Active Directory"] = "file.import-from-active-directory",
        ["File/Current Config/Save to File"] = "file.config.save",
        ["File/Current Config/Load from File"] = "file.config.load",
        ["File/Current Config/Reset to Default"] = "file.config.reset",
        ["File/Current Config/Set Master Password"] = "file.config.set-master-password",
        ["File/Current Config/Remove Master Password"] = "file.config.remove-master-password",
        ["File/Exit"] = "file.exit",
        ["View/Visible Columns"] = "view.visible-columns",
        ["View/Freeze Columns"] = "view.freeze-columns",
        ["View/Unfreeze Columns"] = "view.unfreeze-columns",
        ["View/Remove Sorting"] = "view.remove-sorting",
        ["View/Change Column View"] = "view.change-column-view",
        ["View/Advanced Filter"] = "view.advanced-filter",
        ["View/Shares Filter"] = "view.shares-filter",
        ["View/Find"] = "view.find",
        ["AutoExpandItem"] = "view.tree.auto-expand",
        ["View/Tree/Collapse All"] = "view.tree.collapse-all",
        ["View/Tree/Expand All"] = "view.tree.expand-all",
        ["View/Row Spacing/Compact"] = "view.row-spacing.compact",
        ["View/Row Spacing/Standard"] = "view.row-spacing.standard",
        ["View/Row Spacing/Expanded"] = "view.row-spacing.expanded",
        ["View/Toolbar Settings"] = "view.toolbar-settings",
        ["View/Legend"] = "view.legend",
        ["View/Background Scan"] = "view.background-scan",
        ["View/Background Scan Log"] = "view.background-scan-log",
        ["View/Use System Theme"] = "view.use-system-theme",
        ["View/Dark Mode"] = "view.dark-mode",
        ["StartStopItem"] = "actions.start-stop",
        ["PauseItem"] = "actions.pause",
        ["Actions/Rescan All Displayed Devices/Full Rescan"] = "actions.rescan.full",
        ["Actions/Rescan All Displayed Devices/Rescan Previously Undiscovered Devices"] = "actions.rescan.undiscovered",
        ["Actions/Rescan All Displayed Devices/Rescan Both Displayed and Undiscovered Devices"] = "actions.rescan.both",
        ["Actions/Delete Inactive Devices"] = "actions.delete-inactive-devices",
        ["StopAllMonitoringItem"] = "actions.monitoring.stop-all",
        ["PauseAllMonitoringItem"] = "actions.monitoring.pause-all",
        ["ResumeAllMonitoringItem"] = "actions.monitoring.resume-all",
        ["ResumeAutomaticMonitoringItem"] = "actions.monitoring.resume-automatic",
        ["Actions/DHCP Server Discovery"] = "actions.dhcp-server-discovery",
        ["Actions/UPnP Device Discovery"] = "actions.upnp-device-discovery",
        ["Actions/mDNS Device Discovery"] = "actions.mdns-device-discovery",
        ["Actions/WSD Device Discovery"] = "actions.wsd-device-discovery",
        ["Actions/ONVIF Device Discovery"] = "actions.onvif-device-discovery",
        ["Actions/Find Duplicate IP Addresses"] = "actions.find-duplicate-ip-addresses",
        ["Actions/Remote Shutdown"] = "actions.remote-shutdown",
        ["Actions/Send Message"] = "actions.send-message",
        ["Actions/Create Batch File"] = "actions.create-batch-file",
        ["Actions/Disconnect Network Drive"] = "actions.disconnect-network-drive",
        ["Actions/Clear Results"] = "actions.clear-results",
        ["Actions/Copy Selected Rows"] = "actions.copy-selected-rows",
        ["Actions/Paste an Address from the Clipboard"] = "actions.paste-address",
        ["Options/Scan Options"] = "options.scan-options",
        ["Options/Ignored IP Addresses"] = "options.ignored-ip-addresses",
        ["Options/Detect Local IP Range"] = "options.detect-local-ip-range",
        ["Options/External Tools Manager"] = "options.external-tools-manager",
        ["NotificationCenterItem"] = "options.notification-center",
        ["Options/Friendly Names / Comments"] = "options.friendly-names",
        ["Options/Virtual Columns"] = "options.virtual-columns",
        ["Bookmarks/Add Current Range"] = "bookmarks.add-current-range",
        ["Bookmarks/Manage Bookmarks"] = "bookmarks.manage-bookmarks",
        ["Reports/Compare Scans"] = "reports.compare-scans",
        ["Reports/Device Inventory"] = "reports.device-inventory",
        ["Tools/Download Calculator"] = "tools.download-calculator",
        ["Tools/IP Calculator"] = "tools.ip-calculator",
        ["Tools/RAID Calculator"] = "tools.raid-calculator", // added after schema 2: the path form resolves too
        ["Tools/Device IP Discovery & DHCP Server"] = "tools.device-discovery",
        ["Tools/LLDP / CDP Topology Explorer"] = "tools.topology-explorer",
        ["Tools/Wi-Fi Analyzer & Optimizer"] = "tools.wifi-analyzer",
        ["Tools/DNS Tools"] = "tools.dns-tools",
        ["Tools/HTTP / API Tester"] = "tools.http-tester",
        ["Tools/iPerf Network Performance"] = "tools.iperf",
        ["Tools/Network Path & MTU Analyzer"] = "tools.path-analyzer",
        ["Tools/NTP Time Checker"] = "tools.ntp-time-checker",
        ["Tools/TCP Connection Tester"] = "tools.tcp-connection-tester",
        ["Tools/TLS Certificate Inspector"] = "tools.tls-certificate-inspector",
        ["Tools/LDAP / Active Directory Tester"] = "tools.ldap-tester",
        ["Tools/SMTP Client Tester"] = "tools.smtp-client-tester",
        ["Tools/SNMP Tools"] = "tools.snmp-tools",
        ["Tools/Syslog Receiver"] = "tools.syslog-receiver",
        ["Tools/Credential Manager"] = "tools.credential-manager",
        ["Tools/Remote Query Manager"] = "tools.remote-query-manager",
        ["Tools/Wake-on-LAN Manager"] = "tools.wake-on-lan-manager",
        ["Tools/Group Policy Viewer"] = "tools.group-policy-viewer",
        ["Tools/KMS Activation Manager"] = "tools.kms-activation-manager",
        ["Tools/WinGet Manager"] = "tools.winget-manager",
        ["Help/Navigator"] = "help.navigator",
        ["Help/About IPMaster"] = "help.about",
        ["Actions/Assign Friendly Name"] = "actions.assign-friendly-name",
        ["Tools/DNS Tools/Bulk Audit"] = "tools.dns-tools.bulk-audit",
        ["Tools/DNS Tools/Benchmark"] = "tools.dns-tools.benchmark", // D-148
        ["Tools/SNMP Tools/Interface Monitor"] = "tools.snmp-tools.interface-monitor",
        ["Tools/SMTP Tools/Server & Mail Capture"] = "tools.smtp-tools.mail-capture", // added after schema 2 (D-138): the path form resolves too
        ["Help/Check for Updates"] = "help.check-for-updates", // added after schema 2 (D-141)
        ["Help/Automatically Check for Updates"] = "help.auto-check-updates",
        ["Help/Third-party Notices"] = "help.third-party-notices", // D-142
        ["Tools/IP Address Tools/From Host Name"] = "tools.ip-address-tools.from-host-name",
        ["Tools/IP Address Tools/External IP"] = "tools.ip-address-tools.external-ip",
        ["Tools/Remote Query Manager/Wmi"] = "tools.remote-query-manager.wmi",
        ["Tools/Remote Query Manager/Registry"] = "tools.remote-query-manager.registry",
        ["Tools/Remote Query Manager/Files"] = "tools.remote-query-manager.files",
        ["Tools/Remote Query Manager/Services"] = "tools.remote-query-manager.services",
        ["Tools/Remote Query Manager/Groups"] = "tools.remote-query-manager.groups",
        ["Tools/Remote Query Manager/Performance"] = "tools.remote-query-manager.performance",
        ["Tools/Remote Query Manager/PowerShell"] = "tools.remote-query-manager.powershell",
        ["Tools/Remote Query Manager/Script"] = "tools.remote-query-manager.script",
        ["Tools/Remote Query Manager/Snmp"] = "tools.remote-query-manager.snmp",
        ["Tools/Remote Query Manager/Ssh"] = "tools.remote-query-manager.ssh",
        ["Tools/Remote Query Manager/Xml"] = "tools.remote-query-manager.xml",
        ["Tools/Remote Query Manager/Json"] = "tools.remote-query-manager.json",
        ["Tools/Remote Query Manager/Nmap"] = "tools.remote-query-manager.nmap",
        ["Tools/Remote Query Manager/Python"] = "tools.remote-query-manager.python",
    };

    /// <summary>Hidden-toolbar entry up to schema 1 (the button's tooltip without its shortcut) → stable id.</summary>
    public static readonly IReadOnlyDictionary<string, string> ToolbarFromLegacy = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Clear results"] = "actions.clear-results",
        ["Load results"] = "file.load-results",
        ["Save results"] = "file.save-results",
        ["Collapse all"] = "view.tree.collapse-all",
        ["Expand all"] = "view.tree.expand-all",
        ["Find"] = "view.find",
        ["Paste an address from the clipboard"] = "actions.paste-address",
        ["Import IP/host name list"] = "file.import-list",
        ["Shares filter: only devices with shared folders"] = "view.shares-filter",
        ["Advanced filter"] = "view.advanced-filter",
        ["Scan options"] = "options.scan-options",
        ["DHCP server discovery"] = "actions.dhcp-server-discovery",
        ["Wake-On-LAN manager"] = "tools.wake-on-lan-manager",
        ["Wake-on-LAN manager"] = "tools.wake-on-lan-manager",
        ["Detect local IP range"] = "options.detect-local-ip-range",
        ["Toggle dark mode"] = "view.dark-mode",
    };

    /// <summary>Every stable id.</summary>
    public static IReadOnlySet<string> All { get; } = FromLegacy.Values.ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The stable id for a saved id, with its precedence: 0 = already stable, 1 = a schema-1 id, 2 = an id renamed before
    /// schema 1 (D-111, <see cref="Shortcuts.LegacyIds"/>). Null when the id is unknown (kept, never guessed).
    /// </summary>
    public static (string Id, int Level)? Resolve(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (All.Contains(id)) return (id, 0);
        if (FromLegacy.TryGetValue(id, out var stable)) return (stable, 1);
        if (Shortcuts.LegacyIds.TryGetValue(id, out var renamed) && FromLegacy.TryGetValue(renamed, out var viaRename)) return (viaRename, 2);
        return null;
    }

    /// <summary>
    /// Saved shortcuts with stable ids. Per action the most direct entry wins (stable, then schema 1, then older renames; the
    /// first of equals), so a key the user set for the current command is never replaced by an older one. Unknown ids are
    /// kept unchanged (a newer version's command, or one removed since) and ignored by <see cref="Shortcuts.Effective"/>.
    /// Running it again changes nothing.
    /// </summary>
    public static IReadOnlyList<ShortcutBinding> MigrateShortcuts(IReadOnlyList<ShortcutBinding> saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        var best = new Dictionary<string, (int Level, int Order, string Gesture)>(StringComparer.Ordinal);
        var unknown = new List<ShortcutBinding>();
        for (var i = 0; i < saved.Count; i++)
        {
            var b = saved[i];
            if (Resolve(b.CommandId ?? "") is not { } r)
            {
                if (!string.IsNullOrEmpty(b.CommandId) && !unknown.Exists(u => u.CommandId == b.CommandId)) unknown.Add(b);
                continue;
            }

            if (!best.TryGetValue(r.Id, out var cur) || r.Level < cur.Level) best[r.Id] = (r.Level, i, b.Gesture ?? "");
        }

        return [.. best.OrderBy(p => p.Value.Order).Select(p => new ShortcutBinding { CommandId = p.Key, Gesture = p.Value.Gesture }), .. unknown];
    }

    /// <summary>Hidden toolbar buttons with stable ids; unknown names are kept; duplicates removed. Idempotent.</summary>
    public static IReadOnlyList<string> MigrateToolbar(IReadOnlyList<string> hidden)
    {
        ArgumentNullException.ThrowIfNull(hidden);
        return hidden.Where(h => !string.IsNullOrEmpty(h)).Select(h => All.Contains(h) ? h : ToolbarFromLegacy.GetValueOrDefault(h, h)).Distinct(StringComparer.Ordinal).ToList();
    }
}