using Avalonia.Controls;
using IPMaster.Core.Navigation;
using IPMaster.Core.Queries;
using IPMaster.Desktop.ViewModels;
using IPMaster.Infrastructure.Management;
using IPMaster.Infrastructure.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Tools menu (D-111, flat since D-116). Each utility is one entry here: a group, a header and a factory for its window. The menu
/// lists every tool directly, groups separated by a line. Entries become commands automatically (shortcuts, Navigator), because the
/// command registry walks the menu; <see cref="ToolEntry.Id"/> is "Tools/" + caption, so grouping never changes an id.
/// </summary>
public partial class MainWindow
{
    /// <summary>A Tools menu entry. <paramref name="Id"/> is the stable action id (D-128): never derived from the caption.</summary>
    internal sealed record ToolEntry(string Id, string Category, string Header, Func<MainWindow, MainWindowViewModel, Window> Open, bool Modal = false, string Gesture = "");

    /// <summary>A command without a menu item: opens a tool on one tab or query type (shortcuts, Navigator, old command ids).</summary>
    internal sealed record ToolCommand(string Id, string Name, string Category, Func<MainWindow, MainWindowViewModel, Window> Open);

    private const string Calculators = "Calculators";
    private const string Discovery = "Discovery";
    private const string Diagnostics = "Network Diagnostics";
    private const string Services = "Network Services";
    private const string Remote = "Remote Management";
    private const string Administration = "System Administration";

    /// <summary>
    /// Groups, then entries, alphabetical by caption (accelerator markers and the trailing ellipsis ignored), whatever the order below.
    /// The menu is flat, so every access key is unique across all entries.
    /// </summary>
    internal static readonly ToolEntry[] ToolEntries = Sorted(
    [
        new("tools.download-calculator", Calculators, "D_ownload Calculator…", (_, _) => new TransferCalculatorWindow(new TransferCalculatorViewModel())),
        new("tools.ip-calculator", Calculators, "_IP Calculator…", (_, _) => new IpCalculatorWindow(new IpCalculatorViewModel())),
        new("tools.raid-calculator", Calculators, "RAID Ca_lculator…", (_, _) => new RaidCalculatorWindow(new RaidCalculatorViewModel())), // L: every other letter of the name is taken (D-136)
        new("tools.device-discovery", Discovery, "_Device IP Discovery & DHCP Server…", (_, vm) => new DeviceDiscoveryWindow(vm)),
        new("tools.topology-explorer", Discovery, "LLDP / CDP Topology E_xplorer…", (_, _) => new TopologyExplorerWindow()),
        new("tools.wifi-analyzer", Discovery, "Wi-Fi Analy_zer & Optimizer…", (_, vm) => new WifiAnalyzerWindow(vm.Services.GetRequiredService<IPMaster.Core.Wifi.IWifiProvider>(),
            vm.Services.GetRequiredService<IPMaster.Core.Scanning.IIcmpProbe>())),
        new("tools.dns-tools", Diagnostics, "D_NS Tools…", (_, _) => new DnsToolsWindow()),
        new("tools.http-tester", Diagnostics, "_HTTP / API Tester…", (_, _) => new HttpTesterWindow()),
        new("tools.iperf", Diagnostics, "iPer_f Network Performance…", (_, vm) => new IperfWindow(vm, vm.Services.GetRequiredService<IIperfService>(), vm.Services.GetRequiredService<IPMaster.Core.Network.INetworkAdapterProvider>())),
        new("tools.path-analyzer", Diagnostics, "Network Path & MT_U Analyzer…", (_, vm) => new PathAnalyzerWindow(vm.Services.GetRequiredService<IPMaster.Core.Monitoring.IRouteTracer>())),
        new("tools.ntp-time-checker", Diagnostics, "NT_P Time Checker…", (_, _) => new NtpCheckerWindow()),
        new("tools.tcp-connection-tester", Diagnostics, "_TCP Connection Tester…", (_, _) => new TcpTesterWindow()),
        new("tools.tls-certificate-inspector", Diagnostics, "TLS C_ertificate Inspector…", (_, _) => new TlsInspectorWindow()),
        new("tools.ldap-tester", Services, "LDAP / Acti_ve Directory Tester…", (_, _) => new LdapTesterWindow()),
        new("tools.smtp-client-tester", Services, "_SMTP Tools…", (_, vm) => new SmtpToolsWindow(vm)), // id kept: the SMTP Client Tester became the first tab of SMTP Tools (D-138)
        new("tools.snmp-tools", Services, "SN_MP Tools…", (_, vm) => new SnmpToolsWindow(vm)),
        new("tools.syslog-receiver", Services, "S_yslog Receiver…", (_, _) => new SyslogReceiverWindow()),
        new("tools.credential-manager", Remote, "_Credential Manager…", (_, vm) => CredentialManagerWindow.Create(vm), Modal: true),
        new("tools.remote-query-manager", Remote, "_Remote Query Manager…", (_, vm) => new QueryManagerWindow(vm, QueryKind.Wmi), Gesture: "Ctrl+W"), // Ctrl+W: Remote WMI before D-111
        new("tools.wake-on-lan-manager", Remote, "Wake-on-L_AN Manager…", (_, vm) => WolWindow(vm)),
        new("tools.group-policy-viewer", Administration, "_Group Policy Viewer…", (_, vm) => new GroupPolicyViewerWindow(vm.Services.GetRequiredService<IGroupPolicyService>())),
        new("tools.kms-activation-manager", Administration, "_KMS Activation Manager…", (_, vm) => new KmsManagerWindow(vm, vm.Services.GetRequiredService<IKmsService>())),
        new("tools.winget-manager", Administration, "_WinGet Manager…", (_, vm) => new WinGetManagerWindow(vm.Services.GetRequiredService<IWinGetService>())),
    ]);

