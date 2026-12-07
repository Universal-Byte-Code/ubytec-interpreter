using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Ubytec.Language.Syntax.Fast.Metadata;

/// <summary>
/// Value-shaped alias of an owned native metadata buffer. Copies share the same
/// owner, count and lifetime. Dispose invalidates every alias; abandoned owners
/// are reclaimed by SafeHandle finalization. Mutation and disposal require
/// external synchronization.
/// </summary>
[CLSCompliant(false)]
public unsafe struct MetadataRegistry : IDisposable
{
    private Owner? owner;

    private sealed class Owner : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal uint Count;
        internal uint Capacity;
        private long pressure;
        internal Owner(uint capacity) : base(true)
        {
            Capacity = Math.Max(1u, capacity);
            Allocate(Capacity);
        }

        private void Allocate(uint capacity)
        {
            nuint bytes = checked((nuint)capacity * (nuint)sizeof(MetadataEntry));
            long newPressure = checked((long)bytes);
            // The two-argument overload takes element COUNT and element SIZE.
            var pointer = NativeMemory.AllocZeroed((nuint)capacity, (nuint)sizeof(MetadataEntry));
            try { GC.AddMemoryPressure(newPressure); }
            catch { NativeMemory.Free(pointer); throw; }
            if (!IsInvalid)
            {
                Buffer.MemoryCopy((void*)handle, pointer, newPressure,
                    checked((long)Count * sizeof(MetadataEntry)));
                NativeMemory.Free((void*)handle);
                GC.RemoveMemoryPressure(pressure);
            }
            SetHandle((IntPtr)pointer);
            pressure = newPressure;
            Capacity = capacity;
        }

        internal MetadataEntry* Entries
        {
            get
            {
                if (IsClosed || IsInvalid) throw new ObjectDisposedException(nameof(MetadataRegistry));
                return (MetadataEntry*)handle;
            }
        }

        internal void Grow()
        {
            _ = Entries;
            Allocate(checked(Capacity * 2));
        }

        protected override bool ReleaseHandle()
        {
            NativeMemory.Free((void*)handle);
            if (pressure != 0) GC.RemoveMemoryPressure(pressure);
            pressure = 0;
            return true;
        }
    }

    /// <summary>Number of entries in the live owner; zero when no live owner remains.</summary>
    public readonly uint Count => owner is { IsClosed: false } value ? value.Count : 0;

    /// <summary>Allocate a native metadata registry with the requested initial capacity.</summary>
    public MetadataRegistry(uint capacity) => owner = new Owner(capacity);

    private readonly Owner RequireOwner() => owner is { IsClosed: false } value
        ? value : throw new ObjectDisposedException(nameof(MetadataRegistry));

    /// <summary>Append a metadata entry. As before, lookup returns the first matching key.</summary>
    public void Add(string key, object value)
    {
        var storage = RequireOwner();
        string str = value?.ToString() ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(key) >= MetadataEntry.KEY_SIZE)
            throw new ArgumentException($"Key '{key}' too long for {MetadataEntry.KEY_SIZE}-byte buffer.");
        if (Encoding.UTF8.GetByteCount(str) >= MetadataEntry.VALUE_SIZE)
            throw new ArgumentException($"Value '{str}' too long for {MetadataEntry.VALUE_SIZE}-byte buffer.");
        try
        {
            if (storage.Count == storage.Capacity) storage.Grow();
            MetadataEntry* entry = storage.Entries + storage.Count;
            if (!entry->TrySetKey(key) || !entry->TrySetValue(str))
                throw new InvalidOperationException("Metadata encoding changed unexpectedly.");
            storage.Count++;
        }
        finally { GC.KeepAlive(storage); }
    }

    /// <summary>Decode the value of the first matching metadata key, if present.</summary>
    public readonly bool TryGetValue(string key, out string? value)
    {
        value = null;
        if (Count == 0 || Encoding.UTF8.GetByteCount(key) >= MetadataEntry.KEY_SIZE) return false;
        var storage = RequireOwner();
        try
        {
            for (uint i = 0; i < storage.Count; i++)
            {
                var entry = storage.Entries + i;
                if (!MetadataEntry.KeyEquals(entry, key)) continue;
                value = Decode(MetadataEntry.GetValuePointer(entry), MetadataEntry.VALUE_SIZE);
                return true;
            }
            return false;
        }
        finally { GC.KeepAlive(storage); }
    }

    internal readonly bool TryReadEntry(uint index, out string key, out object? value)
    {
        key = string.Empty; value = null;
        if (index >= Count) return false;
        var storage = RequireOwner();
        try
        {
            var entry = storage.Entries + index;
            key = Decode(entry->Key, MetadataEntry.KEY_SIZE);
            value = Decode(entry->Value, MetadataEntry.VALUE_SIZE);
            return true;
        }
        finally { GC.KeepAlive(storage); }
    }

    private static string Decode(byte* pointer, int capacity)
    {
        var bytes = new ReadOnlySpan<byte>(pointer, capacity);
        int length = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(length < 0 ? bytes : bytes[..length]);
    }

    /// <summary>Borrow a pointer. Valid only while the owner is strongly rooted
    /// and no alias grows or disposes the buffer. Prefer TryGetByIndex.
    /// Call GC.KeepAlive(registry) after the final pointer access.</summary>
    public readonly MetadataEntry* GetEntryPointer(uint index)
    {
        var storage = RequireOwner();
        if (index >= storage.Count) throw new IndexOutOfRangeException();
        return storage.Entries + index;
    }

    /// <summary>Release the shared native owner; aliases must no longer access the backing storage.</summary>
    public void Dispose() => owner?.Dispose();
}
