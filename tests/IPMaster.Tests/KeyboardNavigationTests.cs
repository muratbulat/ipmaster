using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace IPMaster.Tests;

/// <summary>
/// IPM-A11Y-003: every enabled, visible button and input of every registered window can be reached by pressing Tab — real
/// key presses through Avalonia's input pipeline (Avalonia.Headless) — and Tab never gets stuck. Controls on tab pages that are
/// not selected are not visible here; the design-system tests open those pages.
/// </summary>
[Collection("Headless UI")]
public class KeyboardNavigationTests
{
    private static bool Focusable(Control c) =>
        c is Button or TextBox or ComboBox or NumericUpDown or CheckBox or RadioButton or Slider or ListBox or DataGrid or TabItem
        && c.Focusable && c.IsTabStop && c.IsEffectivelyEnabled && c.IsEffectivelyVisible && c.TemplatedParent is null
        && c.FindAncestorOfType<NumericUpDown>() is null;

    private static IInputElement? Focused(Window w) => w.FocusManager?.GetFocusedElement();

    internal static string Describe(IInputElement? e) => e is not Control c ? "(none)" : string.Join(" < ", c.GetSelfAndVisualAncestors().OfType<Control>().Take(5).Select(a => a.GetType().Name + (a.Name is { Length: > 0 } n ? "#" + n : "")));

    private static string Label(Control c) => c.GetType().Name + (c.Name is { Length: > 0 } n ? $" '{n}'" : c is ContentControl { Content: string s } ? $" '{s}'" : c is TabItem { Header: string h } ? $" '{h}'" : "");

    /// <summary>
    /// Presses Tab (or Shift+Tab) until focus is back where the cycle started. Returns the expected controls in the order they
    /// were reached, and whether focus got stuck (a trap). A control's own parts (the text box in a number box) count for it.
    /// </summary>
    private static (List<Control> Order, bool Stuck) Cycle(Window w, HashSet<Control> expected, RawInputModifiers modifiers)
    {
        var order = new List<Control>();
        IInputElement? first = null;
        var stuck = 0;
        for (var i = 0; i < 1000; i++)
        {
            var before = Focused(w);
            w.KeyPressQwerty(PhysicalKey.Tab, modifiers);
            UiDesignSystemTests.Dispatch();
            if (Focused(w) is not { } f) continue;
            stuck = ReferenceEquals(f, before) ? stuck + 1 : 0;
            if (stuck > 3) return (order, true);
            if (first is null) first = f;
            else if (ReferenceEquals(f, first)) break;
            if ((f as Control)?.GetSelfAndVisualAncestors().OfType<Control>().FirstOrDefault(expected.Contains) is { } owner && !order.Contains(owner)) order.Add(owner);
        }

        return (order, false);
    }

    private static Window Open(string name) => AccessibleNameTests.AllWindows().Single(x => x.Window == name).Open();

    /// <summary>
    /// Waits (at most 5 s) until the window's focusable controls stay the same for three checks in a row: windows that load
    /// real data after opening (Wi-Fi adapters on macOS and Windows) disable and re-enable controls while the load runs.
    /// </summary>
    private static HashSet<Control> Settled(Window w)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        HashSet<Control> last = [];
        for (var same = 0; same < 3 && watch.Elapsed < TimeSpan.FromSeconds(5);)
        {
            Thread.Sleep(50);
            UiDesignSystemTests.Dispatch();
            var now = w.GetVisualDescendants().OfType<Control>().Where(Focusable).ToHashSet();
            same = now.SetEquals(last) ? same + 1 : 0;
            last = now;
        }

