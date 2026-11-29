using Ubytec.Language.Operations.Extended;

namespace Ubytec.Language.Operations;

/// <summary>Symbol resolution inside one admitted ISA registry. Package
/// visibility is supplied by the caller; a name never defines wire identity.</summary>
internal sealed class OpcodeSymbolRegistry
{
    private readonly Dictionary<string, Dictionary<string, OpcodeId>> namespaces =
        new(StringComparer.Ordinal);
    private readonly Dictionary<OpcodeId, string> owners = [];

    internal void Register(string opcodeNamespace, string mnemonic, OpcodeId id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(opcodeNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(mnemonic);
        if (id.IsCore != (opcodeNamespace == "core"))
            throw new InvalidOperationException("Core identity and namespace must agree.");
        if (owners.TryGetValue(id, out string? owner) && owner != opcodeNamespace)
            throw new InvalidOperationException("Opcode identity already belongs to another namespace.");
        if (!namespaces.TryGetValue(opcodeNamespace, out var symbols))
            namespaces.Add(opcodeNamespace, symbols = new(StringComparer.OrdinalIgnoreCase));
        if (!symbols.TryAdd(mnemonic, id))
            throw new InvalidOperationException($"Duplicate opcode symbol '{opcodeNamespace}::{mnemonic}'.");
        owners.TryAdd(id, opcodeNamespace);
    }

    internal bool TryResolveQualified(string opcodeNamespace, string mnemonic, out OpcodeId id)
    {
        id = default;
        return namespaces.TryGetValue(opcodeNamespace, out var symbols) &&
            symbols.TryGetValue(mnemonic, out id);
    }

    internal bool TryResolve(string mnemonic, IEnumerable<string> visibleNamespaces, out OpcodeId id)
    {
        id = default;
        bool found = false;
        foreach (string scope in visibleNamespaces.Distinct(StringComparer.Ordinal))
        {
            if (!TryResolveQualified(scope, mnemonic, out var candidate)) continue;
            if (found) throw new InvalidOperationException($"Ambiguous opcode mnemonic '{mnemonic}'; qualify its namespace.");
            id = candidate;
            found = true;
        }
        return found;
    }
}
