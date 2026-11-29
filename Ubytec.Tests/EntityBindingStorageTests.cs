using Ubytec.Language.Exceptions;
using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.Model;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Xunit;
using Id = Ubytec.Language.Portable.PortableBindingInstanceId;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableBindingInstanceId, Ubytec.Tests.EntityBindingStorageTests.CellValue>;

namespace Ubytec.Tests;

public class EntityBindingStorageTests
{
    // A trusted typed reference layout for the managed interpreter, NOT an
    // admitted UBCM image. Reuse the runtime identity shape without assigning
    // an integer representation to designation values.
    public sealed record CellValue(PrimitiveType Type, long Bits);
    private static readonly EntityType I64 = EntityType.Of(PrimitiveType.Int64);
    private static EntityType Ref(EntityType type) => new EntityType.Designation(type);
    private static Operand Number(long value) => new Operand.Value(new CellValue(PrimitiveType.Int64, value));
    private static Operand Bool(bool value) => new Operand.Value(new CellValue(PrimitiveType.Bool, value ? 1 : 0));

    private sealed class Environment
    {
        internal readonly Id X, Y, R, Readonly;
        internal readonly HashSet<Id> Live = [];
        internal readonly Dictionary<Id, EntityAccess> Rights = [];
        internal readonly EntityBindingStorage<Id, CellValue> Storage;

        internal Environment()
        {
            var context = new PortableRuntimeContextId(Guid.NewGuid(), 1);
            var caller = new PortableActivationId(context, 1);
            var callee = new PortableActivationId(context, 2);
            X = new Id(caller, 0);
            Y = new Id(callee, 0);
            R = new Id(callee, 1);
            Readonly = new Id(callee, 2);
            foreach (var id in new[] { X, Y, R, Readonly })
            {
                Live.Add(id);
                Rights[id] = EntityAccess.Read | EntityAccess.Write;
            }
            Storage = new(Live.Contains, value => EntityType.Of(value.Type));
            Storage.Declare(X, I64);
            Storage.Declare(Y, I64);
            Storage.Declare(R, Ref(I64));
            Storage.Declare(Readonly, I64, readOnly: true);
            Storage.Initialize(X, Number(42));
            Storage.Initialize(Y, Number(42));
            Storage.Initialize(R, new Operand.Designation(X));
            Storage.Initialize(Readonly, Number(10));
        }

        internal EntityAccess Access(Id id) => Rights.GetValueOrDefault(id);

        private Id Resolve(string name) => name switch
        {
            "x" => X, "y" => Y, "ref" => R, "ro" => Readonly,
            _ => throw new InvalidOperationException()
        };

        internal EntityEvaluation<Id, CellValue> Evaluator(EntityBindingStorage<Id, CellValue>.PreparedUpdate? update = null) => new(
            Resolve, id => update is null ? Storage.Read(id, Access) : update.Read(id, Access),
            (id, value) => update is null ? Storage.Write(id, value, Access) : update.Write(id, value, Access),
            text => new CellValue(PrimitiveType.Int64, ScalarLiterals.Cell(text)),
            b => new CellValue(PrimitiveType.Bool, b ? 1 : 0),
            (left, right) => left == right, (left, right) => left == right,
            types: new EntityExpressionTypes(name => Storage.Describe(Resolve(name))));

        internal Operand Eval(string text, EntityBindingStorage<Id, CellValue>.PreparedUpdate? update = null) => Evaluator(update).Evaluate(
            ScalarExpressions.Parse([new SyntaxToken(text, 1, 0, text.Length, [])]));
    }

    [Fact]
    public void ReferenceCanDesignateAnotherActivationWithoutCollapsingItsIdentity()
    {
        var env = new Environment();
        Assert.Equal(new Operand.Designation(env.X), env.Eval("@ref"));
        Assert.Equal(Number(42), env.Eval("@@ref"));
        Assert.Equal(Bool(false), env.Eval("x == y"));
        Assert.Equal(Bool(true), env.Eval("x == @ref"));
        Assert.Equal(Number(50), env.Eval("@ref = 50"));
        Assert.Equal(Number(50), env.Eval("@x"));
        Assert.Equal(Number(42), env.Eval("@y"));
        Assert.Equal(new Operand.Designation(env.Y), env.Eval("ref = y"));
        Assert.Equal(Bool(true), env.Eval("y == @ref"));
    }

