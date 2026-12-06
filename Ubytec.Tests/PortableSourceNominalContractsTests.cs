using Ubytec.Language.AST;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Tests;

public sealed class PortableSourceNominalContractsTests
{
    private const string Source = """
        module (name:"nominal-content",version:"1",author:"untrusted-display-author")
        {
            struct Outer
            {
                field t_Inner Value
                field t_bool Flag
            }
            struct Inner
            {
                field t_int64 Number
            }
        }
        """;

    [Fact]
    public void NormalizedForwardDeclarationsBindExactNestedContracts()
    {
        var module = SourceCompiler.ParseReferenceDeclarations(Source);
        var environment = PortableSourceNominalContracts.Bind(module, "selected-authority");
        var outer = module.Structs[0];
        var inner = module.Structs[1];
        var contract = environment.Resolve(new(PrimitiveType.CustomType, id: outer.ID));
        Assert.Same(environment.ByDeclaration[inner.ID], environment.Resolve(outer.Fields[0].Type));
        Assert.Equal(2, contract.CellCount);
        Assert.Equal(PrimitiveType.Int64, contract.LeafType(0));
        Assert.Equal(PrimitiveType.Bool, contract.LeafType(1));
        Assert.Equal(0, contract.Locate([new PortableAggregateContract.Step.Field("Value"),
            new PortableAggregateContract.Step.Field("Number")]).Offset);
        Assert.All(environment.Catalog.Declarations, d => Assert.Equal("selected-authority", d.Identity.Authority));
        var again = PortableSourceNominalContracts.Bind(SourceCompiler.ParseReferenceDeclarations(Source), "selected-authority");
        Assert.Equal(contract.Fingerprint, again.ByDeclaration[outer.ID].Fingerprint);
        var other = PortableSourceNominalContracts.Bind(module, "other-authority");
        Assert.NotEqual(contract.Fingerprint, other.ByDeclaration[outer.ID].Fingerprint);
        Assert.Throws<InvalidDataException>(() => environment.Resolve(new(PrimitiveType.CustomType, id: Guid.NewGuid(), name: outer.Name)));

        var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(contract.Fingerprint));
        var i64 = new PortableEntityTypeEntry(PrimitiveType.Int64, TypeModifiers.None, 0);
        var boolean = new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0);
        var fn = new PortableTypedFunction([], 0, i64,
            [new(PortableTypedOperation.Push, LiteralType: i64, LiteralBits: 42),
             new(PortableTypedOperation.Push, LiteralType: boolean, LiteralBits: 1),
             new(PortableTypedOperation.Pack, LiteralType: type, AggregateContract: contract),
             new(PortableTypedOperation.Project, 0, LiteralType: type, AggregateContract: contract),
             new(PortableTypedOperation.Return)]);
        var bytes = PortableTypedBinary.EncodePayload(new(0, [fn]));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodePayload(bytes));
        var decoded = PortableTypedBinary.DecodePayload(bytes, environment.Trusted);
        Assert.Equal(42L, PortableTypedReference.Run(decoded.Functions, 0).Value!.Value.Bits);
    }

    [Fact]
    public void ChangedNestedDefinitionChangesOuterFingerprintAndRecursiveLayoutIsRejected()
    {
        var a = PortableSourceNominalContracts.Bind(SourceCompiler.ParseReferenceDeclarations(Source), "origin");
        var module = SourceCompiler.ParseReferenceDeclarations(Source.Replace("t_int64 Number", "t_int32 Number"));
        var b = PortableSourceNominalContracts.Bind(module, "origin");
        Assert.NotEqual(a.ByDeclaration[module.Structs[0].ID].Fingerprint,
            b.ByDeclaration[module.Structs[0].ID].Fingerprint);
        var recursive = SourceCompiler.ParseReferenceDeclarations(Source.Replace("t_int64 Number", "t_Outer Number"));
        Assert.Throws<InvalidDataException>(() => PortableSourceNominalContracts.Bind(recursive, "origin"));
    }

    [Fact]
    public void NominalVariablesArgumentsAndReturnsCompileThroughTrustedModule()
    {
        const string source = """
            module (name:"point",version:"1",author:"Ubytec")
            {
                struct Point
                {
                    field t_int64 X
                    field t_int64 Y
                }
                func Copy(t_Point p) -> t_Point
                {
                    return @p;
                }
                func Read(t_Point& p) -> t_int64
                {
                    return project(@@p, 1);
                }
                func Main() -> t_int64
                {
                    t_Point p = new Point(12, 42);
                    t_Point q = Copy(@p);
                    return Read(q);
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(source.Replace("new Point(12, 42)", "Point(12, 42)"), "test-authority"));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(source.Replace("new Point(12, 42)", "new Missing(12, 42)"), "test-authority"));
        Assert.Throws<InvalidDataException>(() => PortableBinaryVerifier.Verify(compiled.Image));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodeModule(compiled.Image));
        PortableBinaryVerifier.VerifyNominal(compiled.Image, compiled.Nominal.Trusted);
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Equal(42L, PortableTypedBinary.RunModule(compiled.Image, trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var serial = PortableTypedTemporal.Run(plan.Functions, [plan.Entry], trustedAggregates: compiled.Nominal.Trusted);
        using var snapshot = serial.Snapshot;
        Assert.Null(serial.Results[0].Fault);
        Assert.Equal(42L, serial.Results[0].Value!.Value.Bits);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(source.Replace("new Point(12, 42)", "new Point(true, 42)"), "test-authority"));
    }

    [Fact]
    public void NamedNestedFieldsPreserveParentIdentityAndScalarLoan()
    {
        const string source = """
            module (name:"nested-fields",version:"1",author:"Ubytec")
            {
                struct Inner
                {
                    field t_int64 Number
                }
                struct Outer
                {
                    field t_Inner Value
                    field t_int64 Sibling
                }
                func Write(t_int64& target) -> t_void
                {
                    @target = 73;
                }
                func Main() -> t_int64
                {
                    t_Outer p = new Outer(new Inner(12), 42);
                    t_Outer q = @p;
                    t_int64& field = p.Value.Number;
                    call Write(@field);
                    p.Sibling = 99;
                    return @p.Value.Number + @q.Value.Number + @p.Sibling;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Equal(184L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.Run(plan.Functions, [plan.Entry], trustedAggregates: compiled.Nominal.Trusted);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(184L, temporal.Results[0].Value!.Value.Bits);
        Assert.Contains(plan.Functions.SelectMany(f => f.Code), i =>
            i.Operation == PortableTypedOperation.SelectElement && i.Argument == 0);
        Assert.Contains(plan.Functions.SelectMany(f => f.Code), i =>
            i.Operation == PortableTypedOperation.SelectElement && i.Argument == 1);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(source.Replace("p.Value.Number", "p.Value.Missing"), "test-authority"));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(source.Replace("p.Sibling = 99", "p.Sibling = true"), "test-authority"));
    }

    [Fact]
    public void ConstructorsConsumeExactFieldValuesOnceAndRejectStructuralSubstitution()
    {
        const string source = """
            module (name:"composed",version:"1",author:"Ubytec")
            {
                struct Inner
                {
                    field t_int64 Number
                    field t_int64 Other
                }
                struct Other
                {
                    field t_int64 Number
                    field t_int64 Other
                }
                struct Outer
                {
                    field t_Inner Value
                    field t_int64 Sibling
                }
                func Make(t_int64& counter) -> t_Inner
                {
                    @counter = @@counter + 1;
                    return new Inner(12, 42);
                }
                func Main() -> t_int64
                {
                    t_int64 count = 0;
                    t_Outer p = new Outer(Make(count), 9);
                    return @p.Value.Number + @p.Value.Other + @p.Sibling + @count;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Equal(64L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.Run(plan.Functions, [plan.Entry], trustedAggregates: compiled.Nominal.Trusted);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(64L, temporal.Results[0].Value!.Value.Bits);
        foreach (string invalid in new[] { "new Outer(new Other(12, 42), 9)", "new Outer(pack(12, 42), 9)", "new Outer(12, 42, 9)" })
            Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
                PortableTypedSourceContracts.CompileNominal(source.Replace("new Outer(Make(count), 9)", invalid), "test-authority"));
    }

    [Fact]
    public void CompoundFieldsCompileAndExecuteThroughLocalLoans()
    {
        const string source = """
            module (name:"subtree-source",version:"1",author:"Ubytec")
            {
                struct Inner
                {
                    field t_int64 Number
                }
                struct Wrapper
                {
                    field t_Inner Value
                }
                struct Outer
                {
                    field t_Wrapper Left
                    field t_Wrapper Right
                }
                func Update(t_Wrapper& target) -> t_void
                {
                    t_Inner& sub = (@target).Value;
                    @sub = new Inner(73);
                    (@sub).Number = 99;
                }
                func Main() -> t_int64
                {
                    t_Outer p = new Outer(new Wrapper(new Inner(12)), new Wrapper(new Inner(42)));
                    t_Wrapper& left = p.Left;
                    t_Inner before = @p.Left.Value;
                    call Update(@left);
                    return @p.Left.Value.Number + @p.Right.Value.Number + @before.Number;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Contains(plan.Functions.SelectMany(f => f.Code), i => i.Operation == PortableTypedOperation.SelectSubtree);
        Assert.Equal(153L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.Run(plan.Functions, [plan.Entry], trustedAggregates: compiled.Nominal.Trusted);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(153L, temporal.Results[0].Value!.Value.Bits);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(source.Replace("t_Inner& sub = (@target).Value",
                "t_Inner& sub = (@target).Missing"), "test-authority"));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(source.Replace("@sub = new Inner(73)",
                "@sub = new Wrapper(new Inner(73))"), "test-authority"));
    }

    [Fact]
    public void UserInitializerIsInvokedOnlyThroughNewAndConstructsCompleteNominalResult()
    {
        const string source = """
            module (name:"initializer",version:"1",author:"Ubytec")
            {
                struct Point
                {
                    field t_int64 X
                    field t_int64 Y
                    func init(t_int64 n) -> t_Point
                    {
                        t_int64 doubled = @n * 2;
                        return construct Point(@n, @doubled);
                    }
                }
                func Main() -> t_int64
                {
                    t_Point p = new Point(21);
                    return @p.X + @p.Y;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Equal(63L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.Run(plan.Functions, [plan.Entry], trustedAggregates: compiled.Nominal.Trusted);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(63L, temporal.Results[0].Value!.Value.Bits);
        foreach (var invalid in new[] { "new Point(21, 42)", "new Point(true)", "construct Point(21, 42)", "init(21)" })
            Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
                PortableTypedSourceContracts.CompileNominal(source.Replace("new Point(21)", invalid), "test-authority"));
    }

    [Fact]
    public void PositionalRecordsUseExactNominalContentAndComposeWithStructs()
    {
        const string source = """
            module (name:"records",version:"1",author:"Ubytec")
            {
                record Point(t_int64 X, t_int64 Y)
                struct PointLike
                {
                    field t_int64 X
                    field t_int64 Y
                }
                record Pair(t_Point Left, t_Point Right)
                func Update(t_Point& target) -> t_void
                {
                    (@target).Y = 73;
                }
                func Main() -> t_int64
                {
                    t_Pair p = new Pair(new Point(12, 42), new Point(9, 21));
                    t_Point old = @p.Left;
                    call Update(p.Left);
                    return @p.Left.Y + @p.Right.Y + @old.Y;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Contains(compiled.Nominal.Catalog.Declarations, d =>
            d.DisplayName == "Point" && d.Kind == NominalDeclarationKind.Record);
        Assert.Equal(136L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.Run(plan.Functions, [plan.Entry], trustedAggregates: compiled.Nominal.Trusted);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(136L, temporal.Results[0].Value!.Value.Bits);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(source.Replace("new Point(12, 42)", "new PointLike(12, 42)"), "test-authority"));
    }

    [Fact]
    public void ContextualClassesDoNotConflateOrdinaryContentWithDesignationIdentity()
    {
        const string source = """
            module (name:"contextual-class",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    field t_int64 Value
                    func init(t_int64 initial) -> t_Counter
                    {
                        return construct Counter(@initial);
                    }
                }
                struct CounterLike
                {
                    field t_int64 Value
                }
                func Increment(t_Counter& target) -> t_void
                {
                    (@target).Value = @(@target).Value + 1;
                }
                func Main() -> t_int64
                {
                    t_Counter first = new Counter(12);
                    t_Counter second = @first;
                    t_Counter& alias = first;
                    call Increment(@alias);
                    if first == second;
                        return -1;
                    end;
                    if first != @alias;
                        return -2;
                    end;
                    return @first.Value * 100 + @second.Value;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Contains(compiled.Nominal.Catalog.Declarations, d =>
            d.DisplayName == "Counter" && d.Kind == NominalDeclarationKind.Class);
        Assert.Equal(1312L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.Run(plan.Functions, [plan.Entry], trustedAggregates: compiled.Nominal.Trusted);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(1312L, temporal.Results[0].Value!.Value.Bits);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(source.Replace("new Counter(12)", "new CounterLike(12)"), "test-authority"));
        Assert.Throws<InvalidDataException>(() =>
            PortableTypedSourceNominalContractsForRecursiveClass());
    }

    private static void PortableTypedSourceNominalContractsForRecursiveClass()
    {
        var module = SourceCompiler.ParseReferenceDeclarations("""
            module (name:"recursive-class",version:"1",author:"Ubytec")
            {
                class Node
                {
                    field t_Node Child
                }
            }
            """);
        _ = PortableSourceNominalContracts.Bind(module, "test-authority");
    }

    [Fact]
    public void InstanceMethodsResolveByNominalOwnerAndBorrowExplicitReceiver()
    {
        const string source = """
            module (name:"methods",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    field t_int64 Value
                    func Add(t_int64 delta) -> t_int64
                    {
                        this.Value = @this.Value + @delta;
                        return @this.Value;
                    }
                }
                struct Other
                {
                    field t_int64 Value
                    func Add(t_int64 delta) -> t_int64
                    {
                        return @this.Value - @delta;
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    t_Other o = new Other(42);
                    t_int64 first = c.Add(3);
                    t_Counter& alias = c;
                    return (@alias).Add(2) + @first + o.Add(5) + @c.Value;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Equal(86L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.Run(plan.Functions, [plan.Entry], trustedAggregates: compiled.Nominal.Trusted);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(86L, temporal.Results[0].Value!.Value.Bits);
        foreach (var invalid in new[] { "c.Add(true)", "c.Missing(3)", "Add(c, 3)", "(@c).Add(3)" })
            Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
                PortableTypedSourceContracts.CompileNominal(source.Replace("c.Add(3)", invalid), "test-authority"));
    }

    [Fact]
    public void InstanceCallStatementsDiscardOnlyActualResults()
    {
        const string source = """
            module (name:"void-methods",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    field t_int64 Value
                    func Reset(t_int64 n) -> t_void
                    {
                        this.Value = @n;
                    }
                    func Add(t_int64 n) -> t_int64
                    {
                        this.Value = @this.Value + @n;
                        return @this.Value;
                    }
                }
                record Pair(t_Counter Left, t_Counter Right)
                func Main() -> t_int64
                {
                    t_Pair p = new Pair(new Counter(12), new Counter(42));
                    t_Counter& alias = p.Left;
                    p.Left.Reset(7);
                    (@alias).Add(2);
                    return @p.Left.Value * 100 + @p.Right.Value;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Equal(942L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.Run(plan.Functions, [plan.Entry], trustedAggregates: compiled.Nominal.Trusted);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(942L, temporal.Results[0].Value!.Value.Bits);
        foreach (var invalid in new[] { "t_int64 n = p.Left.Reset(7)", "p.Left.Reset(true)", "p.Left.Reset()", "(@p.Left).Reset(7)" })
            Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
                PortableTypedSourceContracts.CompileNominal(source.Replace("p.Left.Reset(7)", invalid), "test-authority"));
    }

    [Fact]
    public void ExplicitPublicAndInternalMembersArePinnedAndExecuteInClosedModule()
    {
        const string source = """
            module (name:"member-visibility",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    public field t_int64 Value
                    internal func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func Read() -> t_int64
                    {
                        return @this.Value;
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    return c.Read();
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "test-authority");
        Assert.Equal(12L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        var changed = PortableSourceNominalContracts.Bind(SourceCompiler.ParseReferenceDeclarations(
            source.Replace("public field", "internal field")), "test-authority");
        Assert.NotEqual(Assert.Single(compiled.Nominal.Trusted.Keys), Assert.Single(changed.Trusted.Keys));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.DecodeModule(compiled.Image, changed.Trusted));
        foreach (var invalid in new[] {
            source.Replace("public field", "private field"),
            source.Replace("public field", "protected field"),
            source.Replace("public func Read", "private func Read"),
            source.Replace("internal func init", "protected func init") })
            Assert.Throws<InvalidDataException>(() => PortableSourceNominalContracts.Bind(
                SourceCompiler.ParseReferenceDeclarations(invalid), "test-authority"));
    }

    [Fact]
    public void VisibilityUsesCompleteTrustedOwnerAndResidenceNotJustDeclarationUuid()
    {
        var owner = new NominalTypeIdentity("origin", "module", "1", Guid.NewGuid());
        var other = owner with { DeclarationId = Guid.NewGuid() };
        var foreign = owner with { Authority = "foreign" };
        var version = owner with { Version = "2" };
        bool Allows(TypeModifiers flags, NominalTypeIdentity caller) =>
            PortableNominalVisibility.Evaluate(flags, owner, caller, caller.Authority,
                caller.Module, caller.Version) == Ubytec.Language.Syntax.Scopes.ContextAccessDecision.Allowed;
        Assert.True(Allows(TypeModifiers.Public, foreign));
        Assert.True(Allows(TypeModifiers.Internal, other));
        Assert.True(Allows(TypeModifiers.None, other));
        Assert.False(Allows(TypeModifiers.Internal, foreign));
        Assert.False(Allows(TypeModifiers.Internal, version));
        Assert.True(Allows(TypeModifiers.Private, owner));
        Assert.False(Allows(TypeModifiers.Private, other));
        Assert.False(Allows(TypeModifiers.Private, foreign));
        Assert.True(Allows(TypeModifiers.Protected, owner));
        Assert.False(Allows(TypeModifiers.Protected, other));
        Assert.False(PortableNominalVisibility.AdmittedClosedMember(TypeModifiers.Private));
        Assert.False(PortableNominalVisibility.AdmittedClosedMember(TypeModifiers.Protected));
        Assert.Equal(Ubytec.Language.Syntax.Scopes.ContextAccessDecision.Denied,
            PortableNominalVisibility.Evaluate(TypeModifiers.Private, owner, owner,
                "foreign", owner.Module, owner.Version));
    }

    [Fact]
    public void NominalCodeOwnershipRequiresTheExactHostSelectedExecutable()
    {
        const string source = """
            module (name:"owned-code",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    field t_int64 Value
                    func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    func Read() -> t_int64
                    {
                        return @this.Value;
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    return c.Read();
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        var evidence = compiled.Ownership.Admit(compiled.Image);
        PortableNominalAccessVerifier.Verify(compiled.Image, compiled.Nominal, compiled.Ownership);
        Assert.Null(evidence.OwnerOf(plan.Entry));
        var owned = Enumerable.Range(0, plan.Functions.Count)
            .Where(i => evidence.OwnerOf(i) is not null).ToArray();
        Assert.Equal(2, owned.Length);
        var declaration = Assert.Single(compiled.Nominal.Catalog.Declarations);
        Assert.All(owned, i => Assert.Equal(declaration.Identity, evidence.OwnerOf(i)));
        Assert.True(evidence.Allows(plan.Entry, declaration.Identity, TypeModifiers.Internal));
        Assert.False(evidence.Allows(plan.Entry, declaration.Identity, TypeModifiers.Private));
        Assert.All(owned, i => Assert.True(evidence.Allows(i, declaration.Identity, TypeModifiers.Private)));
        Assert.Throws<InvalidDataException>(() => evidence.OwnerOf(plan.Functions.Count));
        var altered = PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("return @this.Value", "return @this.Value + 1"), "origin");
        Assert.Equal(declaration.Identity, Assert.Single(altered.Nominal.Catalog.Declarations).Identity);
        Assert.Equal(declaration.DefinitionDigest, Assert.Single(altered.Nominal.Catalog.Declarations).DefinitionDigest);
        Assert.Throws<InvalidDataException>(() => compiled.Ownership.Admit(altered.Image));
        Assert.Throws<InvalidDataException>(() => PortableNominalAccessVerifier.Verify(
            altered.Image, compiled.Nominal, compiled.Ownership));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(
            altered.Image, compiled.Nominal, compiled.Ownership));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.RunOwnedModule(
            altered.Image, compiled.Nominal, compiled.Ownership));
        Assert.Equal(12L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership, contexts: 2);
        using var snapshot = temporal.Snapshot;
        Assert.All(temporal.Results, result =>
        {
            Assert.Null(result.Fault);
            Assert.Equal(12L, result.Value!.Value.Bits);
        });
        var corrupt = compiled.Image.ToArray();
        corrupt[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => compiled.Ownership.Admit(corrupt));
        Assert.Equal(12L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
    }

    [Fact]
    public void NominalPathEvidenceIncludesEachCrossedOwnerAndConstructionMember()
    {
        var module = SourceCompiler.ParseReferenceDeclarations(Source);
        var nominal = PortableSourceNominalContracts.Bind(module, "origin");
        var root = nominal.ByDeclaration[module.Structs[0].ID];
        var inner = nominal.ByDeclaration[module.Structs[1].ID];
        var outerOwner = nominal.Catalog.Declarations.Single(d => d.DisplayName == "Outer").Identity;
        var innerOwner = nominal.Catalog.Declarations.Single(d => d.DisplayName == "Inner").Identity;
        Assert.Equal(new[] { (outerOwner, "Value"), (innerOwner, "Number") },
            root.MembersAlong(root.PathForLeaf(0)));
        Assert.Equal(new[] { (outerOwner, "Value") },
            root.MembersAlong(root.SelectSubtree(0).Steps));
        Assert.Equal(new[] { (innerOwner, "Number") },
            inner.MembersAlong(inner.PathForLeaf(0)));
        Assert.Contains((outerOwner, "Flag"), root.ConstructionMembers());
        Assert.Contains((innerOwner, "Number"), root.ConstructionMembers());
        Assert.Equal(3, root.ConstructionMembers().Count);
    }

    [Fact]
    public void WholeContentStoreIsAdmittedFromVerifiedDestinationType()
    {
        const string source = """
            module (name:"whole-content",version:"1",author:"Ubytec")
            {
                struct Inner
                {
                    public field t_int64 Value
                }
                struct Outer
                {
                    internal field t_Inner Left
                    public field t_Inner Right
                }
                func Main() -> t_int64
                {
                    t_Outer p = new Outer(new Inner(12), new Inner(42));
                    t_Outer q = new Outer(new Inner(73), new Inner(21));
                    p = @q;
                    p.Left = new Inner(99);
                    return @p.Left.Value + @p.Right.Value;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin");
        var admitted = PortableNominalAccessVerifier.Admit(compiled.Image, compiled.Nominal, compiled.Ownership);
        Assert.Contains(admitted.Functions.SelectMany(f => f.Code), i =>
            i.Operation is PortableTypedOperation.Store or PortableTypedOperation.StoreResult);
        Assert.Equal(120L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(120L, temporal.Results[0].Value!.Value.Bits);
    }

    [Fact]
    public void ConfinedSelectionsSurviveLocalAliasesAndCannotBeLent()
    {
        const string source = """
            module (name:"confined-designation",version:"1",author:"Ubytec")
            {
                struct Inner
                {
                    field t_int64 Value
                }
                struct Outer
                {
                    field t_Inner Child
                }
                func Read(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Main() -> t_int64
                {
                    t_Outer p = new Outer(new Inner(12));
                    t_Inner& sub = p.Child;
                    t_int64& leaf = (@sub).Value;
                    return @@leaf;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "origin");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        var sites = plan.Functions.SelectMany((f, index) => f.Code.Select((ins, pc) => (ins, index, pc)))
            .Where(s => s.ins.Operation == PortableTypedOperation.SelectSubtree)
            .Select(s => (s.index, s.pc)).ToHashSet();
        Assert.NotEmpty(sites);
        // Simulate a host policy restricting the outer field. Descendant
        // scalar selection and a second local alias preserve confinement.
        _ = PortableDesignationProvenance.InferModule(plan.Functions, confinedSelections: sites);
        var escaping = PortableTypedSourceContracts.CompileNominal(
            source.Replace("return @@leaf", "return Read(@leaf)"), "origin");
        var escapePlan = PortableTypedBinary.DecodeModule(escaping.Image, escaping.Nominal.Trusted);
        var escapeSites = escapePlan.Functions.SelectMany((f, index) => f.Code.Select((ins, pc) => (ins, index, pc)))
            .Where(s => s.ins.Operation == PortableTypedOperation.SelectSubtree)
            .Select(s => (s.index, s.pc)).ToHashSet();
        Assert.NotEmpty(escapeSites);
        _ = PortableDesignationProvenance.InferModule(escapePlan.Functions);
        var error = Assert.Throws<InvalidDataException>(() =>
            PortableDesignationProvenance.InferModule(escapePlan.Functions, confinedSelections: escapeSites));
        Assert.Contains("Confined member designation", error.Message);
    }

    [Fact]
    public void RestrictedMembersRequireExactOwnedExecutionAndNominalOwner()
    {
        const string source = """
            module (name:"restricted-members",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    private field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    private func Hidden() -> t_int64
                    {
                        return @this.Value;
                    }
                    public func Read() -> t_int64
                    {
                        return this.Hidden();
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    return c.Read();
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.True(Assert.Single(compiled.Nominal.Trusted.Values).RequiresOwnedAdmission);
        Assert.Equal(12L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(12L, temporal.Results[0].Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted));
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run(plan.Functions, plan.Entry));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run(plan.Functions, [plan.Entry],
            trustedAggregates: compiled.Nominal.Trusted));
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominal(source, "origin"));
        foreach (var invalid in new[] {
            source.Replace("return c.Read()", "return @c.Value"),
            source.Replace("return c.Read()", "return c.Hidden()"),
            source.Replace("return c.Read()", "c = @c;\n                    return c.Read()") })
            Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(invalid, "origin"));
        var protectedVersion = PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("private field", "protected field"), "origin");
        Assert.Equal(12L, PortableTypedBinary.RunOwnedModule(protectedVersion.Image, protectedVersion.Nominal,
            protectedVersion.Ownership).Value!.Value.Bits);
    }

    [Fact]
    public void RestrictedDesignationMayBeExplicitlyLentWithinVerifiedEffectLimit()
    {
        const string source = """
            module (name:"delegated-field",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                class Counter
                {
                    private field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func Read() -> t_int64
                    {
                        return Observe(this.Value);
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    return c.Read();
                }
            }
            """;
        IReadOnlyList<PortableNominalLoanGrant> Grant(IReadOnlyList<PortableTypedFunction> functions,
            PortableLoanAccess limit)
        {
            var site = Assert.Single(functions.SelectMany((f, index) =>
                f.Code.Select((ins, pc) => (ins, index, pc))), s => s.ins.Operation == PortableTypedOperation.Call &&
                    functions[s.index].Code.Any(i => i.Operation == PortableTypedOperation.SelectElement));
            return [new(site.index, site.pc, 0, limit)];
        }
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(source, "origin"));
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            selectLoans: functions => Grant(functions, PortableLoanAccess.Read));
        Assert.Equal(12L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(12L, temporal.Results[0].Value!.Value.Bits);
        var writing = source.Replace("return @@target", "@target = 73;\n                    return @@target");
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(writing, "origin",
            selectLoans: functions => Grant(functions, PortableLoanAccess.Read)));
        var writable = PortableTypedSourceContracts.CompileNominalOwned(writing, "origin",
            selectLoans: functions => Grant(functions, PortableLoanAccess.Read | PortableLoanAccess.Write));
        Assert.Equal(73L, PortableTypedBinary.RunOwnedModule(writable.Image, writable.Nominal,
            writable.Ownership).Value!.Value.Bits);
        var forwarding = source.Replace("func Observe(t_int64& target)", """
            func Forward(t_int64& value) -> t_int64
            {
                return @@value;
            }
            func Observe(t_int64& target)
            """).Replace("return @@target", "return Forward(@target)");
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(forwarding, "origin",
            selectLoans: functions => Grant(functions, PortableLoanAccess.Read)));
    }

    [Fact]
    public void SourceLendRequestsAreCallScopedAndNeedNamedHostAuthority()
    {
        const string source = """
            module (name:"explicit-lend",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                class Counter
                {
                    private field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func Read() -> t_int64
                    {
                        return Observe(lend this.Value using observeCapability);
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    return c.Read();
                }
            }
            """;
        PortableLoanAccess? Authorize(PortableNominalLoanRequest request) =>
            request.Authority == "observeCapability" && request.CalleeName == "Observe" &&
                request.Argument == 0 && request.Subject == new EntityType.Designation(EntityType.Of(PrimitiveType.Int64))
                ? PortableLoanAccess.Read : null;
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(source, "origin"));
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin", authorizeLoan: Authorize);
        var compact = source.Replace("lend this.Value using observeCapability", "this.Value<observeCapability>");
        var compactCompiled = PortableTypedSourceContracts.CompileNominalOwned(compact, "origin", authorizeLoan: Authorize);
        Assert.Equal(12L, PortableTypedBinary.RunOwnedModule(compactCompiled.Image, compactCompiled.Nominal,
            compactCompiled.Ownership).Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(compact, "origin"));
        Assert.Equal(12L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(12L, temporal.Results[0].Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("observeCapability", "unknownCapability"), "origin", authorizeLoan: Authorize));
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("return @@target", "@target = 73;\n                    return @@target"),
            "origin", authorizeLoan: Authorize));
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("private field", "public field")
                .Replace("return @@target", "@target = 73;\n                    return @@target"),
            "origin", authorizeLoan: Authorize));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominalOwned(
                source.Replace("return Observe(lend this.Value using observeCapability)",
                    "t_int64& alias = lend this.Value using observeCapability;\n                    return @@alias"),
                "origin", authorizeLoan: Authorize));
    }

    [Fact]
    public void ThisIsImplicitReceiverNotFirstUserArgumentOrReassignableSlot()
    {
        const string source = """
            module (name:"implicit-this",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    field t_int64 Value
                    func CopyFrom(t_Counter& other) -> t_int64
                    {
                        this.Value = @(@other).Value;
                        return @this.Value;
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter a = new Counter(12);
                    t_Counter b = new Counter(42);
                    return a.CopyFrom(b);
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominal(source, "origin");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Contains(plan.Functions, f => f.ArgumentCount == 2);
        Assert.Equal(42L, PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted).Value!.Value.Bits);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(
                source.Replace("return a.CopyFrom(b)", "return @this.Value"), "origin"));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominal(
                source.Replace("this.Value = @(@other).Value", "this = @other"), "origin"));
    }

    [Fact]
    public void DerivedReturnPreservesExactCallerOwnedComponentIdentity()
    {
        const string source = """
            module (name:"derived-return",version:"1",author:"Ubytec")
            {
                struct Inner
                {
                    field t_int64 Value
                }
                class Outer
                {
                    field t_Inner Left
                    field t_Inner Right
                    public func SelectLeft() -> t_Inner&
                    {
                        return this.Left;
                    }
                    public func SelectValue() -> t_int64&
                    {
                        return this.SelectLeft().Value;
                    }
                }
                func Main() -> t_int64
                {
                    t_Outer p = new Outer(new Inner(12), new Inner(42));
                    t_int64& leaf = p.SelectValue();
                    @leaf = 73;
                    return @p.Left.Value * 100 + @p.Right.Value;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        var summaries = PortableDesignationProvenance.InferModule(plan.Functions);
        Assert.Equal(2, summaries.Count(s => s.DerivedReturns.SequenceEqual(new[] { 0 })));
        Assert.Equal(7342L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(7342L, temporal.Results[0].Value!.Value.Bits);
        // Restricted resolution still cannot escape without a separate
        // explicit return-delegation policy.
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("field t_Inner Left", "private field t_Inner Left")
                .Replace("public func SelectLeft()", """
                    public func init(t_int64 x, t_int64 y) -> t_Outer
                    {
                        return construct Outer(new Inner(@x), new Inner(@y));
                    }
                    public func SelectLeft()
                    """)
                .Replace("new Outer(new Inner(12), new Inner(42))", "new Outer(12, 42)"), "origin"));
    }

    [Fact]
    public void RestrictedDerivedReturnNeedsExplicitAuthorityAndExactParentOrigin()
    {
        const string source = """
            module (name:"return-authority",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    private field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func GetDesignation() -> t_int64&
                    {
                        return this.Value<exposeCapability>;
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    t_int64& alias = c.GetDesignation();
                    @alias = 73;
                    return @@alias;
                }
            }
            """;
        IReadOnlyList<int>? Authorize(PortableNominalReturnRequest request) =>
            request.Authority == "exposeCapability" &&
            request.FunctionName.EndsWith(":GetDesignation", StringComparison.Ordinal) &&
            request.Subject == new EntityType.Designation(EntityType.Of(PrimitiveType.Int64))
                ? [0] : null;
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(source, "origin"));
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin", authorizeReturn: Authorize);
        Assert.Equal(73L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(73L, temporal.Results[0].Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("<exposeCapability>", ""), "origin", authorizeReturn: Authorize));
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source, "origin", authorizeReturn: _ => [1]));
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("exposeCapability", "unknownCapability"), "origin", authorizeReturn: Authorize));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted));
    }

    [Fact]
    public void DynamicMemberSelectionPreservesIdentityAndRejectsInvisibleOrdinals()
    {
        const string source = """
            module (name:"dynamic-members",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    public field t_int64 First
                    private field t_int64 Hidden
                    public field t_int64 Last
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n, 42, 99);
                    }
                    public func Read(t_int64 index) -> t_int64
                    {
                        return @member(this, @index);
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    t_int64 i = 2;
                    t_int64& alias = member(c, @i);
                    @alias = 73;
                    return @c.Last * 100 + c.Read(1);
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin");
        Assert.Equal(7342L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(7342L, temporal.Results[0].Value!.Value.Bits);
        foreach (var ordinal in new[] { "1", "3", "-1" })
        {
            var invalid = PortableTypedSourceContracts.CompileNominalOwned(
                source.Replace("t_int64 i = 2", "t_int64 i = " + ordinal), "origin");
            Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(invalid.Image,
                invalid.Nominal, invalid.Ownership));
        }
    }

    [Fact]
    public void DynamicCompoundMemberSelectionReturnsTheExactSelectedSubtree()
    {
        const string source = """
            module (name:"dynamic-subtrees",version:"1",author:"Ubytec")
            {
                struct Inner
                {
                    field t_int64 Value
                }
                struct Outer
                {
                    field t_Inner Left
                    field t_Inner Right
                }
                func Main() -> t_int64
                {
                    t_Outer p = new Outer(new Inner(12), new Inner(42));
                    t_int64 i = 1;
                    t_Inner& sub = member(p, @i);
                    (@sub).Value = 73;
                    return @p.Left.Value * 100 + @p.Right.Value;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin");
        Assert.Equal(1273L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(1273L, temporal.Results[0].Value!.Value.Bits);
    }

    [Fact]
    public void HeterogeneousMemberSelectionFiltersByExactScalarOrNominalContentType()
    {
        const string source = """
            module (name:"typed-member",version:"1",author:"Ubytec")
            {
                struct Inner
                {
                    field t_int64 Value
                }
                struct Other
                {
                    field t_int64 Value
                }
                struct Outer
                {
                    field t_int64 Number
                    field t_bool Flag
                    field t_Inner Left
                    field t_Other Right
                }
                func Main() -> t_int64
                {
                    t_Outer p = new Outer(12, true, new Inner(42), new Other(99));
                    t_int64 i = 2;
                    t_Inner& sub = member(p, @i, t_Inner);
                    (@sub).Value = 73;
                    t_int64& number = member(p, 0, t_int64);
                    @number = 21;
                    return @p.Number * 100 + @p.Left.Value;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin");
        Assert.Equal(2173L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(2173L, temporal.Results[0].Value!.Value.Bits);
        foreach (var ordinal in new[] { "0", "1", "3", "4", "-1" })
        {
            var invalid = PortableTypedSourceContracts.CompileNominalOwned(
                source.Replace("t_int64 i = 2", "t_int64 i = " + ordinal), "origin");
            Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(invalid.Image,
                invalid.Nominal, invalid.Ownership));
        }
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominalOwned(source.Replace(", t_Inner)", ")"), "origin"));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominalOwned(source.Replace(", t_Inner)", ", t_Missing)"), "origin"));
    }

    [Fact]
    public void DynamicInvokePreservesReceiverAndEvaluatesArgumentsExactlyOnce()
    {
        const string source = """
            module (name:"dynamic-invoke",version:"1",author:"Ubytec")
            {
                class Counter
                {
                    private field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func Add(t_int64 n) -> t_int64
                    {
                        this.Value = @this.Value + @n;
                        return @this.Value;
                    }
                    private func Hidden(t_int64 n) -> t_int64
                    {
                        return @this.Value + @n;
                    }
                    public func Mismatch(t_bool flag) -> t_int64
                    {
                        return @this.Value;
                    }
                    public func Subtract(t_int64 n) -> t_int64
                    {
                        this.Value = @this.Value - @n;
                        return @this.Value;
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    t_int64 i = 3;
                    t_int64 count = 2;
                    t_int64 result = invoke(c, @i, ++count);
                    return @result * 100 + @count;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin");
        Assert.Equal(903L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(903L, temporal.Results[0].Value!.Value.Bits);
        var add = PortableTypedSourceContracts.CompileNominalOwned(source.Replace("t_int64 i = 3", "t_int64 i = 0"), "origin");
        Assert.Equal(1503L, PortableTypedBinary.RunOwnedModule(add.Image, add.Nominal, add.Ownership).Value!.Value.Bits);
        foreach (var ordinal in new[] { "1", "2", "4", "-1" })
        {
            var invalid = PortableTypedSourceContracts.CompileNominalOwned(
                source.Replace("t_int64 i = 3", "t_int64 i = " + ordinal), "origin");
            Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(invalid.Image,
                invalid.Nominal, invalid.Ownership));
        }
    }

    [Fact]
    public void DynamicInvokeCanReturnDesignationWithoutChangingItsOrigin()
    {
        const string source = """
            module (name:"dynamic-invoke-return",version:"1",author:"Ubytec")
            {
                struct Pair
                {
                    field t_int64 Left
                    field t_int64 Right
                    func GetLeft() -> t_int64&
                    {
                        return this.Left;
                    }
                    func GetRight() -> t_int64&
                    {
                        return this.Right;
                    }
                }
                func Main() -> t_int64
                {
                    t_Pair p = new Pair(12, 42);
                    t_int64 i = 1;
                    t_int64& alias = invoke(p, @i);
                    @alias = 73;
                    return @p.Left * 100 + @p.Right;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin");
        Assert.Equal(1273L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(1273L, temporal.Results[0].Value!.Value.Bits);
    }

    [Fact]
    public void RuntimeAuthorityRevokesExactLoanAndReturnSitesInBothExecutors()
    {
        const string source = """
            module (name:"runtime-authority",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                class Counter
                {
                    private field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func Read() -> t_int64
                    {
                        return Observe(this.Value<observeCapability>);
                    }
                    public func Expose() -> t_int64&
                    {
                        return this.Value<exposeCapability>;
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    t_int64 n = c.Read();
                    t_int64& alias = c.Expose();
                    return @n + @@alias;
                }
            }
            """;
        PortableNominalLoanRequest? loan = null;
        PortableNominalReturnRequest? returned = null;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: request => { loan = request; return PortableLoanAccess.Read; },
            authorizeReturn: request => { returned = request; return [0]; });
        Assert.NotNull(loan);
        Assert.NotNull(returned);
        var bank = compiled.Ownership.CreateRuntimeAuthority();
        Assert.Equal(24L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership, runtimeAuthority: bank).Value!.Value.Bits);
        foreach (var site in new[] { (loan!.Function, loan.Pc), (returned!.Function, returned.Pc) })
        {
            var revoked = compiled.Ownership.CreateRuntimeAuthority();
            Assert.True(revoked.Revoke(site.Function, site.Pc));
            Assert.False(revoked.Revoke(site.Function, site.Pc));
            Assert.Throws<InvalidDataException>(() => revoked.Revoke(-1, -1));
            Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(compiled.Image,
                compiled.Nominal, compiled.Ownership, runtimeAuthority: revoked));
            var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal,
                compiled.Ownership, contexts: 2, parallel: true, runtimeAuthority: revoked);
            using var snapshot = temporal.Snapshot;
            Assert.All(temporal.Results, result => Assert.NotNull(result.Fault));
        }
        var separate = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read, authorizeReturn: _ => [0]);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(separate.Image,
            separate.Nominal, separate.Ownership, runtimeAuthority: bank));
    }

    [Fact]
    public void NamedCapabilitiesHaveScopedRuntimeIdentityAndRevokeAllBoundUses()
    {
        const string source = """
            module (name:"capability-individual",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                class Counter
                {
                    private field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func ReadTwice() -> t_int64
                    {
                        return Observe(this.Value<observeCapability>) + Observe(this.Value<observeCapability>);
                    }
                    public func ReadOnce() -> t_int64
                    {
                        return Observe(this.Value<observeCapability>);
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    return c.ReadTwice() + c.ReadOnce();
                }
            }
            """;
        var requests = new List<PortableNominalLoanRequest>();
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: request => { requests.Add(request); return PortableLoanAccess.Read; });
        var twice = requests.Where(r => r.CallerName.EndsWith(":ReadTwice", StringComparison.Ordinal)).ToArray();
        var once = Assert.Single(requests, r => r.CallerName.EndsWith(":ReadOnce", StringComparison.Ordinal));
        Assert.Equal(2, twice.Length);
        var bank = compiled.Ownership.CreateRuntimeAuthority();
        var handle = bank.Resolve(twice[0].Function, "observeCapability");
        Assert.Same(handle, bank.Resolve(twice[1].Function, "observeCapability"));
        Assert.NotSame(handle, bank.Resolve(once.Function, "observeCapability"));
        Assert.Equal(PortableNominalCapabilityKind.Loan, handle.Kind);
        Assert.Equal(new EntityType.Designation(EntityType.Of(PrimitiveType.Int64)), handle.Subject);
        Assert.Equal(36L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership, runtimeAuthority: bank).Value!.Value.Bits);
        var another = compiled.Ownership.CreateRuntimeAuthority();
        Assert.Throws<InvalidDataException>(() => another.Revoke(handle));
        Assert.Throws<InvalidDataException>(() => bank.Revoke(new PortableNominalRuntimeAuthority.Capability(
            new(twice[0].Function, twice[0].Pc, handle.Name, handle.Kind, handle.Subject))));
        Assert.True(bank.Revoke(handle));
        Assert.False(bank.Revoke(handle));
        Assert.All(twice, site => Assert.Throws<InvalidDataException>(() => bank.Require(site.Function, site.Pc)));
        bank.Require(once.Function, once.Pc);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(compiled.Image,
            compiled.Nominal, compiled.Ownership, runtimeAuthority: bank));
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership, runtimeAuthority: bank);
        using var snapshot = temporal.Snapshot;
        Assert.NotNull(temporal.Results[0].Fault);
        Assert.Equal(36L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership, runtimeAuthority: another).Value!.Value.Bits);
    }

    [Fact]
    public void ExplicitCapabilityDeclarationsAreTypedScopedAndDoNotCreateAuthority()
    {
        const string source = """
            module (name:"declared-capability",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                class Counter
                {
                    private field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func Read() -> t_int64
                    {
                        capability observeCapability loan t_int64;
                        return Observe(this.Value<observeCapability>);
                    }
                    public func GetDesignation() -> t_int64&
                    {
                        capability exposeCapability expose t_int64;
                        return this.Value<exposeCapability>;
                    }
                }
                func Main() -> t_int64
                {
                    t_Counter c = new Counter(12);
                    t_int64& alias = c.GetDesignation();
                    @alias = 73;
                    return c.Read();
                }
            }
            """;
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(source, "origin"));
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read, authorizeReturn: _ => [0]);
        Assert.Equal(73L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(73L, temporal.Results[0].Value!.Value.Bits);
        foreach (var invalid in new[]
        {
            source.Replace("observeCapability loan t_int64", "observeCapability expose t_int64"),
            source.Replace("observeCapability loan t_int64", "observeCapability loan t_bool"),
            source.Replace("observeCapability loan t_int64", "otherCapability loan t_int64"),
            source.Replace("capability observeCapability loan t_int64",
                "capability observeCapability loan t_int64;\n                        capability observeCapability loan t_int64"),
            source.Replace("capability observeCapability loan t_int64",
                "t_int64 n = 0;\n                        capability observeCapability loan t_int64"),
            source.Replace("exposeCapability expose t_int64", "exposeCapability loan t_int64")
        })
            Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
                PortableTypedSourceContracts.CompileNominalOwned(invalid, "origin",
                    authorizeLoan: _ => PortableLoanAccess.Read, authorizeReturn: _ => [0]));
    }

    [Fact]
    public void DelegatedCapabilityRequiresExactLiveCallerAndCannotWidenEffects()
    {
        const string source = """
            module (name:"delegated-capability",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Child(t_int64& target) -> t_int64
                {
                    capability borrowed loan t_int64;
                    return Observe((@target)<borrowed>);
                }
                func Parent(t_int64& target) -> t_int64
                {
                    capability original loan t_int64;
                    t_int64 seen = Observe((@target)<original>);
                    return @seen + Child(@target);
                }
                func Main() -> t_int64
                {
                    t_int64 n = 12;
                    return Parent(n);
                }
            }
            """;
        // Separate confinement of the argument itself: the original loan
        // ends before the ordinary Child call. Child is independently
        // verified for its exact use and only receives a capability lease.
        var uses = new List<PortableNominalLoanRequest>();
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: request => { uses.Add(request); return PortableLoanAccess.Read; });
        var parent = Assert.Single(uses, x => x.CallerName == "Parent");
        var child = Assert.Single(uses, x => x.CallerName == "Child");
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        int pc = Assert.Single(plan.Functions[parent.Function].Code.Select((instruction, index) => (instruction, index)), x => x.instruction.Operation == PortableTypedOperation.Call && x.instruction.Argument == child.Function).index;
        var edge = new PortableNominalCapabilityDelegation(parent.Function, pc, "original", child.Function, "borrowed");
        var bank = compiled.Ownership.CreateRuntimeAuthority([edge]);
        Assert.Equal(24L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership, runtimeAuthority: bank).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership, runtimeAuthority: bank);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(24L, temporal.Results[0].Value!.Value.Bits);
        var bypass = bank.Enter(child.Function);
        Assert.Throws<InvalidDataException>(() => bank.Require(bypass, child.Pc));
        bank.Close(bypass);
        // Even a bank issued for the exact same receipt has its own
        // live activation identities. A matching function is insufficient.
        var otherBank = compiled.Ownership.CreateRuntimeAuthority([edge]);
        var foreign = otherBank.Enter(parent.Function);
        Assert.Throws<InvalidDataException>(() => bank.Require(foreign, parent.Pc));
        Assert.Throws<InvalidDataException>(() => bank.Enter(child.Function, foreign, pc));
        Assert.Throws<InvalidDataException>(() => bank.Close(foreign));
        otherBank.Require(foreign, parent.Pc);
        otherBank.Close(foreign);
        var forged = new PortableNominalRuntimeAuthority.Activation(parent.Function, null,
            new Dictionary<PortableNominalRuntimeAuthority.Capability, PortableNominalRuntimeAuthority.Capability>());
        Assert.Throws<InvalidDataException>(() => bank.Require(forged, parent.Pc));
        Assert.Throws<InvalidDataException>(() => bank.Enter(child.Function, forged, pc));
        var owner = bank.Enter(parent.Function);
        var lease = bank.Enter(child.Function, owner, pc);
        bank.Require(lease, child.Pc);
        bank.Close(owner);
        Assert.Throws<InvalidDataException>(() => bank.Enter(child.Function, owner, pc));
        Assert.Throws<InvalidDataException>(() => bank.Require(lease, child.Pc));
        bank.Close(lease);

        // Guest surrender operates on the current invocation, not the
        // bank-wide host handle. Other contexts and fresh activations survive.
        int parentSlot = bank.LocalSlot(parent.Function, "original");
        int childSlot = bank.LocalSlot(child.Function, "borrowed");
        var firstOwner = bank.Enter(parent.Function);
        var secondOwner = bank.Enter(parent.Function);
        var firstLease = bank.Enter(child.Function, firstOwner, pc);
        var siblingLease = bank.Enter(child.Function, firstOwner, pc);
        var secondLease = bank.Enter(child.Function, secondOwner, pc);
        Assert.Throws<InvalidDataException>(() => bank.Surrender(firstOwner, -1));
        Assert.Throws<InvalidDataException>(() => bank.Surrender(firstOwner, int.MaxValue));
        Assert.True(bank.Surrender(firstLease, childSlot));
        Assert.False(bank.Surrender(firstLease, childSlot));
        Assert.Throws<InvalidDataException>(() => bank.Require(firstLease, child.Pc));
        bank.Require(firstOwner, parent.Pc);
        bank.Require(siblingLease, child.Pc);
        bank.Require(secondLease, child.Pc);
        Assert.True(bank.Surrender(firstOwner, parentSlot));
        Assert.False(bank.Surrender(firstOwner, parentSlot));
        Assert.Throws<InvalidDataException>(() => bank.Require(firstOwner, parent.Pc));
        Assert.Throws<InvalidDataException>(() => bank.Require(siblingLease, child.Pc));
        Assert.Throws<InvalidDataException>(() => bank.Enter(child.Function, firstOwner, pc));
        bank.Require(secondOwner, parent.Pc);
        bank.Require(secondLease, child.Pc);
        var unbound = bank.Enter(child.Function);
        Assert.Throws<InvalidDataException>(() => bank.Surrender(unbound, childSlot));
        bank.Close(unbound);
        var foreignOwner = otherBank.Enter(parent.Function);
        Assert.Throws<InvalidDataException>(() => bank.Surrender(foreignOwner, parentSlot));
        otherBank.Require(foreignOwner, parent.Pc);
        otherBank.Close(foreignOwner);
        bank.Close(firstLease);
        bank.Close(siblingLease);
        bank.Close(firstOwner);
        Assert.Throws<InvalidDataException>(() => bank.Surrender(firstOwner, parentSlot));
        bank.Close(secondLease);
        bank.Close(secondOwner);
        var fresh = bank.Enter(parent.Function);
        bank.Require(fresh, parent.Pc);
        bank.Close(fresh);

        Assert.True(bank.Revoke(bank.Resolve(parent.Function, "original")));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(compiled.Image,
            compiled.Nominal, compiled.Ownership, runtimeAuthority: bank));
        var wrongEdge = compiled.Ownership.CreateRuntimeAuthority([edge with { Pc = parent.Pc }]);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(compiled.Image,
            compiled.Nominal, compiled.Ownership, runtimeAuthority: wrongEdge));
        var wider = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: request => request.CallerName == "Child"
                ? PortableLoanAccess.Read | PortableLoanAccess.Write : PortableLoanAccess.Read);
        Assert.Throws<InvalidDataException>(() => wider.Ownership.CreateRuntimeAuthority([edge]));
    }

    [Fact]
    public void SourceDelegationBindsExactCallAndRequiresIndependentHostAdmission()
    {
        const string source = """
            module (name:"source-delegation",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Child(t_int64& target) -> t_int64
                {
                    capability borrowed loan t_int64;
                    return Observe((@target)<borrowed>);
                }
                func Parent(t_int64& target) -> t_int64
                {
                    capability original loan t_int64;
                    t_int64 seen = Observe((@target)<original>);
                    return @seen + Child(@target)<borrowed=original>;
                }
                func Main() -> t_int64
                {
                    t_int64 n = 12;
                    return Parent(n);
                }
            }
            """;
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source, "origin", authorizeLoan: _ => PortableLoanAccess.Read));
        var edges = new List<PortableNominalCapabilityDelegation>();
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read,
            authorizeDelegation: edge => { edges.Add(edge); return true; });
        var edge = Assert.Single(edges);
        Assert.Equal("original", edge.ParentName);
        Assert.Equal("borrowed", edge.ChildName);
        Assert.Throws<InvalidDataException>(() => compiled.Ownership.CreateRuntimeAuthority([]));
        Assert.Equal(24L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(24L, temporal.Results[0].Value!.Value.Bits);
        var bank = compiled.Ownership.CreateRuntimeAuthority();
        Assert.True(bank.Revoke(bank.Resolve(edge.Caller, "original")));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(compiled.Image,
            compiled.Nominal, compiled.Ownership, runtimeAuthority: bank));
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: request => request.CallerName == "Child"
                ? PortableLoanAccess.Read | PortableLoanAccess.Write : PortableLoanAccess.Read,
            authorizeDelegation: _ => true));
    }

    [Fact]
    public void MultipleSourceDelegationsShareOneCallAndAllRequireApproval()
    {
        const string source = """
            module (name:"multiple-delegations",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Child(t_int64& target) -> t_int64
                {
                    capability a loan t_int64;
                    capability b loan t_int64;
                    t_int64 first = Observe((@target)<a>);
                    return @first + Observe((@target)<b>);
                }
                func Parent(t_int64& target) -> t_int64
                {
                    capability x loan t_int64;
                    capability y loan t_int64;
                    t_int64 first = Observe((@target)<x>);
                    t_int64 second = Observe((@target)<y>);
                    return @first + @second + Child(@target)<a=x,b=y>;
                }
                func Main() -> t_int64
                {
                    t_int64 n = 12;
                    return Parent(n);
                }
            }
            """;
        var edges = new List<PortableNominalCapabilityDelegation>();
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read,
            authorizeDelegation: edge => { edges.Add(edge); return true; });
        Assert.Equal(2, edges.Count);
        Assert.Equal((edges[0].Caller, edges[0].Pc, edges[0].Callee),
            (edges[1].Caller, edges[1].Pc, edges[1].Callee));
        Assert.Equal(new[] { "a", "b" }, edges.Select(edge => edge.ChildName).ToArray());
        Assert.Equal(48L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(48L, temporal.Results[0].Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read,
            authorizeDelegation: edge => edge.ChildName == "a"));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominalOwned(source.Replace("<a=x,b=y>", "<a=x,a=y>"), "origin",
                authorizeLoan: _ => PortableLoanAccess.Read, authorizeDelegation: _ => true));
    }

    [Fact]
    public void InstanceAndDynamicDelegationAdmitEveryExactAlternative()
    {
        const string source = """
            module (name:"method-delegation",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                class Counter
                {
                    private field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func First(t_int64 n) -> t_int64
                    {
                        capability borrowed loan t_int64;
                        return Observe(this.Value<borrowed>) + @n;
                    }
                    public func Second(t_int64 n) -> t_int64
                    {
                        capability borrowed loan t_int64;
                        return Observe(this.Value<borrowed>) - @n;
                    }
                }
                func Main() -> t_int64
                {
                    capability original loan t_int64;
                    t_int64 seed = 12;
                    t_int64 seen = Observe(seed<original>);
                    t_Counter counter = new Counter(12);
                    t_int64 count = 2;
                    t_int64 direct = counter.First(1)<borrowed=original>;
                    t_int64 indirect = invoke(counter,1,++count)<borrowed=original>;
                    return @seen + @direct + @indirect + @count;
                }
            }
            """;
        var edges = new List<PortableNominalCapabilityDelegation>();
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read,
            authorizeDelegation: edge => { edges.Add(edge); return true; });
        Assert.Equal(3, edges.Count);
        Assert.Equal(3, edges.Select(edge => (edge.Caller, edge.Pc)).Distinct().Count());
        Assert.Equal(2, edges.Select(edge => edge.Callee).Distinct().Count());
        Assert.Equal(37L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(37L, temporal.Results[0].Value!.Value.Bits);
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read,
            authorizeDelegation: edge => edge.Callee == edges[0].Callee));
        // Even a non-selected candidate must satisfy the declaration contract.
        int second = source.IndexOf("public func Second", StringComparison.Ordinal);
        string incompatible = source[..second] + source[second..].Replace(
            "capability borrowed loan t_int64", "capability different loan t_int64")
            .Replace("this.Value<borrowed>", "this.Value<different>");
        Assert.NotEqual(source, incompatible);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominalOwned(incompatible, "origin",
                authorizeLoan: _ => PortableLoanAccess.Read, authorizeDelegation: _ => true));
    }

    [Fact]
    public void VoidDelegationUsesNoFabricatedResultAndRejectsValueContexts()
    {
        const string source = """
            module (name:"void-delegation",version:"1",author:"Ubytec")
            {
                func Increment(t_int64& target) -> t_void
                {
                    (@target) = @@target + 1;
                    return;
                }
                func Child(t_int64& target) -> t_void
                {
                    capability borrowed loan t_int64;
                    call Increment((@target)<borrowed>);
                    return;
                }
                class Counter
                {
                    field t_int64 Value
                    public func init(t_int64 n) -> t_Counter
                    {
                        return construct Counter(@n);
                    }
                    public func First(t_int64& target) -> t_void
                    {
                        capability borrowed loan t_int64;
                        call Increment((@target)<borrowed>);
                        return;
                    }
                    public func Second(t_int64& target) -> t_void
                    {
                        capability borrowed loan t_int64;
                        call Increment((@target)<borrowed>);
                        return;
                    }
                }
                func Main() -> t_int64
                {
                    capability original loan t_int64;
                    t_int64 n = 12;
                    call Increment(n<original>);
                    Child(n)<borrowed=original>;
                    t_Counter c = new Counter(0);
                    c.First(n)<borrowed=original>;
                    invoke(c,1,n)<borrowed=original>;
                    return @n;
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read | PortableLoanAccess.Write,
            authorizeDelegation: _ => true);
        Assert.Equal(16L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(16L, temporal.Results[0].Value!.Value.Bits);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominalOwned(source.Replace(
                "Child(n)<borrowed=original>", "t_int64 impossible = Child(n)<borrowed=original>"), "origin",
                authorizeLoan: _ => PortableLoanAccess.Read | PortableLoanAccess.Write, authorizeDelegation: _ => true));
    }

    [Fact]
    public void ExplicitAttenuationIsReceiptBoundAndCannotBeWidened()
    {
        const string source = """
            module (name:"attenuated-delegation",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Child(t_int64& target) -> t_int64
                {
                    capability borrowed loan t_int64;
                    return Observe((@target)<borrowed>);
                }
                func Parent(t_int64& target) -> t_int64
                {
                    capability original loan t_int64;
                    t_int64 seen = Observe((@target)<original>);
                    return @seen + Child(@target)<borrowed=original.read>;
                }
                func Main() -> t_int64
                {
                    t_int64 n = 12;
                    return Parent(n);
                }
            }
            """;
        var edges = new List<PortableNominalCapabilityDelegation>();
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: request => request.CallerName == "Child" ? PortableLoanAccess.Read :
                PortableLoanAccess.Read | PortableLoanAccess.Write,
            authorizeDelegation: edge => { edges.Add(edge); return true; });
        Assert.Equal(PortableLoanAccess.Read, Assert.Single(edges).Limit!.Value);
        Assert.Equal(24L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal,
            compiled.Ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(24L, temporal.Results[0].Value!.Value.Bits);
        // The child's independently admitted ceiling cannot exceed the
        // explicitly requested subset even when the parent could grant it.
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read | PortableLoanAccess.Write,
            authorizeDelegation: _ => true));
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("original.read>", "original.readwrite>"), "origin",
            authorizeLoan: _ => PortableLoanAccess.Read, authorizeDelegation: _ => true));
        Assert.Throws<InvalidDataException>(() => PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("original.read>", "original.write>"), "origin",
            authorizeLoan: request => request.CallerName == "Child" ? PortableLoanAccess.Read :
                PortableLoanAccess.Read | PortableLoanAccess.Write, authorizeDelegation: _ => true));
        Assert.Throws<InvalidDataException>(() => compiled.Ownership.CreateRuntimeAuthority(
            [edges[0] with { Limit = PortableLoanAccess.Read | PortableLoanAccess.Write }]));
    }

    [Fact]
    public void NominalRevocationIsAnOrderedReplayableAdmissionBeforeWorkerTurns()
    {
        const string source = """
            module (name:"temporal-revocation",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Child(t_int64& target) -> t_int64
                {
                    capability borrowed loan t_int64;
                    return Observe((@target)<borrowed>);
                }
                func Parent(t_int64& target) -> t_int64
                {
                    capability original loan t_int64;
                    t_int64 seen = Observe((@target)<original>);
                    return @seen + Child(@target)<borrowed=original>;
                }
                func Main() -> t_int64
                {
                    t_int64 n = 12;
                    return Parent(n);
                }
            }
            """;
        var edges = new List<PortableNominalCapabilityDelegation>();
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read,
            authorizeDelegation: edge => { edges.Add(edge); return true; });
        var edge = Assert.Single(edges);
        var baseline = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership, contexts: 2);
        using var baselineSnapshot = baseline.Snapshot;
        Assert.All(baseline.Results, result => Assert.Equal(24L, result.Value!.Value.Bits));
        ulong entryRound = baseline.Events.First(e => e.Effect is
            { Kind: PortableTemporalEffectKind.TypedCall, Typed.Callee.FunctionIndex: var fn } && fn == (uint)edge.Callee).Effect!.Round;
        // The child's lease already exists. Revocation of the ancestor at
        // the next boundary must invalidate its later loan in both contexts.
        var serial = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership,
            contexts: 2, revocations: [new(entryRound + 1, edge.Caller, "original")]);
        using var serialSnapshot = serial.Snapshot;
        Assert.All(serial.Results, result => Assert.NotNull(result.Fault));
        var admission = Assert.Single(serial.Events, e => e.Effect?.Kind ==
            PortableTemporalEffectKind.NominalCapabilityRevokeAdmission);
        Assert.Equal(entryRound + 1, admission.Effect!.Round);
        Assert.Equal(PortableAdmissionKind.RevokeNominalCapability, Assert.Single(serialSnapshot.Journal).Kind);
        Assert.All(serial.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.TypedFault),
            fault => Assert.Contains(admission.Id, fault.Effect!.Dependencies));
        var replay = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership,
            contexts: 2, parallel: true, expectedReplay: serialSnapshot);
        using var replaySnapshot = replay.Snapshot;
        Assert.All(replay.Results, result => Assert.NotNull(result.Fault));
        Assert.True(serialSnapshot.Trace.SequenceEqual(replaySnapshot.Trace));
        Assert.Equal(compiled.Ownership.PolicyDigest, serialSnapshot.NominalPolicyDigest);
        var equivalent = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read, authorizeDelegation: _ => true);
        Assert.Equal(compiled.Ownership.PolicyDigest, equivalent.Ownership.PolicyDigest);
        var wider = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read | PortableLoanAccess.Write, authorizeDelegation: _ => true);
        Assert.True(compiled.Image.SequenceEqual(wider.Image));
        Assert.NotEqual(compiled.Ownership.PolicyDigest, wider.Ownership.PolicyDigest);
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.RunOwnedModule(
            wider.Image, wider.Nominal, wider.Ownership, contexts: 2, expectedReplay: serialSnapshot));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.RunOwnedModule(
            compiled.Image, compiled.Nominal, compiled.Ownership, contexts: 2,
            expectedReplay: serialSnapshot with { NominalPolicyDigest = null }));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.RunOwnedModule(
            compiled.Image, compiled.Nominal, compiled.Ownership, revocations: [new(0, edge.Caller, "original")]));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.RunOwnedModule(
            compiled.Image, compiled.Nominal, compiled.Ownership, revocations: [new(1, edge.Caller, "missing")]));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.RunOwnedModule(
            compiled.Image, compiled.Nominal, compiled.Ownership, runtimeAuthority: compiled.Ownership.CreateRuntimeAuthority(),
            expectedReplay: serialSnapshot));
    }

    [Fact]
    public void AuthorityRequestDescriptorIsCanonicalAndBoundToExactTypedSites()
    {
        const string source = """
            module (name:"authority-descriptor",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Child(t_int64& target) -> t_int64
                {
                    capability borrowed loan t_int64;
                    return Observe((@target)<borrowed>);
                }
                func Parent(t_int64& target) -> t_int64
                {
                    capability original loan t_int64;
                    t_int64 seen = Observe((@target)<original>);
                    return @seen + Child(@target)<borrowed=original.read>;
                }
                func Main() -> t_int64
                {
                    t_int64 n = 12;
                    return Parent(n);
                }
            }
            """;
        var requests = new List<PortableNominalLoanRequest>();
        var edges = new List<PortableNominalCapabilityDelegation>();
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: r => { requests.Add(r); return PortableLoanAccess.Read; },
            authorizeDelegation: edge => { edges.Add(edge); return true; });
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        var descriptor = PortableNominalAuthorityDescriptor.FromRequests(requests, [], edges);
        var image = PortableModuleFormat.Decode(compiled.Image, compiled.Nominal.Trusted);
        var section = image.GetRequiredSection(PortableModuleSectionKind.NominalAuthorityDescriptor);
        Assert.Equal(PortableModuleSectionFlags.Critical, section.Flags);
        Assert.Equal(descriptor.Encode(), section.Payload.ToArray());
        Assert.All(plan.Functions, f => Assert.True(f.RequiresOwnedAuthority));
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunModule(compiled.Image,
            trustedAggregates: compiled.Nominal.Trusted));
        Assert.Throws<InvalidDataException>(() => PortableTypedReference.Run(plan.Functions, plan.Entry));
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run(plan.Functions, [plan.Entry]));
        Assert.Throws<InvalidDataException>(() => PortableBinaryCodec.Encode(new(image.MajorVersion, image.MinorVersion,
            image.Sections.Where(s => s.Kind != section.Kind).ToArray(), null), compiled.Nominal.Trusted));
        var forged = section with { Payload = (descriptor with
        {
            Edges = [edges[0] with { Limit = PortableLoanAccess.Write }]
        }).Encode() };
        Assert.Throws<InvalidDataException>(() => PortableBinaryCodec.Encode(new(image.MajorVersion, image.MinorVersion,
            image.Sections.Select(s => s.Kind == section.Kind ? forged : s).ToArray(), null), compiled.Nominal.Trusted));
        var bytes = descriptor.Encode();
        var decoded = PortableNominalAuthorityDescriptor.Decode(bytes);
        decoded.Verify(plan.Functions);
        Assert.Equal(bytes, decoded.Encode());
        Assert.Equal(bytes, PortableNominalAuthorityDescriptor.FromRequests(requests.AsEnumerable().Reverse(), [], edges).Encode());
        Assert.Throws<InvalidDataException>(() => PortableNominalAuthorityDescriptor.Decode(bytes[..^1]));
        Assert.Throws<InvalidDataException>(() => PortableNominalAuthorityDescriptor.Decode([.. bytes, 0]));
        Assert.Throws<InvalidDataException>(() => (decoded with
        {
            Edges = [edges[0] with { Pc = -1 }]
        }).Verify(plan.Functions));
        Assert.Throws<InvalidDataException>(() => (decoded with
        {
            Uses = [.. decoded.Uses, decoded.Uses[0]]
        }).Verify(plan.Functions));
        Assert.Throws<InvalidDataException>(() => (decoded with
        {
            Uses = [decoded.Uses[0] with { Argument = int.MaxValue }, .. decoded.Uses.Skip(1)]
        }).Verify(plan.Functions));
    }

    [Fact]
    public void DistributedNominalBinaryRequiresIndependentEvidenceAndFreshHostPolicy()
    {
        const string source = """
            module (name:"distributed-authority",version:"1",author:"untrusted-display-author")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Child(t_int64& target) -> t_int64
                {
                    capability borrowed loan t_int64;
                    return Observe((@target)<borrowed>);
                }
                func Parent(t_int64& target) -> t_int64
                {
                    capability original loan t_int64;
                    t_int64 seen = Observe((@target)<original>);
                    return @seen + Child(@target)<borrowed=original.read>;
                }
                func Main() -> t_int64
                {
                    t_int64 n = 12;
                    return Parent(n);
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read, authorizeDelegation: _ => true);
        byte[] distributed = compiled.Image.ToArray();
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(distributed));
        var evidence = new PortableNominalCodeEvidence(digest, "origin", "distributed-authority", "1",
            new Dictionary<int, Ubytec.Language.Syntax.TypeSystem.NominalTypeIdentity>(),
            new Dictionary<int, TypeModifiers>());
        Assert.Throws<InvalidDataException>(() =>
            PortableNominalBinaryAdmission.Admit(distributed, compiled.Nominal, evidence));
        Assert.Throws<InvalidDataException>(() =>
            PortableNominalBinaryAdmission.Admit(distributed, compiled.Nominal, evidence,
                authorizeLoan: _ => PortableLoanAccess.Read));
        var ownership = PortableNominalBinaryAdmission.Admit(distributed, compiled.Nominal, evidence,
            authorizeLoan: _ => PortableLoanAccess.Read, authorizeDelegation: _ => true);
        Assert.NotSame(compiled.Ownership, ownership);
        Assert.Equal(compiled.Ownership.PolicyDigest, ownership.PolicyDigest);
        Assert.Equal(24L, PortableTypedBinary.RunOwnedModule(distributed, compiled.Nominal, ownership).Value!.Value.Bits);
        var temporal = PortableTypedTemporal.RunOwnedModule(distributed, compiled.Nominal, ownership);
        using var snapshot = temporal.Snapshot;
        Assert.Null(temporal.Results[0].Fault);
        Assert.Equal(24L, temporal.Results[0].Value!.Value.Bits);
        distributed[^1] ^= 1;
        int consulted = 0;
        Assert.Throws<InvalidDataException>(() =>
            PortableNominalBinaryAdmission.Admit(distributed, compiled.Nominal, evidence,
                authorizeLoan: _ => { consulted++; return PortableLoanAccess.Read; }, authorizeDelegation: _ => true));
        Assert.Equal(0, consulted);
    }

    [Fact]
    public void SourceSurrenderIsActivationLocalStackNeutralAndReplayable()
    {
        const string source = """
            module (name:"surrender",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Child(t_int64& target) -> t_int64
                {
                    capability borrowed loan t_int64;
                    t_int64 seen = Observe((@target)<borrowed>);
                    surrender borrowed;
                    surrender borrowed;
                    return @seen;
                }
                func Parent(t_int64& target) -> t_int64
                {
                    capability original loan t_int64;
                    t_int64 seen = Observe((@target)<original>);
                    t_int64 child = Child(@target)<borrowed=original>;
                    return @seen + @child + Observe((@target)<original>);
                }
                func Main() -> t_int64
                {
                    t_int64 n = 12;
                    return Parent(n);
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read, authorizeDelegation: _ => true);
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Equal(2, plan.Functions.SelectMany(f => f.Code).Count(i => i.Operation == PortableTypedOperation.Surrender));
        var payload = PortableModuleFormat.Decode(compiled.Image, compiled.Nominal.Trusted)
            .GetRequiredSection(PortableModuleSectionKind.TypedDesignationExecutable).Payload;
        Assert.Equal(PortableTypedBinary.SurrenderVersion, System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(payload.Span));
        Assert.Equal(36L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership).Value!.Value.Bits);
        var serial = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership,
            contexts: 2, revocations: []);
        using var snapshot = serial.Snapshot;
        Assert.All(serial.Results, result => { Assert.Null(result.Fault); Assert.Equal(36L, result.Value!.Value.Bits); });
        var surrenderEvents = serial.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.NominalCapabilitySurrender).ToArray();
        Assert.Equal(4, surrenderEvents.Length);
        Assert.Equal(2, surrenderEvents.Count(e => e.Effect!.Auxiliary == 1));
        var replay = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership,
            contexts: 2, parallel: true, expectedReplay: snapshot);
        using var replaySnapshot = replay.Snapshot;
        Assert.True(snapshot.Trace.SequenceEqual(replaySnapshot.Trace));
        var denied = PortableTypedSourceContracts.CompileNominalOwned(
            source.Replace("return @seen;", "return Observe((@target)<borrowed>);"), "origin",
            authorizeLoan: _ => PortableLoanAccess.Read, authorizeDelegation: _ => true);
        Assert.Throws<InvalidDataException>(() => PortableTypedBinary.RunOwnedModule(denied.Image, denied.Nominal, denied.Ownership));
        var deniedTemporal = PortableTypedTemporal.RunOwnedModule(denied.Image, denied.Nominal, denied.Ownership);
        using var deniedSnapshot = deniedTemporal.Snapshot;
        Assert.NotNull(deniedTemporal.Results[0].Fault);
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominalOwned(source.Replace("surrender borrowed", "surrender missing"), "origin",
                authorizeLoan: _ => PortableLoanAccess.Read, authorizeDelegation: _ => true));
    }

    [Fact]
    public void CapabilityQueryReturnsBooleanAtCommittedAuthorityBoundary()
    {
        const string source = """
            module (name:"capability-query",version:"1",author:"Ubytec")
            {
                func Observe(t_int64& target) -> t_int64
                {
                    return @@target;
                }
                func Main() -> t_bool
                {
                    capability original loan t_int64;
                    t_int64 n = 12;
                    t_int64 seen = Observe(n<original>);
                    t_bool before = capability_active(original);
                    surrender original;
                    return @before && !capability_active(original);
                }
            }
            """;
        var compiled = PortableTypedSourceContracts.CompileNominalOwned(source, "origin",
            authorizeLoan: _ => PortableLoanAccess.Read);
        Assert.Equal(1L, PortableTypedBinary.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership).Value!.Value.Bits);
        var plan = PortableTypedBinary.DecodeModule(compiled.Image, compiled.Nominal.Trusted);
        Assert.Equal(2, plan.Functions.SelectMany(f => f.Code).Count(i => i.Operation == PortableTypedOperation.CapabilityActive));
        var serial = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership,
            contexts: 2, revocations: []);
        using var snapshot = serial.Snapshot;
        Assert.All(serial.Results, result => { Assert.Null(result.Fault); Assert.Equal(1L, result.Value!.Value.Bits); });
        var queries = serial.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.NominalCapabilityQuery).ToArray();
        Assert.Equal(4, queries.Length);
        Assert.Equal(2, queries.Count(e => e.Effect!.Auxiliary == 1));
        var replay = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership,
            contexts: 2, parallel: true, expectedReplay: snapshot);
        using var replaySnapshot = replay.Snapshot;
        Assert.True(snapshot.Trace.SequenceEqual(replaySnapshot.Trace));
        var revoked = PortableTypedTemporal.RunOwnedModule(compiled.Image, compiled.Nominal, compiled.Ownership,
            contexts: 2, revocations: [new(queries[0].Effect!.Round, plan.Entry, "original")]);
        using var revokedSnapshot = revoked.Snapshot;
        Assert.All(revoked.Results, result => { Assert.Null(result.Fault); Assert.Equal(0L, result.Value!.Value.Bits); });
        Assert.All(revoked.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.NominalCapabilityQuery),
            query => Assert.Equal(0UL, query.Effect!.Auxiliary));
        Assert.Throws<Ubytec.Language.Exceptions.SyntaxException>(() =>
            PortableTypedSourceContracts.CompileNominalOwned(source.Replace("capability_active(original)", "capability_active(missing)"),
                "origin", authorizeLoan: _ => PortableLoanAccess.Read));
    }
}
