using SpineIDE.Views.Editor;

namespace SpineIDE.Tests;

public class FishboneEditorCommentsTests
{
    [Fact]
    public void CommentsLines_AtTheLeastIndentedLine()
    {
        string lines = "    if (x) {\r\n        y = 1;\r\n    }";

        Assert.Equal("    // if (x) {\r\n    //     y = 1;\r\n    // }", FishboneEditorComments.ToggleLineComments(lines));
    }

    [Fact]
    public void UncommentsLines_WhenEveryLineIsCommented()
    {
        string lines = "    // if (x) {\r\n    //     y = 1;\r\n    //}";

        Assert.Equal("    if (x) {\r\n        y = 1;\r\n    }", FishboneEditorComments.ToggleLineComments(lines));
    }

    [Fact]
    public void TogglingTwice_GivesTheLinesBack()
    {
        string lines = "let a = 1;\n\n  let b = \"// not a comment\";";

        Assert.Equal(lines, FishboneEditorComments.ToggleLineComments(FishboneEditorComments.ToggleLineComments(lines)));
    }

    [Fact]
    public void AMixOfCommentedAndPlainLines_IsCommented()
    {
        Assert.Equal("// // a();\n// b();", FishboneEditorComments.ToggleLineComments("// a();\nb();"));
    }

    [Theory]
    [InlineData("a();\n\nb();", "// a();\n\n// b();")]
    [InlineData("   ", "   ")]
    [InlineData("", "")]
    public void BlankLines_AreLeftAlone(string lines, string expected)
    {
        Assert.Equal(expected, FishboneEditorComments.ToggleLineComments(lines));
    }
}
