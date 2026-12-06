using System.Collections;

namespace Ubytec.Language.Portable;

// Serial, append-only logical positions with mutable internal projection
// slots. Unlike List<T>, growth never copies the entire journal. Pages
// remain managed memory; this is not durable storage or history retirement.
internal sealed class PortableJournalPages<T>
{
    internal const int PageShift = 8;
    internal const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;
    private readonly List<T[]> pages = new();
    private HashSet<T[]>? sharedFullPages;
    internal int Count { get; private set; }

    internal T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            return pages[index >> PageShift][index & PageMask];
        }
        set
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            int page = index >> PageShift;
            var rows = pages[page];
            if (sharedFullPages?.Remove(rows) == true)
            {
                rows = (T[])rows.Clone();
                pages[page] = rows;
            }
            rows[index & PageMask] = value;
        }
    }

    // A snapshot owns only its page directory and a copy of the partial
    // tail. Full pages cannot grow and are copied before later replacement.
    // The returned view owns no reference to the mutable journal.
    internal IReadOnlyList<T> CapturePrefix()
    {
        int count = Count;
        if (count == 0) return Array.Empty<T>();
        int full = count >> PageShift;
        int tail = count & PageMask;
        var directory = new T[full + (tail == 0 ? 0 : 1)][];
        if (full != 0)
        {
            var shared = sharedFullPages ??= new();
            for (int i = 0; i < full; ++i)
            {
                directory[i] = pages[i];
                shared.Add(directory[i]);
            }
        }
        if (tail != 0) directory[full] = pages[full].AsSpan(0, tail).ToArray();
        return new Prefix(directory, count);
    }

    private sealed class Prefix(T[][] directory, int count) : IReadOnlyList<T>
    {
        public int Count => count;
        public T this[int index] => (uint)index < (uint)count
            ? directory[index >> PageShift][index & PageMask]
            : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < count; ++i) yield return this[i];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal void Add(T value)
    {
        int position = Count;
        int next = checked(position + 1);
        int page = position >> PageShift;
        int slot = position & PageMask;
        if (page == pages.Count)
            pages.Add(new T[page == 0 ? 4 : PageSize]);
        var rows = pages[page];
        // Small sessions retain the footprint of a small ordinary list.
        // Only the first page can grow, and never beyond PageSize.
        if (slot == rows.Length)
        {
            Array.Resize(ref rows, Math.Min(PageSize, rows.Length * 2));
            pages[page] = rows;
        }
        rows[slot] = value;
        Count = next;
    }
}
