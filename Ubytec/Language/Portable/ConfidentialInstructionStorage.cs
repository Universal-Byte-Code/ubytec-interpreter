using System.Buffers.Binary;
using Ubytec.Language.Operations;

namespace Ubytec.Language.Portable;

/// <summary>Sealed lowered instruction descriptors and selection targets.
/// Literals are read from resident code; block contracts have a separate
/// owner. The payload factory must not capture the original decoded graph.
/// The digest and function index identify the entire residence, not a site.
/// </summary>
internal sealed class ConfidentialInstructionStorage<TPayload> : IDisposable
{
    private const int Width = 7;
    private readonly ConfidentialPlaintextBuffer bytes;
    private readonly string digest;
    private readonly uint function;
    private readonly Func<PortableInstructionOccurrence, TPayload> payload;
    internal IReadOnlyList<RuntimeInstructionSite<TPayload>> Sites { get; }

    internal ConfidentialInstructionStorage(IReadOnlyList<RuntimeInstructionSite<TPayload>> sites,
        Func<TPayload, PortableInstructionOccurrence> identify,
        Func<PortableInstructionOccurrence, TPayload> payload,
        ConfidentialPlaintextMemory memory)
    {
        if (memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new ArgumentOutOfRangeException(nameof(memory));
        if (sites.Count == 0) throw new InvalidDataException("Empty resident instruction plan.");
        var first = identify(sites[0].Payload);
        digest = first.ExecutableDigest;
        function = first.FunctionIndex;
        this.payload = payload;
        long words = (long)Width * sites.Count;
        foreach (var site in sites) words += site.Selection?.Cases.Count ?? 0;
        if (words > PortableModuleFormat.MaxModuleBytes / sizeof(int))
            throw new InvalidDataException("Resident instruction metadata exceeds limit.");
        bytes = ConfidentialPlaintextBuffer.CreateModuleImage(checked((int)words * sizeof(int)), memory);
        try
        {
            int cursor = checked(Width * sites.Count);
            for (int i = 0; i < sites.Count; i++)
            {
                var site = sites[i];
                var id = identify(site.Payload);
                if (id.ExecutableDigest != digest || id.FunctionIndex != function ||
                    site.EnterContract is not null || site.ExitContract is not null)
                    throw new InvalidDataException("Inconsistent resident instruction metadata.");
                int d = i * Width;
                Write(d, site.Operation is { } operation ? (int)operation.Kind : -1);
                Write(d + 1, site.Operation?.Argument ?? 0);
                Write(d + 2, site.Operation?.Opcode ?? 0);
                Write(d + 3, checked((int)id.InstructionOffset));
                Write(d + 4, site.Selection?.Fallback ?? 0);
                Write(d + 5, site.Selection?.Cases.Count ?? -1);
                Write(d + 6, cursor);
                if (site.Selection is { } selection)
                    foreach (var entry in selection.Cases)
                    {
                        if (entry.Cell != 0)
                            throw new InvalidDataException("Resident selection requires redacted case literals.");
                        Write(cursor++, entry.Target);
                    }
            }
            bytes.SealReadOnly();
            Sites = new ConfidentialMetadataView<RuntimeInstructionSite<TPayload>>(sites.Count, ReadSite);
        }
        catch { bytes.Dispose(); throw; }
    }

    private RuntimeInstructionSite<TPayload> ReadSite(int index)
    {
        int d = index * Width;
        int kind = Read(d);
        CoreInstruction? operation = kind == -1 ? null :
            new CoreInstruction((CoreInstructionKind)kind, Read(d + 1), checked((byte)Read(d + 2)));
        int count = Read(d + 5);
        RuntimeSelection? selection = count < 0 ? null : new RuntimeSelection(Read(d + 4),
            new ConfidentialMetadataView<(ulong Cell, int Target)>(count, i => (0UL, Read(Read(d + 6) + i))));
        return new RuntimeInstructionSite<TPayload>(operation,
            payload(new PortableInstructionOccurrence(digest, function, checked((uint)Read(d + 3)))), selection);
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
