using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Tools → Calculators → RAID Calculator (D-136, compact two-column layout D-145): configuration on the left (level, disks, disk
/// capacity, hot spares, RAID 50/60 groups and strip size, with arrow buttons on the counts), results on the right (usable
/// capacity, capacity bar, summary, stripe geometry, disk layout, comparison and technical details). Explanations are tooltips;
/// the main view shows only actionable errors. Narrow windows stack the two columns. Everything recalculates live.
/// </summary>
internal sealed class RaidCalculatorWindow : Window
{
    /// <summary>Above this many disks each disk is drawn as one block (parity is then stated in words, not drawn).</summary>
    internal const int DetailedDiskLimit = 64;

    /// <summary>Below this width the configuration sits above the results.</summary>
    internal const double TwoColumnWidth = 900;

    private static readonly (RaidCell Cell, string Key, string Label)[] Legend =
    [
        (RaidCell.Data, Styling.Theme.Keys.Series1, "Data"),
        (RaidCell.Redundancy, Styling.Theme.Keys.Series2, "Parity or mirror copy"),
        (RaidCell.Spare, Styling.Theme.Keys.Series4, "Hot spare"),
    ];

    /// <summary>The second parity of RAID 6 and 60 (Q), drawn apart from the first (P).</summary>
    private const string SecondParityKey = Styling.Theme.Keys.Series3;

    private readonly RaidCalculatorViewModel _vm;
    private readonly Control _config;
    private readonly Control _results;
    private readonly ContentControl _host = new();
    private bool? _narrow;

    public RaidCalculatorWindow(RaidCalculatorViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        Title = "RAID Calculator";
        Width = 1040;
        Height = 760;
        MinWidth = Styling.Theme.ToolMinWidth;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        // --- configuration ---
        var levels = RaidCalculator.Levels.Select(l =>
        {
            var b = new ToggleButton { Content = l.Name, Padding = new Thickness(8, 3), Tag = l.Level };
            AutomationProperties.SetName(b, l.Name);
            AutomationProperties.SetHelpText(b, l.Description);
            ToolTip.SetTip(b, l.Description);
            b.Click += (_, _) =>
            {
                vm.Level = l.Level;
                b.IsChecked = true; // a click on the selected level keeps it selected
            };
            return b;
        }).ToList();
        var levelRow = new WrapPanel { ItemSpacing = Styling.Theme.TightGap, LineSpacing = Styling.Theme.TightGap };
        levelRow.Children.AddRange(levels);

        Disks = Count("Number of disks", nameof(vm.DisksText), 1, $"All physical disks, hot spares included (1 to {RaidCalculator.MaxDisks}).");
        Spares = Count("Hot spares", nameof(vm.SparesText), 0, "Disks kept idle to rebuild onto after a failure; they are not part of the array's capacity.");
        Groups = Count("RAID groups", nameof(vm.GroupsText), 2, "RAID 50 and 60 stripe across equal groups of RAID 5 or RAID 6 disks.");
        var capacity = ToolKit.Text("Disk capacity", width: 96);
        capacity.Bind(TextBox.TextProperty, new ReflectionBinding(nameof(vm.CapacityText)) { Source = vm, Mode = BindingMode.TwoWay });
        ToolTip.SetTip(capacity, $"The capacity of each disk; every disk is the same size. Decimals are allowed (1{CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator}92).");
        var unit = ToolKit.Combo("Disk capacity unit", RaidCalculatorViewModel.CapacityUnits, 1, 84);
        unit.Bind(SelectingItemsControl.SelectedItemProperty, new ReflectionBinding(nameof(vm.CapacityUnit)) { Source = vm, Mode = BindingMode.TwoWay });
        ToolTip.SetTip(unit, RaidCalculatorViewModel.UnitsNote);
        var presets = RaidCalculatorViewModel.QuickCapacities.Select(p =>
        {
            var b = new ToggleButton { Content = p, Padding = new Thickness(6, 1), FontSize = Styling.Theme.TypeScale.Small };
            AutomationProperties.SetName(b, "Set disk capacity to " + p);
            b.Click += (_, _) =>
            {
                vm.ApplyPreset(p);
                b.IsChecked = vm.ActivePreset == p;
            };
            return b;
        }).ToList();
        var presetRow = new WrapPanel { ItemSpacing = Styling.Theme.TightGap, LineSpacing = Styling.Theme.TightGap };
        presetRow.Children.AddRange(presets);

        StripSize = ToolKit.Combo("Strip (chunk) size", [.. RaidCalculator.StripPresetsKiB.Select(k => k.ToString("N0", CultureInfo.CurrentCulture) + " KiB"), "Custom"], -1, 120);
        ToolTip.SetTip(StripSize, "Strip size (chunk size): the contiguous data written to one member disk before the next (also called stripe unit). It sets the stripe geometry, never the capacity.");
        CustomStrip = Count("Custom strip size in KiB", nameof(vm.StripText), RaidCalculator.MinStripKiB,
            $"Any whole number of KiB from {RaidCalculator.MinStripKiB} to {RaidCalculator.MaxStripKiB:N0}.");
        StripSize.SelectionChanged += (_, _) =>
        {
            var i = StripSize.SelectedIndex;
            if (i >= 0 && i < RaidCalculator.StripPresetsKiB.Count) vm.StripText = RaidCalculator.StripPresetsKiB[i].ToString(CultureInfo.CurrentCulture);
            CustomStrip.IsVisible = i == RaidCalculator.StripPresetsKiB.Count; // stays open until another size is chosen
        };

        var form = new Form();
        form.Add("Disks", Disks);
        form.Add("Disk capacity", new StackPanel { Orientation = Orientation.Horizontal, Spacing = Styling.Theme.TightGap, Children = { capacity, unit } });
        form.Full(presetRow);
        form.Add("Hot spares", Spares);
        var groupRow = form.AddPair("RAID groups", Groups);
        form.Add("Strip (chunk) size", new StackPanel { Orientation = Orientation.Horizontal, Spacing = Styling.Theme.TightGap, Children = { StripSize, CustomStrip } });
        var error = Bound(new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap }, nameof(vm.Error));
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        var stripError = Bound(new TextBlock { Classes = { "error" }, TextWrapping = TextWrapping.Wrap }, nameof(vm.StripError));

        var reset = Ui.Button("Reset", () =>
        {
            CustomStrip.IsVisible = false; // back to the preset list
            vm.Reset();
            return Task.CompletedTask;
        });
        ToolTip.SetTip(reset, "RAID 6, 12 disks of 8 TB, no hot spares, 64 KiB strips");
        var copy = ToolKit.CopyButton(this, vm.CopyText, "Copy results");
        ToolTip.SetTip(copy, "Copy the configuration and the results as text");

        _config = TransferCalculatorWindow.Card(new StackPanel
        {
            Spacing = Styling.Theme.ControlGap,
            Children = { Section("RAID level"), levelRow, Section("Configuration"), form.Grid, error, stripError, Ui.Row(reset, copy) },
        });
        _config.VerticalAlignment = VerticalAlignment.Top;

        // --- results ---
        var usable = Bound(new SelectableTextBlock { Classes = { "result" } }, nameof(vm.Usable));
        AutomationProperties.SetName(usable, "Usable capacity");
        AutomationProperties.SetLiveSetting(usable, AutomationLiveSetting.Polite);
        var headline = new StackPanel
        {
            Spacing = 0,
            Children =
            {
                new TextBlock { Text = "Usable capacity", Classes = { "label" }, FontSize = Styling.Theme.TypeScale.Caption },
                usable,
                Bound(new TextBlock { Classes = { "label" } }, nameof(vm.UsableBinary)),
            },
        };
        ToolTip.SetTip(headline, RaidCalculatorViewModel.Assumptions);

        var bar = new Grid { Height = 12, ClipToBounds = true };
        var barFrame = new Border { CornerRadius = new CornerRadius(3), ClipToBounds = true, Child = bar };
        var legend = new WrapPanel { ItemSpacing = 12, LineSpacing = Styling.Theme.TightGap };
        legend.Children.AddRange(Legend.Select(l => LegendItem(l.Key, l.Label)));
        var secondParity = LegendItem(SecondParityKey, "Second parity (RAID 6, 60)");
        legend.Children.Insert(2, secondParity);

        var tolerance = Value(nameof(vm.FaultTolerance));
        tolerance.TextWrapping = TextWrapping.Wrap;
        tolerance.TextTrimming = TextTrimming.None;
        var summary = TransferCalculatorWindow.Rows(("Raw capacity", Value(nameof(vm.Raw))), ("Redundancy overhead", Value(nameof(vm.Redundancy))),
            ("Hot spare capacity", Value(nameof(vm.Spare))), ("Storage efficiency", Value(nameof(vm.Efficiency))), ("Active disks", Value(nameof(vm.ActiveDisks))),
            ("Fault tolerance", tolerance));

        var width = Value(nameof(vm.StripeWidth));
        width.TextWrapping = TextWrapping.Wrap;
        width.TextTrimming = TextTrimming.None;
        var array = Value(nameof(vm.ArrayStripe));
        var stripeRows = TransferCalculatorWindow.Rows(("Data stripe width", width), ("Data stripe size", Value(nameof(vm.DataStripe))),
            ("Redundancy per stripe", Value(nameof(vm.RedundancyStripe))), ("Full stripe size", Value(nameof(vm.PhysicalStripe))), ("Whole array", array));
        foreach (var c in stripeRows.Children.Where(c => Grid.GetRow(c) == Grid.GetRow(array)).ToList())
        {
            c.Bind(IsVisibleProperty, new ReflectionBinding(nameof(vm.ArrayStripe)) { Source = vm, Converter = StringConverters.IsNotNullOrEmpty }); // RAID 50/60 only
        }
        ToolTip.SetTip(stripeRows, "Data stripe width: the strips of one stripe that hold data. Data stripe size: the data one stripe holds (data strips × strip size). "
            + "Full stripe size: every strip of the stripe, redundancy included. RAID 50 and 60 stripe within each group; the whole array spans every group.");
        var stripe = TransferCalculatorWindow.Card(new StackPanel { Spacing = Styling.Theme.TightGap, Children = { Section("Stripe"), stripeRows } });

        var disksPanel = new StackPanel { Spacing = Styling.Theme.ControlGap };
        var layoutCard = TransferCalculatorWindow.Card(new StackPanel { Spacing = Styling.Theme.ControlGap, Children = { Section("Disk layout"), legend, disksPanel } });

        var compareGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,*"), ColumnSpacing = 14, RowSpacing = 2 };
        ToolTip.SetTip(compareGrid, "The same disks, capacity and hot spares for every level. \"Up to\" counts only failures spread over different mirror pairs or groups; "
            + "the guaranteed number is what any combination of failures can reach.");
        var compare = new Expander { Header = "Compare RAID levels", HorizontalAlignment = HorizontalAlignment.Stretch, Content = compareGrid };
        AutomationProperties.SetName(compare, "Compare RAID levels");
        var formula = Value(nameof(vm.Formula));
        formula.TextWrapping = TextWrapping.Wrap;
        formula.TextTrimming = TextTrimming.None;
        var details = new Expander
        {
            Header = "Technical details", HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = TransferCalculatorWindow.Rows(("Disk capacity", Value(nameof(vm.DiskBytes))), ("Formula", formula)),
        };
        AutomationProperties.SetName(details, "Technical details");

        _results = new StackPanel
        {
            Spacing = Styling.Theme.SectionGap,
            Children = { TransferCalculatorWindow.Card(new StackPanel { Spacing = Styling.Theme.ControlGap, Children = { headline, barFrame, summary } }), stripe, layoutCard, compare, details },
        };

        // the selected level and preset: a primary-text outline on the match surface reads in both themes (Fluent's checked look barely differs in dark)
        Styles.Add(new Style(x => x.OfType<ToggleButton>().Class("selected").Template().OfType<ContentPresenter>())
        {
            Setters =
            {
                new Setter(ContentPresenter.BackgroundProperty, new DynamicResourceExtension(Styling.Theme.Keys.MatchSurface)),
                new Setter(ContentPresenter.BorderBrushProperty, new DynamicResourceExtension(Styling.Theme.Keys.TextPrimary)),
                new Setter(ContentPresenter.ForegroundProperty, new DynamicResourceExtension(Styling.Theme.Keys.TextPrimary)),
                new Setter(ContentPresenter.BorderThicknessProperty, new Thickness(2)),
            },
        });
        Content = new Border { Padding = Styling.Theme.Page, Child = _host };
        SizeChanged += (_, e) => Reflow(e.NewSize.Width);
        Reflow(Width);

        void Refresh()
        {
            foreach (var b in levels) Mark(b, (RaidLevel)b.Tag! == vm.Level);
            foreach (var b in presets) Mark(b, (string)b.Content! == vm.ActivePreset);
            foreach (var c in groupRow) c.IsVisible = vm.ShowGroups;
            secondParity.IsVisible = vm.Result is { } shown && RaidCalculator.Info(shown.Level).ParityPerGroup == 2;
            if (!CustomStrip.IsVisible)
            {
                // follows the view model (Reset, a copied value) unless the user is entering a custom size
                var strip = RaidCalculator.StripPresetsKiB.ToList().IndexOf(int.TryParse(vm.StripText?.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var k) ? k : -1);
                StripSize.SelectedIndex = strip >= 0 ? strip : RaidCalculator.StripPresetsKiB.Count;
            }
            copy.IsEnabled = vm.Result is not null;
            stripe.IsVisible = vm.Result is not null;
            DrawBar(bar, vm.Result);
            DrawDisks(disksPanel, vm.Result);
            DrawComparison(compareGrid, vm.Comparison);
        }

        void OnRecalculated(object? s, EventArgs e) => Refresh();
        vm.Recalculated += OnRecalculated;
        Closed += (_, _) => vm.Recalculated -= OnRecalculated;
        Refresh();
        Opened += (_, _) => Disks.Focus();
    }

    public NumericUpDown Disks { get; }

    public NumericUpDown Spares { get; }

    public NumericUpDown Groups { get; }

    public ComboBox StripSize { get; }

    public NumericUpDown CustomStrip { get; }

    /// <summary>The selected level or preset: checked, and outlined so it stands out in the dark theme too.</summary>
    private static void Mark(ToggleButton b, bool on)
    {
        b.IsChecked = on;
        b.Classes.Set("selected", on);
    }

    /// <summary>Whether the configuration sits above the results (a narrow window).</summary>
    public bool Stacked => _narrow == true;

    /// <summary>Two columns when there is room, configuration above results otherwise; only rebuilt when the mode changes.</summary>
    private void Reflow(double width)
    {
        var narrow = width < TwoColumnWidth;
        if (narrow == _narrow) return;
        _narrow = narrow;
        foreach (var c in new[] { _config, _results }) (c.Parent as Panel)?.Children.Remove(c);
        foreach (var c in new[] { _config, _results })
        {
            if (c.Parent is ScrollViewer s) s.Content = null;
        }

        if (narrow)
        {
            _host.Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 4, 0),
                Content = new StackPanel { Spacing = Styling.Theme.SectionGap, Children = { _config, _results } },
            };
            return;
        }

        var grid = new Grid { ColumnDefinitions = { new ColumnDefinition(400, GridUnitType.Pixel), new ColumnDefinition(1, GridUnitType.Star) }, ColumnSpacing = Styling.Theme.PageMargin };
        var left = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = _config };
        var right = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 4, 0), Content = _results };
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        _host.Content = grid;
    }

    /// <summary>
    /// A count with arrow buttons, bound to the view model's text. The box accepts any number and passes text it cannot parse
    /// as typed, so the view model's validation (range, whole number) shows instead of the box silently keeping the last value.
    /// </summary>
    private NumericUpDown Count(string name, string path, int start, string tip)
    {
        var n = ToolKit.Number(start, 0, int.MaxValue, name, 110);
        n.Bind(NumericUpDown.ValueProperty, new ReflectionBinding(path) { Source = _vm, Mode = BindingMode.TwoWay, Converter = IntText.Instance });
        var property = typeof(RaidCalculatorViewModel).GetProperty(path)!;
        n.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<TextBox>("PART_TextBox") is { } box) box.TextChanged += (_, _) => property.SetValue(_vm, box.Text ?? "");
        };
        n.ParsingNumberStyle = NumberStyles.Integer;
        n.ShowButtonSpinner = true; // D-145: the brief asks for arrow buttons here, an exception to the compact style (D-083)
        ToolTip.SetTip(n, tip);
        return n;
    }

    /// <summary>The view model keeps counts as text (its validation names the field); the boxes show them as numbers.</summary>
    private sealed class IntText : IValueConverter
    {
        public static readonly IntText Instance = new();

        // text the box cannot show as a number (typed "abc") leaves the box as typed; an empty text empties it
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            int.TryParse((value as string)?.Trim(), NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var n) ? (decimal?)n
            : string.IsNullOrWhiteSpace(value as string) ? null : BindingOperations.DoNothing;

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is decimal d ? decimal.Truncate(d).ToString(CultureInfo.CurrentCulture) : "";
    }

    /// <summary>Usable, redundancy and hot spare shares of the raw capacity, in proportion.</summary>
    private static void DrawBar(Grid bar, RaidResult? r)
    {
        bar.Children.Clear();
        bar.ColumnDefinitions.Clear();
        if (r is null)
        {
            AutomationProperties.SetName(bar, "Capacity distribution: no valid configuration");
            return;
        }

        var parts = new[] { (r.UsableBytes, Legend[0].Key), (r.RedundancyBytes, Legend[1].Key), (r.SpareBytes, Legend[2].Key) };
        foreach (var (bytes, key) in parts.Where(p => p.Item1.Sign > 0))
        {
            bar.ColumnDefinitions.Add(new ColumnDefinition((bytes / r.RawBytes).ToDouble(), GridUnitType.Star));
            var cell = Swatch(key, double.NaN, double.NaN);
            Grid.SetColumn(cell, bar.ColumnDefinitions.Count - 1);
            bar.Children.Add(cell);
        }

        static string P(Rational part, Rational whole) => (part / whole * Rational.FromInteger(100)).ToFixed(1, CultureInfo.CurrentCulture, group: false);
        var text = $"Capacity distribution: {P(r.UsableBytes, r.RawBytes)} % usable, {P(r.RedundancyBytes, r.RawBytes)} % redundancy, {P(r.SpareBytes, r.RawBytes)} % hot spare";
        AutomationProperties.SetName(bar, text);
        ToolTip.SetTip(bar, text);
    }

    /// <summary>
    /// The disks: one outlined box per RAID group (RAID 50/60, with its layout), per mirror pair (RAID 1/10) or for the whole set;
    /// hot spares in their own box. Each disk shows one cell per stripe; RAID 6/60 draws the second parity in its own colour.
    /// </summary>
    private static void DrawDisks(StackPanel panel, RaidResult? r)
    {
        panel.Children.Clear();
        if (r is null)
        {
            panel.Children.Add(new TextBlock { Text = "Enter a valid configuration to see the disk layout.", Classes = { "hint" } });
            return;
        }

        var info = RaidCalculator.Info(r.Level);
        var layout = RaidCalculator.Layout(r);
        var detailed = r.Disks <= DetailedDiskLimit;
        var active = layout.Where(d => !d.Spare).ToList();
        var parity = info.ParityPerGroup == 1 ? "1 parity" : $"{info.ParityPerGroup} parity";
        if (info.Grouped)
        {
            foreach (var group in active.GroupBy(d => d.Group))
            {
                panel.Children.Add(Boxed($"Group {group.Key + 1}: {info.Name[..^1]}, {r.DisksPerGroup} disks, {r.DisksPerGroup - info.ParityPerGroup} data + {parity} per stripe",
                    Wrap(group.Select(d => Glyph(d, info, detailed)))));
            }
        }
        else if (info.Mirrored)
        {
            panel.Children.Add(Wrap(active.GroupBy(d => d.Pair).Select(p => (Control)Boxed($"Mirror pair {p.Key + 1}",
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, Children = { Glyph(p.First(), info, detailed), Glyph(p.Last(), info, detailed) } }))));
        }
        else
        {
            var title = info.ParityPerGroup > 0 ? $"{info.Name}: {r.ActiveDisks} disks, {r.ActiveDisks - info.ParityPerGroup} data + {parity} per stripe, rotating"
                : $"{info.Name}: {r.ActiveDisks} {(r.ActiveDisks == 1 ? "disk" : "disks")}";
            panel.Children.Add(Boxed(title, Wrap(active.Select(d => Glyph(d, info, detailed)))));
        }

        if (r.HotSpares > 0) panel.Children.Add(Boxed($"Hot spares: {r.HotSpares}", Wrap(layout.Where(d => d.Spare).Select(d => Glyph(d, info, detailed)))));
        if (!detailed && info.ParityPerGroup > 0) panel.Children.Add(new TextBlock { Text = "Parity is spread over every active disk; at this array size it is not drawn.", Classes = { "hint" }, TextWrapping = TextWrapping.Wrap });
    }

    private static void DrawComparison(Grid grid, IReadOnlyList<RaidComparisonRow> rows)
    {
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        string[] headers = ["RAID level", "Usable capacity", "Efficiency", "Fault tolerance", "Configuration"];
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var c = 0; c < headers.Length; c++) Add(new TextBlock { Text = headers[c], Classes = { "label" }, FontWeight = FontWeight.SemiBold }, 0, c);
        if (rows.Count == 0)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var none = new TextBlock { Text = "Enter the number of disks, the disk capacity and the hot spares to compare.", Classes = { "hint" }, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumnSpan(none, headers.Length);
            Add(none, 1, 0);
            return;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            if (row.Selected)
            {
                var highlight = new Border { CornerRadius = new CornerRadius(3), Margin = new Thickness(-4, 0) };
                highlight.Bind(Border.BackgroundProperty, highlight.GetResourceObservable(Styling.Theme.Keys.MatchSurface));
                Grid.SetColumnSpan(highlight, headers.Length);
                Add(highlight, i + 1, 0);
            }

            string[] cells = [row.Name, row.Usable, row.Efficiency, row.FaultTolerance, row.Validity];
            for (var c = 0; c < cells.Length; c++)
            {
                var t = new TextBlock { Text = cells[c], VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0, 2) };
                if (row.Selected) t.FontWeight = FontWeight.SemiBold;
                if (c == 4)
                {
                    t.TextWrapping = TextWrapping.Wrap;
                    if (!row.Valid) t.Classes.Add("warning");
                }

                Add(t, i + 1, c);
            }
        }

        void Add(Control child, int row, int column)
        {
            Grid.SetRow(child, row);
            Grid.SetColumn(child, column);
            grid.Children.Add(child);
        }
    }

    /// <summary>A disk: a rounded case holding one cell per stripe (or one block for large arrays) and its number underneath.</summary>
    private static Control Glyph(RaidDisk d, RaidLevelInfo info, bool detailed)
    {
        var cells = new StackPanel { Spacing = 1 };
        if (detailed)
        {
            var height = Math.Max(3, (72.0 / d.Cells.Count) - 1);
            for (var i = 0; i < d.Cells.Count; i++) cells.Children.Add(Swatch(d.Tags[i] == "Q" ? SecondParityKey : Key(d.Cells[i]), double.NaN, height));
        }
        else
        {
            cells.Children.Add(Swatch(Key(d.Cells.GroupBy(c => c).OrderByDescending(g => g.Count()).First().Key), double.NaN, 18));
        }

        var body = new Border { Width = detailed ? 30 : 14, Padding = new Thickness(2), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Child = cells };
        body.Bind(Border.BorderBrushProperty, body.GetResourceObservable(Styling.Theme.Keys.Border));
        var parity = d.Tags.Count(t => t == "P");
        var second = d.Tags.Count(t => t == "Q");
        var role = d.Spare ? "hot spare"
            : info.ParityPerGroup > 0 ? $"data, parity in {parity} of {d.Cells.Count} stripes" + (second > 0 ? $", second parity in {second}" : "")
            : info.Mirrored ? (d.Cells[0] == RaidCell.Redundancy ? "mirror copy" : "data") : "data";
        var glyph = new StackPanel
        {
            Spacing = 2,
            Children = { body, new TextBlock { Text = d.Number.ToString(CultureInfo.CurrentCulture), Classes = { "label" }, FontSize = Styling.Theme.TypeScale.Caption, HorizontalAlignment = HorizontalAlignment.Center } },
        };
        ToolTip.SetTip(glyph, $"Disk {d.Number}: {role}");
        AutomationProperties.SetName(glyph, $"Disk {d.Number}: {role}");
        return glyph;
    }

    private static string Key(RaidCell c) => Legend.First(l => l.Cell == c).Key;

    private static StackPanel LegendItem(string key, string label) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 6,
        Children = { Swatch(key, 10, 10), new TextBlock { Text = label, Classes = { "label" }, FontSize = Styling.Theme.TypeScale.Caption, VerticalAlignment = VerticalAlignment.Center } },
    };

    private static Border Swatch(string key, double width, double height)
    {
        var b = new Border { Width = width, Height = height, CornerRadius = new CornerRadius(1) };
        b.Bind(Border.BackgroundProperty, b.GetResourceObservable(key));
        return b;
    }

    private static WrapPanel Wrap(IEnumerable<Control> children)
    {
        var w = new WrapPanel { ItemSpacing = 4, LineSpacing = 6 };
        w.Children.AddRange(children);
        return w;
    }

    /// <summary>A titled, outlined box (a RAID group, a mirror pair, the hot spares).</summary>
    private static Border Boxed(string title, Control content)
    {
        var b = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 4),
            Child = new StackPanel { Spacing = 3, Children = { new TextBlock { Text = title, Classes = { "label" }, FontSize = Styling.Theme.TypeScale.Caption, TextWrapping = TextWrapping.Wrap }, content } },
        };
        b.Bind(Border.BorderBrushProperty, b.GetResourceObservable(Styling.Theme.Keys.Border));
        AutomationProperties.SetName(b, title);
        return b;
    }

    private static TextBlock Section(string title) => new() { Text = title, Classes = { "section" } };

    private SelectableTextBlock Value(string path)
    {
        var t = new SelectableTextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        t.Bind(TextBlock.TextProperty, new ReflectionBinding(path) { Source = _vm });
        t.Bind(ToolTip.TipProperty, new ReflectionBinding(path) { Source = _vm });
        return t;
    }

    private T Bound<T>(T text, string path)
        where T : TextBlock
    {
        text.Bind(TextBlock.TextProperty, new ReflectionBinding(path) { Source = _vm });
        text.Bind(IsVisibleProperty, new ReflectionBinding(path) { Source = _vm, Converter = StringConverters.IsNotNullOrEmpty });
        return text;
    }
}
