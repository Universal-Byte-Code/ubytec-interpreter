using Ubytec.Language.Operations;
using Ubytec.Language.Syntax.TypeSystem;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Id = Ubytec.Language.Portable.PortableScopedBindingInstanceId;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Portable;

internal sealed record PortableTypedResidence(string Module, string SourceDigest,
    PortableLoadedInstanceId Instance);
internal sealed record PortableTypedExecutionResult(RuntimeCellValue? Value,
    IReadOnlyList<PortableObservedScopeEvent> Scopes)
{
    internal IReadOnlyList<PortableTypedResidence> Residences { get; init; } = [];
    internal IReadOnlyList<PortableLifecycleEvent> Activations { get; init; } = [];
}

/// <summary>Bounded serial executable oracle for an admitted normalized typed
/// module, NOT a UBCM loader or the normative temporal scheduler. The same
/// dynamic identity, storage, authority, scope and scalar primitives are used
/// by managed source execution. No designation is represented by scalar bits.
/// </summary>
internal static class PortableTypedReference
{
    internal static PortableTypedExecutionResult Run(IReadOnlyList<PortableTypedFunction> functions,
        int entry = 0, int fuel = 100_000, int maxDepth = 128, int maxStack = 4096) =>
        RunCore(functions, entry, fuel, maxDepth, maxStack, null);

    // Link verified snapshots in memory. Do not accept producer-supplied
    // residence maps as authority or infer them from a flattened binary.
    internal static PortableTypedExecutionResult RunModules(IEnumerable<PortableLinkInput> modules,
        string entryModule, int fuel = 100_000, int maxDepth = 128, int maxStack = 4096)
    {
        var linked = PortableTypedModuleLinker.Link(modules, entryModule);
        return RunCore(linked.Plan.Functions, linked.Plan.Entry, fuel, maxDepth, maxStack, linked.Maps);
    }

