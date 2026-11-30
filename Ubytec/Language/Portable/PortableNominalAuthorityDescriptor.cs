using System.Text;
using Ubytec.Language.Syntax.TypeSystem;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

// Portable *requests*, not grants. No host-selected read/write ceiling,
// origin list, runtime handle or ownership claim is serialized here.
internal sealed record PortableNominalAuthorityUseDescriptor(int Function, int Pc, int Argument,
    string Name, PortableNominalCapabilityKind Kind, PortableEntityTypeEntry Subject);

internal sealed record PortableNominalAuthorityDescriptor(
    IReadOnlyList<PortableNominalAuthorityUseDescriptor> Uses,
    IReadOnlyList<PortableNominalCapabilityDelegation> Edges)
{
    private const int Max = PortableTypedFlow.MaxInstructions;
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static PortableNominalAuthorityDescriptor FromRequests(
        IEnumerable<PortableNominalLoanRequest> loans, IEnumerable<PortableNominalReturnRequest> returns,
        IEnumerable<PortableNominalCapabilityDelegation> edges) => new(
        loans.Select(r => new PortableNominalAuthorityUseDescriptor(r.Function, r.Pc, r.Argument,
            r.Authority, PortableNominalCapabilityKind.Loan, PortableEntityTypeEntry.FromSemantic(r.Subject)))
        .Concat(returns.Select(r => new PortableNominalAuthorityUseDescriptor(r.Function, r.Pc, -1,
            r.Authority, PortableNominalCapabilityKind.Exposure, PortableEntityTypeEntry.FromSemantic(r.Subject))))
        .Take(Max + 1).ToArray(), edges.Take(Max + 1).ToArray());

    private static bool ValidName(string name) => name is { Length: > 0 and <= 1024 } &&
        (char.IsAsciiLetter(name[0]) || name[0] == '_') &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal byte[] Encode()
    {
        if (Uses.Count > Max || Edges.Count > Max) throw new InvalidDataException("Authority descriptor extent.");
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Utf8, leaveOpen: true);
        void Name(string name)
        {
            if (!ValidName(name)) throw new InvalidDataException("Invalid authority descriptor name.");
            writer.Write((ushort)name.Length);
            writer.Write(Utf8.GetBytes(name));
        }
        writer.Write(0u); // descriptor version
        writer.Write(Uses.Count);
        writer.Write(Edges.Count);
        foreach (var use in Uses.OrderBy(x => x.Function).ThenBy(x => x.Pc).ThenBy(x => x.Argument)
            .ThenBy(x => x.Name, StringComparer.Ordinal))
        {
            writer.Write(use.Function); writer.Write(use.Pc); writer.Write(use.Argument);
            Name(use.Name); writer.Write((byte)use.Kind);
            byte[] type = use.Subject.Encode();
            writer.Write((ushort)type.Length); writer.Write(type);
            if (buffer.Length > MaxBytes) throw new InvalidDataException("Authority descriptor byte limit.");
        }
        foreach (var edge in Edges.OrderBy(x => x.Caller).ThenBy(x => x.Pc).ThenBy(x => x.Callee)
            .ThenBy(x => x.ChildName, StringComparer.Ordinal))
        {
            writer.Write(edge.Caller); writer.Write(edge.Pc); writer.Write(edge.Callee);
            Name(edge.ChildName); Name(edge.ParentName);
            writer.Write(edge.Limit is { } limit ? (byte)limit : (byte)0);
            if (buffer.Length > MaxBytes) throw new InvalidDataException("Authority descriptor byte limit.");
        }
        return buffer.ToArray();
    }

    internal static PortableNominalAuthorityDescriptor Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length is < 12 or > MaxBytes) throw new InvalidDataException("Authority descriptor byte extent.");
        using var stream = new MemoryStream(payload.ToArray(), writable: false);
        using var reader = new BinaryReader(stream, Utf8);
        byte[] Bytes(int length)
        {
            var bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new InvalidDataException("Truncated authority descriptor.");
            return bytes;
        }
        string Name()
        {
            int length = reader.ReadUInt16();
            if (length is < 1 or > 1024) throw new InvalidDataException("Authority name extent.");
            string name = Utf8.GetString(Bytes(length));
            if (!ValidName(name)) throw new InvalidDataException("Invalid authority name.");
            return name;
        }
        try
        {
            if (reader.ReadUInt32() != 0) throw new InvalidDataException("Authority descriptor version.");
            int useCount = reader.ReadInt32(), edgeCount = reader.ReadInt32();
            if (useCount is < 0 or > Max || edgeCount is < 0 or > Max)
                throw new InvalidDataException("Authority descriptor count.");
            var uses = new PortableNominalAuthorityUseDescriptor[useCount];
            var edges = new PortableNominalCapabilityDelegation[edgeCount];
            for (int i = 0; i < uses.Length; i++)
            {
                int function = reader.ReadInt32(), pc = reader.ReadInt32(), argument = reader.ReadInt32();
                string name = Name();
                var kind = (PortableNominalCapabilityKind)reader.ReadByte();
                int size = reader.ReadUInt16();
                if (size is < PortableEntityTypeEntry.MinEncodedSize or > PortableEntityTypeEntry.MaxEncodedSize)
                    throw new InvalidDataException("Authority subject extent.");
                uses[i] = new(function, pc, argument, name, kind, PortableEntityTypeEntry.Decode(Bytes(size)));
            }
            for (int i = 0; i < edges.Length; i++)
            {
                int caller = reader.ReadInt32(), pc = reader.ReadInt32(), callee = reader.ReadInt32();
                string child = Name(), parent = Name();
                byte limit = reader.ReadByte();
                if (limit > (byte)(PortableLoanAccess.Read | PortableLoanAccess.Write))
                    throw new InvalidDataException("Authority attenuation flags.");
                edges[i] = new(caller, pc, parent, callee, child, limit == 0 ? null : (PortableLoanAccess)limit);
            }
            var descriptor = new PortableNominalAuthorityDescriptor(Array.AsReadOnly(uses), Array.AsReadOnly(edges));
            if (stream.Position != stream.Length || !payload.SequenceEqual(descriptor.Encode()))
                throw new InvalidDataException("Noncanonical authority descriptor.");
            return descriptor;
        }
        catch (Exception error) when (error is EndOfStreamException or DecoderFallbackException)
        {
            throw new InvalidDataException("Malformed authority descriptor.", error);
        }
    }

    // This verifies the structural/type contract against the exact normalized
    // executable. It deliberately does not issue ownership or infer permissions.
    internal void Verify(IReadOnlyList<PortableTypedFunction> functions)
    {
        if (Uses.Count > Max || Edges.Count > Max) throw new InvalidDataException("Authority descriptor extent.");
        PortableTypedInstruction Site(int function, int pc)
        {
            if ((uint)function >= (uint)functions.Count || (uint)pc >= (uint)functions[function].Code.Count)
                throw new InvalidDataException("Authority descriptor site outside executable.");
            return functions[function].Code[pc];
        }
        var sites = new HashSet<(int, int, int)>();
        var slots = new Dictionary<(int, string), (PortableNominalCapabilityKind, PortableEntityTypeEntry)>();
        foreach (var use in Uses)
        {
            var instruction = Site(use.Function, use.Pc);
            if (!ValidName(use.Name) || use.Subject.DesignationDepth != 1 || use.Subject.HasCommonDomains ||
                !sites.Add((use.Function, use.Pc, use.Argument)))
                throw new InvalidDataException("Invalid or duplicate authority use.");
            if (use.Kind == PortableNominalCapabilityKind.Loan)
            {
                if (instruction.Operation != Op.Call || (uint)instruction.Argument >= (uint)functions.Count ||
                    (uint)use.Argument >= (uint)functions[instruction.Argument].ArgumentCount ||
                    functions[instruction.Argument].Bindings[use.Argument] != use.Subject)
                    throw new InvalidDataException("Authority loan does not match exact call argument.");
            }
            else if (use.Kind != PortableNominalCapabilityKind.Exposure || use.Argument != -1 ||
                instruction.Operation != Op.Return || functions[use.Function].Result != use.Subject)
                throw new InvalidDataException("Authority exposure does not match exact return.");
            var key = (use.Function, use.Name);
            var signature = (use.Kind, use.Subject);
            if (slots.TryGetValue(key, out var previous) && previous != signature)
                throw new InvalidDataException("Conflicting authority descriptor slot.");
            slots[key] = signature;
        }
        var localCounts = slots.Keys.GroupBy(k => k.Item1).ToDictionary(g => g.Key, g => g.Count());
        for (int function = 0; function < functions.Count; function++)
            foreach (var instruction in functions[function].Code)
                if (instruction.Operation is Op.Surrender or Op.CapabilityActive &&
                    (uint)instruction.Argument >= (uint)localCounts.GetValueOrDefault(function))
                    throw new InvalidDataException("Capability operation does not identify a declared local authority slot.");
        var destinations = new HashSet<(int, int, int, string)>();
        foreach (var edge in Edges)
        {
            var instruction = Site(edge.Caller, edge.Pc);
            if (instruction.Operation != Op.Call || instruction.Argument != edge.Callee ||
                !slots.TryGetValue((edge.Caller, edge.ParentName), out var parent) ||
                !slots.TryGetValue((edge.Callee, edge.ChildName), out var child) ||
                parent != child || parent.Item1 != PortableNominalCapabilityKind.Loan ||
                !destinations.Add((edge.Caller, edge.Pc, edge.Callee, edge.ChildName)) ||
                edge.Limit is { } limit && (limit == PortableLoanAccess.None ||
                    (limit & ~(PortableLoanAccess.Read | PortableLoanAccess.Write)) != 0))
                throw new InvalidDataException("Invalid authority descriptor delegation.");
        }
    }
}
