using System.Buffers.Binary;
using System.Collections;
using Ubytec.Language.Operations;

namespace Ubytec.Language.Portable;

/// <summary>Residence-owned, sealed lexical metadata. Region paths are
/// packed into one table, with fixed-width start/count descriptors. No
/// decoded region arrays are retained by the protected plan. Views borrow
/// the owner synchronously and become invalid on residence retirement.</summary>
internal sealed class ConfidentialLexicalStorage : IDisposable
{
    private const int NoReentry = int.MinValue;
    private readonly ConfidentialPlaintextBuffer bytes;
    internal RuntimeLexicalPlan Plan { get; }

    internal ConfidentialLexicalStorage(RuntimeLexicalPlan source, ConfidentialPlaintextMemory memory)
    {
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentOutOfRangeException(nameof(memory));
        int n = source.Regions.Count, b = source.DeclarationSites.Count;
        if (source.Targets.Count != n || source.Reentries.Count != n)
            throw new InvalidDataException("Inconsistent lexical metadata.");
        long words = 4L * n + b;
        foreach (var path in source.Regions) words += path.Count;
        if (words > PortableModuleFormat.MaxModuleBytes / sizeof(int))
            throw new InvalidDataException("Resident lexical metadata exceeds limit.");
        bytes = ConfidentialPlaintextBuffer.CreateModuleImage(Math.Max(sizeof(int), checked((int)words * sizeof(int))), memory);
        try
        {
            int declarations = checked(2 * n);
            int targets = declarations + b;
            int reentries = targets + n;
            int cursor = reentries + n;
            for (int i = 0; i < n; i++)
            {
                var path = source.Regions[i];
                Write(2 * i, cursor);
                Write(2 * i + 1, path.Count);
                foreach (int region in path) Write(cursor++, region);
                Write(targets + i, source.Targets[i]);
                Write(reentries + i, source.Reentries[i] ?? NoReentry);
            }
            for (int i = 0; i < b; i++) Write(declarations + i, source.DeclarationSites[i]);
            bytes.SealReadOnly();
            Plan = new RuntimeLexicalPlan(
                new NativeList<IReadOnlyList<int>>(n, i => new NativeList<int>(Read(2 * i + 1), j => Read(Read(2 * i) + j))),
                new NativeList<int>(b, i => Read(declarations + i)),
                new NativeList<int>(n, i => Read(targets + i)),
                new NativeList<int?>(n, i => Read(reentries + i) is int value && value != NoReentry ? value : null));
        }
        catch { bytes.Dispose(); throw; }
    }

    private int Read(int word)
    {
        try { return BinaryPrimitives.ReadInt32LittleEndian(bytes.ReadOnlySpan[(word * sizeof(int))..]); }
        finally { GC.KeepAlive(bytes); }
    }

    private void Write(int word, int value)
    {
        try { BinaryPrimitives.WriteInt32LittleEndian(bytes.Span[(word * sizeof(int))..], value); }
        finally { GC.KeepAlive(bytes); }
    }

    private sealed class NativeList<T>(int count, Func<int, T> read) : IReadOnlyList<T>
    {
        public int Count => count;
        public T this[int index] => (uint)index < (uint)count ? read(index) : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < count; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public void Dispose() => bytes.Dispose();
}
