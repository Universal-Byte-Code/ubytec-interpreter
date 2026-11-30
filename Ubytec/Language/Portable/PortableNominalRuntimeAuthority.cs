namespace Ubytec.Language.Portable;

/// <summary>Host-owned, receipt-scoped runtime admission of explicitly
/// verified capability uses. Revocation is monotonic for this bank and
/// linearizes against the authorization check, not against prior loans.
/// No guest value can name or manufacture this object.</summary>
internal sealed class PortableNominalRuntimeAuthority
{
    private readonly PortableNominalCodeOwnership receipt;
    private readonly HashSet<(int Function, int Pc)> admitted;
    private readonly HashSet<(int Function, int Pc)> revoked = [];
    private readonly object gate = new();

    internal PortableNominalRuntimeAuthority(PortableNominalCodeOwnership receipt,
        IEnumerable<(int Function, int Pc)> sites)
    {
        this.receipt = receipt;
        admitted = sites.Take(PortableTypedFlow.MaxInstructions + 1).ToHashSet();
        if (admitted.Count > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Runtime authority site limit.");
    }

    internal void RequireReceipt(PortableNominalCodeOwnership expected)
    {
        if (!ReferenceEquals(receipt, expected))
            throw new InvalidDataException("Runtime authority belongs to a different ownership receipt.");
    }

    // Revokes all grants attached to this instruction atomically. This
    // affects future authorization boundaries, not completed operations.
    internal bool Revoke(int function, int pc)
    {
        lock (gate)
        {
            if (!admitted.Contains((function, pc)))
                throw new InvalidDataException("Unknown runtime authority site.");
            return revoked.Add((function, pc));
        }
    }

    internal void Require(int function, int pc)
    {
        lock (gate)
            if (revoked.Contains((function, pc)))
                throw new InvalidDataException("Nominal runtime capability revoked.");
    }
}
