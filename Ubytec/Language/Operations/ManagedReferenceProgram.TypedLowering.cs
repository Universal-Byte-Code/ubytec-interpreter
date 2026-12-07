using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.ExpressionFragments;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Operations;

internal sealed partial class ManagedReferenceProgram
{
    // Reuse source admission, declaration indices, resolved branch targets
    // and lexical regions. This is a deliberately restricted lowering, not
    // another parser or a new source execution semantics.
    internal IReadOnlyList<PortableTypedFunction> LowerTyped()
    {
        var functions = LowerTypedFunctions();
        PortableDesignationProvenance.VerifyModule(functions);
        return functions;
    }

    private IReadOnlyList<PortableTypedFunction> LowerTypedFunctions(List<PortableNominalLoanRequest>? loanRequests = null,
        List<PortableNominalReturnRequest>? returnRequests = null,
        List<PortableNominalCapabilityDelegation>? delegationRequests = null) =>
        Array.AsReadOnly(plans.Values.OrderBy(p => p.Runtime.FunctionIndex)
            .Select(p => LowerTypedFunction(p, loanRequests, returnRequests, delegationRequests)).ToArray());

    internal IReadOnlyDictionary<int, NominalTypeIdentity> NominalOwners()
    {
        var owners = new Dictionary<int, NominalTypeIdentity>();
        if (nominal is null) return owners;
        foreach (var declaration in nominal.Catalog.Declarations)
        {
            Guid id = declaration.Identity.DeclarationId;
            if (nominal.Constructors.ContainsKey(id))
                owners.Add(checked((int)Find(ConstructorName(id)).Runtime.FunctionIndex), declaration.Identity);
            foreach (var method in nominal.Methods.Keys.Where(m => m.Owner == id))
                owners.Add(checked((int)Find(MethodName(id, method.Name)).Runtime.FunctionIndex), declaration.Identity);
        }
        return owners;
    }

    internal IReadOnlyDictionary<int, TypeModifiers> NominalCallableVisibility()
    {
        var visibility = new Dictionary<int, TypeModifiers>();
        if (nominal is null) return visibility;
        foreach (var (id, constructor) in nominal.Constructors)
            visibility.Add(checked((int)Find(ConstructorName(id)).Runtime.FunctionIndex), constructor.Modifiers);
        foreach (var (key, method) in nominal.Methods)
            visibility.Add(checked((int)Find(MethodName(key.Owner, key.Name)).Runtime.FunctionIndex), method.Modifiers);
        return visibility;
    }

