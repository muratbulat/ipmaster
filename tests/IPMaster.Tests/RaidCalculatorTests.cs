using IPMaster.Core.Tools;

namespace IPMaster.Tests;

public class RaidCalculatorTests
{
    private static Rational Bytes(decimal amount, string unit) => Rational.FromDecimal(amount) * DataUnits.Get(unit).Factor / Rational.FromInteger(8);

    private static RaidResult Calc(RaidLevel level, int disks, decimal tb = 8, int spares = 0, int groups = 2)
    {
        Assert.True(RaidCalculator.TryCalculate(level, disks, Bytes(tb, "TB"), spares, groups, out var r, out var error), error);
        return r!;
    }

    private static string Error(RaidLevel level, int disks, decimal tb = 8, int spares = 0, int groups = 2)
    {
        Assert.False(RaidCalculator.TryCalculate(level, disks, Bytes(tb, "TB"), spares, groups, out var r, out var error));
        Assert.Null(r);
        return error;
    }

    [Theory]
    [InlineData(RaidLevel.Raid0, 12, 0, 2, 96)]
    [InlineData(RaidLevel.Raid1, 2, 0, 2, 8)]
    [InlineData(RaidLevel.Raid5, 12, 0, 2, 88)]
    [InlineData(RaidLevel.Raid6, 12, 0, 2, 80)]
    [InlineData(RaidLevel.Raid10, 12, 0, 2, 48)]
    [InlineData(RaidLevel.Raid50, 12, 0, 2, 80)]
    [InlineData(RaidLevel.Raid60, 12, 0, 2, 64)]
    [InlineData(RaidLevel.Raid6, 12, 1, 2, 72)]
    [InlineData(RaidLevel.Jbod, 12, 0, 2, 96)]
    [InlineData(RaidLevel.Raid50, 12, 0, 3, 72)]
    [InlineData(RaidLevel.Raid60, 12, 0, 3, 48)]
    public void Usable_capacity_matches_the_reference_examples(RaidLevel level, int disks, int spares, int groups, int usableTb) =>
        Assert.Equal(Bytes(usableTb, "TB"), Calc(level, disks, 8, spares, groups).UsableBytes);

    [Fact]
    public void Raw_includes_spares_and_the_parts_add_up_to_it()
    {
        var r = Calc(RaidLevel.Raid6, 12, spares: 1);
        Assert.Equal(Bytes(96, "TB"), r.RawBytes);
        Assert.Equal(Bytes(8, "TB"), r.SpareBytes);
        Assert.Equal(Bytes(16, "TB"), r.RedundancyBytes);
        Assert.Equal(11, r.ActiveDisks);
        Assert.Equal(r.RawBytes, r.UsableBytes + r.RedundancyBytes + r.SpareBytes);
        Assert.Equal(Rational.FromInteger(3) / Rational.FromInteger(4), r.Efficiency); // 72 of 96 TB: spares count against efficiency
    }

    [Theory]
    [InlineData(RaidLevel.Raid0, 0, 0, "None")]
    [InlineData(RaidLevel.Jbod, 0, 0, "None")]
    [InlineData(RaidLevel.Raid5, 1, 1, "1 disk")]
    [InlineData(RaidLevel.Raid6, 2, 2, "Any 2 disks")]
    [InlineData(RaidLevel.Raid10, 1, 6, "1 guaranteed, up to 6 if spread")]
    [InlineData(RaidLevel.Raid50, 1, 2, "1 guaranteed, up to 2 if spread")]
    [InlineData(RaidLevel.Raid60, 2, 4, "2 guaranteed, up to 4 if spread")]
    public void Fault_tolerance_separates_guaranteed_from_conditional(RaidLevel level, int guaranteed, int max, string shortText)
    {
        var r = Calc(level, 12);
        Assert.Equal(guaranteed, r.GuaranteedFailures);
        Assert.Equal(max, r.MaxFailures);
        Assert.Equal(shortText, r.FaultToleranceShort);
        if (max > guaranteed) Assert.Contains("only if", r.FaultTolerance, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RaidLevel.Raid0, 1, 0, "at least 2")]
    [InlineData(RaidLevel.Raid1, 3, 0, "exactly 2")]
    [InlineData(RaidLevel.Raid1, 3, 1, "")] // 2 active + 1 spare is valid
    [InlineData(RaidLevel.Raid5, 2, 0, "at least 3")]
    [InlineData(RaidLevel.Raid6, 3, 0, "at least 4")]
    [InlineData(RaidLevel.Raid6, 4, 1, "at least 4")] // the spare is not part of the array
    [InlineData(RaidLevel.Raid10, 2, 0, "at least 4")]
    [InlineData(RaidLevel.Raid10, 7, 0, "even number")]
    [InlineData(RaidLevel.Raid10, 7, 1, "")]
    [InlineData(RaidLevel.Jbod, 1, 0, "")]
    public void Minimum_and_shape_rules(RaidLevel level, int disks, int spares, string expected)
    {
        if (expected.Length == 0) Calc(level, disks, spares: spares);
        else Assert.Contains(expected, Error(level, disks, spares: spares), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RaidLevel.Raid50, 12, 1, "at least 2 groups")]
    [InlineData(RaidLevel.Raid50, 11, 2, "equal groups")]
    [InlineData(RaidLevel.Raid50, 5, 2, "at least 6")]
    [InlineData(RaidLevel.Raid60, 12, 5, "at least 20")]
    [InlineData(RaidLevel.Raid60, 14, 4, "at least 16")]
    [InlineData(RaidLevel.Raid60, 10, 3, "at least 12")]
    public void Invalid_groups_are_rejected(RaidLevel level, int disks, int groups, string expected) =>
        Assert.Contains(expected, Error(level, disks, groups: groups), StringComparison.Ordinal);

