using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;
using IPMaster.Desktop.Views;

namespace IPMaster.Tests;

/// <summary>D-136: RAID Calculator view model (live recalculation, parsing, comparison, reset) and its window.</summary>
public class RaidCalculatorViewModelTests
{
    private static RaidCalculatorViewModel Vm() => new(CultureInfo.InvariantCulture);

    [Fact]
    public void Defaults_are_raid_6_with_12_disks_of_8_tb()
    {
        var vm = Vm();
        Assert.Equal((RaidLevel.Raid6, "12", "8", "TB", "0"), (vm.Level, vm.DisksText, vm.CapacityText, vm.CapacityUnit, vm.SparesText));
        Assert.Equal(("80 TB", "72.76 TiB"), (vm.Usable, vm.UsableBinary));
        Assert.Equal("96 TB (87.31 TiB)", vm.Raw);
        Assert.Equal("16 TB (14.55 TiB)", vm.Redundancy);
        Assert.Equal("0 B (0 B)", vm.Spare);
        Assert.Equal("83.3 %", vm.Efficiency);
        Assert.Equal("12 of 12", vm.ActiveDisks);
        Assert.Equal("Any 2 disks", vm.FaultTolerance);
        Assert.Equal("8 TB", vm.ActivePreset);
        Assert.Equal(12, vm.DiskPosition);
        Assert.False(vm.ShowGroups);
        Assert.Empty(vm.Error);
        Assert.Empty(vm.Warning);
    }

    [Fact]
    public void Every_change_recalculates_at_once()
    {
        var vm = Vm();
        var raised = 0;
        vm.Recalculated += (_, _) => raised++;
        vm.Level = RaidLevel.Raid5;
        Assert.Equal("88 TB", vm.Usable);
        vm.DisksText = "6";
        Assert.Equal("40 TB", vm.Usable);
        vm.Level = RaidLevel.Raid6;
        vm.DisksText = "12";
        vm.SparesText = "1";
        Assert.Equal("72 TB", vm.Usable);
        Assert.Equal("8 TB (7.28 TiB)", vm.Spare);
        Assert.Equal("75 %", vm.Efficiency);
        vm.CapacityText = "1.92";
        Assert.Equal("17.28 TB", vm.Usable); // 9 × 1.92 TB
        Assert.True(raised >= 6);
    }

    [Theory]
    [InlineData(RaidLevel.Raid0, "96 TB")]
    [InlineData(RaidLevel.Raid10, "48 TB")]
    [InlineData(RaidLevel.Raid50, "80 TB")]
    [InlineData(RaidLevel.Raid60, "64 TB")]
    [InlineData(RaidLevel.Jbod, "96 TB")]
    public void Levels_with_the_default_disks(RaidLevel level, string usable)
    {
        var vm = Vm();
        vm.Level = level;
        Assert.Equal(usable, vm.Usable);
        Assert.Equal(level is RaidLevel.Raid50 or RaidLevel.Raid60, vm.ShowGroups);
        Assert.Equal(level is RaidLevel.Raid0 or RaidLevel.Jbod, vm.Warning.Length > 0);
    }

    [Fact]
    public void Raid_1_with_two_disks()
    {
        var vm = Vm();
        vm.Level = RaidLevel.Raid1;
        Assert.Contains("exactly 2", vm.Error, StringComparison.Ordinal);
        vm.DisksText = "2";
        Assert.Equal("8 TB", vm.Usable);
        Assert.Equal("50 %", vm.Efficiency);
    }

    [Theory]
    [InlineData("abc", null, null, "not a whole number")]
    [InlineData("12.5", null, null, "not a whole number")]
    [InlineData("", null, null, "enter a whole number")]
    [InlineData("-3", null, null, "1 to 512")]
    [InlineData("0", null, null, "1 to 512")]
    [InlineData("100000", null, null, "1 to 512")]
    [InlineData("99999999999999999999", null, null, "not a whole number")]
    [InlineData(null, "x", null, "is not a number")]
    [InlineData(null, "-1", null, "cannot be negative")]
    [InlineData(null, "0", null, "more than zero")]
    [InlineData(null, "1e40", null, "is not a number")]
    [InlineData(null, null, "-1", "cannot be negative")]
    [InlineData(null, null, "1.5", "not a whole number")]
    [InlineData(null, null, "12", "at least one active")]
    public void Malformed_input_shows_an_inline_error_and_no_capacity(string? disks, string? capacity, string? spares, string expected)
    {
        var vm = Vm();
        if (disks is not null) vm.DisksText = disks;
        if (capacity is not null) vm.CapacityText = capacity;
        if (spares is not null) vm.SparesText = spares;
        Assert.Contains(expected, vm.Error, StringComparison.Ordinal);
        Assert.Equal("—", vm.Usable);
        Assert.Null(vm.Result);
        Assert.Empty(vm.Raw);
        Assert.Empty(vm.CopyText());
    }

