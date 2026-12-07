using Ubytec.Language.AST;
using Ubytec.Language.Grammar;
using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using Ubytec.Language.Operations.Interfaces;
using Xunit;

namespace Ubytec.Tests;

public class RecursiveOpcodeTests
{
    private static IOpCode Ext(int escapeDepth, byte group, byte code, params ValueType[] operands)
    {
        var encodedTail = Enumerable.Repeat<ValueType>((byte)0xFF, escapeDepth - 1)
            .Concat(new ValueType[] { group, code })
            .Concat(operands)
            .ToArray();
        return OpcodeFactory.Create((byte)0xFF, [], [], encodedTail);
    }

    [Fact]
    public void SourceResolutionPreservesCompleteOpcodeIdentity()
    {
        Assert.True(OpcodeFactory.TryResolveMnemonic("add", out var core));
        Assert.Equal(OpcodeId.Core(0x20), core);
        Assert.Equal(new byte[] { 0x20 }, core.Encode());
        Assert.True(OpcodeFactory.TryResolveMnemonic("extended-stack", "push16", out var extended));
        Assert.Equal(new OpcodeId(1, 0x10, 0x11), extended);
        Assert.True(OpcodeFactory.TryResolveMnemonic("push16", out var unqualified));
        Assert.Equal(extended, unqualified);
        Assert.False(OpcodeFactory.TryResolveMnemonic("core", "push16", out _));
        Assert.IsType<ExtendedStackOperations.PUSH16>(OpcodeFactory.Create(extended, [], [], (ushort)2));
        Assert.Throws<ArgumentOutOfRangeException>(() => OpcodeId.Core(0xFF));
    }

    [Fact]
    public void HomonymsResolveOnlyWithinTheVisibleNamespaceSet()
    {
        var registry = new OpcodeSymbolRegistry();
        var core = OpcodeId.Core(0x20);
        var a = new OpcodeId(1, 0x20, 0x01);
        var b = new OpcodeId(2, 0x20, 0x01);
        registry.Register("core", "ADD", core);
        registry.Register("vendor.a", "ADD", a);
        registry.Register("vendor.b", "ADD", b);
        Assert.True(registry.TryResolveQualified("vendor.b", "add", out var resolved));
        Assert.Equal(b, resolved);
        Assert.True(registry.TryResolve("ADD", ["vendor.a"], out resolved));
        Assert.Equal(a, resolved);
        Assert.False(registry.TryResolve("ADD", ["missing"], out _));
        Assert.Throws<InvalidOperationException>(() => registry.TryResolve("ADD", ["core", "vendor.a"], out _));
        Assert.Throws<InvalidOperationException>(() => registry.TryResolve("ADD", ["vendor.a", "vendor.b"], out _));
        Assert.Throws<InvalidOperationException>(() => registry.Register("vendor.a", "add", b));
        Assert.Throws<InvalidOperationException>(() => registry.Register("vendor.c", "ADD", a));
        registry.Register("vendor.a", "PLUS", a);
        Assert.True(registry.TryResolveQualified("vendor.a", "plus", out resolved));
        Assert.Equal(a, resolved);
    }

    [Fact]
    public void QualifiedSourceHeadsPreserveOpcodeIdentityAndCoreExpressions()
    {
        LexicalAnalyst.InitializeGrammar();
        var tokens = LexicalAnalyst.Tokenize("core::PUSH 2 + 3;\ncore::ADD;\nextended-stack::PUSH16 2;");
        Assert.Contains(tokens, token => token.Source == "extended-stack::PUSH16");
        var instructions = ASTCompiler.Parse([.. tokens]);
        Assert.Equal(3, instructions.Length);
        Assert.NotNull(Assert.IsType<StackOperations.PUSH>(instructions[0]).Expression);
        Assert.IsType<ArithmeticOperations.ADD>(instructions[1]);
        var extended = Assert.IsType<ExtendedStackOperations.PUSH16>(instructions[2]);
        Assert.Equal((ushort)2, extended.StackIndex);
        Assert.Equal(new OpcodeId(1, 0x10, 0x11), ((IExtendedOpCode)extended).OpcodeId);
    }

