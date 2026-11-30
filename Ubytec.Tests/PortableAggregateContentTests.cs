using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Step = Ubytec.Language.Portable.PortableAggregateContract.Step;

namespace Ubytec.Tests;

public sealed class PortableAggregateContentTests
{
    private static readonly Guid Id = Guid.Parse("00112233-4455-8677-8899-aabbccddeeff");
    private static readonly NominalTypeIdentity Identity = new("test", "sample", "1", Id);
    private static readonly string Digest = new('A', 64);
    private static readonly NominalTypeCatalog Catalog = new([new(Identity, NominalDeclarationKind.Struct, "Sample", Digest)]);
    private static readonly UType Aggregate = new(PrimitiveType.CustomType, id: Id, name: "Sample");
    private static readonly IReadOnlyDictionary<Guid, NominalTypeUse> Claims =
        new Dictionary<Guid, NominalTypeUse> { [Id] = Catalog.Bind(Aggregate, Identity, Digest) };
    private static StaticStorageLayout Layout(ulong alignment, bool reversed = false)
    {
        var flag = StaticStorageLayout.Scalar(new(PrimitiveType.Bool), alignment);
        var numbers = StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), alignment), 2);
        return StaticStorageLayout.Aggregate(Aggregate, reversed
            ? new[] { ("Numbers", numbers), ("Flag", flag) }
            : new[] { ("Flag", flag), ("Numbers", numbers) });
    }

    [Fact]
    public void LogicalContentDoesNotDependOnNativePaddingAndProjectionDoesNotMutateSnapshot()
    {
        var narrow = Layout(1); var wide = Layout(8);
        Assert.NotEqual(narrow.Size, wide.Size);
        var a = PortableAggregateContract.Bind(narrow, Catalog, Claims);
        var b = PortableAggregateContract.Bind(wide, Catalog, Claims);
        Assert.Equal(a.Fingerprint, b.Fingerprint);
        Assert.Equal(3, a.CellCount);
        var bytes = a.Encode([new(PrimitiveType.Bool, 1), new(PrimitiveType.Int32, -73), new(PrimitiveType.Int32, 42)]);
        Assert.Equal(24, bytes.Length);
        Step[] path = [new Step.Field("Numbers"), new Step.Index(1)];
        Assert.Equal(42L, b.Read(bytes, path).Bits);
        var changed = b.Replace(bytes, path, new(PrimitiveType.Int32, -9));
        Assert.Equal(42L, a.Read(bytes, path).Bits);
        Assert.Equal(-9L, a.Read(changed, path).Bits);
        Assert.Equal(1L, b.Read(changed, [new Step.Field("Flag")]).Bits);
        Assert.NotEqual(a.Fingerprint, PortableAggregateContract.Bind(Layout(8, true), Catalog, Claims).Fingerprint);
    }

    [Fact]
    public void RejectsWrongTypeNoncanonicalContentBadPathAndUnadmittedNominalIdentity()
    {
        var contract = PortableAggregateContract.Bind(Layout(8), Catalog, Claims);
        var bytes = contract.Encode([new(PrimitiveType.Bool, 1), new(PrimitiveType.Int32, -1), new(PrimitiveType.Int32, 2)]);
        Step[] flag = [new Step.Field("Flag")];
        Assert.Throws<InvalidDataException>(() => contract.Replace(bytes, flag, new(PrimitiveType.Int32, 1)));
        Assert.Throws<InvalidDataException>(() => contract.Read(bytes, [new Step.Field("Numbers"), new Step.Index(2)]));
        Assert.Throws<InvalidDataException>(() => contract.Read(bytes, [new Step.Field("Numbers")]));
        Assert.Throws<InvalidDataException>(() => contract.Validate(bytes.AsSpan(1)));
        bytes[0] = 2;
        Assert.Throws<InvalidDataException>(() => contract.Validate(bytes));
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.Bind(Layout(8), Catalog,
            new Dictionary<Guid, NominalTypeUse>()));
        var wrong = Claims[Id] with { DefinitionDigest = new string('B', 64) };
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.Bind(Layout(8), Catalog,
            new Dictionary<Guid, NominalTypeUse> { [Id] = wrong }));
    }

    [Fact]
    public void RejectsOversizedAndUnsupportedLeafLayouts()
    {
        var scalar = StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8);
        var oversized = StaticStorageLayout.ArrayOf(scalar, PortableAggregateContract.MaxLeaves + 1);
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.Bind(oversized, Catalog, Claims));
        var unsupported = StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Float64), 8), 2);
        Assert.Throws<InvalidDataException>(() => PortableAggregateContract.Bind(unsupported, Catalog, Claims));
    }

    [Fact]
    public void NominalExecutableAdmissionRequiresIndependentExactContract()
    {
        var contract = PortableAggregateContract.Bind(Layout(8), Catalog, Claims);
        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        var i32 = new PortableEntityTypeEntry(PrimitiveType.Int32, TypeModifiers.None, 0);
        var boolean = new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0);
        var op = new PortableTypedFunction([type], 0, i32,
            [new(PortableTypedOperation.Push, LiteralType: boolean, LiteralBits: 1),
             new(PortableTypedOperation.Push, LiteralType: i32, LiteralBits: 12),
             new(PortableTypedOperation.Push, LiteralType: i32, LiteralBits: 42),
             new(PortableTypedOperation.Pack, LiteralType: type, AggregateContract: contract),
             new(PortableTypedOperation.Initialize, 0),
             new(PortableTypedOperation.Designate, 0),
             new(PortableTypedOperation.SelectElement, 2, LiteralType: type, AggregateContract: contract),
             new(PortableTypedOperation.Push, LiteralType: i32, LiteralBits: 99),
             new(PortableTypedOperation.Store),
             new(PortableTypedOperation.Designate, 0), new(PortableTypedOperation.Evaluate),
             new(PortableTypedOperation.Project, 2, LiteralType: type, AggregateContract: contract),
             new(PortableTypedOperation.Return)]);
        var plan = new PortableTypedBinaryPlan(0, [op]);
        byte[] payload = PortableTypedBinary.EncodePayload(plan);
        PortableTypedRawVerifier.Verify(payload);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(payload));
        var reversed = PortableAggregateContract.Bind(Layout(8, true), Catalog, Claims);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(payload,
            new Dictionary<string, PortableAggregateContract> { [reversed.Fingerprint] = reversed }));
        var trusted = new Dictionary<string, PortableAggregateContract> { [contract.Fingerprint] = contract };
        var decoded = PortableTypedBinary.DecodePayload(payload, trusted);
        Assert.Equal(payload, PortableTypedBinary.EncodePayload(decoded));
        Assert.Equal(99L, PortableTypedReference.Run(decoded.Functions, 0).Value!.Value.Bits);
        var serial = PortableTypedTemporal.Run(decoded.Functions, [0], trustedAggregates: trusted);
        using var serialSnapshot = serial.Snapshot;
        var parallel = PortableTypedTemporal.Run(decoded.Functions, [0], parallel: true, trustedAggregates: trusted);
        using var parallelSnapshot = parallel.Snapshot;
        Assert.Null(serial.Results[0].Fault);
        Assert.Null(parallel.Results[0].Fault);
        Assert.Equal(99L, parallel.Results[0].Value!.Value.Bits);
        Assert.Equal(serialSnapshot.Trace.ToArray(), parallelSnapshot.Trace.ToArray());
        Assert.Equal(new Step[] { new Step.Field("Numbers"), new Step.Index(1) }, contract.PathForLeaf(2).ToArray());
        Assert.Throws<InvalidDataException>(() => contract.PathForLeaf(3));
        Assert.Throws<InvalidDataException>(() => { _ = contract.ArrayElementType; });
    }

    [Fact]
    public void CompoundSelectionPreservesExactSubcontractAndDoesNotMutateSiblings()
    {
        var parent = PortableAggregateContract.Bind(Layout(8), Catalog, Claims);
        var child = PortableAggregateContract.Bind(
            StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 1), 2),
            Catalog, Claims);
        var selection = parent.Select([new Step.Field("Numbers")]);
        Assert.Equal(child.Fingerprint, selection.Contract!.Fingerprint);
        Assert.Equal(child.EncodeDescriptor(), selection.Contract.EncodeDescriptor());
        Assert.Equal(1, selection.Offset);
        Assert.Equal(2, selection.CellCount);
        var leaf = selection.Descend([new Step.Index(1)]);
        Assert.Equal(2, leaf.Offset);
        Assert.Equal(PrimitiveType.Int32, leaf.Primitive);
        Assert.True(selection.Contains(leaf));
        Assert.False(leaf.Contains(selection));
        Assert.False(selection.Contains(parent.Select([new Step.Field("Flag")])));
        var original = new PortableAggregateValue(parent,
            [new(PrimitiveType.Bool, 1), new(PrimitiveType.Int32, 12), new(PrimitiveType.Int32, 42)]);
        var snapshot = original.Read(selection);
        Assert.Equal(42L, snapshot.Read(1).Bits);
        var updated = original.Replace(selection, snapshot.Replace(1, new(PrimitiveType.Int32, 99)));
        Assert.Equal(42L, original.Read(2).Bits);
        Assert.Equal(99L, updated.Read(2).Bits);
        Assert.Equal(1L, updated.Read(0).Bits);
        var wrong = PortableAggregateContract.Bind(
            StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.UInt32), 1), 2),
            Catalog, Claims);
        Assert.Throws<InvalidDataException>(() => original.Replace(selection,
            new(wrong, [new(PrimitiveType.UInt32, 12), new(PrimitiveType.UInt32, 42)])));
        Assert.Throws<InvalidDataException>(() => original.Read(leaf));
        var unrelated = PortableAggregateContract.Bind(Layout(8, true), Catalog, Claims);
        Assert.False(selection.Contains(unrelated.Select([new Step.Field("Numbers")])));
        Assert.Throws<InvalidDataException>(() => original.Read(unrelated.Select([new Step.Field("Numbers")])));
    }

    [Fact]
    public void EqualStorageExtentDoesNotCollapseNestedIndividualPaths()
    {
        var module = Ubytec.Language.AST.SourceCompiler.ParseReferenceDeclarations("""
            module (name:"subtree",version:"1",author:"Ubytec")
            {
                struct Root
                {
                    field t_Wrapper Left
                    field t_Wrapper Right
                }
                struct Wrapper
                {
                    field t_Inner Value
                }
                struct Inner
                {
                    field t_int64 Number
                }
            }
            """);
        var environment = PortableSourceNominalContracts.Bind(module, "origin");
        var root = environment.ByDeclaration[module.Structs[0].ID];
        var left = root.Select([new Step.Field("Left")]);
        var inner = left.Descend([new Step.Field("Value")]);
        var leaf = inner.Descend([new Step.Field("Number")]);
        var right = root.Select([new Step.Field("Right")]);
        Assert.Equal(left.Offset, inner.Offset);
        Assert.Equal(left, root.SelectSubtree(0));
        Assert.Equal(inner, root.SelectSubtree(1));
        Assert.Equal(right, root.SelectSubtree(2));
        Assert.Equal(1, root.SubtreeOrdinal([new Step.Field("Left"), new Step.Field("Value")]));
        Assert.Throws<InvalidDataException>(() => root.SelectSubtree(4));
        Assert.Throws<InvalidDataException>(() => root.SubtreeOrdinal([new Step.Field("Left"), new Step.Field("Value"), new Step.Field("Number")]));
        Assert.Equal(left.CellCount, inner.CellCount);
        Assert.NotEqual(left.Path, inner.Path);
        Assert.True(left.Contains(inner));
        Assert.True(left.Contains(leaf));
        Assert.False(inner.Contains(left));
        Assert.False(left.Contains(right));
        Assert.Equal(environment.ByDeclaration[module.Structs[2].ID].Fingerprint, inner.Contract!.Fingerprint);
        // Rebase embedded descriptor coordinates when using a projected
        // contract as a new independent ordinary value.
        Assert.Equal(inner.Contract.Fingerprint,
            left.Contract!.Select([new Step.Field("Value")]).Contract!.Fingerprint);
        var value = new PortableAggregateValue(root, [new(PrimitiveType.Int64, 12), new(PrimitiveType.Int64, 42)]);
        Assert.Equal(12L, value.Read(left).Read(left.Contract.Select([new Step.Field("Value")])).Read(0).Bits);
        var changed = value.Replace(inner, new(inner.Contract, [new(PrimitiveType.Int64, 73)]));
        Assert.Equal(73L, changed.Read(0).Bits);
        Assert.Equal(42L, changed.Read(1).Bits);
        Assert.Equal(12L, value.Read(0).Bits);
    }
}