    [Fact]
    public void Groups_are_ignored_by_levels_without_groups() => Assert.Equal(Bytes(80, "TB"), Calc(RaidLevel.Raid6, 12, groups: 0).UsableBytes);

    [Theory]
    [InlineData(RaidLevel.Raid6, 12, 0, -1, "cannot be negative")]
    [InlineData(RaidLevel.Raid6, 12, 0, 12, "at least one active")]
    [InlineData(RaidLevel.Raid0, 12, 0, 1, "no redundancy")]
    [InlineData(RaidLevel.Jbod, 12, 0, 1, "no redundancy")]
    [InlineData(RaidLevel.Raid6, 0, 0, 0, "1 to 512")]
    [InlineData(RaidLevel.Raid6, 513, 0, 0, "1 to 512")]
    public void Spares_and_disk_counts_out_of_range(RaidLevel level, int disks, int unused, int spares, string expected)
    {
        _ = unused;
        Assert.Contains(expected, Error(level, disks, spares: spares), StringComparison.Ordinal);
    }

    [Fact]
    public void Zero_capacity_is_rejected() => Assert.Contains("more than zero", Error(RaidLevel.Raid5, 4, tb: 0), StringComparison.Ordinal);

    [Fact]
    public void Capacity_below_one_byte_is_rejected() =>
        Assert.Contains("at least 1 byte", Error(RaidLevel.Raid5, 4, tb: 0.0000000000001m), StringComparison.Ordinal); // 0.1 byte

    [Fact]
    public void Fractional_and_binary_capacities_stay_exact()
    {
        Assert.True(RaidCalculator.TryCalculate(RaidLevel.Raid5, 4, Bytes(1.92m, "TB"), 0, 2, out var r, out _));
        Assert.Equal(Rational.FromInteger(5_760_000_000_000), r!.UsableBytes); // 3 × 1.92 TB
        Assert.True(RaidCalculator.TryCalculate(RaidLevel.Raid1, 2, Bytes(1, "TiB"), 0, 2, out r, out _));
        Assert.Equal(Rational.FromInteger(1_099_511_627_776), r!.UsableBytes);
        Assert.True(RaidCalculator.TryCalculate(RaidLevel.Raid0, 3, Bytes(0.5m, "GiB"), 0, 2, out r, out _));
        Assert.Equal(Rational.FromInteger(3 * 536_870_912L), r!.UsableBytes);
    }

    [Fact]
    public void Largest_configuration_does_not_overflow()
    {
        var huge = Bytes(79_000_000_000_000_000_000_000_000m, "TB"); // near decimal's limit, × 512 disks
        Assert.True(RaidCalculator.TryCalculate(RaidLevel.Raid60, 512, huge, 0, 8, out var r, out var error), error);
        Assert.Equal(huge * Rational.FromInteger(512 - 16), r!.UsableBytes);
        Assert.Equal(r.RawBytes, r.UsableBytes + r.RedundancyBytes + r.SpareBytes);
    }

    [Theory]
    [InlineData(RaidLevel.Raid5, 6, 0)]
    [InlineData(RaidLevel.Raid6, 12, 0)]
    [InlineData(RaidLevel.Raid6, 40, 0)] // more disks than drawn stripes
    [InlineData(RaidLevel.Raid60, 13, 1)] // 12 active in 2 groups of 6
    public void Picture_spreads_parity_over_every_disk_of_a_group(RaidLevel level, int disks, int spares)
    {
        var r = Calc(level, disks, spares: spares);
        var layout = RaidCalculator.Layout(r);
        Assert.Equal(r.Disks, layout.Count);
        Assert.Equal(Enumerable.Range(1, r.Disks), layout.Select(d => d.Number));
        var active = layout.Where(d => !d.Spare).ToList();
        var parity = RaidCalculator.Info(level).ParityPerGroup;
        foreach (var stripe in Enumerable.Range(0, active[0].Cells.Count))
        {
            foreach (var group in active.GroupBy(d => d.Group)) Assert.Equal(parity, group.Count(d => d.Cells[stripe] == RaidCell.Redundancy));
        }

        if (r.DisksPerGroup <= RaidCalculator.MaxStripes) Assert.All(active, d => Assert.Contains(RaidCell.Redundancy, d.Cells)); // no dedicated parity disk
        Assert.All(layout.Where(d => d.Spare), d => Assert.All(d.Cells, c => Assert.Equal(RaidCell.Spare, c)));
    }

