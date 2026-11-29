using System.Net;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using IPMaster.Core.Network;
using IPMaster.Desktop.ViewModels;
using IPMaster.Desktop.Views;

namespace IPMaster.Tests;

/// <summary>Synthetic adapters modelled on real machines (Hyper-V, Fortinet, WSL, VMware, Wi-Fi Direct, Docker).</summary>
internal static class Adapters
{
    public static NetworkAdapterInfo Make(string id, string name, string description, string type, string? mac, string[] addresses, string[]? gateways = null, bool up = true) =>
        new(id, name, description, type, mac,
            [.. addresses.Select(a => a.Split('/') is [var ip, var p] ? new AdapterAddress(IPAddress.Parse(ip), int.Parse(p, System.Globalization.CultureInfo.InvariantCulture)) : throw new ArgumentException(a))],
            [.. (gateways ?? []).Select(IPAddress.Parse)], 1_000_000_000, up);

    public static NetworkAdapterInfo Wired => Make("{wired}", "Ethernet", "Intel(R) Ethernet Controller I225-V", "Ethernet", "00-00-5E-00-53-01",
        ["192.168.10.25/24", "172.20.10.50/24", "fe80::1%7/64"], ["192.168.10.1"]);

    public static NetworkAdapterInfo Wifi => Make("{wifi}", "Wi-Fi", "MediaTek Wi-Fi 6E MT7922", "Wireless80211", "00-00-5E-00-53-02", ["192.0.2.100/24"], ["192.0.2.1"]);

    public static NetworkAdapterInfo HyperV => Make("{hv}", "vEthernet (FSE HostVnic)", "Hyper-V Virtual Ethernet Container Adapter", "Ethernet", "00-15-5D-00-00-01", ["172.28.64.1/20"]);

    public static NetworkAdapterInfo Wsl => Make("{wsl}", "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", "Ethernet", "00-15-5D-01-02-03", ["172.28.64.1/20"]);

    public static NetworkAdapterInfo Fortinet => Make("{forti}", "Ethernet 4", "Fortinet Virtual Ethernet Adapter (NDIS 6.30) #2", "Ethernet", "00-09-0F-FE-00-01", ["198.51.100.10/24"], ["198.51.100.1"]);

    public static NetworkAdapterInfo VMware => Make("{vmnet8}", "VMware Network Adapter VMnet8", "VMware Virtual Ethernet Adapter for VMnet8", "Ethernet", "00-50-56-C0-00-08", ["192.168.80.1/24"]);

    public static NetworkAdapterInfo Unplugged => Make("{unplugged}", "Ethernet 2", "Realtek PCIe GbE Family Controller", "Ethernet", "00-00-5E-00-53-09", ["192.168.50.7/24"], ["192.168.50.1"], up: false);

    public static NetworkAdapterInfo Apipa => Make("{apipa}", "Ethernet 3", "Intel(R) Ethernet Connection I219-LM", "Ethernet", "00-00-5E-00-53-0A", ["169.254.12.5/16"]);

    public static NetworkAdapterInfo Big => Make("{big}", "Lab", "Some NIC", "Ethernet", "BC-00-00-00-00-01", ["10.0.0.5/8", "2001:db8::5/64"]);
}

public class AdapterClassifierTests
{
    [Fact]
    public void Kinds_come_from_reliable_evidence_and_unknown_is_not_guessed()
    {
        Assert.Equal((AdapterKind.Ethernet, (bool?)true), (AdapterClassifier.Classify(Adapters.Wired).Kind, AdapterClassifier.Classify(Adapters.Wired).Physical));
        Assert.Equal(AdapterKind.WiFi, AdapterClassifier.Classify(Adapters.Wifi).Kind);
        var hv = AdapterClassifier.Classify(Adapters.HyperV);
        Assert.Equal(AdapterKind.Virtual, hv.Kind);
        Assert.Contains("Hyper-V", hv.Evidence, StringComparison.Ordinal);
        Assert.Equal(AdapterKind.Vpn, AdapterClassifier.Classify(Adapters.Fortinet).Kind);
        Assert.Equal(AdapterKind.Virtual, AdapterClassifier.Classify(Adapters.VMware).Kind);
        Assert.Equal(AdapterKind.Vpn, AdapterClassifier.Classify(Adapters.Make("p", "Dial-up", "WAN Miniport (PPPOE)", "Ppp", null, [])).Kind);
        Assert.Equal(AdapterKind.Virtual, AdapterClassifier.Classify(Adapters.Make("d", "Local Area Connection* 10", "Microsoft Wi-Fi Direct Virtual Adapter #2", "Wireless80211", "86-9E-56-1D-24-07", [])).Kind);
        Assert.Equal(AdapterKind.Vpn, AdapterClassifier.Classify(Adapters.Make("w", "wg0", "WireGuard Tunnel", "Unknown", null, [])).Kind);
        var odd = AdapterClassifier.Classify(Adapters.Make("x", "Thing", "Some adapter", "Fddi", null, []));
        Assert.Equal(AdapterKind.Unknown, odd.Kind);
        Assert.Null(odd.Physical);
        var la = AdapterClassifier.Classify(Adapters.Make("l", "eth1", "USB NIC", "Ethernet", "02-11-22-33-44-55", []));
        Assert.Null(la.Physical); // locally administered MAC: not proof of hardware
    }
}

