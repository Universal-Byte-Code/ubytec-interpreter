namespace Ubytec.Language.Portable;

/// <summary>Fixed-memory, conservative membership accelerator for one
/// authenticated candidate stage. False positives only increase marking;
/// saturation never rejects a candidate or limits journal growth. Digest
/// alone is the physical identity across classification aliases.</summary>
internal sealed class JournalRetirementCandidateFilter
{
    private readonly ulong[] bits = new ulong[131072]; // 1 MiB, 2^23 bits
    private const uint Mask = (1u << 23) - 1;
    private bool sealedFilter;

    private static uint Lane(string digest, int offset) =>
        uint.Parse(digest.AsSpan(offset, 8), System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture) & Mask;

    internal void Add(JournalStorageReference reference)
    {
        if (sealedFilter) throw new InvalidOperationException("Candidate filter is sealed.");
        for (int i = 0; i < 32; i += 8)
        {
            uint bit = Lane(reference.Digest, i);
            bits[bit >> 6] |= 1UL << (int)(bit & 63);
        }
    }

    internal void Seal() => sealedFilter = true;

    internal bool MayContain(JournalStorageReference reference)
    {
        if (!sealedFilter) throw new InvalidOperationException("Candidate filter is incomplete.");
        for (int i = 0; i < 32; i += 8)
        {
            uint bit = Lane(reference.Digest, i);
            if ((bits[bit >> 6] & (1UL << (int)(bit & 63))) == 0) return false;
        }
        return true;
    }
}
