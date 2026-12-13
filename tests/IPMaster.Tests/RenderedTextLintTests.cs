using Avalonia.Controls;
using Avalonia.VisualTree;

namespace IPMaster.Tests;

/// <summary>
/// IPM-TEXT-001 on what users see: every window (and every tab page of it) is rendered and the labels of buttons, check boxes,
/// options, tabs, form labels, table headers and section headings are checked for sentence case. This catches labels the
/// source check cannot see (built by helpers or from data).
/// </summary>
[Collection("Headless UI")]
public class RenderedTextLintTests
{
    private static IEnumerable<string> Labels(Window w)
    {
        foreach (var c in w.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible))
        {
            switch (c)
            {
                case TabItem { Header: string h }:
                    yield return h;
                    break;
                case Expander { Header: string h }:
                    yield return h;
                    break;
                // items of a list (query examples, results) are data, not labels
                case ContentControl { Content: string s } when c is Avalonia.Controls.Primitives.ToggleButton or Button or Label && c.FindAncestorOfType<ListBox>() is null:
                    yield return s;
                    break;
                case DataGrid g:
                    foreach (var col in g.Columns) if (col.Header is string ch) yield return ch;
                    break;
                // selectable text shows data (reports, the selected item's name), not labels
                case TextBlock t when t is not SelectableTextBlock && t.Classes.Contains("section") && t.Text is { } text:
                    yield return text;
                    break;
            }
        }
    }

    [Fact]
    public Task Rendered_labels_use_sentence_case_in_every_window_and_tab() => HeadlessUi.Run(() =>
    {
        var hits = new SortedSet<string>(StringComparer.Ordinal);
        var labels = 0;
        foreach (var (window, open) in AccessibleNameTests.AllWindows())
        {
            var w = open();
            try
            {
                w.Show();
                UiDesignSystemTests.Dispatch();
                void Check()
                {
                    foreach (var label in Labels(w))
                    {
                        labels++;
                        var text = label.Replace("_", "", StringComparison.Ordinal);
                        if (!text.Contains(' ', StringComparison.Ordinal) || text.Contains("://", StringComparison.Ordinal)) continue;
                        if (UxWritingLintTests.TitleCaseWords(text).ToList() is { Count: > 0 } bad) hits.Add($"{window}: \"{text}\" ({string.Join(", ", bad)})");
                    }
                }

                Check();
                // pages that are not selected are not in the visual tree: open each one (nested tab controls too)
                foreach (var tabs in w.GetVisualDescendants().OfType<TabControl>().ToList())
                {
                    for (var i = 0; i < tabs.ItemCount; i++)
                    {
                        tabs.SelectedIndex = i;
                        UiDesignSystemTests.Dispatch();
                        Check();
                    }
                }
            }
            finally
            {
                w.Close();
            }
        }

        Assert.True(labels > 1000, $"only {labels} labels checked: the windows did not render");
        Assert.True(hits.Count == 0, $"{hits.Count} rendered label(s) not in sentence case (docs/standards/UX-WRITING.md):\n" + string.Join('\n', hits));
    });
}
