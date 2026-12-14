using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using IPMaster.Core.Tools;

namespace IPMaster.Desktop.ViewModels;

/// <summary>One row of the RAID level comparison; capacities are empty for an invalid configuration (never a misleading number).</summary>
public sealed record RaidComparisonRow(RaidLevel Level, string Name, string Usable, string Efficiency, string FaultTolerance, string Validity, bool Valid, bool Selected);

/// <summary>
/// RAID Calculator: level, disks, disk capacity, hot spares, groups and strip size in; capacities, efficiency, fault tolerance,
/// the stripe geometry, the disk picture and a comparison of every level out, recalculated on every change. The arithmetic is
/// the exact <see cref="RaidCalculator"/>; nothing is read from or written to a disk. The strip size never changes capacity.
/// </summary>
public sealed partial class RaidCalculatorViewModel : ObservableObject
{
    public static readonly string[] CapacityUnits = ["GB", "TB", "GiB", "TiB"];

    public static readonly string[] QuickCapacities = ["1 TB", "2 TB", "4 TB", "8 TB", "12 TB", "16 TB", "18 TB", "20 TB", "22 TB", "24 TB"];


    public const string UnitsNote = "Decimal units: 1 GB = 10^9 bytes, 1 TB = 10^12 bytes. Binary units: 1 GiB = 2^30 bytes, 1 TiB = 2^40 bytes. "
                                    + "Disk makers use decimal units; operating systems often show binary ones, so an 8 TB disk shows as about 7.28 TiB.";

    public const string Assumptions = "Theoretical capacity of equal-sized disks in a conventional layout, before filesystem, metadata and controller "
                                      + "overhead. Hot spares count in raw capacity but hold no data until a rebuild. No speed, IOPS or rebuild time "
                                      + "is estimated: those depend on the disks, the controller and the workload.";

    private readonly CultureInfo _culture;
    private bool _batch;

    public RaidCalculatorViewModel(CultureInfo? culture = null)
    {
        _culture = culture ?? CultureInfo.CurrentCulture;
        Reset();
    }

    /// <summary>Raised after every recalculation (the view redraws the disk picture).</summary>
    public event EventHandler? Recalculated;

    [ObservableProperty] public partial RaidLevel Level { get; set; } = RaidLevel.Raid6;

    [ObservableProperty] public partial string DisksText { get; set; } = "";


    [ObservableProperty] public partial string CapacityText { get; set; } = "";

    [ObservableProperty] public partial string CapacityUnit { get; set; } = "TB";

    [ObservableProperty] public partial string SparesText { get; set; } = "";

    [ObservableProperty] public partial string GroupsText { get; set; } = "";

    [ObservableProperty] public partial bool ShowGroups { get; set; }

    /// <summary>The strip size in KiB (the block written to one disk before the next).</summary>
    [ObservableProperty] public partial string StripText { get; set; } = "";

    /// <summary>What is wrong with the strip size; the capacities stay valid (they never depend on it).</summary>
    [ObservableProperty] public partial string StripError { get; set; } = "";

    /// <summary>False for RAID 1 and JBOD (no striping) and while the configuration is invalid.</summary>
    [ObservableProperty] public partial bool StripeApplies { get; set; }

    /// <summary>"10 data + 2 parity strips", "N/A: RAID 1 mirrors whole disks", or empty.</summary>
    [ObservableProperty] public partial string StripeWidth { get; set; } = "";

    [ObservableProperty] public partial string DataStripe { get; set; } = "";

    [ObservableProperty] public partial string RedundancyStripe { get; set; } = "";

    [ObservableProperty] public partial string PhysicalStripe { get; set; } = "";

    /// <summary>RAID 50/60: the whole array's stripe across the groups ("2 groups: 1.25 MiB data, 1.5 MiB in all"); empty otherwise.</summary>
    [ObservableProperty] public partial string ArrayStripe { get; set; } = "";

    /// <summary>The usable capacity in decimal units, the focal result ("80 TB"), or "—" while the configuration is invalid.</summary>
    [ObservableProperty] public partial string Usable { get; set; } = "";

    /// <summary>The usable capacity in binary units ("72.76 TiB").</summary>
    [ObservableProperty] public partial string UsableBinary { get; set; } = "";

