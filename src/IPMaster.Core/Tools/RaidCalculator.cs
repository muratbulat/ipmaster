namespace IPMaster.Core.Tools;

public enum RaidLevel
{
    Raid0,
    Raid1,
    Raid5,
    Raid6,
    Raid10,
    Raid50,
    Raid60,
    Jbod,
}

/// <summary>What a cell of the disk picture holds.</summary>
public enum RaidCell
{
    Data,
    Redundancy,
    Spare,
}

/// <param name="ParityPerGroup">Disks' worth of parity per group (RAID 5/50: 1, RAID 6/60: 2), 0 otherwise.</param>
public sealed record RaidLevelInfo(RaidLevel Level, string Name, string Description, int MinimumPerGroup, int ParityPerGroup, bool Mirrored, bool Grouped)
{
    public bool Redundant => ParityPerGroup > 0 || Mirrored;
}

/// <summary>A valid configuration's capacities in bytes (exact) and its fault tolerance.</summary>
/// <param name="GuaranteedFailures">Failed disks the array always survives, whichever they are.</param>
/// <param name="MaxFailures">Failed disks it can survive at best, only when they fall in different mirror pairs or groups.</param>
public sealed record RaidResult(
    RaidLevel Level,
    int Disks,
    int HotSpares,
    int Groups,
    int ActiveDisks,
    Rational DiskBytes,
    Rational RawBytes,
    Rational UsableBytes,
    Rational RedundancyBytes,
    Rational SpareBytes,
    int GuaranteedFailures,
    int MaxFailures)
{
    /// <summary>Usable ÷ raw, where raw includes the hot spares.</summary>
    public Rational Efficiency => UsableBytes / RawBytes;

    public int DisksPerGroup => ActiveDisks / Groups;

    /// <summary>"Any 2 disks"; "1 disk guaranteed; up to 6 only if …": never implies surviving arbitrary multiple failures.</summary>
    public string FaultTolerance => Level switch
    {
        RaidLevel.Raid0 => "None: any failed disk loses the array",
        RaidLevel.Jbod => "None: a failed disk loses its data and usually the volume",
        RaidLevel.Raid1 or RaidLevel.Raid5 => "1 disk",
        RaidLevel.Raid6 => "Any 2 disks",
        RaidLevel.Raid10 => $"1 disk guaranteed; up to {MaxFailures} only if each failed disk is in a different mirror pair",
        RaidLevel.Raid50 => $"1 disk guaranteed; up to {MaxFailures} only if each failed disk is in a different group",
        _ => $"Any 2 disks guaranteed; up to {MaxFailures} only if no group loses more than 2",
    };

    /// <summary>The comparison table's form: "None", "1 disk", "Any 2 disks", "1 guaranteed, up to 6 if spread".</summary>
    public string FaultToleranceShort => GuaranteedFailures == 0 ? "None"
        : MaxFailures == GuaranteedFailures ? (GuaranteedFailures == 1 ? "1 disk" : $"Any {GuaranteedFailures} disks")
        : $"{GuaranteedFailures} guaranteed, up to {MaxFailures} if spread";
}

/// <summary>One physical disk of the picture: its number (1-based), group (0-based), mirror pair (RAID 1/10) and stripe cells.</summary>
public sealed record RaidDisk(int Number, bool Spare, int Group, int Pair, IReadOnlyList<RaidCell> Cells);

/// <summary>
/// RAID capacity for equal-sized disks (conventional layouts, no vendor extensions): pure and exact (<see cref="Rational"/>
/// bytes, never floating point). Hot spares count in raw capacity but not in the array. Theoretical capacity before
/// filesystem, metadata and controller overhead. Nothing here touches a disk.
/// </summary>
public static class RaidCalculator
{
    public const int MaxDisks = 512;

    public const int DefaultGroups = 2;

    /// <summary>Stripes drawn per disk for parity levels, at most (wider groups rotate parity in proportion).</summary>
    public const int MaxStripes = 16;

    public static readonly IReadOnlyList<RaidLevelInfo> Levels =
    [
        new(RaidLevel.Raid0, "RAID 0", "Striping without redundancy: the full capacity, no protection.", 2, 0, false, false),
        new(RaidLevel.Raid1, "RAID 1", "Mirroring: two disks hold the same data.", 2, 0, true, false),
        new(RaidLevel.Raid5, "RAID 5", "Striping with distributed parity: one disk's capacity holds parity, spread over all disks.", 3, 1, false, false),
        new(RaidLevel.Raid6, "RAID 6", "Striping with double distributed parity: two disks' capacity holds parity, spread over all disks.", 4, 2, false, false),
        new(RaidLevel.Raid10, "RAID 10", "A stripe across mirror pairs: half the capacity.", 4, 0, true, false),
        new(RaidLevel.Raid50, "RAID 50", "A stripe across RAID 5 groups: one disk's capacity per group holds parity.", 3, 1, false, true),
        new(RaidLevel.Raid60, "RAID 60", "A stripe across RAID 6 groups: two disks' capacity per group holds parity.", 4, 2, false, true),
        new(RaidLevel.Jbod, "JBOD", "Disks concatenated into one volume, without redundancy.", 1, 0, false, false),
    ];