    internal PortableTypedBinaryPlan LowerTypedModule(string? entry,
        IReadOnlyList<PortableTypedSourceContracts.Import> imports,
        IReadOnlyList<PortableTypedSourceContracts.Export> exports,
        IReadOnlyDictionary<string, PortableTypedInstruction>? intrinsics = null,
        List<PortableNominalLoanRequest>? loanRequests = null,
        List<PortableNominalReturnRequest>? returnRequests = null,
        List<PortableNominalCapabilityDelegation>? delegationRequests = null)
    {
        if ((loanRequests is not null || returnRequests is not null || delegationRequests is not null) && (nominal is null || imports.Count != 0 || exports.Count != 0 || intrinsics is not null))
            throw Invalid("Source loan requests require the closed nominal profile.");
        var functions = LowerTypedFunctions(loanRequests, returnRequests, delegationRequests).ToArray();
        int Index(string name) => checked((int)Find(name).Runtime.FunctionIndex);
        var boundImports = imports.Select(import =>
        {
            int index = Index(import.Alias);
            // Generated source body is TRAP. Lowering appends an unreachable
            // terminal RETURN for void and TRAP otherwise. Canonicalize only
            // that exact generated shape to a signature-only trap stub.
            var stub = functions[index];
            var fallback = stub.Result.Primitive == PrimitiveType.Void ? Op.Return : Op.Trap;
            if (stub.Code.Count != 2 || stub.Code[0] != new PortableTypedInstruction(Op.Trap) ||
                stub.Code[1] != new PortableTypedInstruction(fallback) ||
                stub.Bindings.Count != stub.ArgumentCount)
                throw Invalid("Invalid generated typed import stub.");
            functions[index] = stub with
            {
                Code = Array.AsReadOnly(new[] { new PortableTypedInstruction(Op.Trap) }),
                Lexical = null
            };
            return new PortableTypedImport(index, import.Module, import.Symbol, import.Limit);
        }).ToArray();
        if (intrinsics is not null)
        {
            var replacements = new Dictionary<int, PortableTypedInstruction>();
            foreach (var import in imports)
            {
                if (!intrinsics.TryGetValue(import.Alias, out var instruction)) continue;
                bool pipe = instruction.Operation is Op.Send or Op.Receive or Op.SendDesignation or Op.ReceiveDesignation or Op.SendComponent or Op.ReceiveComponent or Op.SendAggregateValue or Op.ReceiveAggregateValue;
                bool aggregateValue = instruction.Operation is Op.SendAggregateValue or Op.ReceiveAggregateValue;
                bool component = instruction.Operation is Op.SendComponent or Op.ReceiveComponent;
                bool designation = component || instruction.Operation is Op.SendDesignation or Op.ReceiveDesignation or Op.SharedDesignate or Op.RetireDesignation or Op.CreateDesignation;
                if (pipe ? import.Module != "pipe_intrinsic" :
                    import.Module != "medium_intrinsic" ||
                    instruction.Operation is not (Op.SharedRead or Op.SharedWrite or Op.SharedAdd or Op.SharedCompareExchange or Op.SharedDesignate or Op.RetireDesignation or Op.CreateDesignation))
                    throw Invalid("Invalid compiler-owned temporal intrinsic.");
                int index = Index(import.Alias);
                var stub = functions[index];
                int arguments = instruction.Operation switch
                {
                    Op.Send or Op.SendDesignation or Op.SendComponent or Op.SendAggregateValue or Op.SharedWrite or Op.SharedAdd or Op.RetireDesignation or Op.CreateDesignation => 1,
                    Op.SharedCompareExchange => 2,
                    _ => 0
                };
                var payload = component ? PortableEntityTypeEntry.FromSemantic(new EntityType.Designation(
                    EntityType.Of(instruction.AggregateContract!.ArrayElementType), instruction.LiteralType!.Domains!.Domain)) : designation || aggregateValue ? instruction.LiteralType! :
                    new PortableEntityTypeEntry(pipe ? instruction.PipeType : PrimitiveType.UInt64,
                        TypeModifiers.None, 0);
                var result = instruction.Operation switch
                {
                    Op.Send or Op.SendDesignation or Op.SendComponent or Op.SendAggregateValue or Op.SharedWrite or Op.RetireDesignation => new PortableEntityTypeEntry(PrimitiveType.Void, TypeModifiers.None, 0),
                    Op.SharedCompareExchange => new PortableEntityTypeEntry(PrimitiveType.Bool, TypeModifiers.None, 0),
                    _ => payload
                };
                if (stub.ArgumentCount != arguments || stub.Result != result ||
                    stub.Bindings.Any(b => b != (instruction.Operation == Op.CreateDesignation
                        ? payload.Evaluate() : payload)))
                    throw Invalid("Invalid temporal intrinsic signature.");
                replacements.Add(index, instruction);
                // A compiler intrinsic is not a callable boundary. Erase
                // its temporary signature after validating it; retain an
                // inert trap at the same local index.
                if (designation || aggregateValue)
                    functions[index] = new([], 0, new(PrimitiveType.Void, TypeModifiers.None, 0),
                        [new(Op.Trap)]);
            }
            if (replacements.Count != intrinsics.Count)
                throw Invalid("Missing compiler-owned pipe intrinsic.");
            for (int i = 0; i < functions.Length; i++)
                functions[i] = functions[i] with
                {
                    Code = Array.AsReadOnly(functions[i].Code.Select(ins =>
                        ins.Operation == Op.Call && replacements.TryGetValue(ins.Argument, out var replacement)
                            ? replacement : ins).ToArray())
                };
            // Trap-only signature stubs are retained as inert local functions
            // so function indices and lexical paths never need rebasing.
            boundImports = boundImports.Where(i => !replacements.ContainsKey(i.Stub)).ToArray();
        }
        var plan = new PortableTypedBinaryPlan(entry is null ? PortableTypedBinary.NoEntry : Index(entry), Array.AsReadOnly(functions),
            Array.AsReadOnly(boundImports), Array.AsReadOnly(exports.Select(e =>
                new PortableTypedExport(e.Symbol, Index(e.Function))).ToArray()),
            AggregateContracts: functions.SelectMany(f => f.Bindings.Append(f.Result))
                .Where(t => t.IsAggregate).Select(t => t.AggregateFingerprint!).Distinct(StringComparer.Ordinal)
                .Select(fingerprint => aggregateContracts[fingerprint]).ToArray());
        var assumptions = PortableTypedModuleLinker.ValidateContracts(plan);
        _ = PortableDesignationProvenance.InferModule(plan.Functions, importAssumptions: assumptions);
        return plan;
    }