    [Fact]
    public void Slider_and_field_follow_each_other()
    {
        var vm = Vm();
        vm.DisksText = "20";
        Assert.Equal(20, vm.DiskPosition);
        vm.DiskPosition = 30;
        Assert.Equal("30", vm.DisksText);
        vm.DisksText = "100"; // beyond the slider: the field keeps the typed value
        Assert.Equal(RaidCalculatorViewModel.SliderMaximum, vm.DiskPosition);
        Assert.Equal("100", vm.DisksText);
        Assert.Equal("784 TB", vm.Usable);
    }

    [Fact]
    public void Presets_and_units()
    {
        var vm = Vm();
        vm.ApplyPreset("16 TB");
        Assert.Equal(("16", "TB", "16 TB", "160 TB"), (vm.CapacityText, vm.CapacityUnit, vm.ActivePreset, vm.Usable));
        vm.CapacityText = "15";
        Assert.Empty(vm.ActivePreset);
        vm.Level = RaidLevel.Raid1;
        vm.DisksText = "2";
        vm.CapacityUnit = "TiB";
        vm.CapacityText = "1";
        Assert.Equal(("1.1 TB", "1 TiB"), (vm.Usable, vm.UsableBinary));
        Assert.Equal("1,099,511,627,776 bytes", vm.DiskBytes);
        vm.CapacityUnit = "GiB";
        vm.CapacityText = "500";
        Assert.Equal(("536.87 GB", "500 GiB"), (vm.Usable, vm.UsableBinary));
        vm.CapacityUnit = "GB";
        Assert.Equal(("500 GB", "465.66 GiB"), (vm.Usable, vm.UsableBinary));
    }

    [Fact]
    public void Groups_apply_to_raid_50_and_60_only()
    {
        var vm = Vm();
        vm.GroupsText = "x"; // ignored by RAID 6
        Assert.Equal("80 TB", vm.Usable);
        vm.Level = RaidLevel.Raid60;
        Assert.Contains("Groups", vm.Error, StringComparison.Ordinal);
        vm.GroupsText = "3";
        Assert.Equal("48 TB", vm.Usable);
        Assert.Equal("12 of 12 (3 groups of 4)", vm.ActiveDisks);
        Assert.Contains("up to 6 only if no group loses more than 2", vm.FaultTolerance, StringComparison.Ordinal);
        vm.GroupsText = "5";
        Assert.Contains("at least 20", vm.Error, StringComparison.Ordinal);
        Assert.Equal("—", vm.Usable);
    }

    [Fact]
    public void Comparison_covers_every_level_and_never_shows_a_capacity_for_an_invalid_one()
    {
        var vm = Vm();
        Assert.Equal(RaidCalculator.Levels.Select(l => l.Level), vm.Comparison.Select(r => r.Level));
        Assert.Single(vm.Comparison, r => r.Selected);
        Assert.True(vm.Comparison.Single(r => r.Selected).Level == RaidLevel.Raid6);
        var raid1 = vm.Comparison.Single(r => r.Level == RaidLevel.Raid1);
        Assert.False(raid1.Valid);
        Assert.Equal(("—", "—"), (raid1.Usable, raid1.Efficiency));
        Assert.StartsWith("Needs exactly 2", raid1.Validity, StringComparison.Ordinal);
        Assert.Equal("RAID 50 (2 groups)", vm.Comparison.Single(r => r.Level == RaidLevel.Raid50).Name);
        Assert.Equal(("64 TB", "66.7 %", "2 guaranteed, up to 4 if spread"), vm.Comparison.Single(r => r.Level == RaidLevel.Raid60) is var r60 ? (r60.Usable, r60.Efficiency, r60.FaultTolerance) : default);

        vm.SparesText = "1"; // RAID 0 and JBOD cannot use a spare; 11 active disks cannot form 2 groups
        Assert.All(vm.Comparison.Where(r => r.Level is RaidLevel.Raid0 or RaidLevel.Jbod or RaidLevel.Raid50 or RaidLevel.Raid60), r => Assert.False(r.Valid));
        vm.Level = RaidLevel.Raid50;
        Assert.Equal("—", vm.Usable); // the current level is invalid, the comparison stays useful
        Assert.Equal("72 TB", vm.Comparison.Single(r => r.Level == RaidLevel.Raid6).Usable);

        vm.GroupsText = "1"; // invalid for RAID 50: the row compared with 2 groups is not presented as the selection
        Assert.DoesNotContain(vm.Comparison, r => r.Selected);
        vm.GroupsText = "2";
        Assert.True(vm.Comparison.Single(r => r.Level == RaidLevel.Raid50).Selected);

        vm.DisksText = "abc";
        Assert.Empty(vm.Comparison);
    }

    [Fact]
    public void Reset_restores_the_defaults()
    {
        var vm = Vm();
        vm.Level = RaidLevel.Raid60;
        vm.DisksText = "30";
        vm.CapacityUnit = "GiB";
        vm.CapacityText = "x";
        vm.SparesText = "2";
        vm.GroupsText = "4";
        vm.Reset();
        Assert.Equal((RaidLevel.Raid6, "12", "8", "TB", "0", "2"), (vm.Level, vm.DisksText, vm.CapacityText, vm.CapacityUnit, vm.SparesText, vm.GroupsText));
        Assert.Equal(("80 TB", ""), (vm.Usable, vm.Error));
    }