    [ObservableProperty] public partial string Error { get; set; } = "";

    [ObservableProperty] public partial string ActivePreset { get; set; } = "";

    [ObservableProperty] public partial string Raw { get; set; } = "";

    [ObservableProperty] public partial string UsableRow { get; set; } = "";

    [ObservableProperty] public partial string Redundancy { get; set; } = "";

    [ObservableProperty] public partial string Spare { get; set; } = "";

    [ObservableProperty] public partial string Efficiency { get; set; } = "";

    [ObservableProperty] public partial string ActiveDisks { get; set; } = "";

    [ObservableProperty] public partial string FaultTolerance { get; set; } = "";

    [ObservableProperty] public partial string Formula { get; set; } = "";

    [ObservableProperty] public partial string DiskBytes { get; set; } = "";

    /// <summary>The valid configuration's result (the disk picture and capacity bar), or null.</summary>
    [ObservableProperty] public partial RaidResult? Result { get; set; }

    [ObservableProperty] public partial IReadOnlyList<RaidComparisonRow> Comparison { get; set; } = [];

    partial void OnLevelChanged(RaidLevel value) => Recalculate();

    partial void OnDisksTextChanged(string value) => Recalculate();

    partial void OnCapacityTextChanged(string value) => Recalculate();

    partial void OnCapacityUnitChanged(string value) => Recalculate();

    partial void OnSparesTextChanged(string value) => Recalculate();

    partial void OnGroupsTextChanged(string value) => Recalculate();

    partial void OnStripTextChanged(string value) => Recalculate();

    /// <summary>RAID 6, 12 disks of 8 TB, no hot spares, 2 groups (for RAID 50/60), 64 KiB strips.</summary>
    public void Reset() => Batch(() =>
    {
        Level = RaidLevel.Raid6;
        DisksText = "12";
        CapacityText = "8";
        CapacityUnit = "TB";
        SparesText = "0";
        GroupsText = RaidCalculator.DefaultGroups.ToString(_culture);
        StripText = RaidCalculator.DefaultStripKiB.ToString(_culture);
    });

    /// <summary>"8 TB" → 8 and TB.</summary>
    public void ApplyPreset(string preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var parts = preset.Split(' ', 2);
        Batch(() =>
        {
            CapacityUnit = parts[1];
            CapacityText = parts[0];
        });
    }

    public string CopyText()
    {
        if (Result is null) return "";
        var groups = ShowGroups ? $", {Result.Groups} groups of {Result.DisksPerGroup}" : "";
        List<string> lines =
        [
            $"{RaidCalculator.Info(Level).Name}: {DisksText} × {CapacityText} {CapacityUnit}, {SparesText} hot spare(s){groups}",
            $"Usable capacity: {UsableRow}",
            $"Raw capacity: {Raw}",
            $"Redundancy overhead: {Redundancy}",
            $"Hot spare capacity: {Spare}",
            $"Storage efficiency: {Efficiency}",
            $"Active disks: {ActiveDisks}",
            $"Fault tolerance: {FaultTolerance}",
        ];
        if (StripError.Length == 0)
        {
            lines.Add($"Strip size: {int.Parse(StripText.Trim(), NumberStyles.Integer | NumberStyles.AllowThousands, _culture).ToString("N0", _culture)} KiB");
            lines.Add($"Data stripe width: {StripeWidth}");
        }

        if (StripeApplies) lines.AddRange([$"Data stripe size: {DataStripe}", $"Redundancy per stripe: {RedundancyStripe}", $"Full stripe size: {PhysicalStripe}"]);
        if (ArrayStripe.Length > 0) lines.Add($"Whole array: {ArrayStripe}");
        lines.Add("Theoretical capacity before filesystem, metadata and controller overhead.");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>"96 TB (87.31 TiB)".</summary>
    public string Both(Rational bytes) => Decimal(bytes) + " (" + Binary(bytes) + ")";

    private string Decimal(Rational bytes) => Format(bytes, UnitGroup.DecimalBytes);

    private string Binary(Rational bytes) => Format(bytes, UnitGroup.BinaryBytes);

    private string Format(Rational bytes, UnitGroup group)
    {
        var bits = bytes * Rational.FromInteger(8);
        return TransferCalculator.Format(bits, TransferCalculator.Best(bits, group), _culture, decimals: 2);
    }

    private string Percent(Rational fraction) => TransferCalculator.FormatNumber(fraction * Rational.FromInteger(100), _culture, 1) + " %";

    private bool TryInt(string? text, out int value) =>
        int.TryParse((text ?? "").Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowThousands, _culture, out value)
        || int.TryParse((text ?? "").Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    private void Batch(Action change)
    {
        _batch = true;
        try
        {
            change();
        }
        finally
        {
            _batch = false;
        }

        Recalculate();
    }

    private string? ParseInt(string field, string? text, out int value)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            value = 0;
            return $"{field}: enter a whole number.";
        }

        return TryInt(text, out value) ? null : $"{field}: '{text.Trim()}' is not a whole number.";
    }

