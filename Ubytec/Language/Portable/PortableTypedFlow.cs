using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Portable;

// Normalized candidate instruction vocabulary, NOT assigned wire opcodes.
// Lowering must supply the admitted declaration indices and explicit literal
// types. Untyped legacy PUSH cells are not sufficient evidence of a type.
internal enum PortableTypedOperation
{
    Nop, Push, Designate, Evaluate, Store, StoreResult, Initialize, Stack, Scalar,
    IdentityEqual, IdentityNotEqual, Call, BranchFalse, Jump, Return, Trap, Power, Select, EnterBlock, Send, TryReceive, Receive, SharedRead, SharedWrite, SharedAdd, SharedCompareExchange, SharedDesignate, SendDesignation, ReceiveDesignation, RetireDesignation, CreateDesignation, Pack, Project, SelectElement, SelectElementDynamic, SendComponent, ReceiveComponent, SendAggregateValue, ReceiveAggregateValue, SelectSubtree, Surrender, CapabilityActive
}
internal sealed record PortableTypedInstruction(PortableTypedOperation Operation,
    int Argument = 0, byte Opcode = 0, PortableEntityTypeEntry? LiteralType = null, ulong LiteralBits = 0, RuntimeSelection? Selection = null,
    RuntimeBlockContract? Block = null, int? CompleteBlock = null, PrimitiveType PipeType = PrimitiveType.UInt64,
    PortableAggregateContract? AggregateContract = null);

internal sealed record PortableTypedFunction(
    IReadOnlyList<PortableEntityTypeEntry> Bindings, int ArgumentCount,
    PortableEntityTypeEntry Result, IReadOnlyList<PortableTypedInstruction> Code,
    PortableTypedLexicalLayout? Lexical = null, bool RequiresOwnedAuthority = false);

// Type evidence only. In particular a designator type does not attest its
// referent's lifetime, initialization, provenance, or read/write authority.
internal static class PortableTypedFlow
{
    internal const int MaxInstructions = 100_000;
    internal const int MaxEvidenceCells = 1_000_000;

    // First shared invocation ABI: direct scalar common designations.
    // These are resolved by the current context, not contextual loans.
    internal static bool CommonInvocationType(PortableEntityTypeEntry type) =>
        !type.IsAggregate && type.Domains is { Domain: EntityDomain.CommonMedium, Inner: null } &&
        PortableCallableTable.IsScalarSignatureType(type.Primitive, 0, 1, false);