    public static RaidLevelInfo Info(RaidLevel level) => Levels.First(l => l.Level == level);

    /// <summary>Checks the configuration and calculates it; <paramref name="error"/> says what to change when it is invalid.</summary>
    /// <param name="groups">Used by RAID 50 and 60 only.</param>
    public static bool TryCalculate(RaidLevel level, int disks, Rational diskBytes, int hotSpares, int groups, out RaidResult? result, out string error)
    {
        result = null;
        error = Validate(level, disks, diskBytes, hotSpares, groups) ?? "";
        if (error.Length > 0) return false;

        var info = Info(level);
        var active = disks - hotSpares;
        var g = info.Grouped ? groups : 1;
        var dataDisks = info.Mirrored ? active / 2 : active - (info.ParityPerGroup * g);
        var (guaranteed, max) = level switch
        {
            RaidLevel.Raid1 or RaidLevel.Raid5 => (1, 1),
            RaidLevel.Raid6 => (2, 2),
            RaidLevel.Raid10 => (1, active / 2),
            RaidLevel.Raid50 => (1, g),
            RaidLevel.Raid60 => (2, 2 * g),
            _ => (0, 0),
        };
        var raw = diskBytes * Rational.FromInteger(disks);
        var activeBytes = diskBytes * Rational.FromInteger(active);
        var usable = diskBytes * Rational.FromInteger(dataDisks);
        result = new RaidResult(level, disks, hotSpares, g, active, diskBytes, raw, usable, activeBytes - usable,
            diskBytes * Rational.FromInteger(hotSpares), guaranteed, max);
        return true;
    }

    /// <summary>Null when valid, otherwise one sentence naming the input to change.</summary>
    public static string? Validate(RaidLevel level, int disks, Rational diskBytes, int hotSpares, int groups)
    {
        var info = Info(level);
        if (disks < 1 || disks > MaxDisks) return $"Number of disks: enter 1 to {MaxDisks}.";
        if (diskBytes.Sign <= 0) return "Disk capacity: must be more than zero.";
        if (diskBytes < Rational.One) return "Disk capacity: must be at least 1 byte.";
        if (hotSpares < 0) return "Hot spares: cannot be negative.";
        if (hotSpares > 0 && !info.Redundant) return $"Hot spares: {info.Name} has no redundancy to rebuild onto a spare.";
        var active = disks - hotSpares;
        if (active < 1) return "Hot spares: leave at least one active disk.";
        if (level == RaidLevel.Raid1 && active != 2) return $"RAID 1: needs exactly 2 active disks ({Active(active)}). Use RAID 10 for more.";
        if (info.Grouped)
        {
            if (groups < 2) return $"{info.Name}: needs at least 2 groups.";
            var minimum = info.MinimumPerGroup * groups;
            if (active < minimum) return $"{info.Name}: {groups} groups need at least {minimum} active disks ({Active(active)}).";
            if (active % groups != 0) return $"{info.Name}: {active} active disks cannot form {groups} equal groups.";
            return null;
        }

        if (active < info.MinimumPerGroup) return $"{info.Name}: needs at least {info.MinimumPerGroup} active disks ({Active(active)}).";
        if (level == RaidLevel.Raid10 && active % 2 != 0) return $"RAID 10: needs an even number of active disks ({Active(active)}).";
        return null;

        static string Active(int n) => n == 1 ? "1 active" : $"{n} active";
    }

    /// <summary>
    /// The disk picture, deterministic: active disks first (grouped, numbered from 1), then the spares. RAID 5/6 rotate
    /// parity across every disk of a group, one stripe per row (left-symmetric style, simplified); RAID 1/10 show the
    /// second disk of each pair as the mirror copy; RAID 0 and JBOD hold data only.
    /// </summary>
    public static IReadOnlyList<RaidDisk> Layout(RaidResult r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var info = Info(r.Level);
        var perGroup = r.DisksPerGroup;
        var stripes = info.ParityPerGroup > 0 ? Math.Min(perGroup, MaxStripes) : 4;
        var disks = new List<RaidDisk>(r.Disks);
        for (var i = 0; i < r.ActiveDisks; i++)
        {
            var group = i / perGroup;
            var k = i % perGroup;
            var cells = new RaidCell[stripes];
            for (var s = 0; s < stripes; s++)
            {
                // the disk holding stripe s's parity: rotates right to left, spread evenly when there are fewer rows than disks
                var p = perGroup - 1 - (int)((long)s * perGroup / stripes);
                var parity = info.ParityPerGroup > 0 && (k == p || (info.ParityPerGroup == 2 && k == (p - 1 + perGroup) % perGroup));
                cells[s] = parity || (info.Mirrored && k % 2 == 1) ? RaidCell.Redundancy : RaidCell.Data;
            }

            disks.Add(new RaidDisk(i + 1, false, group, info.Mirrored ? k / 2 : -1, cells));
        }

        for (var i = 0; i < r.HotSpares; i++)
        {
            disks.Add(new RaidDisk(r.ActiveDisks + i + 1, true, -1, -1, Enumerable.Repeat(RaidCell.Spare, stripes).ToArray()));
        }

        return disks;
    }
}