    [Fact]
    public void CopyingIdentityDoesNotGrantReadOrWriteAuthority()
    {
        var env = new Environment();
        env.Rights[env.X] = EntityAccess.None;
        Assert.Equal(new Operand.Designation(env.X), env.Eval("@ref"));
        Assert.Equal(Bool(true), env.Eval("x == @ref"));
        Assert.Throws<SyntaxException>(() => env.Eval("@@ref"));
        Assert.Throws<SyntaxException>(() => env.Eval("@ref = 50"));
        env.Rights[env.X] = EntityAccess.Read;
        Assert.Equal(Number(42), env.Eval("@@ref"));
        Assert.Throws<SyntaxException>(() => env.Eval("@ref = 50"));
        env.Rights[env.X] = EntityAccess.Read | EntityAccess.Write;
        Assert.Equal(Number(50), env.Eval("@ref = 50"));
    }

    [Fact]
    public void RetiredTargetCannotBeReadWrittenOrReinitialized()
    {
        var env = new Environment();
        Assert.Throws<SyntaxException>(() => env.Storage.Retire(env.X));
        env.Live.Remove(env.X);
        env.Storage.Retire(env.X);
        Assert.Equal(new Operand.Designation(env.X), env.Eval("@ref"));
        Assert.Throws<SyntaxException>(() => env.Eval("@@ref"));
        Assert.Throws<SyntaxException>(() => env.Eval("@ref = 50"));
        Assert.Throws<SyntaxException>(() => env.Storage.Declare(env.X, I64));
        // A previously stored dead designation can be replaced with a live one.
        Assert.Equal(new Operand.Designation(env.Y), env.Eval("ref = y"));
        Assert.Equal(Number(42), env.Eval("@@ref"));
    }

    [Fact]
    public void RuntimeChecksTypesAndReadonlyEvenWithoutExpressionTypeChecking()
    {
        var env = new Environment();
        Assert.Throws<SyntaxException>(() => env.Storage.Write(env.R, Number(1), env.Access));
        Assert.Throws<SyntaxException>(() => env.Storage.Write(env.X, new Operand.Designation(env.Y), env.Access));
        Assert.Throws<SyntaxException>(() => env.Storage.Write(env.Readonly, Number(1), env.Access));
        Assert.Throws<SyntaxException>(() => env.Storage.Initialize(env.Readonly, Number(1)));
        Assert.Equal(Number(10), env.Storage.Read(env.Readonly, env.Access));
        Assert.Equal(Number(42), env.Storage.Read(env.X, env.Access));
        Assert.Equal(new Operand.Designation(env.X), env.Storage.Read(env.R, env.Access));
    }

    [Fact]
    public void ExpressionBindingUpdatesSeeOwnWritesAndRemainInvisibleUntilCommit()
    {
        var env = new Environment();
        var failed = env.Storage.PrepareUpdate();
        Assert.Equal(Number(50), env.Eval("@ref = 50", failed));
        Assert.Equal(Number(50), env.Eval("@x", failed));
        Assert.Equal(Number(42), env.Eval("@x"));
        Assert.Throws<SyntaxException>(() => failed.Write(env.Readonly, Number(99), env.Access));
        var success = env.Storage.PrepareUpdate();
        env.Eval("@ref = 60", success);
        Assert.Equal(Number(60), env.Eval("@x", success));
        env.Eval("ref = y", success);
        Assert.Equal(Number(42), env.Eval("@@ref", success));
        Assert.Equal(Number(42), env.Eval("@x"));
        success.Commit(env.Storage);
        Assert.Equal(Number(60), env.Eval("@x"));
        Assert.Equal(Number(42), env.Eval("@@ref"));
        Assert.Throws<InvalidOperationException>(() => failed.Commit(env.Storage));
        Assert.Throws<InvalidOperationException>(() => success.Commit(env.Storage));
    }

    [Fact]
    public void UninitializedOrUndeclaredStorageCannotBeAccessed()
    {
        var env = new Environment();
        var other = new Id(env.X.Activation, 99);
        env.Live.Add(other);
        Assert.Throws<SyntaxException>(() => env.Storage.Read(other, _ => EntityAccess.Read));
        env.Storage.Declare(other, I64);
        Assert.Throws<SyntaxException>(() => env.Storage.Read(other, _ => EntityAccess.Read));
        Assert.Throws<SyntaxException>(() => env.Storage.Write(other, Number(1), _ => EntityAccess.Write));
        env.Storage.Initialize(other, Number(2));
        Assert.Equal(Number(2), env.Storage.Read(other, _ => EntityAccess.Read));
    }
}
