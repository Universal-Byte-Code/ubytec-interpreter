using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

/// <summary>Logical, fixed-size aggregate content contract. Host-selected
/// static layouts and nominal claims must already have been resolved.
/// Native offsets, padding, authority and individual identity are NOT
/// content. A projection selects a value within a single individual.
/// This is a preparatory codec, not yet a portable opcode or wire section.</summary>
internal sealed class PortableAggregateContract
{
    internal const int MaxDepth = 32, MaxLeaves = 4096, MaxNodes = 8192, MaxFieldBytes = 256;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal abstract record Step
    {
        internal sealed record Field(string Name) : Step;
        internal sealed record Index(int Value) : Step;
    }

    private sealed record Node(PrimitiveType? Scalar, int Leaves, Node? Element = null,
        int Length = 0, (string Name, Node Type)[]? Fields = null);
    private readonly Node root;
    private readonly byte[] descriptor;
    internal const int MaxDescriptorBytes = 4 * 1024 * 1024;
    internal byte[] EncodeDescriptor() => (byte[])descriptor.Clone();
    internal string Fingerprint { get; }
    internal int CellCount => root.Leaves;
    internal int ByteCount => checked(CellCount * sizeof(ulong));

    private PortableAggregateContract(Node root, byte[] descriptor)
    {
        this.root = root;
        this.descriptor = descriptor;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-AGGREGATE-CONTENT-V0\0"u8);
        hash.AppendData(descriptor);
        Fingerprint = Convert.ToHexString(hash.GetHashAndReset());
    }