public class AdapterPickerViewModelTests
{
    private static readonly NetworkAdapterInfo[] Mixed = [Adapters.Wired, Adapters.HyperV, Adapters.Wsl, Adapters.Fortinet, Adapters.VMware];

    private static AdapterAddressItem Item(AdapterPickerViewModel vm, string address) => vm.Groups.SelectMany(g => g.Addresses).First(a => a.Address.ToString() == address);

    [Fact]
    public void A_single_ethernet_adapter_is_recommended_with_all_its_ipv4_subnets_and_never_vpn_or_virtual()
    {
        var vm = new AdapterPickerViewModel(Mixed);
        Assert.True(Item(vm, "192.168.10.25/24").IsSelected);
        Assert.True(Item(vm, "172.20.10.50/24").IsSelected); // several addresses on one interface
        Assert.False(Item(vm, "fe80::1%7/64").IsSelected); // IPv6 shown, never preselected
        Assert.True(Item(vm, "fe80::1%7/64").IsShown);
        Assert.False(vm.Groups.Single(g => g.Adapter.Id == "{forti}").Addresses[0].IsSelected); // a VPN with a gateway is not
        Assert.All(vm.Groups.Where(g => g.Class.Kind == AdapterKind.Virtual), g => Assert.All(g.Addresses, a => Assert.False(a.IsSelected)));
        Assert.Equal(["{wired}"], vm.Groups.Where(g => g.Recommended).Select(g => g.Adapter.Id));
        Assert.Equal("{wired}", vm.Groups[0].Adapter.Id); // recommended first
        Assert.Equal("{forti}", vm.Groups[^1].Adapter.Id); // VPN after virtual
        Assert.StartsWith("Preselected: Ethernet", vm.DefaultNote, StringComparison.Ordinal);
        Assert.Equal(["192.168.10.0/24", "172.20.10.0/24"], vm.Result().Select(r => r.Range));
    }

    [Fact]
    public void Ethernet_and_wifi_are_both_recommended_and_preselected()
    {
        var vm = new AdapterPickerViewModel([Adapters.HyperV, Adapters.Wifi, Adapters.Wired]);
        Assert.Equal(["{wifi}", "{wired}", "{hv}"], vm.Groups.Select(g => g.Adapter.Id)); // OS order kept within a rank
        Assert.Equal(["192.0.2.0/24", "192.168.10.0/24", "172.20.10.0/24"], vm.Result().Select(r => r.Range));
        Assert.Contains("Wi-Fi, Ethernet", vm.DefaultNote, StringComparison.Ordinal);
        Assert.True(vm.CanSubmit);
    }

    [Fact]
    public void Disconnected_and_self_assigned_adapters_are_listed_with_a_reason_and_never_preselected()
    {
        var vm = new AdapterPickerViewModel([Adapters.Unplugged, Adapters.Apipa]);
        var unplugged = vm.Groups.Single(g => g.Adapter.Id == "{unplugged}");
        Assert.False(unplugged.Recommended);
        Assert.True(unplugged.IsShown);
        Assert.False(unplugged.Addresses[0].Eligible);
        Assert.False(unplugged.Addresses[0].IsShown); // listed one by one only with "Show unavailable addresses"
        Assert.Equal("Disconnected: not available for scanning.", unplugged.Unavailable);
        unplugged.Addresses[0].IsSelected = true;
        Assert.Empty(vm.Result()); // never a range
        var apipa = vm.Groups.Single(g => g.Adapter.Id == "{apipa}");
        Assert.False(apipa.Recommended);
        Assert.True(apipa.Addresses[0].Eligible); // can be chosen by hand
        Assert.False(apipa.Addresses[0].IsSelected);
        Assert.Contains("self-assigned", apipa.Addresses[0].Line, StringComparison.Ordinal);
        Assert.Equal("{apipa}", vm.Groups[0].Adapter.Id); // disconnected last
        Assert.StartsWith("No active physical adapter", vm.DefaultNote, StringComparison.Ordinal);
        vm.ShowUnavailable = true;
        Assert.True(unplugged.Addresses[0].IsShown);
        Assert.Equal("", unplugged.Unavailable);
    }

