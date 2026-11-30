using Ubytec.Language.Operations;

namespace Ubytec.Language.Portable;

/// <summary>Immutable ordinary aggregate value, not an individual identity.</summary>
internal sealed class PortableAggregateValue
{
    private readonly PortableAggregateContract contract;
    private readonly byte[] content;
    internal string Fingerprint => contract.Fingerprint;

    internal PortableAggregateValue(PortableAggregateContract contract, IReadOnlyList<RuntimeCellValue> cells)
    {
        this.contract = contract;
        content = contract.Encode(cells);
    }

    internal RuntimeCellValue Read(int index) => contract.ReadLeaf(content, index);
}
