using MediatR;
using OmniSharp.Extensions.JsonRpc;

namespace Fishbone.DebugAdapter;

/// <summary>
/// A custom DAP request, <c>fishbone/builtins</c>: every name the script's configuration puts
/// into scope, so a client attached to a host can list them. Valid any time during a session.
/// </summary>
[Method(FishboneBuiltInsArguments.Command, Direction.ClientToServer)]
public sealed record FishboneBuiltInsArguments : IRequest<FishboneBuiltInsResponse>
{
    public const string Command = "fishbone/builtins";
}

public sealed record FishboneBuiltInsResponse
{
    public IReadOnlyList<FishboneBuiltInEntry> BuiltIns { get; init; } = [];
}

/// <param name="Kind">A <see cref="FishboneSymbolKind"/> name, in lowercase.</param>
/// <param name="Type">The type of a value or constant. Empty for functions and types.</param>
/// <param name="Signatures">Each overload of a function, or each constructor of a type, as <see cref="FishboneSignature.ToString"/> writes it.</param>
public sealed record FishboneBuiltInEntry(string Name, string Kind, string Type, IReadOnlyList<string> Signatures)
{
    // namespaces are left out, since their members carry the full dotted name
    public static IReadOnlyList<FishboneBuiltInEntry> From(FishboneDescription description) =>
        [.. description.Symbols
            .Where(symbol => symbol.Kind != FishboneSymbolKind.Namespace)
            .OrderBy(symbol => symbol.Name, StringComparer.OrdinalIgnoreCase)
            .Select(symbol => new FishboneBuiltInEntry(
                symbol.Name,
                symbol.Kind.ToString().ToLowerInvariant(),
                symbol.Kind is FishboneSymbolKind.Value or FishboneSymbolKind.Constant ? ReservedTypes.FriendlyName(symbol.Type) : "",
                [.. symbol.Signatures.Select(signature => signature.ToString())]))];
}
