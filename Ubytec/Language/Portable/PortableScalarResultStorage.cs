using System.Collections;

namespace Ubytec.Language.Portable;

/// <summary>Trusted host results stored independently of the retired
/// execution session. Secret results are encrypted even when null; their
/// public projection never distinguishes void/trap/value.</summary>
internal sealed class PortableScalarResultStorage : IReadOnlyList<ulong?>, IDisposable
{
    private sealed record Cell(ulong? Value);
    private readonly PortableProtectedSequence<Cell> cells = new();
    internal IReadOnlyList<PortableScalarResultProjection> PublicResults { get; }

    internal PortableScalarResultStorage(IReadOnlyList<ulong?> values,
        IReadOnlyList<PortableRuntimeContextId> contexts,
        Func<PortableRuntimeContextId, PortableEventVisibility> visibility)
    {
        if (values.Count != contexts.Count)
            throw new InvalidDataException("Result context count mismatch.");
        try
        {
            var projection = new PortableScalarResultProjection[values.Count];
            for (int i = 0; i < values.Count; i++)
            {
                var label = visibility(contexts[i]);
                PortableResourceCipher.ValidateVisibility(label);
                bool secret = label == PortableEventVisibility.Secret;
                ulong? value = values[i];
                cells.Add(new Cell(value), secret);
                projection[i] = new(contexts[i], label, secret ? null : value);
            }
            cells.Seal();
            PublicResults = Array.AsReadOnly(projection);
        }
        catch { cells.Dispose(); throw; }
    }

    public int Count => cells.Count;
    public ulong? this[int index] => cells[index].Value;
    public IEnumerator<ulong?> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Dispose() => cells.Dispose();
}