    /// <summary>Tabs and query types that had menu items of their own before D-111: still commands (shortcuts, Navigator).</summary>
    internal static readonly ToolCommand[] ToolShortcuts =
    [
        new("tools.dns-tools.bulk-audit", "DNS Tools: Bulk Audit", "Tools", (_, _) => new DnsToolsWindow(tab: DnsToolsWindow.BulkAuditTab)),
        new("tools.smtp-tools.mail-capture", "SMTP Tools: Server & mail capture", "Tools", (_, vm) => new SmtpToolsWindow(vm, SmtpToolsWindow.CaptureTab)),
        new("tools.snmp-tools.interface-monitor", "SNMP Tools: Interface Monitor", "Tools", (_, vm) => new SnmpToolsWindow(vm, tab: SnmpToolsWindow.InterfaceMonitorTab)),
        new("tools.ip-address-tools.from-host-name", "IP Address Tools: From Host Name", "Options", (_, vm) => new IpAddressToolsWindow(vm, IpAddressToolsWindow.FromHostNameTab)),
        new("tools.ip-address-tools.external-ip", "IP Address Tools: External IP", "Options", (_, vm) => new IpAddressToolsWindow(vm, IpAddressToolsWindow.ExternalIpTab)),
        .. Enum.GetValues<QueryKind>().Select(k => new ToolCommand("tools.remote-query-manager." + k.ToString().ToLowerInvariant(), "Remote Query Manager: " + QueryColumns.DisplayName(k), "Tools",
            (_, vm) => new QueryManagerWindow(vm, k))),
    ];

    /// <summary>The caption as it is sorted: no "_" accelerator markers, no trailing "…" or "...".</summary>
    internal static string SortKey(string header) => header.Replace("_", "", StringComparison.Ordinal).TrimEnd('…', '.').Trim();

    internal static ToolEntry[] Sorted(IEnumerable<ToolEntry> entries) =>
        [.. entries.OrderBy(e => SortKey(e.Category), StringComparer.OrdinalIgnoreCase).ThenBy(e => SortKey(e.Header), StringComparer.OrdinalIgnoreCase)];

    private static WolManagerWindow WolWindow(MainWindowViewModel vm) =>
        new(vm.Settings.Wol, vm.Services.GetRequiredService<WakeOnLanSender>(), wol => vm.UpdateSettingsAsync(s => s with { Wol = wol }));

    private void ShowTool(Window window, bool modal = false)
    {
        if (modal) _ = window.ShowDialog(this);
        else window.Show(this);
    }

    /// <summary>
    /// Device context menu → Tools: the utilities that take a target, prefilled with the selected device (the Syslog Receiver only
    /// listens and the IP Calculator and SMTP tester have no device target). Name-validating tools get the host name when known,
    /// because certificate checks need the name; the others get the address. Nothing is sent until the user starts the tool.
    /// </summary>
    private void AddToolItems(ContextMenu menu, DeviceNode node, Func<string, Action, MenuItem> item)
    {
        var ip = node.Result.Address.ToString();
        var name = node.Result.HostName.Value?.Name is { Length: > 0 } n ? n.TrimEnd('.') : ip;
        var root = new MenuItem { Header = "Tools" };
        root.Items.Add(item("DNS Diagnostics", () => new DnsToolsWindow(ip).Show(this)));
        root.Items.Add(item("TCP Connection Tester", () => new TcpTesterWindow(ip).Show(this)));
        root.Items.Add(item("TLS Certificate Inspector", () => new TlsInspectorWindow(name).Show(this)));
        root.Items.Add(item("HTTP / API Tester", () => new HttpTesterWindow(name).Show(this)));
        root.Items.Add(item("LDAP / Active Directory Tester", () => new LdapTesterWindow(name).Show(this)));
        root.Items.Add(item("NTP Time Checker", () => new NtpCheckerWindow(ip).Show(this)));
        root.Items.Add(item("SNMP Tester", () => new SnmpToolsWindow(Vm, ip).Show(this)));
        root.Items.Add(item("SNMP Interface Monitor", () => new SnmpToolsWindow(Vm, ip, SnmpToolsWindow.InterfaceMonitorTab).Show(this)));
        root.Items.Add(item("LLDP / CDP Topology Explorer", () => new TopologyExplorerWindow(ip).Show(this)));
        root.Items.Add(item("Network Path & MTU Analyzer", () => new PathAnalyzerWindow(Vm!.Services.GetRequiredService<IPMaster.Core.Monitoring.IRouteTracer>(), ip).Show(this)));
        menu.Items.Add(root);
    }

    /// <summary>Menu item → stable command id, for items whose id is not their menu path (the Tools entries).</summary>
    private readonly Dictionary<MenuItem, string> _commandIds = [];

    private void BuildToolsMenu()
    {
        ToolsMenu.Items.Clear();
        foreach (var group in ToolEntries.GroupBy(t => t.Category))
        {
            if (ToolsMenu.Items.Count > 0) ToolsMenu.Items.Add(new Separator());
            foreach (var tool in group)
            {
                var item = new MenuItem { Header = tool.Header, InputGesture = tool.Gesture.Length > 0 ? Avalonia.Input.KeyGesture.Parse(tool.Gesture) : null };
                item.Click += (_, _) =>
                {
                    if (Vm is { } vm) ShowTool(tool.Open(this, vm), tool.Modal);
                };
                _commandIds[item] = tool.Id;
                ToolsMenu.Items.Add(item);
            }
        }
    }
}