    [Fact]
    public void Picture_pairs_mirrors_and_separates_groups()
    {
        var mirror = RaidCalculator.Layout(Calc(RaidLevel.Raid10, 8));
        Assert.Equal([0, 0, 1, 1, 2, 2, 3, 3], mirror.Select(d => d.Pair));
        Assert.All(mirror.Where(d => d.Number % 2 == 0), d => Assert.All(d.Cells, c => Assert.Equal(RaidCell.Redundancy, c)));
        var grouped = RaidCalculator.Layout(Calc(RaidLevel.Raid50, 12, groups: 3));
        Assert.Equal([0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2], grouped.Select(d => d.Group));
        Assert.All(RaidCalculator.Layout(Calc(RaidLevel.Raid0, 4)), d => Assert.All(d.Cells, c => Assert.Equal(RaidCell.Data, c)));
    }

    [Fact]
    public void Every_level_has_a_name_and_description() =>
        Assert.All(Enum.GetValues<RaidLevel>(), l => Assert.False(string.IsNullOrWhiteSpace(RaidCalculator.Info(l).Description)));

    [Theory]
    [InlineData(RaidLevel.Raid0, 12, 0, 2, 12, 0, 1)] // every disk holds data
    [InlineData(RaidLevel.Raid5, 12, 0, 2, 11, 1, 1)]
    [InlineData(RaidLevel.Raid6, 12, 0, 2, 10, 2, 1)]
    [InlineData(RaidLevel.Raid6, 12, 2, 2, 8, 2, 1)] // hot spares are outside the stripe
    [InlineData(RaidLevel.Raid10, 12, 0, 2, 6, 6, 1)] // half the strips are mirror copies
    [InlineData(RaidLevel.Raid50, 12, 0, 2, 5, 1, 2)] // per group of 6
    [InlineData(RaidLevel.Raid60, 12, 0, 3, 2, 2, 3)] // per group of 4
    public void Stripe_geometry_follows_the_level(RaidLevel level, int disks, int spares, int groups, int data, int redundancy, int stripeGroups)
    {
        var s = RaidCalculator.Stripe(Calc(level, disks, spares: spares, groups: groups), 64)!;
        Assert.Equal((data, redundancy, stripeGroups), (s.DataStrips, s.RedundancyStrips, s.Groups));
        Assert.Equal(65_536L, s.StripBytes);
        Assert.Equal(data * 65_536L, s.DataStripeBytes);
        Assert.Equal(redundancy * 65_536L, s.RedundancyStripeBytes);
        Assert.Equal((data + redundancy) * 65_536L, s.PhysicalStripeBytes);
        Assert.Equal(s.DataStripeBytes * stripeGroups, s.ArrayDataStripeBytes);
        Assert.Equal(s.PhysicalStripeBytes * stripeGroups, s.ArrayPhysicalStripeBytes);
    }

    [Fact]
    public void Striping_does_not_apply_to_raid_1_and_jbod()
    {
        Assert.Null(RaidCalculator.Stripe(Calc(RaidLevel.Raid1, 2), 64));
        Assert.Null(RaidCalculator.Stripe(Calc(RaidLevel.Jbod, 5), 64));
    }

    [Fact]
    public void Strip_size_never_changes_capacity_and_is_bounded()
    {
        var r = Calc(RaidLevel.Raid60, 16, groups: 2);
        var usable = r.UsableBytes;
        foreach (var kib in new[] { 4, 64, 100, 2048 })
        {
            var s = RaidCalculator.Stripe(r, kib)!;
            Assert.Equal(kib * 1024L * 6, s.DataStripeBytes); // 8 per group, 2 parity
            Assert.Equal(usable, r.UsableBytes);
        }

        Assert.Null(RaidCalculator.ValidateStrip(4));
        Assert.Null(RaidCalculator.ValidateStrip(2048));
        Assert.NotNull(RaidCalculator.ValidateStrip(3));
        Assert.NotNull(RaidCalculator.ValidateStrip(2049));
        Assert.Throws<ArgumentOutOfRangeException>(() => RaidCalculator.Stripe(r, 1));
        Assert.Equal([4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048], RaidCalculator.StripPresetsKiB);
    }

    [Fact]
    public void Each_stripe_tags_its_parity_and_mirror_cells()
    {
        var r6 = RaidCalculator.Layout(Calc(RaidLevel.Raid6, 6));
        for (var s = 0; s < r6[0].Cells.Count; s++)
        {
            Assert.Equal(1, r6.Count(d => d.Tags[s] == "P"));
            Assert.Equal(1, r6.Count(d => d.Tags[s] == "Q"));
            Assert.All(r6.Where(d => d.Tags[s] != ""), d => Assert.Equal(RaidCell.Redundancy, d.Cells[s]));
        }

        Assert.DoesNotContain(RaidCalculator.Layout(Calc(RaidLevel.Raid5, 5)).SelectMany(d => d.Tags), t => t == "Q");
        Assert.All(RaidCalculator.Layout(Calc(RaidLevel.Raid10, 4)).Where(d => d.Number % 2 == 0), d => Assert.All(d.Tags, t => Assert.Equal("M", t)));
    }
}