    private static PortableTypedExecutionResult RunCore(IReadOnlyList<PortableTypedFunction> functions,
        int entry, int fuel, int maxDepth, int maxStack, IReadOnlyList<PortableTypedFunctionMap>? maps)
    {
        if (fuel is < 1 or > 1_000_000 || maxDepth is < 1 or > 128 ||
            (uint)entry >= (uint)functions.Count || functions.Count > PortableTypedFlow.MaxInstructions ||
            functions.Sum(f => (long)f.Code.Count) > PortableTypedFlow.MaxInstructions)
            throw new InvalidDataException("Invalid typed reference execution extent.");

        // Own the plan arrays before verification. No caller-controlled
        // mutable list survives admission into the serial executor.
        var snapshot = functions.Select(f => f with
        {
            Bindings = f.Bindings.ToArray(),
            Code = f.Code.Select(ins => ins with
            {
                Selection = ins.Selection is { } table
                    ? new RuntimeSelection(table.Fallback, Array.AsReadOnly(table.Cases.ToArray())) : null,
                Block = ins.Block is { } block
                    ? new RuntimeBlockContract(block.Inputs is { } inputs ? Array.AsReadOnly(inputs.ToArray()) : null,
                        block.Result, block.Checked) : null
            }).ToArray(),
            Lexical = f.Lexical is { } layout ? new PortableTypedLexicalLayout(
                layout.Paths.Select(p => (IReadOnlyList<int>)p.ToArray()).ToArray(),
                layout.BindingOwners.ToArray(), layout.IterationRegions.ToArray()) : null
        }).ToArray();
        var summaries = PortableDesignationProvenance.InferModule(snapshot, maxStack);
        if (snapshot[entry].ArgumentCount != 0 || snapshot[entry].Result.IsDesignation)
            throw new InvalidDataException("Typed reference root must accept no arguments and return no designation.");
        var topology = snapshot.Select(f => new PortableTypedLexicalTopology(f)).ToArray();
        var identity = new PortableRuntimeIdentity();
        // Each independently admitted module has its own loaded instance
        // and local function namespace. Global indices are analysis/dispatch
        // indices only; they never become dynamic activation identities.
        var locations = new (PortableLoadedInstanceId Instance, uint Function)[snapshot.Length];
        var residences = new List<PortableTypedResidence>();
        var covered = new bool[snapshot.Length];
        var partitions = maps ?? [new PortableTypedFunctionMap("", "",
            Array.AsReadOnly(Enumerable.Range(0, snapshot.Length).ToArray()))];
        foreach (var map in partitions)
        {
            if (map.Functions.Count == 0)
                throw new InvalidDataException("Empty typed residence.");
            foreach (int index in map.Functions)
            {
                if ((uint)index >= (uint)snapshot.Length || covered[index])
                    throw new InvalidDataException("Invalid typed residence partition.");
                covered[index] = true;
            }
            var instance = identity.RegisterManagedSource(
                map.Functions.Select(i => checked((uint)snapshot[i].Bindings.Count)).ToArray(),
                map.Functions.Select(i => snapshot[i].Code.Count).ToArray());
            residences.Add(new(map.Module, map.SourceDigest, instance));
            for (int local = 0; local < map.Functions.Count; local++)
                locations[map.Functions[local]] = (instance, checked((uint)local));
        }
        if (covered.Any(x => !x)) throw new InvalidDataException("Incomplete typed residence partition.");
        var context = identity.CreateContext();
        var live = new HashSet<Id>();
        var storage = new EntityBindingStorage<Id, RuntimeCellValue>(
            id => live.Contains(id) && identity.IsScopeLive(id.Scope), value => EntityType.Of(value.Type));
        var scopes = new List<PortableObservedScopeEvent>();
        var activations = new List<PortableLifecycleEvent>();

        void Charge()
        {
            if (fuel-- <= 0) throw new InvalidDataException("Typed reference fuel exhausted.");
        }
        Id Target(Operand operand) => operand is Operand.Designation target ? target.Identity :
            throw new InvalidDataException("Typed reference requires designation operand.");

        Operand? Invoke(int index, Operand[] args, RuntimeEntityAuthority? caller, int depth)
        {
            if (depth >= maxDepth) throw new InvalidDataException("Typed reference invocation depth exceeded.");
            Charge();
            var function = snapshot[index];
            var lexical = topology[index];
            var location = locations[index];
            var entered = identity.EnterObserved(context, location.Instance, location.Function);
            activations.Add(entered);
            var activation = entered.Activation;
            bool completed = false;
            var authority = new RuntimeEntityAuthority(identity, activation, live.Contains);
            var scopeStack = new RuntimeScopeStack();
            var owned = new Dictionary<int, Id>();
            var stack = new List<Operand>();

            void Transition(IReadOnlyList<int> target, int? reenter = null, bool cleanup = false)
            {
                foreach (var step in scopeStack.Plan(target, reenter))
                {
                    if (!cleanup) Charge();
                    scopeStack.Commit(step,
                        region =>
                        {
                            var entered = identity.EnterObservedScope(activation, region);
                            scopes.Add(entered);
                            return entered.Scope;
                        },
                        (region, scope) =>
                        {
                            scopes.Add(identity.LeaveObservedScope(scope, region));
                            foreach (int binding in owned.Where(p => p.Value.Scope == scope).Select(p => p.Key).ToArray())
                            {
                                Id id = owned[binding];
                                authority.RetireOwned(id);
                                live.Remove(id);
                                storage.Retire(id);
                                owned.Remove(binding);
                            }
                        },
                        (region, scope) =>
                        {
                            for (int i = 0; i < function.Bindings.Count; i++)
                            {
                                if (lexical.Owner(i) != region) continue;
                                var type = function.Bindings[i];
                                bool readOnly = (type.Modifiers & (TypeModifiers.ReadOnly | TypeModifiers.Const)) != 0;
                                Id id = identity.ResolveScopedBindingIdentity(scope, checked((uint)i));
                                owned.Add(i, id);
                                live.Add(id);
                                storage.Declare(id, type.ToEntityType(), readOnly);
                                authority.AdmitOwned(id, readOnly);
                            }
                        });
                }
            }

            try
            {
                Transition(lexical.Path(0));
                var loans = args.Select(a => a is Operand.Designation d ? (Id?)d.Identity : null).ToArray();
                if (caller is null) authority.AdmitSourceLoans(null, loans);
                else authority.AdmitVerifiedLoans(caller, loans, summaries[index]);
                for (int i = 0; i < args.Length; i++)
                    storage.Initialize(owned[i], RuntimeCellOperand.CanonicalizeTyped(args[i]));
                int pc = 0;
                while (true)
                {
                    Charge();
                    var ins = function.Code[pc];
                    int next = pc + 1;
                    Operand Pop() => CoreInstruction.Pop(stack);
                    switch (ins.Operation)
                    {
                        case PortableTypedOperation.Nop: break;
                        case PortableTypedOperation.EnterBlock:
                            if (!RuntimeCellOperand.TryEnterBlock(stack, ins.Block!))
                                throw new InvalidDataException("Checked BLOCK input conversion failed.");
                            break;
                        case PortableTypedOperation.Push:
                            stack.Add(RuntimeCellOperand.Typed(ins.LiteralType!.Primitive, ins.LiteralBits)); break;
                        case PortableTypedOperation.Designate:
                            stack.Add(new Operand.Designation(owned[ins.Argument])); break;
                        case PortableTypedOperation.Evaluate:
                            stack.Add(storage.Read(Target(Pop()), authority.Access)); break;
                        case PortableTypedOperation.Initialize:
                            storage.Initialize(owned[ins.Argument], RuntimeCellOperand.CanonicalizeTyped(Pop())); break;
                        case PortableTypedOperation.Store:
                        case PortableTypedOperation.StoreResult:
                        {
                            var value = RuntimeCellOperand.CanonicalizeTyped(Pop());
                            var target = Target(Pop());
                            var stored = storage.Write(target, value, authority.Access);
                            if (ins.Operation == PortableTypedOperation.StoreResult) stack.Add(stored);
                            break;
                        }
                        case PortableTypedOperation.Stack:
                            new CoreInstruction(CoreInstructionKind.Stack, ins.Argument, ins.Opcode).Apply(stack, 0, maxStack);
                            break;
                        case PortableTypedOperation.Scalar:
                        {
                            var right = RuntimeCellOperand.Scalar(stack[^1]);
                            var left = RuntimeCellOperand.IsUnary(ins.Opcode) ? right : RuntimeCellOperand.Scalar(stack[^2]);
                            var type = RuntimeOperandTypes.ScalarResult(ins.Opcode, EntityType.Of(left.Type), EntityType.Of(right.Type));
                            if (!RuntimeCellOperand.TryApplyScalar(stack, ins.Opcode, type))
                                throw new InvalidDataException("Typed reference scalar trap.");
                            break;
                        }
                        case PortableTypedOperation.Power:
                        {
                            var right = Pop();
                            var left = Pop();
                            stack.Add(RuntimeCellOperand.Power(left, right, RuntimeCellOperand.Scalar(left).Type));
                            break;
                        }
                        case PortableTypedOperation.Select:
                            next = ins.Selection!.Resolve(RuntimeCellOperand.Bits(Pop()));
                            break;
                        case PortableTypedOperation.IdentityEqual:
                        case PortableTypedOperation.IdentityNotEqual:
                        {
                            bool equal = Target(Pop()) == Target(Pop());
                            stack.Add(RuntimeCellOperand.Typed(PrimitiveType.Bool,
                                equal == (ins.Operation == PortableTypedOperation.IdentityEqual) ? 1UL : 0UL));
                            break;
                        }
                        case PortableTypedOperation.Call:
                        {
                            var arguments = new Operand[snapshot[ins.Argument].ArgumentCount];
                            for (int i = arguments.Length - 1; i >= 0; i--) arguments[i] = Pop();
                            var result = Invoke(ins.Argument, arguments, authority, depth + 1);
                            if (result is not null) stack.Add(result);
                            break;
                        }
                        case PortableTypedOperation.BranchFalse:
                            if (RuntimeCellOperand.Bits(Pop()) == 0) next = ins.Argument;
                            break;
                        case PortableTypedOperation.Jump:
                            if (ins.CompleteBlock is int header &&
                                !RuntimeCellOperand.TryExitBlock(stack, function.Code[header].Block!))
                                throw new InvalidDataException("Checked BLOCK result conversion failed.");
                            next = ins.Argument; break;
                        case PortableTypedOperation.Return:
                        {
                            var result = function.Result.Primitive == PrimitiveType.Void ? null :
                                RuntimeCellOperand.CanonicalizeTyped(Pop());
                            if (result is Operand.Designation designation)
                                authority.RequireVerifiedReturn(designation.Identity);
                            completed = true;
                            return result;
                        }
                        case PortableTypedOperation.Trap: throw new InvalidDataException("Typed reference explicit trap.");
                        default: throw new InvalidDataException("Unsupported typed reference operation.");
                    }
                    if (stack.Count > maxStack) throw new InvalidDataException("Typed reference stack limit.");
                    Transition(lexical.Path(next), lexical.Reentry(pc, next));
                    pc = next;
                }
            }
            finally
            {
                Transition([], cleanup: true);
                authority.Close();
                activations.Add(identity.CloseObserved(activation, aborted: !completed));
            }
        }

        try
        {
            var result = Invoke(entry, [], null, 0);
            return new((result as Operand.Value)?.Content, Array.AsReadOnly(scopes.ToArray()))
            {
                Residences = Array.AsReadOnly(residences.ToArray()),
                Activations = Array.AsReadOnly(activations.ToArray())
            };
        }
        finally
        {
            identity.RetireContext(context);
            foreach (var residence in residences.AsEnumerable().Reverse())
                identity.Unload(residence.Instance);
        }
    }
}
