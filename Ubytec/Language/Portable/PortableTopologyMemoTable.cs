using System.Runtime.CompilerServices;
using System.Threading;

namespace Ubytec.Language.Portable;

// Shared bounded storage for immutable topology descriptors. Hashes select
// candidates only; the owning semantic domain must prove exact equality.
// An eviction replaces a directory reference, never an existing descriptor.
// No guest state, counter values, authority or dynamic identity is interned
// by this infrastructure. Separate typed directories isolate their domains.
internal sealed class PortableTopologyMemoTable<T> where T : class
{
    private readonly T?[] slots;
    internal int Capacity => slots.Length;

    internal PortableTopologyMemoTable(int capacity)
    {
        if (capacity <= 0 || (capacity & (capacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Expected power of two.");
        slots = new T?[capacity];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T? Probe(ulong hash, out int slot)
    {
        slot = (int)(hash & (ulong)(slots.Length - 1));
        return Volatile.Read(ref slots[slot]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Publish(int slot, T value) => Volatile.Write(ref slots[slot], value);

    // Used by optional plan families. Concurrent first use may allocate
    // redundant empty directories but cannot replace an admitted directory.
    internal static PortableTopologyMemoTable<T> Ensure(
        ref PortableTopologyMemoTable<T>? table, int capacity)
    {
        var existing = Volatile.Read(ref table);
        if (existing is not null) return existing;
        var created = new PortableTopologyMemoTable<T>(capacity);
        return Interlocked.CompareExchange(ref table, created, null) ?? created;
    }
}
