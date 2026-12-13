using System.Globalization;
using IPMaster.Core.Configuration;
using IPMaster.Core.Results;
using IPMaster.Core.Scanning;
using IPMaster.Desktop.ViewModels;

namespace IPMaster.Tests;

/// <summary>D-130 / IPM-DATA-001: result timestamps keep the released local form by default; ISO 8601 with offset on request.</summary>
public class TimestampFormatTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 13, 9, 41, 5, TimeSpan.FromHours(3));

    private static DeviceResult Device() => Samples.Device("10.0.0.7") with { LastScanned = At, LastSeen = At };

    [Fact]
    public void The_default_is_the_released_local_form()
    {
        var expected = At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Assert.Equal(expected, ColumnCatalog.LastScanned.Text(Device(), ColumnFormat.Default));
        Assert.Equal(expected, ColumnCatalog.LastSeen.Text(Device(), new AppSettings().Format));
    }

    [Fact]
    public void Iso_mode_writes_rfc3339_with_the_stored_offset()
    {
        var iso = new ColumnFormat { IsoTimestamps = true };
        Assert.Equal("2026-12-13T09:41:05+03:00", ColumnCatalog.LastScanned.Text(Device(), iso)); // the value's offset, not converted
        Assert.Equal("2026-12-13T09:41:05+03:00", ColumnCatalog.LastSeen.Text(Device(), iso));
        Assert.True(DateTimeOffset.TryParseExact(ColumnCatalog.LastSeen.Text(Device(), iso), "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var back));
        Assert.Equal(At, back);
    }

    [Fact]
    public void Csv_export_follows_the_setting_and_keeps_its_columns()
    {
        var legacy = new StringWriter();
        CsvExporter.Write(legacy, [ColumnCatalog.IpAddress, ColumnCatalog.LastSeen], [Device()], new CsvOptions(), ColumnFormat.Default);
        var iso = new StringWriter();
        CsvExporter.Write(iso, [ColumnCatalog.IpAddress, ColumnCatalog.LastSeen], [Device()], new CsvOptions(), new ColumnFormat { IsoTimestamps = true });
        Assert.StartsWith("IP Address,Last Seen\r\n", legacy.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("IP Address,Last Seen\r\n", iso.ToString(), StringComparison.Ordinal); // same export names either way
        Assert.Contains("10.0.0.7,2026-12-13T09:41:05+03:00", iso.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("T09:41:05", legacy.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_setting_round_trips_and_resets_to_the_compatible_default()
    {
        var on = new AppSettings { View = new ViewSettings { IsoTimestamps = true } };
        Assert.True(on.Format.IsoTimestamps);
        var vm = new OptionsViewModel(on, new ScanProbes(new FakeIcmp(), new FakeArp(), new FakeDns()));
        Assert.True(vm.IsoTimestamps);
        Assert.True(vm.ToSettings().View.IsoTimestamps);
        vm.RestoreDefaultsCommand.Execute(null);
        Assert.False(vm.ToSettings().View.IsoTimestamps);
    }
}
