using Ubytec.Language.Operations;

namespace Ubytec.Language.Portable;

/// <summary>Immutable ordinary aggregate value, not an individual identity.</summary>
internal sealed class PortableAggregateValue
{
    // Cumulative PACK budget per executing context; no refund on drop or
    // return. Aliases of an immutable value do not allocate another body.
    internal const int MaxLifetimeBytes = 16 * 1024 * 1024;
    private readonly PortableAggregateContract contract;
    private readonly byte[] content;
    internal string Fingerprint => contract.Fingerprint;

    internal PortableAggregateValue(PortableAggregateContract contract, IReadOnlyList<RuntimeCellValue> cells)
    {
        this.contract = contract;
        content = contract.Encode(cells);
    }

    internal ReadOnlySpan<byte> Bytes => content;
    // Only the commit adapter may share this immutable backing array. It
    // must replace the entire array on write, never modify its elements.
    internal byte[] CommittedStorage => content;
    internal static PortableAggregateValue FromCommitted(PortableAggregateContract contract, byte[] immutableContent) => new(contract, immutableContent);
    private PortableAggregateValue(PortableAggregateContract contract, byte[] immutableContent)
    {
        this.contract = contract;
        contract.Validate(immutableContent);
        content = immutableContent; // coordinator replaces arrays, never mutates them
    }

    internal PortableAggregateValue Replace(int index, RuntimeCellValue value) =>
        new(contract, contract.Replace(content, contract.PathForLeaf(index), value));

    internal RuntimeCellValue Read(int index) => contract.ReadLeaf(content, index);

    internal PortableAggregateValue Read(PortableAggregateContract.Selection selection)
    {
        var bytes = contract.ReadSubtree(content, selection);
        return new(selection.Contract!, bytes);
    }

    internal PortableAggregateValue Replace(PortableAggregateContract.Selection selection, PortableAggregateValue replacement) =>
        new(contract, contract.ReplaceSubtree(content, selection, replacement.contract, replacement.content));
}