    [Theory]
    [InlineData("missing::ADD")]
    [InlineData("core::PUSH16 2")]
    [InlineData("extended-stack::ADD")]
    public void UnknownQualifiedSourceNeverFallsBack(string source)
    {
        LexicalAnalyst.InitializeGrammar();
        var error = Assert.Throws<SyntaxException>(() => ASTCompiler.Parse([.. LexicalAnalyst.Tokenize(source + ";")]));
        Assert.Contains(source.Split(' ')[0], error.Message);
    }

    [Fact]
    public void QualifiedCoreReturnSurvivesModuleSemanticParsing()
    {
        const string source = """
module (name:"qualified", version:"0.1", author:"Ubytec")
{
    func Main() -> t_int64
    {
        core::RETURN 2 + 3;
    }
}
""";
        _ = SourceCompiler.CompileSemantic(source);
    }

    [Fact]
    public void ExistingDepthOneEncodingRemainsCompatible()
    {
        var op = Assert.IsType<ExtendedStackOperations.PUSH16>(Ext(1, 0x10, 0x11, (ushort)2));
        IExtendedOpCode extended = op;
        Assert.Equal(1, extended.EscapeDepth);
        Assert.Equal(new byte[] { 0xFF, 0x10, 0x11 }, extended.OpcodeId.Encode());
    }

    [Fact]
    public void EscapeDepthIsPartOfOpcodeIdentity()
    {
        const byte group = 0x7E;
        const byte code = 0x01;

        ExtendedOpcodeFactory.Register(2, group, code, (_, _, _) => new CoreOperations.NOP());
        ExtendedOpcodeFactory.Register(3, group, code, (_, _, _) => new CoreOperations.TRAP());

        Assert.IsType<CoreOperations.NOP>(Ext(2, group, code));
        Assert.IsType<CoreOperations.TRAP>(Ext(3, group, code));
        Assert.Throws<NotSupportedException>(() => Ext(1, group, code));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void OpcodeIdProducesCanonicalWirePrefix(int escapeDepth)
    {
        var id = new OpcodeId(escapeDepth, 0x20, 0x01);
        byte[] expected = Enumerable.Repeat((byte)0xFF, escapeDepth)
            .Concat(new byte[] { 0x20, 0x01 })
            .ToArray();
        Assert.Equal(expected, id.Encode());
    }

    [Fact]
    public void IncompleteEscapePrefixesAreRejected()
    {
        Assert.Throws<NotSupportedException>(() => OpcodeFactory.Create((byte)0xFF, [], []));
        Assert.Throws<NotSupportedException>(() => OpcodeFactory.Create((byte)0xFF, [], [], (byte)0x10));
        Assert.Throws<NotSupportedException>(() => OpcodeFactory.Create((byte)0xFF, [], [], (byte)0xFF));
        Assert.Throws<NotSupportedException>(() => OpcodeFactory.Create((byte)0xFF, [], [], (byte)0xFF, (byte)0x10));
    }

    [Fact]
    public void EscapeByteCannotBeAllocatedAsGroupOrOpcode()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpcodeId(1, 0xFF, 0x01));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpcodeId(1, 0x10, 0xFF));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpcodeId(0, 0x10, 0x01));
        Assert.Throws<NotSupportedException>(() =>
            OpcodeFactory.Create((byte)0xFF, [], [], (byte)0x10, (byte)0xFF));
    }

    [Fact]
    public void RuntimeRejectsEscapeDepthBeyondDefensiveLimit()
    {
        ValueType[] excessivePrefix = Enumerable
            .Repeat<ValueType>((byte)0xFF, ExtendedOpcodeFactory.MAX_SUPPORTED_ESCAPE_DEPTH)
            .ToArray();

        Assert.Throws<NotSupportedException>(() =>
            OpcodeFactory.Create((byte)0xFF, [], [], excessivePrefix));
    }
}
