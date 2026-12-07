using System.Buffers.Binary;

namespace Ubytec.Language.Portable;

/// <summary>Exact verified instruction membership for one loaded residence.
/// Only the executable digest and table sizes remain in managed fields.
/// Records are sorted by (function, offset) in verifier order. This is not
/// an execution capability and does not hide already published occurrences.
/// </summary>
internal sealed class ConfidentialIdentityStorage : IDisposable
{
    private readonly ConfidentialPlaintextBuffer bytes;
    private readonly int bindingCount, siteCount;
    private readonly string? digest;
    internal IReadOnlyList<uint> BindingCounts { get; }

    internal ConfidentialIdentityStorage(PortableBinaryVerifier.VerifiedExecutable evidence,
        ConfidentialPlaintextMemory memory)
    {
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentOutOfRangeException(nameof(memory));
        bindingCount = evidence.BindingCounts.Count;
        siteCount = evidence.Sites.Count;
        digest = siteCount == 0 ? null : evidence.Sites[0].ExecutableDigest;
        long words = bindingCount + 2L * siteCount;
        if (words > PortableModuleFormat.MaxModuleBytes / sizeof(uint))
            throw new InvalidDataException("Verified identity table exceeds limit.");
        bytes = ConfidentialPlaintextBuffer.CreateModuleImage(Math.Max(sizeof(uint), checked((int)words * sizeof(uint))), memory);
        try
        {
            for (int i = 0; i < bindingCount; i++) Write(i, evidence.BindingCounts[i]);
            uint previousFunction = 0, previousOffset = 0;
            for (int i = 0; i < siteCount; i++)
            {
                var site = evidence.Sites[i];
                if (site.ExecutableDigest != digest || site.FunctionIndex >= (uint)bindingCount ||
                    i != 0 && (site.FunctionIndex < previousFunction ||
                        site.FunctionIndex == previousFunction && site.InstructionOffset <= previousOffset))
                    throw new InvalidDataException("Invalid verified instruction order.");
                int word = bindingCount + 2 * i;
                Write(word, site.FunctionIndex);
                Write(word + 1, site.InstructionOffset);
                previousFunction = site.FunctionIndex;
                previousOffset = site.InstructionOffset;
            }
            bytes.SealReadOnly();
            BindingCounts = new ConfidentialMetadataView<uint>(bindingCount, Read);
        }
        catch { bytes.Dispose(); throw; }
    }

    internal bool TryFind(uint function, uint offset, out PortableInstructionOccurrence occurrence)
    {
        // Check lifetime even for empty tables and out-of-range queries.
        _ = bytes.ReadOnlySpan.Length;
        int lo = 0, hi = siteCount;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            int word = bindingCount + 2 * mid;
            uint f = Read(word), o = Read(word + 1);
            if (f == function && o == offset)
            {
                occurrence = new(digest!, function, offset);
                return true;
            }
            if (f < function || f == function && o < offset) lo = mid + 1;
            else hi = mid;
        }
        occurrence = default;
        return false;
    }

    private uint Read(int word)
    {
        try { return BinaryPrimitives.ReadUInt32LittleEndian(bytes.ReadOnlySpan[(word * sizeof(uint))..]); }
        finally { GC.KeepAlive(bytes); }
    }

    private void Write(int word, uint value)
    {
        try { BinaryPrimitives.WriteUInt32LittleEndian(bytes.Span[(word * sizeof(uint))..], value); }
        finally { GC.KeepAlive(bytes); }
    }

    public void Dispose() => bytes.Dispose();
}
