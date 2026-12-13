using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.VisualTree;
using IPMaster.Desktop.Views;

namespace IPMaster.Tests;

/// <summary>
/// IPM-A11Y-001/002: every visible button and input in every registered window has an accessible name, as Avalonia's own
/// automation peer reports it to screen readers (AutomationProperties.Name, text content or, for buttons, the tooltip).
/// </summary>
[Collection("Headless UI")]
public class AccessibleNameTests
{
    internal static IEnumerable<(string Window, Func<Window> Open)> AllWindows()
    {
        yield return ("Main window", () => new MainWindow { DataContext = HeadlessUi.Vm });
        foreach (var t in MainWindow.ToolEntries) yield return (t.Header.Replace("_", "", StringComparison.Ordinal).TrimEnd('…'), () => t.Open(null!, HeadlessUi.Vm));
        foreach (var (name, open) in UiDesignSystemTests.OtherWindows) yield return (name, open);
    }

    private static bool Checked(Control c) => c.IsEffectivelyVisible && c.TemplatedParent is null && c.FindAncestorOfType<NumericUpDown>() is null;

    private static string Describe(Control c) => $"{c.GetType().Name}" + c switch
    {
        TextBox t when t.PlaceholderText is { Length: > 0 } p => $" (placeholder '{p}')",
        Button b when b.Content is string s => $" '{s}'",
        _ => c.Name is { Length: > 0 } n ? $" '{n}'" : "",
    };

    [Fact]
    public Task Every_visible_button_and_input_has_an_accessible_name() => HeadlessUi.Run(() =>
    {
        var missing = new List<string>();
        var buttons = 0;
        foreach (var (window, open) in AllWindows())
        {
            var w = open();
            try
            {
                w.Show();
                UiDesignSystemTests.Dispatch();
                foreach (var c in w.GetVisualDescendants().OfType<Control>().Where(c => c is Button or TextBox or ComboBox or NumericUpDown or Slider or ListBox or DataGrid or TreeView && Checked(c)))
                {
                    if (c is Button) buttons++;
                    if (string.IsNullOrWhiteSpace(ControlAutomationPeer.CreatePeerForElement(c).GetName())) missing.Add($"{window}: {Describe(c)}");
                }
            }
            finally
            {
                w.Close();
            }
        }

        Assert.True(buttons > 300, $"only {buttons} buttons inspected: the windows did not render"); // guards against an empty pass
        Assert.True(missing.Count == 0, $"{missing.Count} control(s) without an accessible name:\n" + string.Join('\n', missing.Distinct()));
    });
}