    // Incoming descriptors do not create trusted nominal declarations.
    // The host chooses independently resolved contracts, and the complete
    // canonical bytes must agree with one of those contracts.
    internal static PortableAggregateContract ResolveDescriptor(ReadOnlySpan<byte> bytes,
        IReadOnlyDictionary<string, PortableAggregateContract> admitted)
    {
        if (bytes.IsEmpty || bytes.Length > MaxDescriptorBytes)
            throw Invalid("Invalid aggregate descriptor extent.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("UBYTEC-AGGREGATE-CONTENT-V0\0"u8);
        hash.AppendData(bytes);
        string fingerprint = Convert.ToHexString(hash.GetHashAndReset());
        if (!admitted.TryGetValue(fingerprint, out var contract) ||
            contract.Fingerprint != fingerprint || !bytes.SequenceEqual(contract.descriptor))
            throw Invalid("Unknown or mismatched aggregate contract descriptor.");
        return contract;
    }

    internal static PortableAggregateContract Bind(StaticStorageLayout layout,
        NominalTypeCatalog catalog, IReadOnlyDictionary<Guid, NominalTypeUse> claims)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(claims);
        using var wire = new MemoryStream();
        void Append(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > MaxDescriptorBytes - wire.Length)
                throw Invalid("Aggregate descriptor byte limit.");
            wire.Write(bytes);
        }
        int nodes = MaxNodes;
        void Int(int value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            Append(bytes);
        }
        void Text(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxFieldBytes)
                throw Invalid("Invalid aggregate contract name extent.");
            byte[] bytes = Utf8.GetBytes(value);
            if (bytes.Length > MaxFieldBytes) throw Invalid("Invalid aggregate contract name extent.");
            Int(bytes.Length); Append(bytes);
        }
        Node Build(StaticStorageLayout current, int depth)
        {
            if (depth > MaxDepth || --nodes < 0)
                throw Invalid("Aggregate descriptor complexity limit.");
            if (current.Type.DesignationDepth != 0 ||
                (current.Type.Modifiers & (TypeModifiers.Nullable | TypeModifiers.NullableArray | TypeModifiers.NullableItems)) != 0)
                throw Invalid("Reference-bearing or nullable aggregate content is not admitted.");
            if (current.Element is { } element)
            {
                if (current.Length is not ulong count || count is < 1 or > MaxLeaves)
                    throw Invalid("Invalid fixed aggregate array extent.");
                Int(1); Int((int)count);
                var child = Build(element, depth + 1);
                long total = (long)child.Leaves * (long)count;
                if (total > MaxLeaves) throw Invalid("Aggregate content cell limit.");
                return new(null, (int)total, child, (int)count);
            }
            if (current.Type.Type == PrimitiveType.CustomType)
            {
                if (current.Type.ID is not Guid id || !claims.TryGetValue(id, out var claim))
                    throw Invalid("Aggregate nominal declaration is not admitted.");
                var declaration = catalog.Resolve(claim.Identity, claim.DefinitionDigest);
                if (claim.Identity.DeclarationId != id || claim.DesignationDepth != 0 ||
                    claim.FixedArraySize != 1 || declaration.Kind is not (NominalDeclarationKind.Struct or NominalDeclarationKind.Record))
                    throw Invalid("Invalid aggregate nominal binding.");
                if (current.Members.Count is < 1 or > MaxLeaves)
                    throw Invalid("Invalid aggregate field extent.");
                Int(2); Text(claim.Identity.Authority); Text(claim.Identity.Module); Text(claim.Identity.Version);
                Append(id.ToByteArray(bigEndian: true));
                Append(Convert.FromHexString(declaration.DefinitionDigest));
                Int(current.Members.Count);
                var fields = new (string Name, Node Type)[current.Members.Count];
                int leaves = 0;
                for (int i = 0; i < fields.Length; i++)
                {
                    var member = current.Members[i];
                    Text(member.Name);
                    var child = Build(member.Layout, depth + 1);
                    leaves = checked(leaves + child.Leaves);
                    if (leaves > MaxLeaves) throw Invalid("Aggregate content cell limit.");
                    fields[i] = (member.Name, child);
                }
                return new(null, leaves, Fields: fields);
            }
            var scalar = current.Type.Type;
            if (!PortableCallableTable.IsScalarSignatureType(scalar, 0, 1, false))
                throw Invalid("Unsupported aggregate scalar leaf.");
            Int(0); Int((byte)scalar);
            return new(scalar, 1);
        }
        var root = Build(layout, 0);
        if (root.Scalar.HasValue) throw Invalid("Aggregate contract requires an array or nominal aggregate.");
        return new(root, wire.ToArray());
    }

    // First executable aggregate profile: structurally self-describing fixed
    // scalar arrays. Nominal descriptors require a separate trusted catalog.
    internal static PortableAggregateContract DecodeStructural(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 16 || BinaryPrimitives.ReadInt32LittleEndian(bytes) != 1 ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]) != 0)
            throw Invalid("Executable aggregate descriptor requires a fixed scalar array.");
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
        int raw = BinaryPrimitives.ReadInt32LittleEndian(bytes[12..]);
        if (count is < 1 or > MaxLeaves || raw is < 0 or > 255 ||
            !PortableCallableTable.IsScalarSignatureType((PrimitiveType)raw, 0, 1, false))
            throw Invalid("Invalid executable aggregate array descriptor.");
        var result = Bind(StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new((PrimitiveType)raw), 1), (ulong)count),
            new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());
        if (!bytes.SequenceEqual(result.descriptor)) throw Invalid("Noncanonical aggregate array descriptor.");
        return result;
    }

    // The only construction paths are Bind (independent catalog/layout)
    // and DecodeStructural (self-describing scalar array). Nominal content
    // must enter a wire decoder via an explicit trusted contract table.
    internal void RequireExecutable()
    {
        if (root.Fields is null && root.Element?.Scalar is not null)
        {
            _ = DecodeStructural(descriptor);
            return;
        }
        // A bound logical contract supports heterogeneous flattened leaves.
        // Dynamic selection and component pipes retain their separate
        // homogeneous-array checks.
        if (root.Scalar.HasValue || CellCount is < 1 or > MaxLeaves)
            throw Invalid("Invalid executable aggregate content.");
    }

    // Canonical flattened ordinal -> logical projection path. This is
    // not a native byte address; nested fields preserve their declaration
    // order independently of native layout and padding.
    internal IReadOnlyList<Step> PathForLeaf(int index)
    {
        if ((uint)index >= (uint)CellCount) throw Invalid("Aggregate leaf index out of range.");
        var path = new List<Step>();
        Node node = root;
        while (node.Scalar is null)
        {
            if (node.Element is { } element)
            {
                path.Add(new Step.Index(index / element.Leaves));
                index %= element.Leaves;
                node = element;
            }
            else
            {
                bool found = false;
                foreach (var field in node.Fields!)
                {
                    if (index < field.Type.Leaves)
                    {
                        path.Add(new Step.Field(field.Name));
                        node = field.Type;
                        found = true;
                        break;
                    }
                    index -= field.Type.Leaves;
                }
                if (!found) throw Invalid("Invalid aggregate leaf path.");
            }
        }
        return path.AsReadOnly();
    }

    internal PrimitiveType ArrayElementType => root.Element?.Scalar ?? throw Invalid("Dynamic selection requires a homogeneous scalar array.");

    internal int CheckedIndex(RuntimeCellValue value)
    {
        _ = ArrayElementType;
        if (!RuntimeCellOperand.IsInteger(value.Type) || value.Visibility != PortableEventVisibility.Public ||
            value.UnsignedBits >= (ulong)CellCount)
            throw Invalid("Array index outside admitted extent or invalid index type.");
        return (int)value.UnsignedBits;
    }

    internal PrimitiveType LeafType(int index)
    {
        if ((uint)index >= (uint)CellCount) throw Invalid("Aggregate leaf index out of range.");
        Node node = root;
        while (node.Scalar is null)
        {
            if (node.Element is { } element)
            {
                index %= element.Leaves;
                node = element;
            }
            else
            {
                foreach (var field in node.Fields!)
                {
                    if (index < field.Type.Leaves) { node = field.Type; break; }
                    index -= field.Type.Leaves;
                }
            }
        }
        return node.Scalar.Value;
    }

    internal RuntimeCellValue ReadLeaf(ReadOnlySpan<byte> bytes, int index)
    {
        Validate(bytes);
        var primitive = LeafType(index);
        return new(primitive, BinaryPrimitives.ReadInt64LittleEndian(bytes[(index * 8)..]));
    }

    internal (int Offset, PrimitiveType Primitive) Locate(IReadOnlyList<Step> path)
    {
        if (path.Count is < 1 or > MaxDepth) throw Invalid("Invalid aggregate projection extent.");
        Node node = root;
        int offset = 0;
        foreach (var step in path)
        {
            switch (step)
            {
                case Step.Index index when node.Element is { } child && (uint)index.Value < (uint)node.Length:
                    offset += index.Value * child.Leaves;
                    node = child;
                    break;
                case Step.Field field when node.Fields is { } fields:
                    bool found = false;
                    foreach (var candidate in fields)
                    {
                        if (StringComparer.Ordinal.Equals(candidate.Name, field.Name))
                        {
                            node = candidate.Type; found = true; break;
                        }
                        offset += candidate.Type.Leaves;
                    }
                    if (!found) throw Invalid("Unknown aggregate field.");
                    break;
                default: throw Invalid("Projection does not match the aggregate shape.");
            }
        }
        return node.Scalar is PrimitiveType primitive ? (offset, primitive)
            : throw Invalid("Scalar projection required.");
    }

    internal byte[] Encode(IReadOnlyList<RuntimeCellValue> cells)
    {
        if (cells.Count != CellCount) throw Invalid("Aggregate content extent mismatch.");
        byte[] bytes = new byte[ByteCount];
        int index = 0;
        Visit(root, primitive =>
        {
            var cell = cells[index];
            if (cell.Type != primitive || cell.Visibility != PortableEventVisibility.Public ||
                RuntimeCellOperand.Canonical(primitive, cell.UnsignedBits) != cell.UnsignedBits)
                throw Invalid("Invalid or confidential aggregate leaf.");
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(index++ * 8), cell.UnsignedBits);
        });
        return bytes;
    }

    internal void Validate(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != ByteCount) throw Invalid("Aggregate content extent mismatch.");
        int index = 0;
        ValidateNode(root, bytes, ref index);
    }

    private static void ValidateNode(Node node, ReadOnlySpan<byte> bytes, ref int index)
    {
        if (node.Scalar is PrimitiveType primitive)
        {
            ulong bits = BinaryPrimitives.ReadUInt64LittleEndian(bytes[(index++ * 8)..]);
            if (RuntimeCellOperand.Canonical(primitive, bits) != bits)
                throw Invalid("Noncanonical aggregate leaf.");
        }
        else if (node.Element is { } element)
            for (int i = 0; i < node.Length; i++) ValidateNode(element, bytes, ref index);
        else
            foreach (var field in node.Fields!) ValidateNode(field.Type, bytes, ref index);
    }

    internal RuntimeCellValue Read(ReadOnlySpan<byte> bytes, IReadOnlyList<Step> path)
    {
        Validate(bytes);
        var (offset, primitive) = Locate(path);
        return new(primitive, BinaryPrimitives.ReadInt64LittleEndian(bytes[(offset * 8)..]));
    }

    internal byte[] Replace(ReadOnlySpan<byte> bytes, IReadOnlyList<Step> path, RuntimeCellValue value)
    {
        Validate(bytes);
        var (offset, primitive) = Locate(path);
        if (value.Type != primitive || value.Visibility != PortableEventVisibility.Public ||
            RuntimeCellOperand.Canonical(primitive, value.UnsignedBits) != value.UnsignedBits)
            throw Invalid("Invalid aggregate replacement leaf.");
        byte[] result = bytes.ToArray();
        BinaryPrimitives.WriteUInt64LittleEndian(result.AsSpan(offset * 8), value.UnsignedBits);
        return result;
    }

    private static void Visit(Node node, Action<PrimitiveType> visit)
    {
        if (node.Scalar is PrimitiveType scalar) visit(scalar);
        else if (node.Element is { } element)
            for (int i = 0; i < node.Length; i++) Visit(element, visit);
        else
            foreach (var field in node.Fields!) Visit(field.Type, visit);
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
