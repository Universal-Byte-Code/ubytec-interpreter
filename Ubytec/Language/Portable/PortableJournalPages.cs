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
            pages[index >> PageShift][index & PageMask] = value;
        }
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