    [Fact]
    public void No_eligible_adapters_cannot_be_submitted()
    {
        var empty = new AdapterPickerViewModel([]);
        Assert.Empty(empty.Groups);
        Assert.Equal("", empty.DefaultNote);
        Assert.False(empty.CanSubmit);
        var virtualOnly = new AdapterPickerViewModel([Adapters.HyperV, Adapters.Fortinet, Adapters.Unplugged]);
        Assert.Empty(virtualOnly.Result());
        Assert.False(virtualOnly.CanSubmit);
        Assert.Equal("Nothing selected.", virtualOnly.Summary);
    }

    [Fact]
    public void Search_and_filters_change_visibility_only_and_keep_selections()
    {
        var vm = new AdapterPickerViewModel(Mixed);
        vm.Search = "vmnet";
        Assert.Equal(["{vmnet8}"], vm.Groups.Where(g => g.IsShown).Select(g => g.Adapter.Id));
        Assert.True(Item(vm, "192.168.10.25/24").IsSelected); // hidden selection kept
        Assert.Contains("hidden by the filters", vm.Summary, StringComparison.Ordinal);
        vm.SelectVisible();
        Assert.True(Item(vm, "192.168.80.1/24").IsSelected);
        vm.Search = "";
        vm.Filter = AdapterFilter.Vpn;
        Assert.Equal(["{forti}"], vm.Groups.Where(g => g.IsShown).Select(g => g.Adapter.Id));
        vm.Search = "198.51.100.1"; // gateway search
        Assert.Single(vm.Groups, g => g.IsShown);
        vm.Search = "00-15-5D";
        vm.Filter = AdapterFilter.Virtual;
        Assert.Equal(2, vm.Groups.Count(g => g.IsShown));
        vm.ClearVisible();
        Assert.True(Item(vm, "192.168.10.25/24").IsSelected); // not visible, not cleared
        vm.ClearAll();
        Assert.Empty(vm.Result());
    }

    [Fact]
    public void Ip_family_filter_and_group_checkbox_act_on_shown_eligible_addresses()
    {
        var vm = new AdapterPickerViewModel([Adapters.Wired]);
        var g = vm.Groups[0];
        Assert.Null(g.GroupChecked); // both IPv4 selected; the IPv6 link-local address is shown and not selected
        vm.ShowIPv6 = false;
        Assert.True(g.GroupChecked);
        vm.ShowIPv4 = false;
        Assert.False(g.IsShown); // nothing of this family
        vm.ShowIPv4 = true;
        vm.ShowIPv6 = true;
        g.GroupChecked = true;
        Assert.True(Item(vm, "fe80::1%7/64").IsSelected);
        Assert.Contains(vm.Result(), r => r.Range == "ff02::1%7"); // neighbour discovery kept from the old dialog
        g.GroupChecked = false;
        Assert.Empty(vm.Result());
    }

    [Fact]
    public void Identical_subnets_are_merged_and_oversized_ranges_are_disabled_with_a_reason()
    {
        var vm = new AdapterPickerViewModel([Adapters.HyperV, Adapters.Wsl, Adapters.Big]);
        foreach (var g in vm.Groups) g.GroupChecked = true;
        vm.ShowIPv6 = true;
        var ranges = vm.Result();
        Assert.Single(ranges, r => r.Range == "172.28.64.0/20");
        Assert.Contains("duplicate subnet", vm.Summary, StringComparison.Ordinal);
        var v6 = Item(vm, "2001:db8::5/64");
        Assert.False(v6.Eligible);
        Assert.Contains("too large", v6.Detail, StringComparison.Ordinal);
        Assert.Contains("2001:db8::5/64", vm.Groups.Single(g => g.Adapter.Id == "{big}").Unavailable, StringComparison.Ordinal);
        v6.IsSelected = true; // even if forced, an ineligible address never becomes a range
        Assert.DoesNotContain(vm.Result(), r => r.Address.Address.Equals(IPAddress.Parse("2001:db8::5")));
    }

    [Fact]
    public void Large_selections_warn_and_nothing_selected_cannot_be_submitted()
    {
        var vm = new AdapterPickerViewModel([Adapters.Big], largeThreshold: 65_536);
        Assert.False(vm.CanSubmit);
        vm.Groups[0].GroupChecked = true; // 10.0.0.0/8
        Assert.True(vm.CanSubmit);
        Assert.True(vm.IsLarge);
        Assert.Contains("16,777,216", vm.Warning.Replace('.', ','), StringComparison.Ordinal);
    }

