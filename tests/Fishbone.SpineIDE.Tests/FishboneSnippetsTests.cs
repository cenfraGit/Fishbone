using Fishbone;
using SpineIDE.Views.Editor;

namespace SpineIDE.Tests;

public class FishboneSnippetsTests
{
    public static TheoryData<string> Names() => new(FishboneSnippets.Groups.SelectMany(group => group).Select(snippet => snippet.Name));

    private static FishboneSnippet Get(string name) => FishboneSnippets.Groups.SelectMany(group => group).Single(snippet => snippet.Name == name);

    [Theory]
    [MemberData(nameof(Names))]
    public void EverySnippet_Parses_AndSelectsSomethingInIt(string name)
    {
        var snippet = Get(name);
        FishboneProgram.FromSourceCode(snippet.Text); // throws if the syntax ever moves on

        var (text, start, length) = FishboneSnippets.Place(snippet, "    ", "\r\n");
        Assert.InRange(start, 0, text.Length - length);
        Assert.Equal(snippet.Select ?? "", text.Substring(start, length));
    }

    [Fact]
    public void LinesAfterTheFirst_LineUpWithTheCaretsLine()
    {
        var (text, _, _) = FishboneSnippets.Place(Get("if / else"), "    ", "\r\n");

        Assert.Equal("if (condition) {\r\n        \r\n    } else {\r\n        \r\n    }", text);
    }

    [Fact]
    public void WithoutAPlaceholder_TheCaretGoesIntoTheFirstBlock()
    {
        var (text, start, length) = FishboneSnippets.Place(Get("try / catch"), "  ", "\n");

        Assert.Equal(0, length);
        Assert.Equal("try {\n      ", text[..start]);
    }

    [Fact]
    public void Names_AreUnique()
    {
        var names = FishboneSnippets.Groups.SelectMany(group => group).Select(snippet => snippet.Name).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
    }
}
