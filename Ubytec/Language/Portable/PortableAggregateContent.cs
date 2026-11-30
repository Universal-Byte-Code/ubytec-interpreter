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
        int Length = 0, (string Name, Node Type)[]? Fields = null,
        int DescriptorStart = 0, int DescriptorLength = 0, int CompoundCount = 0,
        NominalTypeIdentity? Owner = null, bool RequiresOwnedAdmission = false);
    private readonly Node root;
    private readonly byte[] descriptor;
    internal const int MaxSubtreeOrdinals = MaxDepth * MaxLeaves;
    internal const int MaxDescriptorBytes = 4 * 1024 * 1024;
    internal byte[] EncodeDescriptor() => (byte[])descriptor.Clone();
    internal string Fingerprint { get; }
    internal int CellCount => root.Leaves;
    internal bool RequiresOwnedAdmission => root.RequiresOwnedAdmission;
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
        NominalTypeCatalog catalog, IReadOnlyDictionary<Guid, NominalTypeUse> claims,
        IReadOnlySet<Guid>? restrictedDeclarations = null)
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
            int start = checked((int)wire.Length);
            Node Finish(Node node) => node with
            {
                RequiresOwnedAdmission = node.RequiresOwnedAdmission ||
                    node.Element?.RequiresOwnedAdmission == true ||
                    node.Fields?.Any(f => f.Type.RequiresOwnedAdmission) == true,
                DescriptorStart = start,
                DescriptorLength = checked((int)wire.Length - start),
                CompoundCount = node.Scalar.HasValue ? 0 : checked(1 + (node.Element is { } e
                    ? e.CompoundCount * node.Length : node.Fields!.Sum(f => f.Type.CompoundCount)))
            };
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
                return Finish(new(null, (int)total, child, (int)count));
            }
            if (current.Type.Type == PrimitiveType.CustomType)
            {
                if (current.Type.ID is not Guid id || !claims.TryGetValue(id, out var claim))
                    throw Invalid("Aggregate nominal declaration is not admitted.");
                var declaration = catalog.Resolve(claim.Identity, claim.DefinitionDigest);
                if (claim.Identity.DeclarationId != id || claim.DesignationDepth != 0 ||
                    claim.FixedArraySize != 1 || declaration.Kind is not (NominalDeclarationKind.Struct or NominalDeclarationKind.Record or NominalDeclarationKind.Class))
                    throw Invalid("Invalid aggregate nominal binding.");
                if (current.Members.Count is < 1 or > MaxLeaves)
                    throw Invalid("Invalid aggregate field extent.");
                // Preserve existing struct/record wire identities; class
                // content has a separate descriptor tag even when its
                // exact layout matches an inline struct.
                bool restricted = restrictedDeclarations?.Contains(id) == true;
                // Separate canonical tags prevent a restricted contract from
                // being confused with an unowned nominal layout.
                Int(restricted ? declaration.Kind == NominalDeclarationKind.Class ? 5 : 4 :
                    declaration.Kind == NominalDeclarationKind.Class ? 3 : 2);
                Text(claim.Identity.Authority); Text(claim.Identity.Module); Text(claim.Identity.Version);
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
                return Finish(new(null, leaves, Fields: fields, Owner: declaration.Identity,
                    RequiresOwnedAdmission: restricted));
            }
            var scalar = current.Type.Type;
            if (!PortableCallableTable.IsScalarSignatureType(scalar, 0, 1, false))
                throw Invalid("Unsupported aggregate scalar leaf.");
            Int(0); Int((byte)scalar);
            return Finish(new(scalar, 1));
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

    // Each selection is bound to the exact original contract and a
    // canonical logical path, not merely a flattened storage interval.
    // In particular a one-field wrapper and its child may have identical
    // storage extents while denoting distinct individuals.
    internal sealed class Selection : IEquatable<Selection>
    {
        private readonly PortableAggregateContract parent;
        private readonly IReadOnlyList<Step> steps;
        private Selection(PortableAggregateContract parent, IReadOnlyList<Step> steps,
            string path, int offset, Node node)
        {
            this.parent = parent;
            this.steps = steps;
            Path = path;
            Offset = offset;
            CellCount = node.Leaves;
            Primitive = node.Scalar;
            if (node.Scalar is null)
                Contract = new(Rebase(node, node.DescriptorStart),
                    parent.descriptor.AsSpan(node.DescriptorStart, node.DescriptorLength).ToArray());
        }

        internal string ParentFingerprint => parent.Fingerprint;
        internal int ParentByteCount => parent.ByteCount;
        internal PortableAggregateContract RootContract => parent;
        internal string Path { get; }
        internal IReadOnlyList<Step> Steps => steps;
        internal int Offset { get; }
        internal int CellCount { get; }
        internal PrimitiveType? Primitive { get; }
        internal PortableAggregateContract? Contract { get; }

        public bool Equals(Selection? other) => other is not null &&
            ParentFingerprint == other.ParentFingerprint && Path == other.Path;
        public override bool Equals(object? obj) => obj is Selection other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(ParentFingerprint, Path);

        internal static Selection Bind(PortableAggregateContract parent, IReadOnlyList<Step> path)
        {
            var owned = Array.AsReadOnly(path.Take(MaxDepth + 1).ToArray());
            var (offset, node, key) = parent.LocateNode(owned);
            return new(parent, owned, key, offset, node);
        }

        // This is a containment predicate, not an authority grant. A loan
        // adapter must additionally match the live parent individual.
        internal bool Contains(Selection other) =>
            ParentFingerprint == other.ParentFingerprint &&
            other.Path.StartsWith(Path, StringComparison.Ordinal) &&
            other.Offset >= Offset && other.Offset + other.CellCount <= Offset + CellCount;

        internal Selection Descend(Selection relative)
        {
            if (Contract is null || relative.ParentFingerprint != Contract.Fingerprint)
                throw Invalid("Relative selection contract mismatch.");
            return Descend(relative.steps);
        }

        internal Selection Descend(IReadOnlyList<Step> suffix)
        {
            if (suffix.Count == 0 || suffix.Count > MaxDepth - steps.Count || Contract is null)
                throw Invalid("Invalid aggregate descendant path.");
            return Bind(parent, steps.Concat(suffix).ToArray());
        }
    }

    private static Node Rebase(Node node, int origin) => node with
    {
        DescriptorStart = node.DescriptorStart - origin,
        Element = node.Element is { } element ? Rebase(element, origin) : null,
        Fields = node.Fields?.Select(f => (f.Name, Rebase(f.Type, origin))).ToArray()
    };

    internal Selection Select(IReadOnlyList<Step> path) => Selection.Bind(this, path);

    // Direct declaration order, independent of flattened storage offsets.
    // The returned names are host contract evidence, not guest authority.
    internal IReadOnlyList<(int Ordinal, NominalTypeIdentity Owner, string Name)> DirectMembers()
    {
        if (root.Owner is not { } owner || root.Fields is not { } fields)
            throw Invalid("Dynamic member selection requires a nominal individual.");
        return Array.AsReadOnly(fields.Select((f, i) => (i, owner, f.Name)).ToArray());
    }

    internal IReadOnlyList<(NominalTypeIdentity Owner, string Member)> MembersAlong(IReadOnlyList<Step> path)
    {
        _ = LocateNode(path);
        var members = new List<(NominalTypeIdentity, string)>();
        Node current = root;
        foreach (var step in path)
        {
            if (step is Step.Field field)
            {
                if (current.Owner is not { } owner)
                    throw Invalid("Missing admitted member owner.");
                members.Add((owner, field.Name));
                current = current.Fields!.Single(f => f.Name == field.Name).Type;
            }
            else current = current.Element!;
        }
        return members.AsReadOnly();
    }

    // PACK consumes flattened scalar cells, so it crosses every nominal
    // field boundary. Traverse the descriptor tree once, not every array
    // repetition. This conservative policy is separate from content copying.
    internal IReadOnlyList<(NominalTypeIdentity Owner, string Member)> ConstructionMembers()
    {
        var members = new HashSet<(NominalTypeIdentity, string)>();
        void Visit(Node node)
        {
            if (node.Element is { } element) Visit(element);
            if (node.Fields is not { } fields) return;
            if (node.Owner is not { } owner) throw Invalid("Missing admitted construction owner.");
            foreach (var field in fields)
            {
                members.Add((owner, field.Name));
                Visit(field.Type);
            }
        }
        Visit(root);
        return Array.AsReadOnly(members.ToArray());
    }

    // Preorder of compound descendants, excluding the root and scalar
    // leaves. Array repetitions count separately without expanding layout.
    internal Selection SelectSubtree(int ordinal)
    {
        if (ordinal < 0 || ordinal >= root.CompoundCount - 1)
            throw Invalid("Compound selection ordinal out of range.");
        int remaining = ordinal + 1;
        Node node = root;
        var path = new List<Step>();
        while (remaining != 0)
        {
            remaining--;
            if (node.Element is { } element)
            {
                if (element.CompoundCount == 0) throw Invalid("No compound array child.");
                int index = remaining / element.CompoundCount;
                if ((uint)index >= (uint)node.Length) throw Invalid("Invalid compound array ordinal.");
                path.Add(new Step.Index(index));
                remaining %= element.CompoundCount;
                node = element;
            }
            else
            {
                bool found = false;
                foreach (var field in node.Fields!)
                {
                    if (remaining < field.Type.CompoundCount)
                    {
                        path.Add(new Step.Field(field.Name));
                        node = field.Type;
                        found = true;
                        break;
                    }
                    remaining -= field.Type.CompoundCount;
                }
                if (!found) throw Invalid("Invalid compound field ordinal.");
            }
        }
        return Select(path);
    }

    internal int SubtreeOrdinal(IReadOnlyList<Step> path)
    {
        if (path.Count is < 1 or > MaxDepth) throw Invalid("Invalid compound path extent.");
        int ordinal = -1;
        Node node = root;
        foreach (var step in path)
        {
            ordinal++;
            if (step is Step.Index index && node.Element is { } element &&
                (uint)index.Value < (uint)node.Length)
            {
                ordinal += index.Value * element.CompoundCount;
                node = element;
            }
            else if (step is Step.Field field && node.Fields is { } fields)
            {
                bool found = false;
                foreach (var candidate in fields)
                {
                    if (candidate.Name == field.Name) { node = candidate.Type; found = true; break; }
                    ordinal += candidate.Type.CompoundCount;
                }
                if (!found) throw Invalid("Unknown compound field.");
            }
            else throw Invalid("Invalid compound selector.");
            if (node.Scalar.HasValue) throw Invalid("Compound selection requires aggregate content.");
        }
        return ordinal;
    }

    private (int Offset, Node Node, string Path) LocateNode(IReadOnlyList<Step> path)
    {
        if (path.Count is < 1 or > MaxDepth) throw Invalid("Invalid aggregate projection extent.");
        Node node = root;
        int offset = 0;
        var key = new StringBuilder();
        foreach (var step in path)
        {
            switch (step)
            {
                case Step.Index index when node.Element is { } child && (uint)index.Value < (uint)node.Length:
                    key.Append('i').Append(index.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('/');
                    offset += index.Value * child.Leaves;
                    node = child;
                    break;
                case Step.Field field when node.Fields is { } fields:
                    bool found = false;
                    for (int i = 0; i < fields.Length; i++)
                    {
                        var candidate = fields[i];
                        if (StringComparer.Ordinal.Equals(candidate.Name, field.Name))
                        {
                            key.Append('f').Append(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('/');
                            node = candidate.Type; found = true; break;
                        }
                        offset += candidate.Type.Leaves;
                    }
                    if (!found) throw Invalid("Unknown aggregate field.");
                    break;
                default: throw Invalid("Projection does not match the aggregate shape.");
            }
        }
        return (offset, node, key.ToString());
    }

    internal (int Offset, PrimitiveType Primitive) Locate(IReadOnlyList<Step> path)
    {
        var (offset, node, _) = LocateNode(path);
        return node.Scalar is PrimitiveType primitive ? (offset, primitive)
            : throw Invalid("Scalar projection required.");
    }

    private PortableAggregateContract RequireSubtree(Selection selection)
    {
        if (selection.ParentFingerprint != Fingerprint || selection.Contract is not { } child ||
            selection.Offset < 0 || selection.CellCount > CellCount - selection.Offset ||
            child.CellCount != selection.CellCount)
            throw Invalid("Selection does not identify a compound component of this contract.");
        return child;
    }

    internal byte[] ReadSubtree(ReadOnlySpan<byte> bytes, Selection selection)
    {
        var child = RequireSubtree(selection);
        Validate(bytes);
        byte[] result = bytes.Slice(selection.Offset * sizeof(ulong), child.ByteCount).ToArray();
        child.Validate(result);
        return result;
    }

    internal byte[] ReplaceSubtree(ReadOnlySpan<byte> bytes, Selection selection,
        PortableAggregateContract replacementContract, ReadOnlySpan<byte> replacement)
    {
        var child = RequireSubtree(selection);
        if (child.Fingerprint != replacementContract.Fingerprint ||
            !child.descriptor.AsSpan().SequenceEqual(replacementContract.descriptor))
            throw Invalid("Compound replacement requires the exact selected contract.");
        Validate(bytes);
        child.Validate(replacement);
        byte[] result = bytes.ToArray();
        replacement.CopyTo(result.AsSpan(selection.Offset * sizeof(ulong), child.ByteCount));
        return result;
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
