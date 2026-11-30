using Ubytec.Language.Operations;
using Ubytec.Language.Operations.Extended;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

namespace Ubytec.Language.Portable;

/// <summary>Profile-specific operand grammar over the shared recursive ISA
/// identities. The linked package is selected by the host, not the artifact.
/// No source/native constructor or scalar execution admission is implied.</summary>
internal static class PortableTypedOpcodeCatalog
{
    private static readonly ExtensionOpcodeLink Link = ExtensionOpcodeLinker.TypedDesignationLink();
    private static readonly byte[] Binding = PortableExtensionBindings.Encode(Link);
    internal static ReadOnlySpan<byte> LinkBinding => Binding;
    private static readonly ExtensionOpcodeLink AuthorityLink = ExtensionOpcodeLinker.TypedAuthorityLink();
    private static readonly byte[] AuthorityBinding = PortableExtensionBindings.Encode(AuthorityLink);
    private static readonly ExtensionOpcodeLink QueryLink = ExtensionOpcodeLinker.TypedAuthorityQueryLink();
    private static readonly byte[] QueryBinding = PortableExtensionBindings.Encode(QueryLink);
    internal static ReadOnlySpan<byte> BindingFor(uint version) => version switch
    {
        PortableTypedBinary.QueryVersion => QueryBinding,
        PortableTypedBinary.SurrenderVersion => AuthorityBinding,
        _ => Binding
    };
    private static readonly Dictionary<Op, OpcodeId> Fixed = new()
    {
        [Op.Trap] = OpcodeId.Core(0x00),
        [Op.Nop] = OpcodeId.Core(0x01),
        [Op.EnterBlock] = OpcodeId.Core(0x02),
        [Op.Return] = OpcodeId.Core(0x09),
        [Op.Select] = OpcodeId.Core(0x0B),
        [Op.Push] = OpcodeId.Core(0x11),
        [Op.Evaluate] = OpcodeId.Core(0x50),
        [Op.Store] = OpcodeId.Core(0x51),
        [Op.Call] = OpcodeId.Core(0x60),
        [Op.Designate] = Extension("DESIGNATE"),
        [Op.StoreResult] = Extension("STORE_RESULT"),
        [Op.Initialize] = Extension("INITIALIZE"),
        [Op.IdentityEqual] = Extension("IDENTITY_EQ"),
        [Op.IdentityNotEqual] = Extension("IDENTITY_NEQ"),
        [Op.BranchFalse] = Extension("BRANCH_FALSE"),
        [Op.Jump] = Extension("JUMP"),
        [Op.Power] = Extension("POWER"),
        [Op.Pack] = Extension("PACK"),
        [Op.Project] = Extension("PROJECT"),
        [Op.SelectElement] = Extension("SELECT_ELEMENT"),
        [Op.SelectElementDynamic] = Extension("SELECT_ELEMENT_DYNAMIC"),
        [Op.SelectSubtree] = Extension("SELECT_SUBTREE"),
        [Op.Surrender] = AuthorityLink.Resolve("typed-designation", "SURRENDER").Effective,
        [Op.CapabilityActive] = QueryLink.Resolve("typed-designation", "CAPABILITY_ACTIVE").Effective,
        [Op.Send] = Link.Resolve("typed-temporal", "SEND").Effective,
        [Op.TryReceive] = Link.Resolve("typed-temporal", "TRY_RECEIVE").Effective,
        [Op.Receive] = Link.Resolve("typed-temporal", "RECEIVE").Effective,
        [Op.SharedRead] = Link.Resolve("typed-temporal", "SHARED_READ").Effective,
        [Op.SharedWrite] = Link.Resolve("typed-temporal", "SHARED_WRITE").Effective,
        [Op.SharedAdd] = Link.Resolve("typed-temporal", "SHARED_ADD").Effective,
        [Op.SharedCompareExchange] = Link.Resolve("typed-temporal", "SHARED_CAS").Effective,
        [Op.SharedDesignate] = Link.Resolve("typed-temporal", "SHARED_DESIGNATE").Effective,
        [Op.SendDesignation] = Link.Resolve("typed-temporal", "SEND_DESIGNATION").Effective,
        [Op.ReceiveDesignation] = Link.Resolve("typed-temporal", "RECEIVE_DESIGNATION").Effective,
        [Op.RetireDesignation] = Link.Resolve("typed-temporal", "RETIRE_DESIGNATION").Effective,
        [Op.CreateDesignation] = Link.Resolve("typed-temporal", "CREATE_DESIGNATION").Effective,
        [Op.SendComponent] = Link.Resolve("typed-temporal", "SEND_COMPONENT").Effective,
        [Op.ReceiveComponent] = Link.Resolve("typed-temporal", "RECEIVE_COMPONENT").Effective,
        [Op.SendAggregateValue] = Link.Resolve("typed-temporal", "SEND_AGGREGATE_VALUE").Effective,
        [Op.ReceiveAggregateValue] = Link.Resolve("typed-temporal", "RECEIVE_AGGREGATE_VALUE").Effective
    };
    private static readonly Dictionary<OpcodeId, Op> Reverse = Fixed.ToDictionary(x => x.Value, x => x.Key);

    private static OpcodeId Extension(string mnemonic) => Link.Resolve("typed-designation", mnemonic).Effective;

    internal static OpcodeId Identity(Op op, byte opcode = 0)
    {
        if (op == Op.Stack && CoreInstruction.IsStack(opcode) ||
            op == Op.Scalar && RuntimeCellOperand.IsScalar(opcode))
            return OpcodeId.Core(opcode);
        if (Fixed.TryGetValue(op, out var id) && opcode == 0) return id;
        throw new InvalidDataException("Operation has no admitted typed opcode identity.");
    }

    internal static (Op Operation, byte Opcode) Resolve(OpcodeId id)
    {
        if (Reverse.TryGetValue(id, out var op)) return (op, 0);
        if (id.IsCore && CoreInstruction.IsStack(id.ExtendedOpCode)) return (Op.Stack, id.ExtendedOpCode);
        if (id.IsCore && RuntimeCellOperand.IsScalar(id.ExtendedOpCode)) return (Op.Scalar, id.ExtendedOpCode);
        throw new InvalidDataException("Opcode identity is not admitted by the typed profile.");
    }

    internal static bool HasStackIndex(byte opcode) => opcode is 0x18 or 0x1D or 0x1E;
}
