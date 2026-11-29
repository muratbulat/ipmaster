using IPMaster.Core.Management;

namespace IPMaster.Tests;

/// <summary>Audit 2026-11-29 (N-3): device text in a launched command line stays one argument, quoted template or not.</summary>
public class LaunchArgumentTests
{
    private static string Expand(string template, string host) =>
        CommandTemplate.Expand(template, "10.0.0.5", host, "AA-BB-CC-DD-EE-FF", new Dictionary<string, string>(), []);

    [Fact]
    public void An_unquoted_column_with_spaces_is_quoted()
    {
        Assert.Equal(@"tool.exe ""x --config=\\evil\s"" -v", Expand("tool.exe %1 -v", @"x --config=\\evil\s"));
    }

    [Fact]
    public void A_quoted_column_is_left_as_the_user_wrote_it()
    {
        Assert.Equal(@"tool.exe ""my host"" -v", Expand(@"tool.exe ""%1"" -v", "my host"));
    }

    [Fact]
    public void A_plain_value_is_unchanged_and_a_trailing_backslash_cannot_escape_the_added_quote()
    {
        Assert.Equal("ping 10.0.0.5 -n 1 printer01", Expand("ping %0 -n 1 %1", "printer01"));
        Assert.Equal(@"tool.exe ""a b\\"" -v", Expand("tool.exe %1 -v", @"a b\"));
    }

    [Fact]
    public void A_trailing_backslash_cannot_escape_the_templates_own_closing_quote()
    {
        // review of D-121: inside "%1" a value ending in \ turned the closing quote into an escaped one
        Assert.Equal(@"tool.exe ""abc\\"" -v", Expand(@"tool.exe ""%1"" -v", @"abc\"));
        Assert.Equal(@"tool.exe ""abc\ x"" -v", Expand(@"tool.exe ""%1 x"" -v", @"abc\")); // not before a quote: literal, unchanged
    }

    [Fact]
    public void An_escaped_quote_in_the_template_does_not_open_a_quoted_argument()
    {
        Assert.Equal(@"tool.exe \""lit\"" ""a b""", Expand(@"tool.exe \""lit\"" %1", "a b"));
    }

    [Fact]
    public void Device_text_is_not_rescanned_for_placeholders()
    {
        Assert.Equal("tool.exe x%2y AA-BB-CC-DD-EE-FF", Expand("tool.exe %1 %2", "x%2y")); // the host name's "%2" stays text
    }
}
