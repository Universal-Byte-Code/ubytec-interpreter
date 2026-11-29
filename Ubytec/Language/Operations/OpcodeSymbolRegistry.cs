using Ubytec.Language.Syntax.Scopes;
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
        return LexicalLookup.TryResolveQualified(namespaces, opcodeNamespace, mnemonic, out id);
    }

    internal bool TryResolve(string mnemonic, IEnumerable<string> visibleNamespaces, out OpcodeId id)
    {
        var status = LexicalLookup.ResolveUnique(namespaces, visibleNamespaces, mnemonic, out id);
        if (status == SymbolResolutionStatus.Ambiguous)
            throw new InvalidOperationException($"Ambiguous opcode mnemonic '{mnemonic}'; qualify its namespace.");
        return status == SymbolResolutionStatus.Found;
    }
}
