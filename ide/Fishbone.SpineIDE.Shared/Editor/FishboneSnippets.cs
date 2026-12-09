namespace SpineIDE.Views.Editor;

/// <summary>
/// A piece of code the Insert menu puts at the caret. <paramref name="Select"/> is the part that
/// gets selected afterwards, so typing replaces it. Without one, the caret goes into the first block.
/// </summary>
public sealed record FishboneSnippet(string Name, string Text, string? Select = null);

/// <summary>The snippets in SpineIDE's Insert menu, so nobody has to look up how to write a loop.</summary>
public static class FishboneSnippets
{
    /// <summary>
    /// The menu shows a separator between groups. The first group is named for what it makes, the
    /// rest for the keywords they start with.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<FishboneSnippet>> Groups { get; } =
    [
        [
            new("Variable", "let name = value;", "name"),
            new("List", "let items = [1, 2, 3];", "items"),
            new("List item", "let item = items[0];", "items"),
            new("Dictionary", "let table = {\"a\": 1, \"b\": 2};", "table"),
            new("Empty dictionary", "let table = {:};", "table"),
            new("Dictionary value", "let value = table[\"a\"];", "table"),
            new("Text with values", "let text = $\"name is {name}\";", "name is {name}"),
            new("Cast type", "let number = value as int;", "value"),
            new("Function", "func name(a, b) {\n    return a;\n}", "name"),
            new("Call with out argument", "name(input, out result);", "name"),
        ],
        [
            new("if", "if (condition) {\n    \n}", "condition"),
            new("if / else", "if (condition) {\n    \n} else {\n    \n}", "condition"),
            new("if / else if / else", "if (condition) {\n    \n} else if (other) {\n    \n} else {\n    \n}", "condition"),
        ],
        [
            new("while", "while (condition) {\n    \n}", "condition"),
            new("for (range)", "for (i in 0, 10) {\n    \n}"),
            new("for (range with step)", "for (i in 0, 10, 2) {\n    \n}"),
            new("foreach", "foreach (item in items) {\n    \n}", "items"),
        ],
        [
            new("try / catch", "try {\n    \n} catch (e) {\n    \n}"),
            new("try / catch / finally", "try {\n    \n} catch (e) {\n    \n} finally {\n    \n}"),
            new("throw", "throw \"message\";", "message"),
        ],
    ];

    /// <summary>
    /// The text to insert on a line indented by <paramref name="indent"/>, with every line after the
    /// first indented the same, and the range to select afterwards, relative to the start of the text.
    /// </summary>
    public static (string Text, int SelectStart, int SelectLength) Place(FishboneSnippet snippet, string indent, string newLine)
    {
        string text = snippet.Text.Replace("\n", newLine + indent);
        if (snippet.Select is { } select)
            return (text, text.IndexOf(select, StringComparison.Ordinal), select.Length);

        // the end of the empty line inside the first block
        int body = text.IndexOf("{" + newLine, StringComparison.Ordinal) + 1 + newLine.Length;
        return (text, text.IndexOf(newLine, body, StringComparison.Ordinal), 0);
    }
}