    internal static IReadOnlyDictionary<int, IReadOnlyList<EntityType>> Verify(
        IReadOnlyList<PortableTypedFunction> functions, int functionIndex,
        int maxStack = 4096)
    {
        if (functionIndex < 0 || functionIndex >= functions.Count || maxStack is < 1 or > 4096)
            throw new InvalidDataException("Invalid typed flow admission parameters.");
        var function = functions[functionIndex];
        if (function.ArgumentCount < 0 || function.ArgumentCount > function.Bindings.Count ||
            function.Bindings.Count > MaxEvidenceCells ||
            function.Code.Count is < 1 or > MaxInstructions)
            throw new InvalidDataException("Invalid typed function extent.");
        // Executable medium profile: an ordinary scalar shared individual,
        // optionally held behind contextual local bindings. Direct scalar
        // common designations may cross same-context invocation boundaries.
        static bool AdmittedMedium(PortableEntityTypeEntry type)
        {
            if (!type.HasCommonDomains) return true;
            if (!type.IsAggregate && !PortableCallableTable.IsScalarSignatureType(type.Primitive, 0, 1, false)) return false;
            var layer = type.Domains;
            while (layer?.Domain is EntityDomain.Contextual) layer = layer.Inner;
            return layer is { Domain: EntityDomain.CommonMedium, Inner: null };
        }

        if (function.Result.HasCommonDomains && !CommonInvocationType(function.Result) ||
            function.Bindings.Take(function.ArgumentCount).Any(b => b.HasCommonDomains && !CommonInvocationType(b)) ||
            function.Bindings.Any(b => !AdmittedMedium(b)))
            throw new InvalidDataException("Common-medium designation signature or content not admitted.");
        var bindings = function.Bindings.Select(x => x.ToEntityType()).ToArray();
        EntityType? result = Result(function.Result);
        var states = new Dictionary<int, IReadOnlyList<EntityType>>();
        var frontier = new Queue<int>();
        int evidenceCells = 0;

        // Canonical instruction shape is checked even for unreachable code.
        for (int pc = 0; pc < function.Code.Count; pc++)
        {
            var ins = function.Code[pc];
            if (!Enum.IsDefined(typeof(PortableTypedOperation), ins.Operation) ||
                (ins.Operation is PortableTypedOperation.Push or PortableTypedOperation.SharedDesignate or
                    PortableTypedOperation.SendDesignation or PortableTypedOperation.ReceiveDesignation or PortableTypedOperation.RetireDesignation or PortableTypedOperation.CreateDesignation or PortableTypedOperation.Pack or PortableTypedOperation.Project or PortableTypedOperation.SelectElement or PortableTypedOperation.SelectElementDynamic or PortableTypedOperation.SelectSubtree or PortableTypedOperation.SendComponent or PortableTypedOperation.ReceiveComponent or PortableTypedOperation.SendAggregateValue or PortableTypedOperation.ReceiveAggregateValue) != (ins.LiteralType is not null) ||
                (ins.LiteralType?.IsAggregate == true) != (ins.AggregateContract is not null) ||
                ins.Operation != PortableTypedOperation.Push && ins.LiteralBits != 0 ||
                (ins.Operation == PortableTypedOperation.Select) != (ins.Selection is not null) ||
                (ins.Operation == PortableTypedOperation.EnterBlock) != (ins.Block is not null) ||
                ins.CompleteBlock is not null && ins.Operation != PortableTypedOperation.Jump ||
                ins.Operation is not (PortableTypedOperation.Send or PortableTypedOperation.Receive or PortableTypedOperation.TryReceive) &&
                    ins.PipeType != PrimitiveType.UInt64 ||
                ins.Operation is not (PortableTypedOperation.Stack or PortableTypedOperation.Scalar) && ins.Opcode != 0 ||
                ins.Operation is not (PortableTypedOperation.CapabilityActive or PortableTypedOperation.Surrender or PortableTypedOperation.Designate or PortableTypedOperation.Initialize or
                    PortableTypedOperation.Stack or PortableTypedOperation.Call or
                    PortableTypedOperation.BranchFalse or PortableTypedOperation.Jump or
                    PortableTypedOperation.Send or PortableTypedOperation.TryReceive or PortableTypedOperation.Receive or
                    PortableTypedOperation.SharedRead or PortableTypedOperation.SharedWrite or
                    PortableTypedOperation.SharedAdd or PortableTypedOperation.SharedCompareExchange or
                    PortableTypedOperation.SharedDesignate or PortableTypedOperation.SendDesignation or
                    PortableTypedOperation.ReceiveDesignation or PortableTypedOperation.Project or PortableTypedOperation.SelectElement or PortableTypedOperation.SelectSubtree or PortableTypedOperation.SendComponent or PortableTypedOperation.ReceiveComponent or PortableTypedOperation.SendAggregateValue or PortableTypedOperation.ReceiveAggregateValue) && ins.Argument != 0)
                throw new InvalidDataException("Noncanonical typed instruction.");
            if (ins.AggregateContract is { } contract)
            {
                if (contract.Fingerprint != ins.LiteralType!.AggregateFingerprint)
                    throw new InvalidDataException("Invalid aggregate contract evidence.");
                contract.RequireExecutable();
            }
            switch (ins.Operation)
            {
                case PortableTypedOperation.SelectSubtree:
                    if (ins.LiteralType is not { IsAggregate: true, IsDesignation: false })
                        throw new InvalidDataException("Invalid compound selection parent contract.");
                    _ = ins.AggregateContract!.SelectSubtree(ins.Argument);
                    break;
                case PortableTypedOperation.Pack:
                case PortableTypedOperation.Project:
                case PortableTypedOperation.SelectElement:
                case PortableTypedOperation.SelectElementDynamic:
                    if (ins.LiteralType is not { IsAggregate: true, IsDesignation: false } aggregate ||
                        ins.AggregateContract!.Fingerprint != aggregate.AggregateFingerprint ||
                        (ins.Operation is PortableTypedOperation.Project or PortableTypedOperation.SelectElement) && (uint)ins.Argument >= (uint)ins.AggregateContract.CellCount)
                        throw new InvalidDataException("Invalid aggregate operation contract.");
                    break;
                case PortableTypedOperation.Push:
                    if (!ins.LiteralType!.IsScalarCell)
                        throw new InvalidDataException("Only ordinary scalar literals are admitted.");
                    break;
                case PortableTypedOperation.CapabilityActive:
                case PortableTypedOperation.Surrender:
                    if ((uint)ins.Argument >= MaxInstructions)
                        throw new InvalidDataException("Invalid local capability ordinal.");
                    break;
                case PortableTypedOperation.Designate:
                case PortableTypedOperation.Initialize:
                    if ((uint)ins.Argument >= (uint)bindings.Length ||
                        ins.Operation == PortableTypedOperation.Initialize && ins.Argument < function.ArgumentCount)
                        throw new InvalidDataException("Invalid typed binding index.");
                    break;
                case PortableTypedOperation.CreateDesignation:
                case PortableTypedOperation.RetireDesignation:
                    if (ins.LiteralType is not { Modifiers: TypeModifiers.None,
                        Domains: { Domain: EntityDomain.CommonMedium, Inner: null } } type ||
                        !type.IsAggregate && !PortableCallableTable.IsScalarSignatureType(type.Primitive, 0, 1, false))
                        throw new InvalidDataException("Invalid retired designation type.");
                    break;
                case PortableTypedOperation.SendAggregateValue:
                case PortableTypedOperation.ReceiveAggregateValue:
                    if ((uint)ins.Argument >= 128 || ins.LiteralType is not { IsAggregate: true, IsDesignation: false })
                        throw new InvalidDataException("Invalid ordinary aggregate pipe contract or peer.");
                    break;
                case PortableTypedOperation.SendComponent:
                case PortableTypedOperation.ReceiveComponent:
                    if (ins.LiteralType is not { IsAggregate: true }) throw new InvalidDataException("Component pipe requires aggregate parent contract.");
                    _ = ins.AggregateContract!.ArrayElementType;
                    goto case PortableTypedOperation.SendDesignation;
                case PortableTypedOperation.SharedDesignate:
                case PortableTypedOperation.SendDesignation:
                case PortableTypedOperation.ReceiveDesignation:
                    if ((uint)ins.Argument >= (ins.Operation == PortableTypedOperation.SharedDesignate ? 1024u : 128u) ||
                        ins.LiteralType is not { Modifiers: TypeModifiers.None, Domains: { Domain: EntityDomain.CommonMedium, Inner: null } } designator ||
                        !designator.IsAggregate && !PortableCallableTable.IsScalarSignatureType(designator.Primitive, 0, 1, false))
                        throw new InvalidDataException("Invalid common-medium designation type or slot.");
                    break;
                case PortableTypedOperation.SharedRead:
                case PortableTypedOperation.SharedWrite:
                case PortableTypedOperation.SharedAdd:
                case PortableTypedOperation.SharedCompareExchange:
                    if ((uint)ins.Argument >= 1024)
                        throw new InvalidDataException("Invalid typed common-medium slot.");
                    break;
                case PortableTypedOperation.Send:
                case PortableTypedOperation.TryReceive:
                case PortableTypedOperation.Receive:
                    if ((uint)ins.Argument >= 128 ||
                        !PortableCallableTable.IsScalarSignatureType(ins.PipeType, 0, 1, false))
                        throw new InvalidDataException("Invalid typed pipe peer slot or scalar payload type.");
                    break;
                case PortableTypedOperation.Call:
                    if ((uint)ins.Argument >= (uint)functions.Count)
                        throw new InvalidDataException("Invalid typed call target.");
                    break;
                case PortableTypedOperation.BranchFalse:
                case PortableTypedOperation.Jump:
                    if ((uint)ins.Argument >= (uint)function.Code.Count)
                        throw new InvalidDataException("Invalid typed control target.");
                    break;
                case PortableTypedOperation.EnterBlock:
                    if (ins.Block!.Inputs is { } inputs &&
                        (inputs.Count > maxStack || inputs.Any(t => !FunctionCode.IsCellType(new UType(t)))) ||
                        ins.Block.Result != PrimitiveType.Void && !FunctionCode.IsCellType(new UType(ins.Block.Result)))
                        throw new InvalidDataException("Invalid typed BLOCK contract.");
                    break;
                case PortableTypedOperation.Select:
                    if (ins.Selection!.Cases.Count > MaxInstructions ||
                        ins.Selection.Targets.Any(t => (uint)t >= (uint)function.Code.Count))
                        throw new InvalidDataException("Invalid typed selection target.");
                    break;
                case PortableTypedOperation.Stack:
                    if (!CoreInstruction.IsStack(ins.Opcode) || ins.Argument < 0 ||
                        (ins.Opcode is not (0x18 or 0x1D or 0x1E) && ins.Argument != 0))
                        throw new InvalidDataException("Invalid typed stack operation.");
                    break;
                case PortableTypedOperation.Scalar:
                    if (!RuntimeCellOperand.IsScalar(ins.Opcode))
                        throw new InvalidDataException("Invalid typed scalar opcode.");
                    break;
            }
        }

        var lexical = new PortableTypedLexicalTopology(function);
        void RequireCell(EntityType type)
        {
            if (type is not EntityType.Ordinary ordinary || !FunctionCode.IsCellType(ordinary.Type))
                throw new InvalidDataException("BLOCK conversion requires ordinary scalar.");
        }

        void Reach(int pc, List<EntityType> stack)
        {
            if ((uint)pc >= (uint)function.Code.Count)
                throw new InvalidDataException("Reachable typed function fallthrough.");
            if (stack.Count > maxStack)
                throw new InvalidDataException("Typed evaluation stack limit.");
            if (states.TryGetValue(pc, out var prior))
            {
                RuntimeOperandTypes.RequireJoin(prior, stack);
                return;
            }
            if (stack.Count > MaxEvidenceCells - evidenceCells)
                throw new InvalidDataException("Typed flow evidence limit.");
            evidenceCells += stack.Count;
            states.Add(pc, Array.AsReadOnly(stack.ToArray()));
            frontier.Enqueue(pc);
        }

        Reach(0, []);
        while (frontier.TryDequeue(out int pc))
        {
            var stack = states[pc].ToList();
            var ins = function.Code[pc];
            int floor = 0;
            foreach (int region in lexical.Path(pc))
                if (region > 0 && function.Code[region - 1].Block?.Inputs is { } inputs)
                {
                    if (!states.TryGetValue(region - 1, out var header))
                        throw new InvalidDataException("BLOCK entry has no verified predecessor.");
                    floor = Math.Max(floor, header.Count - inputs.Count);
                }
            EntityType Pop()
            {
                if (stack.Count <= floor) throw new InvalidDataException("Typed stack underflow or protected BLOCK prefix.");
                var value = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                return value;
            }
            switch (ins.Operation)
            {
                case PortableTypedOperation.Nop: case PortableTypedOperation.Surrender: break;
                case PortableTypedOperation.CapabilityActive: stack.Add(EntityType.Of(PrimitiveType.Bool)); break;
                case PortableTypedOperation.Pack:
                    for (int i = ins.AggregateContract!.CellCount - 1; i >= 0; i--)
                        RuntimeOperandTypes.RequireAssignable(EntityType.Of(ins.AggregateContract.LeafType(i)), Pop());
                    stack.Add(ins.LiteralType!.ToEntityType());
                    break;
                case PortableTypedOperation.SelectSubtree:
                {
                    if (Pop() is not EntityType.Designation parent || parent.Domain is not EntityDomain.Contextual ||
                        parent.Content != ins.LiteralType!.ToEntityType())
                        throw new InvalidDataException("Compound selection requires an exact local aggregate designation.");
                    var selection = ins.AggregateContract!.SelectSubtree(ins.Argument);
                    stack.Add(new EntityType.Designation(new EntityType.Aggregate(selection.Contract!.Fingerprint), parent.Domain));
                    break;
                }
                case PortableTypedOperation.SelectElementDynamic:
                case PortableTypedOperation.SelectElement:
                {
                    bool dynamic = ins.Operation == PortableTypedOperation.SelectElementDynamic;
                    if (dynamic) RuntimeOperandTypes.RequireIndex(Pop());
                    if (Pop() is not EntityType.Designation parent || parent.Content != ins.LiteralType!.ToEntityType())
                        throw new InvalidDataException("Element selection requires an exact aggregate designation.");
                    stack.Add(new EntityType.Designation(EntityType.Of(dynamic
                        ? ins.AggregateContract!.ArrayElementType : ins.AggregateContract!.LeafType(ins.Argument)), parent.Domain));
                    break;
                }
                case PortableTypedOperation.Project:
                    RuntimeOperandTypes.RequireAssignable(ins.LiteralType!.ToEntityType(), Pop());
                    stack.Add(EntityType.Of(ins.AggregateContract!.LeafType(ins.Argument)));
                    break;
                case PortableTypedOperation.CreateDesignation:
                    RuntimeOperandTypes.RequireAssignable(ins.LiteralType!.Evaluate().ToEntityType(), Pop());
                    stack.Add(ins.LiteralType!.ToEntityType());
                    break;
                case PortableTypedOperation.SendComponent:
                case PortableTypedOperation.ReceiveComponent:
                {
                    var type = new EntityType.Designation(EntityType.Of(ins.AggregateContract!.ArrayElementType), ins.LiteralType!.Domains!.Domain);
                    if (ins.Operation == PortableTypedOperation.SendComponent) RuntimeOperandTypes.RequireAssignable(type, Pop());
                    else stack.Add(type);
                    break;
                }
                case PortableTypedOperation.SendAggregateValue:
                    RuntimeOperandTypes.RequireAssignable(ins.LiteralType!.ToEntityType(), Pop());
                    break;
                case PortableTypedOperation.ReceiveAggregateValue:
                    stack.Add(ins.LiteralType!.ToEntityType());
                    break;
                case PortableTypedOperation.RetireDesignation:
                case PortableTypedOperation.SendDesignation:
                    RuntimeOperandTypes.RequireAssignable(ins.LiteralType!.ToEntityType(), Pop());
                    break;
                case PortableTypedOperation.ReceiveDesignation:
                case PortableTypedOperation.SharedDesignate:
                    stack.Add(ins.LiteralType!.ToEntityType());
                    break;
                case PortableTypedOperation.SharedRead:
                    stack.Add(EntityType.Of(PrimitiveType.UInt64));
                    break;
                case PortableTypedOperation.SharedWrite:
                    RuntimeOperandTypes.RequireAssignable(EntityType.Of(PrimitiveType.UInt64), Pop());
                    break;
                case PortableTypedOperation.SharedAdd:
                    RuntimeOperandTypes.RequireAssignable(EntityType.Of(PrimitiveType.UInt64), Pop());
                    stack.Add(EntityType.Of(PrimitiveType.UInt64));
                    break;
                case PortableTypedOperation.SharedCompareExchange:
                    RuntimeOperandTypes.RequireAssignable(EntityType.Of(PrimitiveType.UInt64), Pop());
                    RuntimeOperandTypes.RequireAssignable(EntityType.Of(PrimitiveType.UInt64), Pop());
                    stack.Add(EntityType.Of(PrimitiveType.Bool));
                    break;
                case PortableTypedOperation.Send:
                    // The current wire pipe establishes no resolution medium.
                    EntityDomainTransfer.RequireCompatible(EntityType.Of(ins.PipeType), Pop(),
                        EntityDomainEnvironment.Empty, EntityDomainEnvironment.Empty);
                    break;
                case PortableTypedOperation.Receive:
                    stack.Add(EntityType.Of(ins.PipeType));
                    break;
                case PortableTypedOperation.TryReceive:
                    stack.Add(EntityType.Of(ins.PipeType));
                    stack.Add(EntityType.Of(PrimitiveType.Bool));
                    break;
                case PortableTypedOperation.Push:
                    stack.Add(ins.LiteralType!.ToEntityType()); break;
                case PortableTypedOperation.Designate:
                    stack.Add(RuntimeOperandTypes.Designate(bindings[ins.Argument])); break;
                case PortableTypedOperation.Evaluate:
                    stack.Add(RuntimeOperandTypes.Evaluate(Pop())); break;
                case PortableTypedOperation.Store:
                case PortableTypedOperation.StoreResult:
                {
                    var value = Pop();
                    var destination = RuntimeOperandTypes.Evaluate(Pop());
                    RuntimeOperandTypes.RequireAssignable(destination, value);
                    if (ins.Operation == PortableTypedOperation.StoreResult) stack.Add(value);
                    break;
                }
                case PortableTypedOperation.Initialize:
                    RuntimeOperandTypes.RequireAssignable(bindings[ins.Argument], Pop());
                    break;
                case PortableTypedOperation.Stack:
                    RuntimeOperandTypes.ApplyStack(stack, ins.Opcode, ins.Argument, floor, maxStack);
                    break;
                case PortableTypedOperation.Scalar:
                    RuntimeOperandTypes.ApplyScalar(stack, ins.Opcode, floor); break;
                case PortableTypedOperation.EnterBlock:
                    if (ins.Block!.Inputs is { } inputs)
                    {
                        if (stack.Count - floor < inputs.Count)
                            throw new InvalidDataException("BLOCK input underflow or protected prefix.");
                        for (int i = inputs.Count - 1; i >= 0; i--) RequireCell(Pop());
                        foreach (var type in inputs) stack.Add(EntityType.Of(type));
                    }
                    break;
                case PortableTypedOperation.Power:
                {
                    var right = Pop();
                    var left = Pop();
                    // Same ordinary integer compatibility as multiplication.
                    stack.Add(EntityType.Of(RuntimeOperandTypes.ScalarResult(0x22, left, right)));
                    break;
                }
                case PortableTypedOperation.Select:
                    RuntimeOperandTypes.RequirePredicate(Pop());
                    foreach (int target in ins.Selection!.Targets) Reach(target, stack);
                    continue;
                case PortableTypedOperation.IdentityEqual:
                case PortableTypedOperation.IdentityNotEqual:
                    RuntimeOperandTypes.RequireIdentityComparable(Pop(), Pop());
                    stack.Add(EntityType.Of(PrimitiveType.Bool));
                    break;
                case PortableTypedOperation.Call:
                {
                    var target = functions[ins.Argument];
                    if (target.ArgumentCount < 0 || target.ArgumentCount > target.Bindings.Count ||
                        target.ArgumentCount > stack.Count)
                        throw new InvalidDataException("Invalid typed call signature or argument count.");
                    for (int i = target.ArgumentCount - 1; i >= 0; i--)
                        RuntimeOperandTypes.RequireAssignable(target.Bindings[i].ToEntityType(), Pop());
                    if (Result(target.Result) is { } returned) stack.Add(returned);
                    break;
                }
                case PortableTypedOperation.BranchFalse:
                    RuntimeOperandTypes.RequirePredicate(Pop());
                    Reach(ins.Argument, stack);
                    break;
                case PortableTypedOperation.Jump:
                    if (ins.CompleteBlock is int header)
                    {
                        var contract = function.Code[header].Block!;
                        int prefix = states[header].Count - (contract.Inputs?.Count ?? 0);
                        int count = contract.Result == PrimitiveType.Void ? 0 : 1;
                        if (stack.Count != prefix + count)
                            throw new InvalidDataException("BLOCK exit has incompatible stack depth.");
                        if (count != 0)
                        {
                            // Nonlocal exit completes only the destination's
                            // contract, not abandoned intermediate contracts.
                            RequireCell(stack[^1]);
                            stack[^1] = EntityType.Of(contract.Result);
                        }
                    }
                    Reach(ins.Argument, stack);
                    continue;
                case PortableTypedOperation.Return:
                    if (result is not null) RuntimeOperandTypes.RequireAssignable(result, Pop());
                    if (stack.Count != 0) throw new InvalidDataException("Unbalanced typed return.");
                    continue;
                case PortableTypedOperation.Trap:
                    continue;
                default: throw new InvalidDataException("Unsupported typed operation.");
            }
            Reach(pc + 1, stack);
        }
        return new System.Collections.ObjectModel.ReadOnlyDictionary<int, IReadOnlyList<EntityType>>(states);
    }

    private static EntityType? Result(PortableEntityTypeEntry type) =>
        type.Primitive == PrimitiveType.Void ? null : type.ToEntityType();
}