    [Fact]
    public void Copy_text_states_the_configuration_results_and_limits()
    {
        var text = Vm().CopyText();
        Assert.Contains("RAID 6: 12 × 8 TB, 0 hot spare(s)", text, StringComparison.Ordinal);
        Assert.Contains("Usable capacity: 80 TB (72.76 TiB)", text, StringComparison.Ordinal);
        Assert.Contains("Fault tolerance: Any 2 disks", text, StringComparison.Ordinal);
        Assert.Contains("RAID is not a backup.", text, StringComparison.Ordinal);
    }
}

[Collection("Headless UI")]
public class RaidCalculatorWindowTests
{
    [Fact]
    public void Registered_as_a_calculator_with_a_stable_id()
    {
        var entry = Assert.Single(MainWindow.ToolEntries, t => t.Id == "tools.raid-calculator");
        Assert.Equal(("Calculators", "RAID Ca_lculator…"), (entry.Category, entry.Header));
    }

    [Fact]
    public Task Window_recalculates_draws_the_disks_and_resets() => HeadlessUi.Run(() =>
    {
        var entry = MainWindow.ToolEntries.Single(t => t.Id == "tools.raid-calculator");
        var w = Assert.IsType<RaidCalculatorWindow>(entry.Open(null!, HeadlessUi.Vm));
        w.Height = 1700; // the whole page fits, so review snapshots show the disk layout
        w.Show();
        void Snapshot(string name) => HeadlessUi.Snapshot(w, "RAID Calculator " + name);
        try
        {
            UiDesignSystemTests.Dispatch();
            var usable = w.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => AutomationProperties.GetName(t) == "Usable capacity");
            var disks = w.GetVisualDescendants().OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == "Number of disks");
            var slider = w.GetVisualDescendants().OfType<Slider>().Single();
            ToggleButton Level(string name) => w.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Content as string == name);
            int Glyphs() => w.GetVisualDescendants().OfType<StackPanel>().Count(p => ToolTip.GetTip(p) is string s && s.StartsWith("Disk ", StringComparison.Ordinal));
            Assert.Equal("80 TB", usable.Text);
            Assert.True(Level("RAID 6").IsChecked);
            Assert.Equal(12, Glyphs());

            Level("RAID 5").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UiDesignSystemTests.Dispatch();
            Assert.Equal("88 TB", usable.Text);
            Assert.Single(RaidCalculator.Levels, l => Level(l.Name).IsChecked == true);

            slider.Value = 20;
            UiDesignSystemTests.Dispatch();
            Assert.Equal(("20", "152 TB"), (disks.Text, usable.Text));
            Assert.Equal(20, Glyphs());

            Level("RAID 60").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            disks.Text = "13";
            w.GetVisualDescendants().OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == "Hot spares").Text = "1";
            UiDesignSystemTests.Dispatch();
            Assert.Equal("64 TB", usable.Text); // 12 active in 2 groups of 6: 12 − 2 × 2 data disks
            var sections = w.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Where(t => t is not null && (t.StartsWith("Group ", StringComparison.Ordinal) || t == "Hot spares")).ToList();
            Assert.Equal(["Group 1 (RAID 6)", "Group 2 (RAID 6)", "Hot spares"], sections);
            Snapshot("RAID 60 with a hot spare");

            Level("RAID 10").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            disks.Text = "8";
            w.GetVisualDescendants().OfType<TextBox>().Single(t => AutomationProperties.GetName(t) == "Hot spares").Text = "0";
            UiDesignSystemTests.Dispatch();
            Assert.Equal(4, w.GetVisualDescendants().OfType<Border>().Count(b => ToolTip.GetTip(b) is string s && s.StartsWith("Mirror pair ", StringComparison.Ordinal)));
            Snapshot("RAID 10 mirror pairs");

            disks.Text = "300"; // large array: one block per disk, still every disk
            Level("RAID 6").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UiDesignSystemTests.Dispatch();
            Assert.Equal(300, Glyphs());

            disks.Text = "x";
            UiDesignSystemTests.Dispatch();
            Assert.Equal("—", usable.Text);
            Assert.Equal(0, Glyphs());
            Assert.False(w.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Copy results").IsEnabled);

            w.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Reset").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UiDesignSystemTests.Dispatch();
            Assert.Equal(("12", "80 TB", 12.0), (disks.Text, usable.Text, slider.Value));

            // expanded sections in both themes, nothing cut off
            foreach (var e in w.GetVisualDescendants().OfType<Expander>()) e.IsExpanded = true;
            foreach (var variant in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
            {
                HeadlessUi.SetTheme(variant);
                UiDesignSystemTests.Dispatch();
                HeadlessUi.Snapshot(w, $"RAID Calculator expanded - {variant}");
                UiDesignSystemTests.AssertNoActionCutOff(w, "RAID Calculator expanded");
            }
        }
        finally
        {
            w.Close();
            HeadlessUi.SetTheme(Avalonia.Styling.ThemeVariant.Default);
        }
    });
}