    [Fact]
    public void Refresh_keeps_selections_that_still_exist_and_reports_the_rest()
    {
        var vm = new AdapterPickerViewModel(Mixed);
        Item(vm, "192.168.80.1/24").IsSelected = true;
        var wiredChanged = Adapters.Make("{wired}", "Ethernet (renamed)", "Intel(R) Ethernet Controller I225-V", "Ethernet", "00-00-5E-00-53-01", ["192.168.10.25/24"], ["192.168.10.1"]);
        vm.Refresh([wiredChanged, Adapters.HyperV]); // 172.20.10.50 and VMnet8 gone; renamed adapter keeps its id
        Assert.True(Item(vm, "192.168.10.25/24").IsSelected);
        Assert.Contains("172.20.10.50/24", vm.RefreshNote, StringComparison.Ordinal);
        Assert.Contains("VMware Network Adapter VMnet8", vm.RefreshNote, StringComparison.Ordinal);
        Assert.Equal(["192.168.10.0/24"], vm.Result().Select(r => r.Range));
        vm.Refresh([wiredChanged with { IsUp = false }]); // unplugged: its selection is dropped and reported
        Assert.Empty(vm.Result());
        Assert.Contains("192.168.10.25/24", vm.RefreshNote, StringComparison.Ordinal);
    }
}

[Collection("Headless UI")]
public class AdapterPickerWindowTests
{
    public static TheoryData<int> Counts() => [1, 30];

    [Theory]
    [MemberData(nameof(Counts))]
    public Task Picker_renders_and_keeps_its_actions_reachable(int count) => HeadlessUi.Run(() =>
    {
        var list = new List<NetworkAdapterInfo> { Adapters.Wired };
        for (var i = 1; i < count; i++)
        {
            list.Add(i % 3 == 0 ? Adapters.Make($"{{v{i}}}", $"vEthernet (Switch {i})", "Hyper-V Virtual Ethernet Adapter", "Ethernet", $"00-15-5D-00-00-{i:X2}", [$"172.{16 + i}.0.1/20"])
                : i % 3 == 1 ? Adapters.Make($"{{t{i}}}", $"VPN {i}", "WireGuard Tunnel", "Unknown", null, [$"10.{i}.0.2/24"])
                : Adapters.Make($"{{e{i}}}", $"Ethernet {i}", "USB Ethernet", "Ethernet", $"BC-00-00-00-00-{i:X2}", [$"192.168.{i}.10/24", $"fe80::{i}%{i}/64"]));
        }

        foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            HeadlessUi.SetTheme(variant);
            // as in IP Address Tools → Local Range (D-111): a tab of a window at that window's sizes
            var picker = Dialogs.AdapterPicker(() => list, 65_536, (_, _) => "", () => { });
            var dialog = new Window { Width = 800, Height = 620, MinWidth = 560, MinHeight = 400, Content = new TabControl { Items = { new TabItem { Header = "Local Range", Content = picker } } } };
            dialog.Show();
            try
            {
                UiDesignSystemTests.Dispatch();
                HeadlessUi.Snapshot(dialog, $"Adapter picker {count} - {variant}");
                dialog.Width = dialog.MinWidth;
                dialog.Height = dialog.MinHeight;
                UiDesignSystemTests.Dispatch();
                HeadlessUi.Snapshot(dialog, $"Adapter picker {count} - {variant} - minimum size");
                UiDesignSystemTests.AssertNoActionCutOff(dialog, "Adapter picker");
            }
            finally
            {
                dialog.Close();
            }
        }

        HeadlessUi.SetTheme(ThemeVariant.Default);
    });
}

[Collection("Headless UI")]
public class AdapterPickerActionTests
{
    private static T Find<T>(Control root, Func<T, bool> match) where T : Control =>
        root.GetLogicalDescendants().OfType<T>().First(match);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Use_selected_ranges_passes_replace_or_append_then_closes_and_scans_nothing(bool append) => HeadlessUi.RunAsync(async () =>
    {
        IReadOnlyList<Dialogs.AdapterChoice>? chosen = null;
        bool? appended = null;
        var closed = 0;
        var picker = Dialogs.AdapterPicker(() => [Adapters.Wired, Adapters.HyperV], 65_536, (c, a) =>
        {
            (chosen, appended) = (c, a);
            return "";
        }, () => closed++);
        var window = new Window { Width = 760, Height = 580, Content = picker };
        window.Show();
        try
        {
            UiDesignSystemTests.Dispatch();
            if (append) Find<RadioButton>(picker, r => r.Content as string == "Add to the current ranges").IsChecked = true;
            Find<Button>(picker, b => b.Content as string == "Use Selected Ranges").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(50, TestContext.Current.CancellationToken);
            UiDesignSystemTests.Dispatch();
            Assert.Equal(append, appended);
            Assert.Equal(["192.168.10.0/24", "172.20.10.0/24"], chosen!.Select(c => c.Range));
            Assert.Equal(1, closed);
            Find<Button>(picker, b => b.Content as string == "Cancel").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, closed);
            Assert.False(Find<Expander>(picker, _ => true).IsExpanded); // the advanced section starts collapsed
        }
        finally
        {
            window.Close();
        }
    });
}
