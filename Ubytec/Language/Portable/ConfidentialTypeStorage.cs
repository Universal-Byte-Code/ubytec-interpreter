using System.Buffers.Binary;
using System.Collections;
using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

// Borrowed read-only index. It owns no payload and cannot mutate the backing.
internal sealed class ConfidentialMetadataView<T>(int count, Func<int, T> read) : IReadOnlyList<T>
    {
        public int Count => count;
        public T this[int index] => (uint)index < (uint)count ? read(index) : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < count; i++) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

// Resident-only type metadata. The binding layout and both block contract
// tables share one sealed owner. Descriptors use -2 for absent and -1 for
// result-only, preserving the distinction from an explicit zero-input block.
internal sealed class ConfidentialTypeStorage : IDisposable
{
    private const int DescriptorWords = 4;
    private const int Absent = -2, ResultOnly = -1;
    private readonly ConfidentialPlaintextBuffer bytes;
    private readonly int bindingCount, siteCount;
    internal IReadOnlyList<PrimitiveType> Bindings { get; }

    internal ConfidentialTypeStorage(IReadOnlyList<PrimitiveType> bindings,
        IReadOnlyList<RuntimeBlockContract?> enter, IReadOnlyList<RuntimeBlockContract?> exit,
        ConfidentialPlaintextMemory memory)
    {
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentOutOfRangeException(nameof(memory));
        if (enter.Count != exit.Count) throw new InvalidDataException("Inconsistent block metadata.");
        bindingCount = bindings.Count;
        siteCount = enter.Count;
        long header = bindingCount + 2L * DescriptorWords * siteCount;
        long words = header;
        foreach (var contract in enter.Concat(exit)) words += contract?.Inputs?.Count ?? 0;
        if (words > PortableModuleFormat.MaxModuleBytes / sizeof(int))
            throw new InvalidDataException("Resident type metadata exceeds limit.");
        bytes = ConfidentialPlaintextBuffer.CreateModuleImage(Math.Max(sizeof(int), checked((int)words * sizeof(int))), memory);
        try
        {
            int cursor = (int)header;
            for (int b = 0; b < bindingCount; b++) Write(b, (int)bindings[b]);
            for (int i = 0; i < siteCount; i++)
            {
                Store(i, false, enter[i], ref cursor);
                Store(i, true, exit[i], ref cursor);
            }
            bytes.SealReadOnly();
            Bindings = new ConfidentialMetadataView<PrimitiveType>(bindingCount, i => (PrimitiveType)Read(i));
        }
        catch { bytes.Dispose(); throw; }
    }

    private int Descriptor(int site, bool exit)
    {
        if ((uint)site >= (uint)siteCount) throw new ArgumentOutOfRangeException(nameof(site));
        return bindingCount + (site * 2 + (exit ? 1 : 0)) * DescriptorWords;
    }

    private void Store(int site, bool exit, RuntimeBlockContract? contract, ref int cursor)
    {
        int d = Descriptor(site, exit);
        Write(d, contract is null ? Absent : contract.Inputs?.Count ?? ResultOnly);
        if (contract is null) return;
        Write(d + 1, (int)contract.Result);
        Write(d + 2, contract.Checked ? 1 : 0);
        Write(d + 3, cursor);
        if (contract.Inputs is { } inputs)
            foreach (var type in inputs) Write(cursor++, (int)type);
    }

    internal RuntimeBlockContract? Contract(int site, bool exit)
    {
        int d = Descriptor(site, exit);
        int count = Read(d);
        if (count == Absent) return null;
        IReadOnlyList<PrimitiveType>? inputs = count == ResultOnly ? null :
            new ConfidentialMetadataView<PrimitiveType>(count, i => (PrimitiveType)Read(Read(d + 3) + i));
        return new RuntimeBlockContract(inputs, (PrimitiveType)Read(d + 1), Read(d + 2) != 0);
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

    public void Dispose() => bytes.Dispose();
}
