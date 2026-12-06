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

    internal static PortableTypedExecutionResult RunOwnedModule(ReadOnlySpan<byte> image,
        PortableSourceNominalContracts nominal, PortableNominalCodeOwnership ownership, int fuel,
        PortableNominalRuntimeAuthority? runtimeAuthority = null)
    {
        var plan = PortableNominalAccessVerifier.Admit(image, nominal, ownership);
        if (plan.Entry == PortableTypedBinary.NoEntry)
            throw new InvalidDataException("Owned nominal library has no execution entry.");
        var bank = runtimeAuthority ?? ownership.CreateRuntimeAuthority();
        bank.RequireReceipt(ownership);
        bank.RequirePlan(plan.Functions);
        return RunCore(plan.Functions, plan.Entry, fuel, 128, 4096, null, ownedAdmission: true,
            runtimeAuthority: bank);
    }

    // Link verified snapshots in memory. Do not accept producer-supplied
    // residence maps as authority or infer them from a flattened binary.
    internal static PortableTypedExecutionResult RunModules(IEnumerable<PortableLinkInput> modules,
        string entryModule, int fuel = 100_000, int maxDepth = 128, int maxStack = 4096)
    {
        var linked = PortableTypedModuleLinker.Link(modules, entryModule);
        return RunCore(linked.Plan.Functions, linked.Plan.Entry, fuel, maxDepth, maxStack, linked);
    }

    private static PortableTypedExecutionResult RunCore(IReadOnlyList<PortableTypedFunction> functions,
        int entry, int fuel, int maxDepth, int maxStack, PortableTypedLinkResult? linked,
        PortableRuntimeIdentity? persistentIdentity = null,
        IReadOnlyDictionary<string, PortableTypedResidence>? persistentResidences = null, bool ownedAdmission = false,
        PortableNominalRuntimeAuthority? runtimeAuthority = null)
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
        if (snapshot.Any(f => f.Result.HasCommonDomains || f.Bindings.Any(b => b.HasCommonDomains) ||
            f.Code.Any(i => i.Operation is PortableTypedOperation.SharedDesignate or
                PortableTypedOperation.SendDesignation or PortableTypedOperation.ReceiveDesignation or PortableTypedOperation.SendComponent or PortableTypedOperation.ReceiveComponent or PortableTypedOperation.SendAggregateValue or PortableTypedOperation.ReceiveAggregateValue or PortableTypedOperation.RetireDesignation or PortableTypedOperation.CreateDesignation)))
            throw new InvalidDataException("Common-medium designations require the temporal executor.");
        if (!ownedAdmission) PortableNominalExecutionGate.RequireUnowned(snapshot);
        var summaries = PortableDesignationProvenance.InferModule(snapshot, maxStack);
        if (snapshot[entry].ArgumentCount != 0 || snapshot[entry].Result.IsDesignation || snapshot[entry].Result.IsAggregate)
            throw new InvalidDataException("Typed reference root must accept no arguments and return no designation.");
        var identity = persistentIdentity ?? new PortableRuntimeIdentity();
        // The closed projection establishes types, provenance and effects.
        // Resident functions retain their original local CALL operands.
        var modules = linked?.Modules ?? [new PortableTypedBoundModule(
            new("", "", Array.AsReadOnly(Enumerable.Range(0, snapshot.Length).ToArray())),
            Array.AsReadOnly(snapshot),
            new System.Collections.ObjectModel.ReadOnlyDictionary<int, PortableTypedLocalFunction>(
                new Dictionary<int, PortableTypedLocalFunction>()))];
        var root = linked?.Entry ?? new PortableTypedLocalFunction(0, entry);
        var residences = new List<PortableTypedResidence>();
        var covered = new bool[snapshot.Length];
        var topologies = new PortableTypedLexicalTopology[modules.Count][];
        PortableTypedLocalFunction Resolve(int module, int operand)
        {
            var resident = modules[module];
            if ((uint)operand >= (uint)resident.Functions.Count)
                throw new InvalidDataException("Invalid resident call operand.");
            return resident.Imports.TryGetValue(operand, out var target)
                ? target : new(module, operand);
        }
        int AnalysisIndex(PortableTypedLocalFunction target)
        {
            if ((uint)target.Module >= (uint)modules.Count ||
                (uint)target.Function >= (uint)modules[target.Module].Functions.Count ||
                modules[target.Module].Imports.ContainsKey(target.Function))
                throw new InvalidDataException("Invalid resident invocation target.");
            return modules[target.Module].Map.Functions[target.Function];
        }
        // Verify exact correspondence between resident instructions and the
        // closed analysis graph, including every relocated CALL operand.
        // Non-call bodies are shared immutable records from the decoder.
        for (int m = 0; m < modules.Count; m++)
        {
            var resident = modules[m];
            var map = resident.Map;
            if (map.Functions.Count == 0 || map.Functions.Count != resident.Functions.Count)
                throw new InvalidDataException("Invalid typed residence extent.");
            for (int f = 0; f < map.Functions.Count; f++)
            {
                int index = map.Functions[f];
                if ((uint)index >= (uint)snapshot.Length || covered[index])
                    throw new InvalidDataException("Invalid typed residence partition.");
                covered[index] = true;
                var local = resident.Functions[f];
                var projected = linked is null ? snapshot[index] : functions[index];
                if (local.Code.Count != projected.Code.Count ||
                    local.ArgumentCount != projected.ArgumentCount ||
                    local.Result != projected.Result ||
                    !local.Bindings.SequenceEqual(projected.Bindings) ||
                    !Equals(local.Lexical, projected.Lexical))
                    throw new InvalidDataException("Resident declaration differs from analysis projection.");
                for (int pc = 0; pc < local.Code.Count; pc++)
                {
                    var ins = local.Code[pc];
                    var expected = ins.Operation == PortableTypedOperation.Call
                        ? ins with { Argument = AnalysisIndex(Resolve(m, ins.Argument)) } : ins;
                    if (expected != projected.Code[pc])
                        throw new InvalidDataException("Resident instruction differs from analysis projection.");
                }
            }
        }
        if (covered.Any(x => !x) || AnalysisIndex(root) != entry)
            throw new InvalidDataException("Incomplete typed residence partition.");
        for (int m = 0; m < modules.Count; m++)
        {
            var resident = modules[m];
            if (persistentResidences is not null)
            {
                if (!persistentResidences.TryGetValue(resident.Map.Module, out var loaded) ||
                    loaded.SourceDigest != resident.Map.SourceDigest || loaded.Instance.Session != identity.Session)
                    throw new InvalidDataException("Linked image does not match persistent residence.");
                identity.RequireManagedSource(loaded.Instance);
                residences.Add(loaded);
            }
            else
            {
                var instance = identity.RegisterManagedSource(
                    resident.Functions.Select(f => checked((uint)f.Bindings.Count)).ToArray(),
                    resident.Functions.Select(f => f.Code.Count).ToArray());
                residences.Add(new(resident.Map.Module, resident.Map.SourceDigest, instance));
            }
            topologies[m] = resident.Functions.Select(f => new PortableTypedLexicalTopology(f)).ToArray();
        }
        var context = identity.CreateContext();
        int aggregateAllocatedBytes = 0;
        var live = new HashSet<Id>();
        var storage = new EntityBindingStorage<Id, RuntimeCellValue>(
            id => live.Contains(id) && identity.IsScopeLive(id.Scope), value => EntityType.Of(value.Type));
        var scopes = new List<PortableObservedScopeEvent>();
        var activations = new List<PortableLifecycleEvent>();

        void Charge()
        {
            if (fuel == 0) throw new InvalidDataException("Typed reference fuel exhausted.");
            fuel--;
        }
        Id Target(Operand operand) => operand is Operand.Designation target ? target.Identity :
            throw new InvalidDataException("Typed reference requires designation operand.");

        Operand? Invoke(PortableTypedLocalFunction address, Operand[] args, RuntimeEntityAuthority? caller, int depth,
            PortableNominalRuntimeAuthority.Activation? callerCapability = null, int callerPc = -1)
        {
            if (depth >= maxDepth) throw new InvalidDataException("Typed reference invocation depth exceeded.");
            // CALL was charged by the caller; root admission is not an opcode.
            int index = AnalysisIndex(address);
            var capabilityFrame = runtimeAuthority?.Enter(index, callerCapability, callerPc);
            var function = modules[address.Module].Functions[address.Function];
            var lexical = topologies[address.Module][address.Function];
            var entered = identity.EnterObserved(context, residences[address.Module].Instance, checked((uint)address.Function));
            activations.Add(entered);
            var activation = entered.Activation;
            bool completed = false;
            var authority = new RuntimeEntityAuthority(identity, activation, live.Contains);
            var scopeStack = new RuntimeScopeStack();
            var owned = new Dictionary<int, Id>();
            var stack = new List<Operand>();

            void Transition(IReadOnlyList<int> target, int? reenter = null)
            {
                // Canonical scope transitions belong to the preceding
                // instruction or root admission and do not consume fuel.
                foreach (var step in scopeStack.Plan(target, reenter))
                {
                    scopeStack.Commit(step,
                        region =>
                        {
                            var scopeEntry = identity.EnterObservedScope(activation, region);
                            scopes.Add(scopeEntry);
                            return scopeEntry.Scope;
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
                var loans = args.Select(a => a switch
                {
                    Operand.Designation d => (RuntimeEntityAuthority.Target?)new RuntimeEntityAuthority.Target(d.Identity),
                    Operand.ElementDesignation e => new RuntimeEntityAuthority.Target(e.Parent, e.Contract.Fingerprint, e.Leaf),
                    Operand.SubtreeDesignation s => RuntimeEntityAuthority.Target.ForSelection(s.Parent, s.Selection),
                    _ => null
                }).ToArray();
                if (caller is null) authority.AdmitSourceLoans(null, []);
                else authority.AdmitVerifiedPathLoans(caller, loans, summaries[index]);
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
                        case PortableTypedOperation.CapabilityActive:
                            if (capabilityFrame is null || runtimeAuthority is null)
                                throw new InvalidDataException("CAPABILITY_ACTIVE requires owned authority.");
                            stack.Add(RuntimeCellOperand.Typed(PrimitiveType.Bool,
                                runtimeAuthority.IsActive(capabilityFrame, ins.Argument) ? 1UL : 0UL));
                            break;
                        case PortableTypedOperation.Surrender:
                            if (capabilityFrame is null || runtimeAuthority is null)
                                throw new InvalidDataException("SURRENDER requires owned authority.");
                            _ = runtimeAuthority.Surrender(capabilityFrame, ins.Argument);
                            break;
                        case PortableTypedOperation.EnterBlock:
                            if (!RuntimeCellOperand.TryEnterBlock(stack, ins.Block!))
                                throw new InvalidDataException("Checked BLOCK input conversion failed.");
                            break;
                        case PortableTypedOperation.Pack:
                        {
                            if (ins.AggregateContract!.ByteCount > PortableAggregateValue.MaxLifetimeBytes - aggregateAllocatedBytes)
                                throw new InvalidDataException("Aggregate value lifetime allocation limit.");
                            var cells = new RuntimeCellValue[ins.AggregateContract.CellCount];
                            for (int i = cells.Length - 1; i >= 0; i--) cells[i] = RuntimeCellOperand.Scalar(Pop());
                            stack.Add(new Operand.AggregateValue(new(ins.AggregateContract, cells)));
                            aggregateAllocatedBytes += ins.AggregateContract.ByteCount;
                            break;
                        }
                        case PortableTypedOperation.SelectSubtree:
                        {
                            var relative = ins.AggregateContract!.SelectSubtree(ins.Argument);
                            var target = Pop();
                            if (target is Operand.SubtreeDesignation ancestor)
                            {
                                if (ancestor.Selection.Contract!.Fingerprint != ins.AggregateContract.Fingerprint ||
                                    storage.Describe(ancestor.Parent) != new EntityType.Aggregate(ancestor.Selection.ParentFingerprint))
                                    throw new InvalidDataException("Compound ancestor contract mismatch.");
                                stack.Add(new Operand.SubtreeDesignation(ancestor.Parent, ancestor.Selection.Descend(relative)));
                            }
                            else
                            {
                                var parent = Target(target);
                                if (storage.Describe(parent) != ins.LiteralType!.ToEntityType())
                                    throw new InvalidDataException("Compound parent contract mismatch.");
                                stack.Add(new Operand.SubtreeDesignation(parent, relative));
                            }
                            break;
                        }
                        case PortableTypedOperation.SelectElement:
                        case PortableTypedOperation.SelectElementDynamic:
                        {
                            int leaf = ins.Operation == PortableTypedOperation.SelectElementDynamic
                                ? ins.AggregateContract!.CheckedIndex(RuntimeCellOperand.Scalar(Pop())) : ins.Argument;
                            var target = Pop();
                            if (target is Operand.SubtreeDesignation subtree)
                            {
                                if (subtree.Selection.Contract!.Fingerprint != ins.AggregateContract!.Fingerprint ||
                                    storage.Describe(subtree.Parent) != new EntityType.Aggregate(subtree.Selection.ParentFingerprint))
                                    throw new InvalidDataException("Element ancestor contract mismatch.");
                                var selected = subtree.Selection.Descend(ins.AggregateContract.PathForLeaf(leaf));
                                stack.Add(new Operand.ElementDesignation(subtree.Parent, subtree.Selection.RootContract, selected.Offset));
                                break;
                            }
                            var parent = Target(target);
                            if (storage.Describe(parent) != ins.LiteralType!.ToEntityType())
                                throw new InvalidDataException("Element parent contract mismatch.");
                            stack.Add(new Operand.ElementDesignation(parent, ins.AggregateContract!, leaf));
                            break;
                        }
                        case PortableTypedOperation.Project:
                        {
                            if (Pop() is not Operand.AggregateValue aggregate ||
                                aggregate.Content.Fingerprint != ins.AggregateContract!.Fingerprint)
                                throw new InvalidDataException("Aggregate projection operand mismatch.");
                            stack.Add(new Operand.Value(aggregate.Content.Read(ins.Argument)));
                            break;
                        }
                        case PortableTypedOperation.Push:
                            stack.Add(RuntimeCellOperand.Typed(ins.LiteralType!.Primitive, ins.LiteralBits)); break;
                        case PortableTypedOperation.Designate:
                            stack.Add(new Operand.Designation(owned[ins.Argument])); break;
                        case PortableTypedOperation.Evaluate:
                        {
                            var target = Pop();
                            if (target is Operand.ElementDesignation element)
                            {
                                if (storage.Read(element.Parent, _ => authority.Access(new RuntimeEntityAuthority.Target(element.Parent, element.Contract.Fingerprint, element.Leaf))) is not Operand.AggregateValue parent ||
                                    parent.Content.Fingerprint != element.Contract.Fingerprint)
                                    throw new InvalidDataException("Element parent content mismatch.");
                                stack.Add(new Operand.Value(parent.Content.Read(element.Leaf)));
                            }
                            else if (target is Operand.SubtreeDesignation subtree)
                            {
                                int bytes = subtree.Selection.Contract!.ByteCount;
                                if (bytes > PortableAggregateValue.MaxLifetimeBytes - aggregateAllocatedBytes)
                                    throw new InvalidDataException("Aggregate value lifetime allocation limit.");
                                stack.Add(storage.ReadSubtree(subtree, s => authority.Access(
                                    RuntimeEntityAuthority.Target.ForSelection(s.Parent, s.Selection))));
                                aggregateAllocatedBytes += bytes;
                            }
                            else stack.Add(storage.Read(Target(target), authority.Access));
                            break;
                        }
                        case PortableTypedOperation.Initialize:
                            storage.Initialize(owned[ins.Argument], RuntimeCellOperand.CanonicalizeTyped(Pop())); break;
                        case PortableTypedOperation.Store:
                        case PortableTypedOperation.StoreResult:
                        {
                            var value = RuntimeCellOperand.CanonicalizeTyped(Pop());
                            var target = Pop();
                            Operand stored;
                            if (target is Operand.ElementDesignation element)
                            {
                                if (element.Contract.ByteCount > PortableAggregateValue.MaxLifetimeBytes - aggregateAllocatedBytes)
                                    throw new InvalidDataException("Aggregate value lifetime allocation limit.");
                                _ = storage.Transform(element.Parent, old => old is Operand.AggregateValue parent && parent.Content.Fingerprint == element.Contract.Fingerprint
                                    ? new Operand.AggregateValue(parent.Content.Replace(element.Leaf, RuntimeCellOperand.Scalar(value)))
                                    : throw new InvalidDataException("Element parent content mismatch."), _ => authority.Access(new RuntimeEntityAuthority.Target(element.Parent, element.Contract.Fingerprint, element.Leaf)));
                                aggregateAllocatedBytes += element.Contract.ByteCount;
                                stored = value;
                            }
                            else if (target is Operand.SubtreeDesignation subtree)
                            {
                                int bytes = subtree.Selection.ParentByteCount;
                                if (bytes > PortableAggregateValue.MaxLifetimeBytes - aggregateAllocatedBytes)
                                    throw new InvalidDataException("Aggregate value lifetime allocation limit.");
                                stored = storage.WriteSubtree(subtree, value, s => authority.Access(
                                    RuntimeEntityAuthority.Target.ForSelection(s.Parent, s.Selection)));
                                aggregateAllocatedBytes += bytes;
                            }
                            else stored = storage.Write(Target(target), value, authority.Access);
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
                            var right = Pop(); var left = Pop();
                            if (left is Operand.ElementDesignation l) _ = storage.Describe(l.Parent);
                            if (right is Operand.ElementDesignation rr) _ = storage.Describe(rr.Parent);
                            if (left is Operand.SubtreeDesignation ls) _ = storage.Describe(ls.Parent);
                            if (right is Operand.SubtreeDesignation rs) _ = storage.Describe(rs.Parent);
                            bool equal = left is Operand.SubtreeDesignation || right is Operand.SubtreeDesignation
                                ? left is Operand.SubtreeDesignation aTree && right is Operand.SubtreeDesignation bTree &&
                                    aTree.Parent == bTree.Parent && aTree.Selection.Equals(bTree.Selection)
                                : left is Operand.ElementDesignation a && right is Operand.ElementDesignation b
                                    ? a.Parent == b.Parent && a.Leaf == b.Leaf && a.Contract.Fingerprint == b.Contract.Fingerprint
                                    : left is not Operand.ElementDesignation && right is not Operand.ElementDesignation && Target(left) == Target(right);
                            stack.Add(RuntimeCellOperand.Typed(PrimitiveType.Bool,
                                equal == (ins.Operation == PortableTypedOperation.IdentityEqual) ? 1UL : 0UL));
                            break;
                        }
                        case PortableTypedOperation.Call:
                        {
                            if (capabilityFrame is not null) runtimeAuthority!.Require(capabilityFrame, pc);
                            var destination = Resolve(address.Module, ins.Argument);
                            var arguments = new Operand[modules[destination.Module].Functions[destination.Function].ArgumentCount];
                            for (int i = arguments.Length - 1; i >= 0; i--) arguments[i] = Pop();
                            var result = Invoke(destination, arguments, authority, depth + 1, capabilityFrame, pc);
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
                            if (capabilityFrame is not null) runtimeAuthority!.Require(capabilityFrame, pc);
                            var result = function.Result.Primitive == PrimitiveType.Void ? null :
                                RuntimeCellOperand.CanonicalizeTyped(Pop());
                            if (result is Operand.Designation designation)
                                authority.RequireVerifiedReturn(designation.Identity);
                            else if (result is Operand.ElementDesignation element)
                                authority.RequireVerifiedReturn(new RuntimeEntityAuthority.Target(element.Parent, element.Contract.Fingerprint, element.Leaf));
                            else if (result is Operand.SubtreeDesignation subtree)
                                authority.RequireVerifiedReturn(RuntimeEntityAuthority.Target.ForSelection(subtree.Parent, subtree.Selection));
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
                Transition([]);
                authority.Close();
                if (capabilityFrame is not null) runtimeAuthority!.Close(capabilityFrame);
                activations.Add(identity.CloseObserved(activation, aborted: !completed));
            }
        }

        try
        {
            var result = Invoke(root, [], null, 0);
            return new((result as Operand.Value)?.Content, Array.AsReadOnly(scopes.ToArray()))
            {
                Residences = Array.AsReadOnly(residences.ToArray()),
                Activations = Array.AsReadOnly(activations.ToArray())
            };
        }
        finally
        {
            identity.RetireContext(context);
            if (persistentResidences is null)
                foreach (var residence in residences.AsEnumerable().Reverse())
                    identity.Unload(residence.Instance);
        }
    }

    /// <summary>Host-owned persistent serial loader. Residence identity survives
    /// executions, but each run has a fresh context and fresh binding storage.
    /// Only the root dependency closure is linked. No mutable binding graph
    /// survives a run, and no load/unload occurs while a run is active.</summary>
    internal sealed class Session : IDisposable
    {
        private sealed record Loaded(PortableTypedResidence Residence, byte[] Image,
            IReadOnlyList<string> Dependencies);
        private readonly object gate = new();
        private readonly PortableRuntimeIdentity identity;
        private readonly PortableTemporalCoordinator? temporal;
        private readonly int owner = Environment.CurrentManagedThreadId;
        internal Session(bool temporalExecution = false)
        {
            temporal = temporalExecution ? new PortableTemporalCoordinator(maxEvents: 4_000_000, maxContexts: 4096) : null;
            identity = temporal?.Identity ?? new PortableRuntimeIdentity();
        }
        private readonly Dictionary<string, Loaded> modules = new(StringComparer.Ordinal);
        private bool disposed, running;
        private long totalBytes;

        internal PortableTypedResidence Load(string module, ReadOnlySpan<byte> image)
        {
            lock (gate)
            {
                RequireIdle();
                PortableTypedModuleLinker.RequireName(module);
                if (modules.ContainsKey(module) || modules.Count >= 256 ||
                    image.Length > PortableModuleFormat.MaxModuleBytes - totalBytes)
                    throw new InvalidDataException("Duplicate typed residence or session extent limit.");
                byte[] snapshot = image.ToArray();
                var plan = PortableTypedBinary.DecodeModule(snapshot);
                if (plan.Topology is not null)
                    throw new InvalidDataException("Closed process topology requires its batch executor.");
                var dependencies = (plan.Imports ?? []).Select(i => i.Module)
                    .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(snapshot));
                var instance = temporal is not null
                    ? identity.RegisterManagedTyped(plan.Functions, digest)
                    : identity.RegisterManagedSource(
                        plan.Functions.Select(f => checked((uint)f.Bindings.Count)).ToArray(),
                        plan.Functions.Select(f => f.Code.Count).ToArray());
                var residence = new PortableTypedResidence(module, digest, instance);
                modules.Add(module, new(residence, snapshot, Array.AsReadOnly(dependencies)));
                totalBytes += snapshot.Length;
                return residence;
            }
        }

        internal IReadOnlyList<PortableTypedResidence> Residences
        {
            get
            {
                lock (gate)
                {
                    RequireIdle();
                    return Array.AsReadOnly(modules.Values.Select(x => x.Residence)
                        .OrderBy(x => x.Instance.Ordinal).ToArray());
                }
            }
        }

        // The exact residence token is required: a stale token must never
        // unload a later instance with the same symbolic module name.
        internal void Unload(PortableTypedResidence residence)
        {
            lock (gate)
            {
                RequireIdle();
                if (!modules.TryGetValue(residence.Module, out var loaded) || loaded.Residence != residence)
                    throw new InvalidOperationException("Unknown or stale typed residence.");
                identity.Unload(loaded.Residence.Instance);
                modules.Remove(residence.Module);
                totalBytes -= loaded.Image.Length;
            }
        }

        internal PortableTypedExecutionResult Run(string entryModule, int fuel = 100_000,
            int maxDepth = 128, int maxStack = 4096)
        {
            lock (gate)
            {
                RequireIdle();
                PortableTypedModuleLinker.RequireName(entryModule);
                running = true;
                try
                {
                    if (temporal is not null) throw new InvalidOperationException("Use RunTemporal for a temporal session.");
                    var (linked, residences) = LinkClosure(entryModule);
                    return RunCore(linked.Plan.Functions, linked.Plan.Entry, fuel, maxDepth, maxStack,
                        linked, identity, residences);
                }
                finally { running = false; }
            }
        }

        internal RuntimeExecutionSession.Outcome<PortableTypedTemporalResult> RunTemporal(string entryModule,
            int contexts = 1, int fuel = 100_000, int maxDepth = 128, int maxStack = 4096, bool parallel = false)
        {
            lock (gate)
            {
                RequireIdle();
                if (temporal is null) throw new InvalidOperationException("Session was not created for temporal execution.");
                PortableTypedModuleLinker.RequireName(entryModule);
                running = true;
                try
                {
                    var (linked, residences) = LinkClosure(entryModule);
                    return PortableTypedTemporal.RunLinked(temporal, linked, contexts, fuel, maxDepth, maxStack, parallel, residences);
                }
                finally { running = false; }
            }
        }

        private (PortableTypedLinkResult Link, IReadOnlyDictionary<string, PortableTypedResidence> Residences)
            LinkClosure(string entryModule)
        {
        var selected = new Dictionary<string, Loaded>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(entryModule);
        while (pending.TryPop(out var name))
        {
            if (selected.ContainsKey(name)) continue;
            if (!modules.TryGetValue(name, out var loaded))
                throw new InvalidDataException($"Missing typed residence '{name}'.");
            selected.Add(name, loaded);
            foreach (string dependency in loaded.Dependencies)
                pending.Push(dependency);
        }
        // Revalidate the exact current closure and all loan
        // contracts before opening the execution context.
        var linked = PortableTypedModuleLinker.Link(selected.Select(x =>
            new PortableLinkInput(x.Key, x.Value.Image)), entryModule);
        var residences = selected.ToDictionary(x => x.Key, x => x.Value.Residence,
            StringComparer.Ordinal);
            return (linked, residences);
        }

        private void RequireIdle()
        {
            if (temporal is not null && Environment.CurrentManagedThreadId != owner)
                throw new InvalidOperationException("Temporal session requires its coordinator owner thread.");
            if (disposed) throw new ObjectDisposedException(nameof(Session));
            if (running) throw new InvalidOperationException("Typed session is executing.");
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                RequireIdle();
                foreach (var loaded in modules.Values.OrderByDescending(x => x.Residence.Instance.Ordinal))
                    identity.Unload(loaded.Residence.Instance);
                modules.Clear();
                totalBytes = 0;
                disposed = true;
                temporal?.Dispose();
            }
        }
    }
}
