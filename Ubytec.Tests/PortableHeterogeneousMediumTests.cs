using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Tests;

public sealed class PortableHeterogeneousMediumTests
{
    private static readonly Guid M = EntityDomain.SourceBinder("M");
    private static PortableEntityTypeEntry Type(PrimitiveType primitive) => new(primitive, TypeModifiers.None, 0);
    private static PortableEntityTypeEntry Designation(PrimitiveType primitive) =>
        Type(primitive).Designate(new EntityDomain.CommonMedium(M));

    [Fact]
    public void OneMediumHoldsIndependentScalarTypesAndPreservesSignedContent()
    {
        var i = Designation(PrimitiveType.Int32);
        var b = Designation(PrimitiveType.Bool);
        var function = new PortableTypedFunction([], 0, Type(PrimitiveType.Int32),
            [new(Op.SharedDesignate, 1, LiteralType: b), new(Op.RetireDesignation, LiteralType: b),
             new(Op.SharedDesignate, 0, LiteralType: i), new(Op.Push, LiteralType: Type(PrimitiveType.Int32), LiteralBits: unchecked((ulong)-7L)),
             new(Op.Store), new(Op.SharedDesignate, 0, LiteralType: i), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([unchecked((ulong)-3L), 1UL],
            [new(0, 0, 0, PortableSharedRights.Read | PortableSharedRights.Write, M),
             new(0, 1, 1, PortableSharedRights.Retire, M)],
            InitialTypes: [PrimitiveType.Int32, PrimitiveType.Bool]);
        var run = PortableTypedTemporal.Run([function], [0], medium: medium, parallel: true);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.Equal(-7L, run.Results[0].Value!.Value.Bits);
        Assert.Single(run.Events, e => e.Effect?.Kind == PortableTemporalEffectKind.SharedRetire);
        var serial = PortableTypedTemporal.Run([function], [0], medium: medium);
        using var serialSnapshot = serial.Snapshot;
        Assert.Equal(snapshot.Trace.ToArray(), serialSnapshot.Trace.ToArray());
    }

    [Fact]
    public void StaticTypeCannotBeReinterpretedAndInitialBitsMustBeCanonical()
    {
        var actual = Designation(PrimitiveType.Int32);
        var function = new PortableTypedFunction([], 0, Type(PrimitiveType.Int32),
            [new(Op.SharedDesignate, 0, LiteralType: actual), new(Op.Evaluate), new(Op.Return)]);
        var medium = new PortableTypedCommonMedium([unchecked((ulong)-3L), 1UL],
            [new(0, 0, 0, PortableSharedRights.Read, M), new(0, 1, 1, PortableSharedRights.Read, M)],
            InitialTypes: [PrimitiveType.Int32, PrimitiveType.Bool]);
        var run = PortableTypedTemporal.Run([function], [0], medium: medium);
        using var snapshot = run.Snapshot;
        Assert.Null(run.Results[0].Fault);
        Assert.Equal(-3L, run.Results[0].Value!.Value.Bits);
        var forged = function with { Result = Type(PrimitiveType.Bool),
            Code = [new(Op.SharedDesignate, 0, LiteralType: Designation(PrimitiveType.Bool)), new(Op.Evaluate), new(Op.Return)] };
        var denied = PortableTypedTemporal.Run([forged], [0], medium: medium);
        using var deniedSnapshot = denied.Snapshot;
        Assert.IsType<InvalidDataException>(denied.Results[0].Fault);
        Assert.Throws<InvalidDataException>(() => PortableTypedTemporal.Run([function], [0],
            medium: medium with { InitialValues = [unchecked((ulong)-3L), 2UL] }));
    }
}
