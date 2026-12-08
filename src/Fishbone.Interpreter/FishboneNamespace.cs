// --------------------------------------------------------------------------------
// FishboneNamespace.cs
//
// built-ins registered under dotted names, like camera.tools.scale, grouped
// into a tree. the root goes into the script like any built-in, and '.' on it
// reaches its members, which are more namespaces or the built-ins themselves.
// --------------------------------------------------------------------------------

namespace Fishbone.Interpreter;

internal sealed class FishboneNamespace(string name)
{
    /// <summary>The full dotted name, like <c>camera.tools</c>.</summary>
    public string Name { get; } = name;

    public Dictionary<string, object> Members { get; } = new(StringComparer.Ordinal);

    public override string ToString() => $"namespace {Name}";
}
