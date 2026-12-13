using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using IPMaster.Core.Tools;
using IPMaster.Desktop.ViewModels;

namespace IPMaster.Desktop.Views;

/// <summary>
/// Tools → Calculators → RAID Calculator (D-136): RAID level (segmented buttons), disks (field and slider), disk capacity
/// (field, unit, quick sizes), hot spares and RAID 50/60 groups in one card; usable capacity as the focal result; a summary;
/// the disk picture (stripe cells per disk, mirror pairs, groups, spares) with a proportional capacity bar; and collapsed
/// comparison and technical sections. Laid out like the Download Calculator; everything recalculates live.
/// </summary>
internal sealed class RaidCalculatorWindow : Window
{
    /// <summary>Above this many disks each disk is drawn as one block (parity is then stated in words, not drawn).</summary>
    internal const int DetailedDiskLimit = 64;

    private static readonly (RaidCell Cell, string Key, string Label)[] Legend =
    [
        (RaidCell.Data, Styling.Theme.Keys.Series1, "Usable data"),
        (RaidCell.Redundancy, Styling.Theme.Keys.Series2, "Parity or mirror copy"),
        (RaidCell.Spare, Styling.Theme.Keys.Series4, "Hot spare"),
    ];

    private readonly RaidCalculatorViewModel _vm;

    public RaidCalculatorWindow(RaidCalculatorViewModel vm)
    {
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        Title = "RAID Calculator";
        Width = 760;
        Height = 820;
        MinWidth = Styling.Theme.ToolMinWidth;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        // --- inputs ---
        var levels = RaidCalculator.Levels.Select(l =>
        {
            var b = new ToggleButton { Content = l.Name, Padding = new Thickness(10, 3), Tag = l.Level };
            AutomationProperties.SetName(b, l.Name);
            ToolTip.SetTip(b, l.Description);
            b.Click += (_, _) =>
            {
                vm.Level = l.Level;
                b.IsChecked = true; // a click on the selected level keeps it selected
            };
            return b;
        }).ToList();
        var description = Bound(new TextBlock { Classes = { "hint" }, TextWrapping = TextWrapping.Wrap }, nameof(vm.Description));

        var disks = Number("Number of disks", nameof(vm.DisksText), 80);
        disks.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(disks, $"All physical disks, hot spares included (1 to {RaidCalculator.MaxDisks}).");
        var slider = new Slider
        {
            Minimum = RaidCalculatorViewModel.SliderMinimum, Maximum = RaidCalculatorViewModel.SliderMaximum, SmallChange = 1, LargeChange = 4,
            TickFrequency = 1, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center,
        };
        slider.Bind(RangeBase.ValueProperty, new ReflectionBinding(nameof(vm.DiskPosition)) { Source = vm, Mode = BindingMode.TwoWay });
        AutomationProperties.SetName(slider, $"Number of disks, {RaidCalculatorViewModel.SliderMinimum} to {RaidCalculatorViewModel.SliderMaximum}");
        ToolTip.SetTip(slider, $"Drag or use the arrow keys. Type up to {RaidCalculator.MaxDisks} disks in the field.");

        var capacity = Number("Disk capacity", nameof(vm.CapacityText));
        ToolTip.SetTip(capacity, $"The capacity of each disk; every disk is the same size. Decimals are allowed (1{System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator}92).");
        var unit = ToolKit.Combo("Disk capacity unit", RaidCalculatorViewModel.CapacityUnits, 1, 100);
        unit.Bind(SelectingItemsControl.SelectedItemProperty, new ReflectionBinding(nameof(vm.CapacityUnit)) { Source = vm, Mode = BindingMode.TwoWay });
        ToolTip.SetTip(unit, "GB and TB are decimal (10^9, 10^12 bytes), as on disk labels; GiB and TiB are binary (2^30, 2^40 bytes).");
        var presets = RaidCalculatorViewModel.QuickCapacities.Select(p =>
        {
            var b = new ToggleButton { Content = p, Padding = new Thickness(8, 3) };
            AutomationProperties.SetName(b, "Set disk capacity to " + p);
            b.Click += (_, _) =>
            {
                vm.ApplyPreset(p);
                b.IsChecked = vm.ActivePreset == p;
            };
            return b;
        }).ToList();

        var spares = Number("Hot spares", nameof(vm.SparesText), 80);
        ToolTip.SetTip(spares, "Disks kept idle to rebuild onto after a failure; they are not part of the array's capacity.");
        var groups = Number("RAID groups", nameof(vm.GroupsText), 80);
        ToolTip.SetTip(groups, "RAID 50 and 60 stripe across equal groups of RAID 5 or RAID 6 disks.");
        var groupsPanel = new StackPanel { Spacing = Styling.Theme.TightGap, Children = { TransferCalculatorWindow.Heading("RAID GROUPS", groups), groups } };
        groupsPanel.Bind(IsVisibleProperty, new ReflectionBinding(nameof(vm.ShowGroups)) { Source = vm });
        var counts = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 24,
            Children = { new StackPanel { Spacing = Styling.Theme.TightGap, Children = { TransferCalculatorWindow.Heading("HOT SPARES", spares), spares } }, groupsPanel },
        };

