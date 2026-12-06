using System.Collections;

namespace Ubytec.Language.Portable;

// Serial, append-only logical positions with mutable internal projection
// slots. Unlike List<T>, growth never copies the entire journal. Pages
// remain managed memory; this is not durable storage or history retirement.
internal sealed class PortableSegmentedJournalPages<T>
{
    internal const int PageShift = 8;
    internal const int PageSize = 1 << PageShift;
    private const int PageMask = PageSize - 1;
    // Ordinary pages preserve the existing array representation. Only a
    // bulk append can introduce a run page. Run ends are exclusive offsets,
    // independent of the logical positions encoded by the stored value.
    private readonly List<object> pages = new();
    private HashSet<T[]>? sharedFullPages;
    internal int Count { get; private set; }

    private sealed class RunPage
    {
        private readonly List<(int End, T Value)> runs = new();
        internal int Count => runs.Count == 0 ? 0 : runs[^1].End;
        internal int StoredReferences => runs.Count;
        internal void Append(T value, int count) => runs.Add((Count + count, value));

        internal T Read(int slot)
        {
            int lo = 0, hi = runs.Count - 1;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (slot < runs[mid].End) hi = mid;
                else lo = mid + 1;
            }
            return runs[lo].Value;
        }

        internal RunPage Copy()
        {
            var copy = new RunPage();
            copy.runs.AddRange(runs);
            return copy;
        }

        internal T[] Expand()
        {
            var rows = new T[PageSize];
            int start = 0;
            foreach (var run in runs)
            {
                rows.AsSpan(start, run.End - start).Fill(run.Value);
                start = run.End;
            }
            return rows;
        }
    }

    private static T Read(object page, int slot) =>
        page is T[] rows ? rows[slot] : ((RunPage)page).Read(slot);

    // Diagnostic only: number of occupied backing entries, not byte size.
    internal int StoredReferences
    {
        get
        {
            int result = 0;
            for (int i = 0; i < pages.Count; i++)
                result += pages[i] is RunPage run ? run.StoredReferences :
                    Math.Min(PageSize, Count - (i << PageShift));
            return result;
        }
    }

    internal T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            return Read(pages[index >> PageShift], index & PageMask);
        }
        set
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            int page = index >> PageShift;
            T[] rows;
            if (pages[page] is RunPage run)
            {
                // A projection replacement must not alter a captured prefix.
                // Promote only this page, never the segment or the whole journal.
                rows = run.Expand();
                pages[page] = rows;
            }
            else
            {
                rows = (T[])pages[page];
                if (sharedFullPages?.Remove(rows) == true)
                {
                    rows = (T[])rows.Clone();
                    pages[page] = rows;
                }
            }
            rows[index & PageMask] = value;
        }
    }

    // A snapshot owns only its page directory and a copy of the partial
    // tail. Full run pages are immutable: replacement promotes the live
    // directory entry. Full array pages retain the existing copy-on-write.
    internal IReadOnlyList<T> CapturePrefix()
    {
        int count = Count;
        if (count == 0) return Array.Empty<T>();
        int full = count >> PageShift;
        int tail = count & PageMask;
        var directory = new object[full + (tail == 0 ? 0 : 1)];
        if (full != 0)
        {
            for (int i = 0; i < full; ++i)
            {
                directory[i] = pages[i];
                if (pages[i] is T[] rows)
                    (sharedFullPages ??= new()).Add(rows);
            }
        }
        if (tail != 0)
            directory[full] = pages[full] is RunPage run ? run.Copy() :
                ((T[])pages[full]).AsSpan(0, tail).ToArray();
        return new Prefix(directory, count);
    }

    private sealed class Prefix(object[] directory, int count) : IReadOnlyList<T>
    {
        public int Count => count;
        public T this[int index] => (uint)index < (uint)count
            ? Read(directory[index >> PageShift], index & PageMask)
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
        if (pages[page] is RunPage run)
            run.Append(value, 1);
        else
        {
            var rows = (T[])pages[page];
            // Small sessions retain the footprint of a small ordinary list.
            // Only the first page can grow, and never beyond PageSize.
            if (slot == rows.Length)
            {
                Array.Resize(ref rows, Math.Min(PageSize, rows.Length * 2));
                pages[page] = rows;
            }
            rows[slot] = value;
        }
        Count = next;
    }

    // One stored value per intersected page for the repeated interval,
    // including unaligned starts and tails. A scalar prefix is converted
    // at most once per page; no equality/aliasing assumptions about T.
    internal void AddRepeated(T value, int count)
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        int end = checked(Count + count);
        while (Count < end)
        {
            int page = Count >> PageShift;
            int slot = Count & PageMask;
            int length = Math.Min(PageSize - slot, end - Count);
            RunPage run;
            if (page == pages.Count)
            {
                run = new RunPage();
                pages.Add(run);
            }
            else if (pages[page] is RunPage existing)
                run = existing;
            else
            {
                var rows = (T[])pages[page];
                run = new RunPage();
                for (int i = 0; i < slot; i++) run.Append(rows[i], 1);
                pages[page] = run;
            }
            run.Append(value, length);
            Count += length;
        }
    }
}