        return last;
    }

    [Fact]
    public Task Tab_and_shift_tab_reach_every_control_in_every_window_without_a_trap() => HeadlessUi.Run(() =>
    {
        var problems = new List<string>();
        var checkedControls = 0;
        foreach (var (window, open) in AccessibleNameTests.AllWindows())
        {
            var w = open();
            try
            {
                w.Show();
                UiDesignSystemTests.Dispatch();
                var expected = Settled(w);
                if (expected.Count == 0) continue;
                checkedControls += expected.Count;
                foreach (var (key, modifiers) in new[] { ("Tab", RawInputModifiers.None), ("Shift+Tab", RawInputModifiers.Shift) })
                {
                    List<Control> Missed(List<Control> order)
                    {
                        // a radio group is one Tab stop (arrow keys move inside it), as on every desktop platform
                        var groups = order.OfType<RadioButton>().Select(r => r.GroupName).Where(g => g is not null).ToHashSet();
                        // a control an async load disabled or hid during the cycle cannot be reached; every control still reachable must be
                        return [.. expected.Where(c => Focusable(c) && !order.Contains(c) && !(c is RadioButton { GroupName: { } g } && groups.Contains(g)))];
                    }

                    var (order, stuck) = Cycle(w, expected, modifiers);
                    var missed = Missed(order);
                    if (missed.Count > 0)
                    {
                        // a load that finished during the cycle (it disabled the controls for a moment): once more, settled;
                        // a control that is really unreachable is missed again
                        Settled(w);
                        (order, stuck) = Cycle(w, expected, modifiers);
                        missed = Missed(order);
                    }

                    if (stuck) problems.Add($"{window}: {key} stopped moving at {Label(order.LastOrDefault() ?? w)}");
                    if (missed.Count > 0) problems.Add($"{window}: {missed.Count} of {expected.Count} control(s) never reached with {key}: " + string.Join(", ", missed.Take(6).Select(Label)));
                }
            }
            finally
            {
                w.Close();
            }
        }

        Assert.True(checkedControls > 300, $"only {checkedControls} controls checked: the windows did not render");
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    });

    [Fact]
    public Task IP_calculator_family_address_and_every_tab_work_from_the_keyboard() => HeadlessUi.Run(() =>
    {
        var w = Open("IP Calculator");
        try
        {
            w.Show();
            UiDesignSystemTests.Dispatch();
            var address = Assert.IsType<TextBox>(Focused(w)); // the address has the focus on opening
            Assert.Equal("IP address", Avalonia.Automation.AutomationProperties.GetName(address));
            var v6 = w.GetVisualDescendants().OfType<RadioButton>().Single(r => (r.Content as string) == "IPv_6");
            for (var i = 0; i < 60 && !ReferenceEquals(Focused(w), v6); i++)
            {
                w.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
                UiDesignSystemTests.Dispatch();
            }

            Assert.Same(v6, Focused(w));
            w.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
            w.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None); // buttons act on release, as on the desktop
            UiDesignSystemTests.Dispatch();
            Assert.True(v6.IsChecked); // the family is chosen with the keyboard

            var tabs = w.GetVisualDescendants().OfType<TabItem>().ToList();
            Assert.Equal(3, tabs.Count);
            for (var i = 0; i < 80 && !ReferenceEquals(Focused(w), tabs[0]); i++)
            {
                w.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
                UiDesignSystemTests.Dispatch();
            }

            Assert.Same(tabs[0], Focused(w)); // the tab strip is reached with Tab
            foreach (var tab in tabs.Skip(1))
            {
                w.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None); // arrow keys open the next tab
                w.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
                UiDesignSystemTests.Dispatch();
                Assert.True(tab.IsSelected, $"{tab.Header} is opened with the keyboard");
            }
        }
        finally
        {
            w.Close();
        }
    });

    [Fact]
    public Task Nmap_page_tab_order_follows_the_layout() => HeadlessUi.Run(() =>
    {
        var w = Open("Remote Query Manager - Nmap");
        try
        {
            w.Show();
            UiDesignSystemTests.Dispatch();
            var expected = w.GetVisualDescendants().OfType<Control>().Where(Focusable).ToHashSet();
            var order = Cycle(w, expected, RawInputModifiers.None).Order.OfType<Button>().Select(b => b.Content as string).ToList();
            var settings = order.IndexOf("Settings…");
            Assert.True(settings > order.IndexOf("Download Nmap") && order.IndexOf("Download Nmap") > order.IndexOf("Choose location…"), string.Join(" → ", order));
        }
        finally
        {
            w.Close();
        }
    });
}