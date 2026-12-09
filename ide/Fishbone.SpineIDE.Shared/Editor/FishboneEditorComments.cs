using System.Text.RegularExpressions;

namespace SpineIDE.Views.Editor;

public static class FishboneEditorComments
{
    /// <summary>
    /// Comments out whole lines with <c>//</c>, or uncomments them when every line with code already
    /// starts with one. The marks line up at the least indented line, and blank lines are left alone.
    /// <paramref name="lines"/> keeps its line endings.
    /// </summary>
    public static string ToggleLineComments(string lines)
    {
        string[] split = Regex.Split(lines, "(?<=\n)");
        static string Content(string line) => line.TrimEnd('\r', '\n');
        static bool IsBlank(string line) => Content(line).Trim().Length == 0;

        var code = split.Where(line => !IsBlank(line)).ToList();
        if (code.Count == 0)
            return lines;

        bool uncomment = code.All(line => Content(line).TrimStart().StartsWith("//", StringComparison.Ordinal));
        int indent = code.Min(line => Content(line).Length - Content(line).TrimStart().Length);

        return string.Concat(split.Select(line =>
        {
            if (IsBlank(line))
                return line;
            if (!uncomment)
                return line.Insert(indent, "// ");
            int mark = line.IndexOf("//", StringComparison.Ordinal);
            return line.Remove(mark, mark + 2 < line.Length && line[mark + 2] == ' ' ? 3 : 2);
        }));
    }
}
