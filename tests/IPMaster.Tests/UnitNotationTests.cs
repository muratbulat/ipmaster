using System.Globalization;
using IPMaster.Core.Tools;

namespace IPMaster.Tests;

/// <summary>IPM-DATA-003/004: SI bit-rate notation in display, older spellings still accepted, values unchanged.</summary>
public class UnitNotationTests
{
    [Theory]
    [InlineData("Mbps", "Mbit/s")]
    [InlineData("kbps", "kbit/s")]
    [InlineData("Gbps", "Gbit/s")]
    [InlineData("Kib/s", "Kibit/s")]
    [InlineData("Mib/s", "Mibit/s")]
    public void Older_rate_spellings_resolve_to_the_same_unit(string legacy, string current)
    {
        var a = DataUnits.TryGet(legacy);
        var b = DataUnits.TryGet(current);
        Assert.NotNull(a);
        Assert.Same(b, a);
        Assert.Equal(current, a!.RateSymbol);
    }

    [Fact]
    public void Decimal_and_binary_units_keep_their_exact_sizes()
    {
        Assert.Equal(8_000, (long)DataUnits.Get("kB").Bits);
        Assert.Equal(8L * 1024, (long)DataUnits.Get("KiB").Bits);
        Assert.Equal(1_000_000, (long)DataUnits.Get("Mb").Bits);
        Assert.Equal(1024L * 1024, (long)DataUnits.Get("Mib").Bits);
        Assert.Equal("MB/s", DataUnits.Get("MB").RateSymbol); // bytes per second keep the byte symbol
    }

    [Fact]
    public void Rates_are_displayed_in_bit_notation_and_values_are_unchanged()
    {
        var vm = new IPMaster.Desktop.ViewModels.TransferCalculatorViewModel(CultureInfo.InvariantCulture);
        Assert.Equal("100 Mbit/s = 12.5 MB/s", vm.SpeedNote);
        vm.SizeText = "1";
        vm.SizeUnit = "GB";
        vm.SpeedText = "1";
        vm.SpeedUnit = "Gbit/s";
        Assert.Equal("8 seconds", vm.Result); // 1 GB = 8 Gbit at 1 Gbit/s
        Assert.Equal(["kbit/s", "Mbit/s", "Gbit/s", "MB/s", "GB/s"], IPMaster.Desktop.ViewModels.TransferCalculatorViewModel.SpeedUnits);
        Assert.Equal(["kB", "MB", "GB", "TB", "PB"], IPMaster.Desktop.ViewModels.TransferCalculatorViewModel.SizeUnits);
    }
}
