using System.Collections;
using System.Text.Json;

namespace Ubytec.Language.Portable;

internal readonly record struct PortableSnapshotContext(ulong Ordinal, string Status, bool Clock,
    bool Timer, ulong? Deadline, PortableEventVisibility Visibility);

/// <summary>Owned typed context history. Secret rows use independent binary
/// authenticated storage. The former textual interface is diagnostic only.</summary>
internal sealed class PortableSnapshotContexts : IReadOnlyList<string>, IDisposable
{
    private readonly PortableProtectedSequence<PortableSnapshotContext> rows = new();

    internal void Add(PortableSnapshotContext row)
    {
        PortableResourceCipher.ValidateVisibility(row.Visibility);
        rows.Add(row, row.Visibility == PortableEventVisibility.Secret);
    }

    internal void Seal() => rows.Seal();
    internal PortableSnapshotContext Read(int index) => rows[index];
    public int Count => rows.Count;

    public string this[int index]
    {
        get
        {
            var row = Read(index);
            return row.Visibility == PortableEventVisibility.Secret
                ? JsonSerializer.Serialize(new { row.Ordinal, row.Status, row.Clock, row.Timer, row.Deadline, row.Visibility })
                : JsonSerializer.Serialize(new { row.Ordinal, row.Status, row.Clock, row.Timer, row.Deadline });
        }
    }

    internal static bool ReplayEquals(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count) return false;
        if (left is not PortableSnapshotContexts a || right is not PortableSnapshotContexts b)
            return left.SequenceEqual(right, StringComparer.Ordinal);
        for (int i = 0; i < a.Count; ++i)
            if (a.Read(i) != b.Read(i)) return false;
        return true;
    }

    public IEnumerator<string> GetEnumerator()
    {
        for (int i = 0; i < Count; ++i) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Dispose() => rows.Dispose();
}