    private void Recalculate()
    {
        if (_batch) return;
        var info = RaidCalculator.Info(Level);
        ShowGroups = info.Grouped;

        var error = ParseInt("Number of disks", DisksText, out var disks);
        var unit = DataUnits.TryGet(CapacityUnit ?? "");
        var capacity = Rational.Zero;
        if (unit is null || !CapacityUnits.Contains(unit.Symbol)) error ??= "Disk capacity: choose a unit.";
        else if (!TransferCalculator.TryParse(CapacityText, _culture, out capacity, out var e)) error ??= "Disk capacity: " + e;
        var sparesError = ParseInt("Hot spares", SparesText, out var spares);
        error ??= sparesError;
        var sharedError = error; // the inputs every level of the comparison uses
        var groupsError = ParseInt("Groups", GroupsText, out var groups);
        if (info.Grouped) error ??= groupsError;
        else if (groupsError is not null) groups = RaidCalculator.DefaultGroups;

        var diskBytes = unit is null ? Rational.Zero : capacity * unit.Factor / Rational.FromInteger(8);
        ActivePreset = unit is null ? "" : QuickCapacities.FirstOrDefault(p => p == $"{CapacityText?.Trim()} {unit.Symbol}") ?? "";
        RaidResult? result = null;
        if (error is null && !RaidCalculator.TryCalculate(Level, disks, diskBytes, spares, groups, out result, out var invalid)) error = invalid;
        Error = error ?? "";
        Result = result;
        Comparison = sharedError is null && CanCompare(disks, diskBytes, spares) ? Compare(disks, diskBytes, spares, groups) : [];

        if (result is null)
        {
            Usable = "—";
            UsableBinary = Raw = UsableRow = Redundancy = Spare = Efficiency = ActiveDisks = FaultTolerance = Formula = DiskBytes = "";
        }
        else
        {
            Usable = Decimal(result.UsableBytes);
            UsableBinary = Binary(result.UsableBytes);
            Raw = Both(result.RawBytes);
            UsableRow = Both(result.UsableBytes);
            Redundancy = Both(result.RedundancyBytes);
            Spare = Both(result.SpareBytes);
            Efficiency = Percent(result.Efficiency);
            ActiveDisks = $"{result.ActiveDisks} of {result.Disks}" + (info.Grouped ? $" ({result.Groups} groups of {result.DisksPerGroup})" : "");
            FaultTolerance = result.FaultTolerance;
            DiskBytes = TransferCalculator.FormatNumber(result.DiskBytes, _culture, 0) + " bytes";
            Formula = FormulaText(result);
        }

        ShowStripe(result, info);
        Recalculated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The stripe geometry for the strip size entered (D-145): per group for RAID 50/60, N/A where nothing is striped.</summary>
    private void ShowStripe(RaidResult? result, RaidLevelInfo info)
    {
        StripError = ParseInt("Strip size", StripText, out var kib) ?? RaidCalculator.ValidateStrip(kib) ?? "";
        var stripe = result is null || StripError.Length > 0 ? null : RaidCalculator.Stripe(result, kib);
        StripeApplies = stripe is not null;
        DataStripe = RedundancyStripe = PhysicalStripe = ArrayStripe = "";
        if (result is not null && stripe is null && StripError.Length == 0)
        {
            StripeWidth = result.Level == RaidLevel.Raid1 ? "N/A: RAID 1 mirrors whole disks, nothing is striped" : "N/A: JBOD concatenates disks, nothing is striped";
            return;
        }

        if (stripe is null)
        {
            StripeWidth = "";
            return;
        }

        var kind = info.Mirrored ? "mirror" : "parity";
        var scope = stripe.Groups > 1 ? " per group" : "";
        StripeWidth = stripe.RedundancyStrips == 0
            ? $"{stripe.DataStrips} data strips (no redundancy)"
            : $"{stripe.DataStrips} data + {stripe.RedundancyStrips} {kind} strips{scope}";
        DataStripe = Binary(Rational.FromInteger(stripe.DataStripeBytes)) + scope;
        RedundancyStripe = (stripe.RedundancyStrips == 0 ? "None" : $"{Binary(Rational.FromInteger(stripe.RedundancyStripeBytes))} ({stripe.RedundancyStrips} × {kib.ToString("N0", _culture)} KiB)") + scope;
        PhysicalStripe = Binary(Rational.FromInteger(stripe.PhysicalStripeBytes)) + scope;
        ArrayStripe = stripe.Groups > 1
            ? $"{stripe.Groups} groups: {Binary(Rational.FromInteger(stripe.ArrayDataStripeBytes))} data, {Binary(Rational.FromInteger(stripe.ArrayPhysicalStripeBytes))} physical"
            : "";
    }

    // the comparison needs only the shared inputs to be numbers; each level is then checked on its own
    private static bool CanCompare(int disks, Rational diskBytes, int spares) => disks >= 1 && disks <= RaidCalculator.MaxDisks && diskBytes.Sign > 0 && spares >= 0;

    private List<RaidComparisonRow> Compare(int disks, Rational diskBytes, int spares, int groups) =>
    [
        .. RaidCalculator.Levels.Select(l =>
        {
            var g = l.Grouped ? Math.Max(groups, 2) : 1;
            var name = l.Grouped ? $"{l.Name} ({g} groups)" : l.Name;
            return RaidCalculator.TryCalculate(l.Level, disks, diskBytes, spares, g, out var r, out var why)
                ? new RaidComparisonRow(l.Level, name, Decimal(r!.UsableBytes), Percent(r.Efficiency), r.FaultToleranceShort, "Valid", true, Selected(l, g))
                : new RaidComparisonRow(l.Level, name, "—", "—", "—", Reason(why), false, Selected(l, g));
        }),
    ];

    // highlighted only when the row is the configuration entered (not a RAID 50/60 row compared with 2 groups instead of an invalid count)
    private bool Selected(RaidLevelInfo l, int g) => l.Level == Level && (!l.Grouped || (TryInt(GroupsText, out var entered) && entered == g));

    /// <summary>"RAID 1: needs exactly 2 …" → "Needs exactly 2 …" (the row already names the level).</summary>
    private static string Reason(string error)
    {
        var s = error[(error.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
        return s.Length == 0 ? error : char.ToUpperInvariant(s[0]) + s[1..];
    }

    private string FormulaText(RaidResult r)
    {
        var info = RaidCalculator.Info(r.Level);
        var d = Decimal(r.DiskBytes);
        var usable = Decimal(r.UsableBytes);
        return r.Level switch
        {
            RaidLevel.Raid0 or RaidLevel.Jbod => $"usable = active disks × disk capacity = {r.ActiveDisks} × {d} = {usable}",
            RaidLevel.Raid1 or RaidLevel.Raid10 => $"usable = active disks ÷ 2 × disk capacity = {r.ActiveDisks} ÷ 2 × {d} = {usable}",
            RaidLevel.Raid5 or RaidLevel.Raid6 => $"usable = (active disks − {info.ParityPerGroup}) × disk capacity = ({r.ActiveDisks} − {info.ParityPerGroup}) × {d} = {usable}",
            _ => $"usable = (active disks − {info.ParityPerGroup} × groups) × disk capacity = ({r.ActiveDisks} − {info.ParityPerGroup} × {r.Groups}) × {d} = {usable}",
        };
    }
}