    internal PortableTypedExecutionResult RunTyped(string entry = "Main", int fuel = 100_000) =>
        PortableTypedReference.Run(LowerTyped(), checked((int)Find(entry).Runtime.FunctionIndex), fuel);

    private PortableTypedFunction LowerTypedFunction(Plan plan, List<PortableNominalLoanRequest>? loanRequests,
        List<PortableNominalReturnRequest>? returnRequests, List<PortableNominalCapabilityDelegation>? delegationRequests)
    {
        if (plan.Capabilities.Count != 0 && (loanRequests is null || returnRequests is null))
            throw Invalid("Explicit capability declarations require owned nominal admission.");
        var authoritySites = new List<(int Site, string Name)>();
        var code = new List<PortableTypedInstruction>();
        var paths = new List<IReadOnlyList<int>>();
        var starts = new int[plan.Body.Length + 1];
        var regions = new Dictionary<int, int> { [-1] = -1 };
        var fixups = new List<(int Site, int SourceTarget)>();
        var selections = new List<(int Site, RuntimeSelection Source)>();
        RuntimeSelection? pendingSelection = null;
        int pc = 0;
        IReadOnlyList<int> path = new[] { -1 };

        int Emit(Op op, int argument = 0, byte opcode = 0,
            PortableEntityTypeEntry? literal = null, ulong bits = 0)
        {
            if (code.Count >= PortableTypedFlow.MaxInstructions)
                throw Invalid("Typed lowering instruction limit.");
            int site = code.Count;
            code.Add(new(op, argument, opcode, literal, bits));
            paths.Add(path);
            return site;
        }
        void Patch(int site, int target) => code[site] = code[site] with { Argument = target };
        void JumpSource(Op op, int target) => fixups.Add((Emit(op), target));
        void Stack(byte opcode, int argument = 0) => Emit(Op.Stack, argument, opcode);
        void Push(PrimitiveType type, ulong bits) =>
            Emit(Op.Push, literal: new(type, TypeModifiers.None, 0), bits: bits);
        void PushValue(Operand value)
        {
            var scalar = RuntimeCellOperand.Scalar(value);
            Push(scalar.Type, scalar.UnsignedBits);
        }
        PrimitiveType Primitive(ScalarExpressionFragment node) =>
            Types(plan, pc).Infer(node) is EntityType.Ordinary ordinary ? ordinary.Type.Type :
                throw Invalid("Typed lowering requires ordinary scalar operand.");
        void Booleanize(ScalarExpressionFragment node, bool negate = false)
        {
            Push(Primitive(node), 0);
            Emit(Op.Scalar, opcode: negate ? (byte)0x40 : (byte)0x41);
        }
        List<(int Argument, string Authority, EntityType Subject)> CallArguments(
            IReadOnlyList<ScalarExpressionFragment>? arguments, int argumentOffset = 0)
        {
            var requests = new List<(int Argument, string Authority, EntityType Subject)>();
            if (arguments is not null)
                for (int i = 0; i < arguments.Count; i++)
                {
                    var argument = arguments[i];
                    if (argument.Operator != "lend" && !(nominal is not null && argument.Operator == "authority-apply"))
                    {
                        Expression(argument);
                        continue;
                    }
                    if (loanRequests is null)
                        throw Invalid("LEND requires explicit host loan admission.");
                    var subject = LoanSubject(argument, Types(plan, pc).Infer);
                    RequireDeclaredCapability(plan, argument, PortableNominalCapabilityKind.Loan, subject);
                    requests.Add((i + argumentOffset, argument.Operands[1].Value!, subject));
                    Expression(argument.Operands[0]);
                }
            return requests;
        }
        int EmitCall(Plan target, IReadOnlyList<(int Argument, string Authority, EntityType Subject)> requests)
        {
            int site = Emit(Op.Call, checked((int)target.Runtime.FunctionIndex));
            foreach (var request in requests)
            {
                if (loanRequests!.Count >= PortableTypedFlow.MaxInstructions)
                    throw Invalid("Source loan request limit.");
                loanRequests.Add(new(checked((int)plan.Runtime.FunctionIndex), site,
                    checked((int)target.Runtime.FunctionIndex), request.Argument, request.Authority,
                    request.Subject, plan.Name, target.Name));
            }
            return site;
        }
        void Call(Plan target, IReadOnlyList<ScalarExpressionFragment>? arguments) =>
            EmitCall(target, CallArguments(arguments));

        void BindDelegation(Plan target, int site,
            IReadOnlyList<(string ParentName, string ChildName, PortableLoanAccess? Limit)> bindings)
        {
            if (delegationRequests is null || bindings.Count > PortableTypedFlow.MaxInstructions - delegationRequests.Count)
                throw Invalid("Delegation requires explicit bounded host admission.");
            foreach (var binding in bindings)
                delegationRequests.Add(new(checked((int)plan.Runtime.FunctionIndex), site,
                    binding.ParentName, checked((int)target.Runtime.FunctionIndex), binding.ChildName, binding.Limit));
        }

        void EmitDynamicCall(ScalarExpressionFragment node, DynamicInvokeOperation dynamicInvoke,
            IReadOnlyList<(string ParentName, string ChildName, PortableLoanAccess? Limit)>? bindings = null)
        {
            // Evaluate receiver, ordinal and arguments exactly once in
            // source order. Every possible CALL gets its own policy edge.
            Expression(node.Operands[0]);
            Expression(node.Operands[1]);
            var arguments = node.Operands.Skip(2).ToArray();
            var requests = CallArguments(arguments, argumentOffset: 1);
            if (arguments.Length != 0) Stack(0x1E, arguments.Length);
            int dispatch = Emit(Op.Select);
            int fallback = Emit(Op.Trap);
            var targets = new List<(ulong Cell, int Target)>();
            var joins = new List<int>();
            foreach (var alternative in dynamicInvoke.Cases)
            {
                targets.Add(((ulong)alternative.Ordinal, code.Count));
                int site = EmitCall(alternative.Target, requests);
                if (bindings is not null) BindDelegation(alternative.Target, site, bindings);
                joins.Add(Emit(Op.Jump));
            }
            foreach (int join in joins) Patch(join, code.Count);
            code[dispatch] = code[dispatch] with
            {
                Selection = new RuntimeSelection(fallback, targets.AsReadOnly())
            };
        }

        bool EmitDelegatedCall(ScalarExpressionFragment node, bool allowVoid)
        {
            if (delegationRequests is null)
                throw Invalid("Delegation requires explicit host admission.");
            var edge = DelegatedCall(plan, node, Types(plan, pc).Infer, allowVoid);
            var invocation = node.Operands[0];
            if (edge.Dynamic is { } dispatch)
            {
                EmitDynamicCall(invocation, dispatch, edge.Bindings);
                return dispatch.Result is not null;
            }
            var target = edge.Target!;
            int site = EmitCall(target, CallArguments(invocation.Operands));
            BindDelegation(target, site, edge.Bindings);
            return target.Runtime.Result is not null;
        }

        void Expression(ScalarExpressionFragment node)
        {
            if (node.Operator == "delegate-call")
            {
                _ = EmitDelegatedCall(node, allowVoid: false);
                return;
            }
            if (node.Operator == "lend" || nominal is not null && node.Operator == "authority-apply")
                throw Invalid("Loan authority application must be an immediate call argument.");
            if (node.Operator == "this")
            {
                _ = InstanceReceiver(plan);
                Emit(Op.Designate, 0);
                Emit(Op.Evaluate);
                return;
            }
            if (QualifiedDesignation(plan, pc, node) is { } shared)
            {
                int site = Emit(Op.SharedDesignate, shared.Slot, literal: shared.Type);
                code[site] = code[site] with { AggregateContract = shared.Contract };
                return;
            }
            if (EntityDesignation.TryRoot(node, out string name, out bool evaluated))
            {
                Emit(Op.Designate, VisibleBinding(plan, name, pc));
                if (evaluated) Emit(Op.Evaluate);
                return;
            }
            if (DynamicInvoke(plan, node, Types(plan, pc).Infer) is { } dynamicInvoke)
            {
                EmitDynamicCall(node, dynamicInvoke);
                return;
            }
            if (DynamicMember(plan, node, Types(plan, pc).Infer) is { } dynamicMember)
            {
                // Both operands are evaluated once, in source order. The
                // parent designation remains on the protected stack prefix.
                Expression(node.Operands[0]);
                Expression(node.Operands[1]);
                int dispatch = Emit(Op.Select);
                int fallback = Emit(Op.Trap);
                var targets = new List<(ulong Cell, int Target)>();
                var joins = new List<int>();
                var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(dynamicMember.Contract.Fingerprint));
                foreach (var member in dynamicMember.Cases)
                {
                    targets.Add(((ulong)member.Ordinal, code.Count));
                    int site = Emit(member.Compound ? Op.SelectSubtree : Op.SelectElement, member.Selection, literal: type);
                    code[site] = code[site] with { AggregateContract = dynamicMember.Contract };
                    joins.Add(Emit(Op.Jump));
                }
                foreach (int join in joins) Patch(join, code.Count);
                code[dispatch] = code[dispatch] with
                {
                    Selection = new RuntimeSelection(fallback, targets.AsReadOnly())
                };
                return;
            }
            if (ElementSelector(plan, pc, node, Types(plan, pc).Infer) is { } selection)
            {
                Expression(selection.Root);
                var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(selection.Contract.Fingerprint));
                if (selection.DynamicIndex is { } index) Expression(index);
                int site = selection.Subtree is int subtree ? Emit(Op.SelectSubtree, subtree, literal: type) :
                    selection.Leaf is int ordinal ? Emit(Op.SelectElement, ordinal, literal: type) :
                    Emit(Op.SelectElementDynamic, literal: type);
                code[site] = code[site] with { AggregateContract = selection.Contract };
                return;
            }
            if (InstanceMethod(node, Types(plan, pc).Infer) is { } method)
            {
                Call(method, node.Operands);
                return;
            }
            if (AggregateIntrinsic(plan, node, Types(plan, pc).Infer) is { } aggregate)
            {
                if (aggregate.Constructor is { } constructor)
                {
                    Call(constructor, node.Operands);
                    return;
                }
                var type = PortableEntityTypeEntry.FromSemantic(new EntityType.Aggregate(aggregate.Contract.Fingerprint));
                int site;
                if (aggregate.Leaf is int leaf)
                {
                    Expression(node.Operands[0]);
                    site = Emit(Op.Project, leaf, literal: type);
                }
                else
                {
                    foreach (var operand in node.Operands)
                    {
                        Expression(operand);
                        if (node.Operator is not ("new" or "construct") || Types(plan, pc).Infer(operand) is not EntityType.Aggregate child)
                            continue;
                        // Evaluate the argument exactly once. Project its
                        // immutable snapshot in leaf order, then discard
                        // only the original aggregate stack operand.
                        var contract = aggregateContracts[child.Fingerprint];
                        var childType = PortableEntityTypeEntry.FromSemantic(child);
                        for (int i = 0; i < contract.CellCount; i++)
                        {
                            Stack(0x1D, i);
                            int projection = Emit(Op.Project, i, literal: childType);
                            code[projection] = code[projection] with { AggregateContract = contract };
                        }
                        Stack(0x18, contract.CellCount);
                    }
                    site = Emit(Op.Pack, literal: type);
                }
                code[site] = code[site] with { AggregateContract = aggregate.Contract };
                return;
            }
            switch (node.Operator)
            {
                case "capability-active":
                    _ = CapabilityActiveType(plan, node);
                    if (loanRequests is null || returnRequests is null)
                        throw Invalid("Capability query requires owned nominal admission.");
                    authoritySites.Add((Emit(Op.CapabilityActive), node.Operands[0].Value!));
                    break;
                case "value" when node.Value is { } literal:
                    PushValue(Literal(literal)); break;
                case "evaluate":
                    Expression(node.Operands[0]); Emit(Op.Evaluate); break;
                case "call" when node.Value is { } function:
                    Call(Find(function), node.Operands); break;
                case "=":
                    Expression(node.Operands[0]); Expression(node.Operands[1]);
                    Emit(Op.StoreResult); break;
                case "pre++" or "pre--" or "post++" or "post--":
                {
                    Expression(node.Operands[0]); Stack(0x13); Emit(Op.Evaluate);
                    bool post = node.Operator.StartsWith("post", StringComparison.Ordinal);
                    if (post) Stack(0x13);
                    Emit(Op.Scalar, opcode: node.Operator.EndsWith("++", StringComparison.Ordinal) ? (byte)0x25 : (byte)0x26);
                    if (post)
                    {
                        // target, old, new -> old, target, new
                        Stack(0x1E, 2); Stack(0x14); Emit(Op.Store);
                    }
                    else Emit(Op.StoreResult);
                    break;
                }
                case "positive":
                    Expression(node.Operands[0]); break;
                case "negative":
                    Expression(node.Operands[0]); Emit(Op.Scalar, opcode: 0x27); break;
                case "!":
                    Expression(node.Operands[0]); Booleanize(node.Operands[0], true); break;
                case "&&" or "||":
                {
                    Expression(node.Operands[0]);
                    int branch = Emit(Op.BranchFalse);
                    if (node.Operator == "||") Push(PrimitiveType.Bool, 1);
                    else { Expression(node.Operands[1]); Booleanize(node.Operands[1]); }
                    int done = Emit(Op.Jump);
                    Patch(branch, code.Count);
                    if (node.Operator == "&&") Push(PrimitiveType.Bool, 0);
                    else { Expression(node.Operands[1]); Booleanize(node.Operands[1]); }
                    Patch(done, code.Count);
                    Emit(Op.Nop);
                    break;
                }
                case "==" or "!=":
                {
                    Expression(node.Operands[0]); Expression(node.Operands[1]);
                    if (Types(plan, pc).Infer(node.Operands[0]) is EntityType.Designation)
                        Emit(node.Operator == "==" ? Op.IdentityEqual : Op.IdentityNotEqual);
                    else Emit(Op.Scalar, opcode: ScalarExpressions.BinaryOpcode(node.Operator, () => false));
                    break;
                }
                case "^":
                    Expression(node.Operands[0]); Expression(node.Operands[1]); Emit(Op.Power); break;
                case "+" or "-" or "*" or "/" or "%" or "&" or "|" or "<<" or "<<<" or ">>" or ">>>" or
                    "<" or "<=" or ">" or ">=":
                    Expression(node.Operands[0]); Expression(node.Operands[1]);
                    Emit(Op.Scalar, opcode: ScalarExpressions.BinaryOpcode(node.Operator,
                        () => RuntimeCellOperand.IsUnsignedInteger(Primitive(node.Operands[0]))));
                    break;
                default: throw Invalid($"Operator '{node.Operator}' is outside normalized typed lowering.");
            }
        }

        for (pc = 0; pc < plan.Body.Length; pc++)
        {
            starts[pc] = code.Count;
            var sourcePath = plan.Runtime.Lexical.Regions[pc];
            foreach (int region in sourcePath)
                if (!regions.ContainsKey(region)) regions.Add(region, code.Count);
            path = sourcePath.Select(region => regions[region]).ToArray();
            // A SWITCH selects from inside its canonical outer region.
            // This avoids jumping directly across two unadmitted scope levels.
            if (pendingSelection is { } table)
            {
                selections.Add((Emit(Op.Select), table));
                pendingSelection = null;
            }
            var site = plan.Runtime.Instructions[pc];
            if (site.EnterContract is { } contract)
            {
                int header = Emit(Op.EnterBlock);
                code[header] = code[header] with { Block = contract };
                continue;
            }
            if (site.ExitContract is not null)
            {
                var edge = plan.Flow[pc];
                int jump = Emit(Op.Jump);
                code[jump] = code[jump] with { CompleteBlock = starts[edge.BlockExit!.Value] };
                fixups.Add((jump, edge.Target));
                continue;
            }
            var core = site.Operation!.Value;
            var expression = site.Payload.Expression;
            if (expression is { Operator: "capability-surrender", Value: { } surrenderName })
            {
                if (loanRequests is null || returnRequests is null || !plan.Capabilities.ContainsKey(surrenderName))
                    throw Invalid("Surrender requires owned nominal admission.");
                authoritySites.Add((Emit(Op.Surrender), surrenderName));
                continue;
            }
            if (plan.Body[pc] is FunctionOperations.CALL call)
            {
                Call(Find(call.FunctionName), call.ArgumentExpressions);
                continue;
            }

            switch (core.Kind)
            {
                case CoreInstructionKind.Nop: Emit(Op.Nop); break;
                case CoreInstructionKind.Initialize:
                    if (expression is not null) Expression(expression);
                    else PushValue(site.Payload.Initial!);
                    Emit(Op.Initialize, core.Argument); break;
                case CoreInstructionKind.Push:
                    if (expression is not null) Expression(expression);
                    else PushValue(site.Payload.Initial!);
                    break;
                case CoreInstructionKind.Discard:
                    if (expression is { Operator: "delegate-call" })
                    {
                        if (EmitDelegatedCall(expression, allowVoid: true)) Stack(0x12);
                        break;
                    }
                    if (expression is not null)
                    {
                        var method = InstanceMethod(expression, Types(plan, pc).Infer);
                        Expression(expression);
                        // A void invocation has no result cell to discard.
                        if (method is not null && method.Runtime.Result is null) break;
                    }
                    Stack(0x12); break;
                case CoreInstructionKind.Load:
                    Expression(expression!); Emit(Op.Evaluate); break;
                case CoreInstructionKind.Store:
                    // Source STORE evaluates its destination once, with the
                    // value already on the operand stack.
                    Expression(expression!); Stack(0x14); Emit(Op.Store); break;
                case CoreInstructionKind.Stack: Stack(core.Opcode, core.Argument); break;
                case CoreInstructionKind.Scalar: Emit(Op.Scalar, opcode: core.Opcode); break;
                case CoreInstructionKind.BranchFalse:
                    if (expression is not null) Expression(expression);
                    JumpSource(Op.BranchFalse, core.Argument); break;
                case CoreInstructionKind.Select:
                    if (expression is not null) Expression(expression);
                    pendingSelection = site.Selection ?? throw Invalid("Missing SWITCH table.");
                    Emit(Op.Nop);
                    break;
                case CoreInstructionKind.Jump: JumpSource(Op.Jump, core.Argument); break;
                case CoreInstructionKind.Return:
                    if (nominal is not null && expression is { Operator: "authority-apply" })
                    {
                        if (returnRequests is null || returnRequests.Count >= PortableTypedFlow.MaxInstructions ||
                            plan.Runtime.Result is not EntityType.Designation)
                            throw Invalid("Return authority requires the owned designation return profile.");
                        var subject = LoanSubject(expression, Types(plan, pc).Infer);
                        RequireDeclaredCapability(plan, expression, PortableNominalCapabilityKind.Exposure, subject);
                        Expression(expression.Operands[0]);
                        int returnSite = Emit(Op.Return);
                        returnRequests.Add(new(checked((int)plan.Runtime.FunctionIndex), returnSite,
                            expression.Operands[1].Value!, subject, plan.Name));
                    }
                    else
                    {
                        if (expression is not null) Expression(expression);
                        Emit(Op.Return);
                    }
                    break;
                case CoreInstructionKind.Trap: Emit(Op.Trap); break;
                default: throw Invalid($"Operation '{core.Kind}' is outside normalized typed lowering.");
            }
            if (code.Count == starts[pc]) Emit(Op.Nop);
        }
        starts[^1] = code.Count;
        path = new[] { -1 };
        // Retain canonical valid targets for unreachable source end edges.
        Emit(plan.Runtime.Result is null ? Op.Return : Op.Trap);
        foreach (var (site, target) in fixups) Patch(site, starts[target]);
        foreach (var (site, table) in selections)
            code[site] = code[site] with { Selection = new RuntimeSelection(starts[table.Fallback],
                Array.AsReadOnly(table.Cases.Select(c => (c.Cell, starts[c.Target])).ToArray())) };
        if (authoritySites.Count != 0)
        {
            int function = checked((int)plan.Runtime.FunctionIndex);
            var names = loanRequests!.Where(r => r.Function == function).Select(r => r.Authority)
                .Concat(returnRequests!.Where(r => r.Function == function).Select(r => r.Authority))
                .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            foreach (var (site, name) in authoritySites)
            {
                int slot = Array.IndexOf(names, name);
                if (slot < 0) throw Invalid("Capability operation requires an admitted capability use.");
                Patch(site, slot);
            }
        }
        var owners = Enumerable.Range(0, plan.Bindings.Length)
            .Select(i => regions[plan.Runtime.Lexical.Owner(i)[^1]]).ToArray();
        // Source loops jump to the header outside the body region; ordinary
        // lexical retirement already creates a fresh scope on each entry.
        var lexical = new PortableTypedLexicalLayout(paths.ToArray(), owners, []);
        var resultType = PortableEntityTypeEntry.FromSemantic(plan.Runtime.Result);
        return new(plan.Bindings.Select(b => b.Type.IsArray || b.Type.Type == PrimitiveType.CustomType ? PortableEntityTypeEntry.FromSemantic(Declared(b.Type)) : PortableEntityTypeEntry.FromDeclared(b.Type)).ToArray(),
            plan.Runtime.ArgumentCount, resultType, code.ToArray(), lexical);
    }
}