        var diskRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = Styling.Theme.ControlGap * 2 };
        Grid.SetColumn(slider, 1);
        diskRow.Children.Add(disks);
        diskRow.Children.Add(slider);

        var card = TransferCalculatorWindow.Card(new StackPanel
        {
            Spacing = Styling.Theme.TightGap,
            Children =
            {
                TransferCalculatorWindow.Heading("RAID LEVEL", levels[0]), Ui.Row([.. levels]), description,
                TransferCalculatorWindow.Spacer(), TransferCalculatorWindow.Heading("NUMBER OF DISKS", disks), diskRow,
                TransferCalculatorWindow.Spacer(), TransferCalculatorWindow.Heading("DISK CAPACITY", capacity), TransferCalculatorWindow.Field(capacity, unit), Ui.Row([.. presets]),
                TransferCalculatorWindow.Spacer(), counts,
            },
        });

        // --- result ---
        var usable = Bound(new SelectableTextBlock { Classes = { "result" }, HorizontalAlignment = HorizontalAlignment.Center }, nameof(vm.Usable));
        AutomationProperties.SetName(usable, "Usable capacity");
        AutomationProperties.SetLiveSetting(usable, AutomationLiveSetting.Polite);
        var output = new StackPanel
        {
            Spacing = 2, Margin = new Thickness(0, Styling.Theme.SectionGap * 2, 0, Styling.Theme.SectionGap),
            Children =
            {
                new TextBlock { Text = "Usable capacity", Classes = { "label" }, FontSize = Styling.Theme.TypeScale.Caption, HorizontalAlignment = HorizontalAlignment.Center },
                usable,
                Bound(new TextBlock { Classes = { "label" }, HorizontalAlignment = HorizontalAlignment.Center }, nameof(vm.UsableBinary)),
                Centered(Bound(new TextBlock { Classes = { "warning" } }, nameof(vm.Warning))),
                Centered(Bound(new TextBlock { Classes = { "error" } }, nameof(vm.Error))),
                Centered(new TextBlock { Text = "RAID is not a backup.", Classes = { "hint" } }),
            },
        };

        // --- summary ---
        var tolerance = Value(nameof(vm.FaultTolerance));
        tolerance.TextWrapping = TextWrapping.Wrap;
        tolerance.TextTrimming = TextTrimming.None;
        var summary = TransferCalculatorWindow.Rows(("Raw capacity", Value(nameof(vm.Raw))), ("Usable capacity", Value(nameof(vm.UsableRow))),
            ("Redundancy overhead", Value(nameof(vm.Redundancy))), ("Hot spare capacity", Value(nameof(vm.Spare))), ("Storage efficiency", Value(nameof(vm.Efficiency))),
            ("Active disks", Value(nameof(vm.ActiveDisks))), ("Fault tolerance", tolerance));

        // --- disk picture ---
        var bar = new Grid { Height = 12, ClipToBounds = true };
        var barFrame = new Border { CornerRadius = new CornerRadius(3), ClipToBounds = true, Child = bar, Margin = new Thickness(0, 2, 0, 0) };
        var legend = Ui.Row([.. Legend.Select(l => (Control)new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 12, 0),
            Children = { Swatch(l.Key, 10, 10), new TextBlock { Text = l.Label, Classes = { "label" }, VerticalAlignment = VerticalAlignment.Center } },
        })]);
        var disksPanel = new StackPanel { Spacing = Styling.Theme.ControlGap };
        var parityNote = new TextBlock { Classes = { "hint" }, TextWrapping = TextWrapping.Wrap };
        var picture = TransferCalculatorWindow.Card(new StackPanel
        {
            Spacing = Styling.Theme.ControlGap,
            Children = { new TextBlock { Text = "Disk layout", Classes = { "section" } }, barFrame, legend, disksPanel, parityNote },
        });

        // --- comparison and technical details ---
        var compareGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto,*"), ColumnSpacing = 14, RowSpacing = 2 };
        var compare = new Expander
        {
            Header = "Compare RAID levels", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0),
            Content = new StackPanel
            {
                Spacing = Styling.Theme.ControlGap,
                Children =
                {
                    compareGrid,
                    new TextBlock
                    {
                        Text = "The same disks, capacity and hot spares for every level. \"Up to\" counts only failures spread over different mirror pairs or groups; "
                               + "the guaranteed number is what any combination of failures can reach.",
                        Classes = { "hint" }, TextWrapping = TextWrapping.Wrap,
                    },
                },
            },
        };
        AutomationProperties.SetName(compare, "Compare RAID levels");
        var formula = Value(nameof(vm.Formula));
        formula.TextWrapping = TextWrapping.Wrap;
        formula.TextTrimming = TextTrimming.None;
        var details = new Expander
        {
            Header = "Technical details", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0),
            Content = new StackPanel
            {
                Spacing = Styling.Theme.TightGap,
                Children =
                {
                    TransferCalculatorWindow.Rows(("Disk capacity", Value(nameof(vm.DiskBytes)))),
                    new TextBlock { Text = "Formula", Classes = { "label" }, Margin = new Thickness(0, 4, 0, 0) }, formula,
                    new TextBlock { Text = RaidCalculatorViewModel.UnitsNote, Classes = { "hint" }, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) },
                    new TextBlock { Text = RaidCalculatorViewModel.Assumptions, Classes = { "hint" }, TextWrapping = TextWrapping.Wrap },
                },
            },
        };
        AutomationProperties.SetName(details, "Technical details");

        // --- actions ---
        var reset = Ui.Button("Reset", () =>
        {
            vm.Reset();
            return Task.CompletedTask;
        });
        ToolTip.SetTip(reset, "RAID 6, 12 disks of 8 TB, no hot spares");
        var copy = ToolKit.CopyButton(this, vm.CopyText, "Copy results");
        ToolTip.SetTip(copy, "Copy the configuration and the results as text");
        var buttons = new DockPanel { LastChildFill = false, Margin = new Thickness(0, Styling.Theme.SectionGap, 0, 0) };
        DockPanel.SetDock(reset, Dock.Left);
        DockPanel.SetDock(copy, Dock.Right);
        buttons.Children.Add(reset);
        buttons.Children.Add(copy);

        var body = new StackPanel { Children = { card, output, TransferCalculatorWindow.Card(summary), Gap(), picture, compare, details } };
        var page = new DockPanel { Margin = Styling.Theme.Page };
        DockPanel.SetDock(buttons, Dock.Bottom);
        page.Children.Add(buttons);
        page.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0, 0, 4, 0) });
        Content = page;

        void Refresh()
        {
            foreach (var b in levels) b.IsChecked = (RaidLevel)b.Tag! == vm.Level;
            foreach (var b in presets) b.IsChecked = (string)b.Content! == vm.ActivePreset;
            copy.IsEnabled = vm.Result is not null;
            DrawBar(bar, vm.Result);
            DrawDisks(disksPanel, parityNote, vm.Result);
            DrawComparison(compareGrid, vm.Comparison);
        }

        void OnRecalculated(object? s, EventArgs e) => Refresh();
        vm.Recalculated += OnRecalculated;
        Closed += (_, _) => vm.Recalculated -= OnRecalculated;
        Refresh();
        Opened += (_, _) => disks.Focus();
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

        static string P(Rational part, Rational whole) => (part / whole * Rational.FromInteger(100)).ToFixed(1, System.Globalization.CultureInfo.CurrentCulture, group: false);
        var text = $"Capacity distribution: {P(r.UsableBytes, r.RawBytes)} % usable, {P(r.RedundancyBytes, r.RawBytes)} % redundancy, {P(r.SpareBytes, r.RawBytes)} % hot spare";
        AutomationProperties.SetName(bar, text);
        ToolTip.SetTip(bar, text);
    }

    /// <summary>The disks: grouped (RAID 50/60), paired (RAID 1/10) or in one row; hot spares in their own group.</summary>
    private static void DrawDisks(StackPanel panel, TextBlock note, RaidResult? r)
    {
        panel.Children.Clear();
        if (r is null)
        {
            note.Text = "Enter a valid configuration to see the disk layout.";
            return;
        }

        var info = RaidCalculator.Info(r.Level);
        var layout = RaidCalculator.Layout(r);
        var detailed = r.Disks <= DetailedDiskLimit;
        var active = layout.Where(d => !d.Spare).ToList();
        if (info.Grouped)
        {
            foreach (var group in active.GroupBy(d => d.Group)) panel.Children.Add(Section($"Group {group.Key + 1} ({info.Name[..^1]})", Wrap(group.Select(d => Glyph(d, info, detailed)))));
        }
        else if (info.Mirrored)
        {
            panel.Children.Add(Wrap(active.GroupBy(d => d.Pair).Select(p => (Control)Outline(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 3, Children = { Glyph(p.First(), info, detailed), Glyph(p.Last(), info, detailed) },
            }, $"Mirror pair {p.Key + 1}"))));
        }
        else
        {
            panel.Children.Add(Wrap(active.Select(d => Glyph(d, info, detailed))));
        }

        if (r.HotSpares > 0) panel.Children.Add(Section("Hot spares", Wrap(layout.Where(d => d.Spare).Select(d => Glyph(d, info, detailed)))));
        note.Text = info.ParityPerGroup > 0
            ? (detailed ? "Each row is a stripe: parity rotates across every disk, so no disk is a dedicated parity disk (simplified)." : "Parity is distributed across every active disk; it is not drawn at this array size.")
            : info.Mirrored ? "Both disks of a pair hold the same data; the second is shown as the copy." : "";
        note.IsVisible = note.Text.Length > 0;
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
            var height = Math.Max(2, 44.0 / d.Cells.Count - 1);
            foreach (var c in d.Cells) cells.Children.Add(Swatch(Key(c), double.NaN, height));
        }
        else
        {
            cells.Children.Add(Swatch(Key(d.Cells.GroupBy(c => c).OrderByDescending(g => g.Count()).First().Key), double.NaN, 18));
        }

        var body = new Border { Width = detailed ? 28 : 14, Padding = new Thickness(2), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Child = cells };
        body.Bind(Border.BorderBrushProperty, body.GetResourceObservable(Styling.Theme.Keys.Border));
        var role = d.Spare ? "hot spare" : info.ParityPerGroup > 0 ? "data and parity" : info.Mirrored ? (d.Cells[0] == RaidCell.Redundancy ? "mirror copy" : "data") : "data";
        var glyph = new StackPanel
        {
            Spacing = 2,
            Children = { body, new TextBlock { Text = d.Number.ToString(System.Globalization.CultureInfo.CurrentCulture), Classes = { "label" }, FontSize = Styling.Theme.TypeScale.Caption, HorizontalAlignment = HorizontalAlignment.Center } },
        };
        ToolTip.SetTip(glyph, $"Disk {d.Number}: {role}");
        AutomationProperties.SetName(glyph, $"Disk {d.Number}: {role}");
        return glyph;
    }

    private static string Key(RaidCell c) => Legend.First(l => l.Cell == c).Key;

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

    private static Border Outline(Control child, string name)
    {
        var b = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(3), Child = child };
        b.Bind(Border.BorderBrushProperty, b.GetResourceObservable(Styling.Theme.Keys.Border));
        ToolTip.SetTip(b, name);
        AutomationProperties.SetName(b, name);
        return b;
    }

    private static Control Section(string title, Control content) => new StackPanel
    {
        Spacing = 3, Children = { new TextBlock { Text = title, Classes = { "label" }, FontSize = Styling.Theme.TypeScale.Caption }, content },
    };

    private static Control Gap() => new Border { Height = Styling.Theme.SectionGap };

    private static TextBlock Centered(TextBlock t)
    {
        t.HorizontalAlignment = HorizontalAlignment.Center;
        t.TextAlignment = TextAlignment.Center;
        t.TextWrapping = TextWrapping.Wrap;
        return t;
    }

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
        text.Bind(IsVisibleProperty, new ReflectionBinding(path) { Source = _vm, Converter = Avalonia.Data.Converters.StringConverters.IsNotNullOrEmpty });
        return text;
    }

    private TextBox Number(string name, string path, double width = double.NaN)
    {
        var t = ToolKit.Text(name, width: width);
        t.Bind(TextBox.TextProperty, new ReflectionBinding(path) { Source = _vm, Mode = BindingMode.TwoWay });
        return t;
    }
}
