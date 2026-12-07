using Ubytec.Language.Operations;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Operand = Ubytec.Language.Operations.EntityOperand<Ubytec.Language.Portable.PortableScopedBindingInstanceId, Ubytec.Language.Operations.RuntimeCellValue>;

namespace Ubytec.Language.Portable;

// First region specialization: predecode only stack-local, authority-free
// operations in the admitted closed typed profile. Every occurrence still
// uses its private workspace, fuel charge, lexical transition and primary
// journal event. No speculative state or authority is cached.
internal sealed class PortableTypedRegionPlan
{
    private enum Kind : byte { Generic, Nop, Push, Stack, Scalar, Power, BranchFalse, Jump }
    private readonly record struct Step(Kind Kind, int Argument = 0, byte Opcode = 0,
        Operand? Literal = null, int? TakenReentry = null);
    private readonly Step[] steps;
    private readonly Dictionary<int, int[]> bindingsByRegion;
    internal readonly record struct Region(int Start, int End)
    {
        internal bool HasInterior => End - Start > 1;
        internal bool Contains(int pc) => PortableAffineMath.ContainsUnitInterval(Start, End, pc);
        internal bool Continues(int pc, int next) => next == pc + 1 && Contains(pc) && Contains(next);
    }
    private readonly int[]? regionByPc;
    private readonly Region[]? regions;
    private PortableCausalRegionHistory? causalHistory;
    private readonly ShapeMemo? sharedShapes;
    private readonly bool publicBooleanMemo;
    private readonly bool publicSmallIntegerMemo;

    // Only serial commit records observations. The shared memo owns
    // normalized immutable steps, not activation/PC or causal identities.
    internal bool HasStableCausalVisit(Region region) => causalHistory?.Contains(region) == true;

    internal bool HasStableCausalShape(Region region) =>
        sharedShapes?.Contains(this, region) == true;

    internal void RecordStableCausalVisit(Region region)
    {
        if (HasStableCausalVisit(region)) return;
        (causalHistory ??= new()).Record(region);
        sharedShapes?.Record(this, region);
    }

    private ReadOnlySpan<Step> ShareableShape(Region region)
    {
        if (region.End - region.Start is not (> 64 and <= 256) ||
            !TryGetRegion(region.Start, out var actual) || actual != region)
            return ReadOnlySpan<Step>.Empty;
        var shape = steps.AsSpan(region.Start, region.End - region.Start);
        foreach (var step in shape)
            if (step.Kind is Kind.Generic or Kind.BranchFalse or Kind.Jump)
                return ReadOnlySpan<Step>.Empty;
        return shape;
    }

    // One session-local bounded memo of exact straight-line shapes.
    // The static step comparison includes literal values, primitive types
    // and operands. Relative PC placement is deliberately excluded.
    // A match is a metadata-warming hint, never a proof of causal stability.
    internal sealed class ShapeMemo
    {
        private const int Capacity = 16;
        private PortableSequenceTopologyMemo<Step>? entries;

        internal bool Contains(PortableTypedRegionPlan plan, Region region) =>
            entries?.Contains(plan.ShareableShape(region)) == true;

        internal void Record(PortableTypedRegionPlan plan, Region region)
        {
            var shape = plan.ShareableShape(region);
            if (shape.IsEmpty) return;
            (entries ??= new(Capacity)).Record(shape);
        }
    }

    internal PortableTypedRegionPlan(PortableTypedFunction function, PortableTypedLexicalTopology topology,
        bool recurrentRegions = true, ShapeMemo? sharedShapes = null, bool publicBooleanMemo = false,
        bool publicSmallIntegerMemo = false)
    {
        this.sharedShapes = sharedShapes;
        this.publicBooleanMemo = publicBooleanMemo;
        this.publicSmallIntegerMemo = publicSmallIntegerMemo;
        // Binding indices are ordered exactly as in the admitted declaration.
        // Only static ownership is cached, never a dynamic scope or binding ID.
        bindingsByRegion = Enumerable.Range(0, function.Bindings.Count)
            .GroupBy(topology.Owner).ToDictionary(group => group.Key, group => group.ToArray());
        steps = new Step[function.Code.Count];
        var canonicalNop = new PortableTypedInstruction(PortableTypedOperation.Nop);
        for (int pc = 0; pc < steps.Length; pc++)
        {
            var ins = function.Code[pc];
            steps[pc] = ins.Operation switch
            {
                // The NOP argument is otherwise unused by this plan. Keep an
                // exact-record marker, not just the decoded operation kind.
                PortableTypedOperation.Nop => new(Kind.Nop, Argument: ins == canonicalNop ? 1 : 0),
                // Ordinary immutable public constants carry no entity identity.
                PortableTypedOperation.Push => new(Kind.Push,
                    Literal: RuntimeCellOperand.Typed(ins.LiteralType!.Primitive, ins.LiteralBits)),
                PortableTypedOperation.Stack => new(Kind.Stack, ins.Argument, ins.Opcode),
                PortableTypedOperation.Scalar => new(Kind.Scalar, Opcode: ins.Opcode),
                PortableTypedOperation.Power => new(Kind.Power),
                PortableTypedOperation.BranchFalse => new(Kind.BranchFalse, ins.Argument,
                    TakenReentry: topology.Reentry(pc, ins.Argument)),
                PortableTypedOperation.Jump when ins.CompleteBlock is null =>
                    new(Kind.Jump, ins.Argument, TakenReentry: topology.Reentry(pc, ins.Argument)),
                _ => default
            };
        }
        if (!recurrentRegions) return;

        // A region has a single linear interior. Every explicit target
        // (including generic SELECT / block completion) starts a region.
        // Changes in lexical ancestry and all non-local operations cut it.
        var targets = new bool[steps.Length];
        void Mark(int target)
        {
            if ((uint)target < (uint)targets.Length) targets[target] = true;
        }
        foreach (var instruction in function.Code)
        {
            if (instruction.Operation is PortableTypedOperation.BranchFalse or PortableTypedOperation.Jump)
                Mark(instruction.Argument);
            else if (instruction.Operation == PortableTypedOperation.Select)
                foreach (int target in instruction.Selection!.Targets) Mark(target);
        }

        regionByPc = new int[steps.Length];
        Array.Fill(regionByPc, -1);
        var list = new List<Region>();
        for (int pc = 0; pc < steps.Length;)
        {
            if (!Contains(pc)) { pc++; continue; }
            int start = pc++;
            while (pc < steps.Length && Contains(pc) && !targets[pc] &&
                steps[pc - 1].Kind is not (Kind.BranchFalse or Kind.Jump) &&
                SamePath(topology.Path(start), topology.Path(pc)))
                pc++;
            if (pc - start < 2) continue; // singleton cannot amortize planning
            int ordinal = list.Count;
            list.Add(new(start, pc));
            for (int i = start; i < pc; i++) regionByPc[i] = ordinal;
        }
        regions = list.ToArray();
    }

    private static bool SamePath(IReadOnlyList<int> left, IReadOnlyList<int> right) =>
        left.Count == right.Count && RuntimeScopePath.CommonDepth(left, right) == left.Count;

    internal bool TryGetRegion(int pc, out Region region)
    {
        if (regionByPc is not null && (uint)pc < (uint)regionByPc.Length &&
            regionByPc[pc] >= 0)
        {
            region = regions![regionByPc[pc]];
            return true;
        }
        region = default;
        return false;
    }

    // R3b: static half of the regional proof. This returns only a length,
    // never a dynamic admission receipt. The caller must bind the current
    // activation/frame/PC and obtain a fresh scheduler budget independently.
    // Keep the successor inside the same verified straight-line region:
    // a final NOP may otherwise cross a lexical or control-entry boundary.
    // The scan is bounded by the coordinator quantum on the experimental path.
    internal int GetCanonicalNopPrefix(int pc, int budget)
    {
        if (budget < 0) throw new ArgumentOutOfRangeException(nameof(budget));
        if (budget == 0 || !TryGetRegion(pc, out var region)) return 0;
        int limit = Math.Min(budget, region.End - pc - 1);
        int length = 0;
        while (length < limit &&
            steps[pc + length] is { Kind: Kind.Nop, Argument: 1 })
            length++;
        return length;
    }

    private static bool IsPublicScalarStep(Step step) =>
        step is { Kind: Kind.Nop, Argument: 1 } ||
        step.Kind == Kind.Scalar ||
        step is { Kind: Kind.Push, Literal: Operand.Value value } &&
            value.Content.Visibility == PortableEventVisibility.Public;

    // Static extent only; no claim that a dynamic scalar operation succeeds.
    // The final successor must remain within the same lexical region.
    internal int GetPublicScalarPrefix(int pc, int budget)
    {
        if (budget < 0) throw new ArgumentOutOfRangeException(nameof(budget));
        if (budget == 0 || !TryGetRegion(pc, out var region)) return 0;
        int limit = Math.Min(budget, region.End - pc - 1);
        int length = 0;
        while (length < limit && IsPublicScalarStep(steps[pc + length])) length++;
        return length;
    }

    // Bounded, session-plan-local memo. Its keys contain the exact PC,
    // and its values contain static extents only, never execution state.
    private const int RegionalExtentSlots = 32;
    private readonly record struct RegionalExtent(int Pc, int Nop, int Scalar, bool Present);
    private RegionalExtent[]? regionalExtents;
    internal (int Nop, int Scalar) GetCertifiedPrefixes(int pc, int budget)
    {
        if (budget < 0) throw new ArgumentOutOfRangeException(nameof(budget));
        if (budget == 0) return default;
        var entries = regionalExtents ??= new RegionalExtent[RegionalExtentSlots];
        ref var entry = ref entries[(int)((uint)pc % RegionalExtentSlots)];
        if (!entry.Present || entry.Pc != pc)
            entry = new(pc, GetCanonicalNopPrefix(pc, 256), GetPublicScalarPrefix(pc, 256), true);
        return (Math.Min(budget, entry.Nop), Math.Min(budget, entry.Scalar));
    }

    private static class RegionalOpcodes
    {
        internal static readonly string Nop = Convert.ToHexString(
            PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Nop).Encode());
        internal static readonly string Push = Convert.ToHexString(
            PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Push).Encode());
        internal static readonly string?[] Scalars = Enumerable.Range(0, 256)
            .Select(i => RuntimeCellOperand.IsScalar((byte)i)
                ? Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Scalar, (byte)i).Encode())
                : null).ToArray();
    }

    internal bool MatchesPublicScalarOpcode(int pc, string opcode)
    {
        var step = steps[pc];
        return IsPublicScalarStep(step) && opcode == (step.Kind switch
        {
            Kind.Nop => RegionalOpcodes.Nop,
            Kind.Push => RegionalOpcodes.Push,
            Kind.Scalar => RegionalOpcodes.Scalars[step.Opcode],
            _ => null
        });
    }

    // R6a: a bounded compiler for an exact, public integer stack prefix.
    // The accumulator follows x -> A*x+B in Z/(2^64). There is no
    // canonicalization at intermediate typed-cell arithmetic boundaries.
    // A leading binary op may consume two dynamic operands; a trailing
    // PUSH may remain on the stack at a fuel/observation cut. Neither is
    // erased from the semantic interval. No division, checked conversion,
    // branch, binding, identity or potentially trapping op is summarized.
    private readonly record struct AffineProgram(int Pc, int Count, bool Valid,
        PrimitiveType? Type, byte Leading, ulong A, ulong B,
        int Operations, bool NeedsExtraCell, Operand.Value? Trailing);
    private AffineProgram[]? affinePrograms;
    private static bool IsAffineType(PrimitiveType type) =>
        type is PrimitiveType.Int64 or PrimitiveType.UInt64;

    private AffineProgram CompileAffine(int pc, int count)
    {
        AffineProgram Reject() => new(pc, count, false, null, 0, 0, 0, 0, false, null);
        int end = pc + count, cursor = pc;
        byte leading = 0;
        ulong a = 1, b = 0;
        int operations = 0;
        bool extra = false;
        PrimitiveType? type = null;
        Operand.Value? trailing = null;
        while (cursor < end && steps[cursor] is { Kind: Kind.Nop, Argument: 1 }) cursor++;
        if (cursor < end && steps[cursor] is { Kind: Kind.Scalar, Opcode: >= 0x20 and <= 0x22 } first)
        {
            leading = first.Opcode;
            operations++;
            cursor++;
        }
        while (cursor < end)
        {
            var step = steps[cursor++];
            if (step is { Kind: Kind.Nop, Argument: 1 }) continue;
            if (step is { Kind: Kind.Scalar, Opcode: 0x25 or 0x26 or 0x27 or 0x33 })
            {
                operations++;
                switch (step.Opcode)
                {
                    case 0x25: b = unchecked(b + 1); break;
                    case 0x26: b = unchecked(b - 1); break;
                    case 0x27: a = unchecked(0UL - a); b = unchecked(0UL - b); break;
                    case 0x33: a = unchecked(0UL - a); b = ~b; break;
                }
                continue;
            }
            if (step is not { Kind: Kind.Push, Literal: Operand.Value literal } ||
                literal.Content.Visibility != PortableEventVisibility.Public ||
                !IsAffineType(literal.Content.Type))
                return Reject();
            extra = true;
            // Preserve a cut after PUSH (including following NOPs).
            while (cursor < end && steps[cursor] is { Kind: Kind.Nop, Argument: 1 }) cursor++;
            if (cursor == end)
            {
                trailing = literal;
                break;
            }
            if (steps[cursor++] is not { Kind: Kind.Scalar, Opcode: >= 0x20 and <= 0x22 } op ||
                type is not null && type != literal.Content.Type)
                return Reject();
            type = literal.Content.Type;
            ulong k = literal.Content.UnsignedBits;
            operations++;
            switch (op.Opcode)
            {
                case 0x20: b = unchecked(b + k); break;
                case 0x21: b = unchecked(b - k); break;
                case 0x22: a = unchecked(a * k); b = unchecked(b * k); break;
            }
        }
        return operations >= 2 ? new(pc, count, true, type, leading, a, b,
            operations, extra, trailing) : Reject();
    }

    // R6b: only a complete, straight-line affine body followed by its
    // own unconditional back edge. Its net stack change is exactly zero.
    // The certificate is static and never authorizes a scheduler turn.
    private readonly record struct AffineCycle(int Pc, bool Present, int Period, AffineProgram Body);
    private AffineCycle[]? affineCycles;
    private AffineCycle GetAffineCycle(int pc)
    {
        if (!TryGetRegion(pc, out var region) || region.Start != pc ||
            region.End - pc is < 3 or > 256)
            return default;
        var entries = affineCycles ??= new AffineCycle[32];
        ref var entry = ref entries[(int)((uint)pc % 32)];
        if (entry.Present && entry.Pc == pc) return entry;
        int bodyCount = region.End - pc - 1;
        var body = CompileAffine(pc, bodyCount);
        bool valid = steps[region.End - 1] is { Kind: Kind.Jump, TakenReentry: null } jump &&
            jump.Argument == pc && GetCertifiedPrefixes(pc, bodyCount).Scalar == bodyCount &&
            body.Valid && body.Leading == 0 && body.Trailing is null;
        entry = new(pc, true, valid ? bodyCount + 1 : 0, body);
        return entry;
    }

    internal int GetAffineCyclePeriod(int pc) => GetAffineCycle(pc).Period;

    private static readonly string AffineBackEdgeOpcode = Convert.ToHexString(
        PortableTypedOpcodeCatalog.Identity(PortableTypedOperation.Jump).Encode());

    internal bool MatchesAffineCycleOpcode(int pc, int offset, string opcode)
    {
        int period = GetAffineCyclePeriod(pc);
        if ((uint)offset >= (uint)period) return false;
        return offset == period - 1 ? opcode == AffineBackEdgeOpcode :
            MatchesPublicScalarOpcode(pc + offset, opcode);
    }

    // Composition by squaring in the same unchecked 64-bit ring used by
    // ScalarCellOperations. No division by A-1, including A=0 or A=1.
    internal static (ulong A, ulong B) PowerAffine(ulong a, ulong b, ulong iterations)
    {
        ulong resultA = 1, resultB = 0;
        while (iterations != 0)
        {
            if ((iterations & 1) != 0)
            {
                resultB = unchecked(a * resultB + b);
                resultA = unchecked(a * resultA);
            }
            b = unchecked(a * b + b);
            a = unchecked(a * a);
            iterations >>= 1;
        }
        return (resultA, resultB);
    }

    internal bool TryApplyAffineCycle(int pc, int period, int iterations,
        List<Operand> stack, int maxStack, out long operations)
    {
        operations = 0;
        var cycle = GetAffineCycle(pc);
        var body = cycle.Body;
        if (period == 0 || cycle.Period != period || iterations < 1 ||
            stack.Count == 0 || stack.Count > maxStack ||
            stack[^1] is not Operand.Value input ||
            input.Content.Visibility != PortableEventVisibility.Public ||
            !IsAffineType(input.Content.Type) ||
            body.Type is PrimitiveType expected && expected != input.Content.Type ||
            body.NeedsExtraCell && stack.Count >= maxStack)
            return false;
        var (a, b) = PowerAffine(body.A, body.B, (ulong)iterations);
        stack[^1] = RuntimeCellOperand.MaterializeArithmeticScalar(
            new(input.Content.Type, unchecked((long)(a * input.Content.UnsignedBits + b))),
            publicBooleanMemo, publicSmallIntegerMemo);
        operations = (long)body.Operations * iterations;
        return true;
    }

    // R6c research compiler: symbolic execution over exactly two live
    // integer cells. An untouched deeper prefix is never addressed.
    // The verified region must be closed and return to the same stack shape.
    // Static evidence only: dynamic admission is owned by the coordinator.
    internal bool TryCompileAffinePairCycle(int pc, out PortableAffinePair.Cycle cycle)
    {
        cycle = default;
        if (!TryGetRegion(pc, out var region) || region.Start != pc ||
            region.End - pc is < 3 or > 256 ||
            steps[region.End - 1] is not { Kind: Kind.Jump, TakenReentry: null } jump ||
            jump.Argument != pc)
            return false;
        var forms = new List<PortableAffinePair.Form> { new(1, 0, 0), new(0, 1, 0) };
        int peak = 2, arithmetic = 0;
        PrimitiveType? type = null;
        for (int site = pc; site < region.End - 1; ++site)
        {
            var step = steps[site];
            switch (step.Kind)
            {
                case Kind.Nop when step.Argument == 1:
                    break;
                case Kind.Push when step.Literal is Operand.Value literal &&
                    literal.Content.Visibility == PortableEventVisibility.Public &&
                    IsAffineType(literal.Content.Type):
                    if (type is not null && type != literal.Content.Type) return false;
                    type = literal.Content.Type;
                    forms.Add(new(0, 0, literal.Content.UnsignedBits));
                    break;
                case Kind.Stack:
                    // Exact subset of CoreInstruction stack movements.
                    // Bounds are relative to the two-cell suffix, not the
                    // entire frame; no access below that suffix is admitted.
                    switch (step.Opcode)
                    {
                        case 0x12 when forms.Count >= 1:
                            forms.RemoveAt(forms.Count - 1); break;
                        case 0x13 when forms.Count >= 1:
                            forms.Add(forms[^1]); break;
                        case 0x14 when forms.Count >= 2:
                            (forms[^2], forms[^1]) = (forms[^1], forms[^2]); break;
                        case 0x16 when forms.Count >= 2:
                            forms.Add(forms[^2]); break;
                        case 0x17 when forms.Count >= 2:
                            forms.RemoveAt(forms.Count - 2); break;
                        default: return false;
                    }
                    break;
                case Kind.Scalar when step.Opcode is 0x25 or 0x26 or 0x27 or 0x33:
                    if (forms.Count < 1) return false;
                    var value = forms[^1];
                    forms[^1] = step.Opcode switch
                    {
                        0x25 => value.Add(new(0, 0, 1)),
                        0x26 => value.Add(new(0, 0, ulong.MaxValue)),
                        0x27 => value.Scale(ulong.MaxValue),
                        _ => value.Scale(ulong.MaxValue).Add(new(0, 0, ulong.MaxValue))
                    };
                    arithmetic++;
                    break;
                case Kind.Scalar when step.Opcode is >= 0x20 and <= 0x22:
                    if (forms.Count < 2) return false;
                    var left = forms[^2];
                    var right = forms[^1];
                    PortableAffinePair.Form result;
                    if (step.Opcode == 0x20) result = left.Add(right);
                    else if (step.Opcode == 0x21) result = left.Subtract(right);
                    else if (!left.TryMultiply(right, out result)) return false;
                    forms.RemoveAt(forms.Count - 1);
                    forms[^1] = result;
                    arithmetic++;
                    break;
                default: return false;
            }
            peak = Math.Max(peak, forms.Count);
        }
        if (forms.Count != 2 || arithmetic == 0) return false;
        cycle = new(region.End - pc, peak, arithmetic, type, new(forms[0], forms[1]));
        return true;
    }

    private readonly record struct AffinePairMemo(int Pc, bool Present, PortableAffinePair.Cycle Cycle);
    private AffinePairMemo[]? affinePairs;

    private PortableAffinePair.Cycle GetAffinePairCycle(int pc)
    {
        if (!TryGetRegion(pc, out var region) || region.Start != pc) return default;
        var entries = affinePairs ??= new AffinePairMemo[32];
        ref var entry = ref entries[(int)((uint)pc % 32)];
        if (!entry.Present || entry.Pc != pc)
        {
            _ = TryCompileAffinePairCycle(pc, out var cycle);
            entry = new(pc, true, cycle);
        }
        return entry.Cycle;
    }

    internal int GetAffinePairCyclePeriod(int pc) => GetAffinePairCycle(pc).Period;

    internal bool MatchesAffinePairCycleOpcode(int pc, int offset, string opcode)
    {
        int period = GetAffinePairCyclePeriod(pc);
        if ((uint)offset >= (uint)period) return false;
        if (offset == period - 1) return opcode == AffineBackEdgeOpcode;
        var step = steps[pc + offset];
        return step.Kind == Kind.Stack
            ? opcode == Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(
                PortableTypedOperation.Stack, step.Opcode).Encode())
            : MatchesPublicScalarOpcode(pc + offset, opcode);
    }

    // Dynamic application is a generation-guarded private-stack primitive.
    // Prove both cells' exact primitive type/visibility and peak stack
    // consumption before modifying either. No scheduler state is cached.
    internal bool TryApplyAffinePairCycle(int pc, int iterations, List<Operand> stack,
        int maxStack, out long operations)
    {
        operations = 0;
        var cycle = GetAffinePairCycle(pc);
        if (iterations < 1 || stack.Count < 2 || stack.Count > maxStack ||
            cycle.Period == 0 ||
            cycle.PeakCells - 2 > maxStack - stack.Count ||
            stack[^2] is not Operand.Value x || stack[^1] is not Operand.Value y ||
            x.Content.Visibility != PortableEventVisibility.Public ||
            y.Content.Visibility != PortableEventVisibility.Public ||
            x.Content.Type != y.Content.Type || !IsAffineType(x.Content.Type) ||
            cycle.Type is PrimitiveType type && type != x.Content.Type)
            return false;
        var result = cycle.Transform.Power((ulong)iterations).Apply(
            x.Content.UnsignedBits, y.Content.UnsignedBits);
        var first = RuntimeCellOperand.MaterializeArithmeticScalar(
            new(x.Content.Type, unchecked((long)result.X)), publicBooleanMemo, publicSmallIntegerMemo);
        var second = RuntimeCellOperand.MaterializeArithmeticScalar(
            new(y.Content.Type, unchecked((long)result.Y)), publicBooleanMemo, publicSmallIntegerMemo);
        stack[^2] = first;
        stack[^1] = second;
        operations = (long)cycle.ArithmeticOperations * iterations;
        return true;
    }

    // Native lowering consumes the same certified static recurrence as
    // the managed executor. The result is a pure arithmetic kernel, not
    // a receipt: the owner must still validate live cells, stack capacity,
    // the exact cycle extent and the observation boundary before use.
    internal bool TryLowerAffineX64Cycle(int pc, int iterations, bool pair,
        out PortableAffineX64Kernel kernel)
    {
        kernel = default;
        if (iterations < 1) return false;
        if (pair)
        {
            var cycle = GetAffinePairCycle(pc);
            if (cycle.Period == 0) return false;
            kernel = new(cycle.Period, iterations, 2, cycle.PeakCells,
                cycle.Type, cycle.Transform.Power((ulong)iterations));
            return true;
        }
        var scalar = GetAffineCycle(pc);
        if (scalar.Period == 0) return false;
        var body = scalar.Body;
        var (a, b) = PowerAffine(body.A, body.B, (ulong)iterations);
        kernel = new(scalar.Period, iterations, 1, body.NeedsExtraCell ? 2 : 1,
            body.Type, new(new(a, 0, b), new(0, 1, 0)));
        return true;
    }

    // Only private scratch may be supplied. A failed dynamic guard does
    // not modify it; the ordinary regional evaluator remains available.
    internal bool TryApplyAffineInterval(int pc, int count, List<Operand> stack,
        int maxStack, out int operations)
    {
        operations = 0;
        if (count is < 2 or > 256 || GetCertifiedPrefixes(pc, count).Scalar != count)
            return false;
        var entries = affinePrograms ??= new AffineProgram[32];
        int slot = (int)(unchecked((uint)pc * 2654435761U ^ (uint)count) % 32);
        ref var program = ref entries[slot];
        if (program.Count == 0 || program.Pc != pc || program.Count != count)
            program = CompileAffine(pc, count);
        if (!program.Valid || stack.Count > maxStack) return false;
        int inputs = program.Leading == 0 ? 1 : 2;
        if (stack.Count < inputs || stack[stack.Count - inputs] is not Operand.Value input ||
            input.Content.Visibility != PortableEventVisibility.Public || !IsAffineType(input.Content.Type) ||
            program.Type is PrimitiveType expected && expected != input.Content.Type)
            return false;
        int afterLeading = stack.Count - inputs + 1;
        if (program.NeedsExtraCell && afterLeading >= maxStack) return false;
        ulong bits = input.Content.UnsignedBits;
        if (program.Leading != 0)
        {
            if (stack[^1] is not Operand.Value right || right.Content.Type != input.Content.Type ||
                right.Content.Visibility != PortableEventVisibility.Public ||
                !ScalarCellOperations.TryBinary(program.Leading, bits, right.Content.UnsignedBits, out bits))
                return false;
        }
        var result = RuntimeCellOperand.MaterializeArithmeticScalar(
            new(input.Content.Type, unchecked((long)(program.A * bits + program.B))),
            publicBooleanMemo, publicSmallIntegerMemo);
        if (inputs == 2) stack.RemoveAt(stack.Count - 1);
        stack[^1] = result;
        if (program.Trailing is not null) stack.Add(program.Trailing);
        operations = program.Operations;
        return true;
    }

    // Work only on the adapter's generation-guarded private stack. A failed
    // guard discards the entire proposal; an ordinary turn then establishes
    // the precise first fault and its individual publication boundary.
    internal bool TryApplyPublicScalarInterval(int pc, int count, List<Operand> stack, int maxStack, bool certified = false)
    {
        if (count < 2 || (certified ? GetCertifiedPrefixes(pc, count).Scalar : GetPublicScalarPrefix(pc, count)) != count || stack.Count > maxStack)
            return false;
        for (int i = 0; i < count; ++i)
        {
            int site = pc + i;
            var step = steps[site];
            if (step.Kind == Kind.Nop) continue;
            if (step.Kind == Kind.Scalar)
            {
                int arity = RuntimeCellOperand.IsUnary(step.Opcode) ? 1 : 2;
                if (stack.Count < arity) return false;
                for (int j = 0; j < arity; j++)
                    if (stack[stack.Count - 1 - j] is not Operand.Value value ||
                        value.Content.Visibility != PortableEventVisibility.Public)
                        return false;
            }
            if (!TryPrepareSuffix(site, stack, maxStack, out int next, out int? reentry,
                out int remove, out var append) || next != site + 1 || reentry is not null)
                return false;
            if (append is not Operand.Value result || result.Content.Visibility != PortableEventVisibility.Public)
                return false;
            if (remove != 0) stack.RemoveRange(stack.Count - remove, remove);
            stack.Add(append);
        }
        return true;
    }

    internal bool Contains(int pc) => steps[pc].Kind != Kind.Generic;

    internal ReadOnlySpan<int> Bindings(int region) =>
        bindingsByRegion.TryGetValue(region, out var indices) ? indices : ReadOnlySpan<int>.Empty;

    // Only NOP and non-BLOCK-completing JUMP are stack invariant.
    // The predecoded lexical reentry is still applied by serial commit.
    internal bool TryUnchangedStack(int pc, out int next, out int? reentry)
    {
        var step = steps[pc];
        reentry = null;
        next = pc + 1;
        if (step.Kind == Kind.Nop) return true;
        if (step.Kind != Kind.Jump) return false;
        next = step.Argument;
        reentry = step.TakenReentry;
        return true;
    }

    // Exact one-instruction suffix plans. No speculative state is
    // published here, and all complex or unsupported stack shapes fall
    // back to the original workspace evaluator.
    internal bool TryPrepareSuffix(int pc, IReadOnlyList<Operand> stack, int maxStack,
        out int next, out int? reentry, out int remove, out Operand? append,
        bool extended = false)
    {
        var step = steps[pc];
        next = pc + 1;
        reentry = null;
        remove = 0;
        append = null;
        switch (step.Kind)
        {
            case Kind.Push:
                append = step.Literal!;
                break;
            case Kind.Stack when step.Opcode == 0x12 && stack.Count >= 1:
                remove = 1;
                break;
            // Preserve CoreInstruction's underflow/limit error contract
            // by falling back on a failed guard rather than translating it.
            case Kind.Stack when extended && step.Opcode == 0x13 &&
                stack.Count >= 1 && stack.Count < maxStack:
                append = stack[^1];
                break;
            case Kind.Stack when extended && step.Opcode == 0x16 &&
                stack.Count >= 2 && stack.Count < maxStack:
                append = stack[^2];
                break;
            case Kind.Stack when extended && step.Opcode == 0x1D &&
                (uint)step.Argument < (uint)stack.Count && stack.Count < maxStack:
                append = stack[stack.Count - 1 - step.Argument];
                break;
            case Kind.Stack when extended && step.Opcode == 0x17 && stack.Count >= 2:
                remove = 2;
                append = stack[^1];
                break;
            case Kind.Power when extended && stack.Count >= 2:
                remove = 2;
                var leftPower = stack[^2];
                append = RuntimeCellOperand.Power(leftPower, stack[^1],
                    RuntimeCellOperand.Scalar(leftPower).Type);
                break;
            case Kind.Scalar:
            {
                bool unary = RuntimeCellOperand.IsUnary(step.Opcode);
                remove = unary ? 1 : 2;
                if (stack.Count < remove) return false;
                var right = RuntimeCellOperand.Scalar(stack[^1]);
                var left = unary ? right : RuntimeCellOperand.Scalar(stack[^2]);
                var type = RuntimeOperandTypes.ScalarResult(step.Opcode, left.Type, right.Type);
                RuntimeCellValue result;
                if (unary) result = RuntimeCellOperand.UnaryValue(step.Opcode, right, type);
                else if (!RuntimeCellOperand.TryBinaryValue(step.Opcode, left, right, type, out result))
                    throw new InvalidDataException("Typed reference scalar trap.");
                append = RuntimeCellOperand.MaterializeArithmeticScalar(result,
                    !unary && publicBooleanMemo, publicSmallIntegerMemo);
                break;
            }
            case Kind.BranchFalse when stack.Count >= 1:
                remove = 1;
                if (RuntimeCellOperand.Bits(stack[^1]) == 0)
                {
                    next = step.Argument;
                    reentry = step.TakenReentry;
                }
                break;
            default:
                return false;
        }
        if (stack.Count - remove + (append is null ? 0 : 1) > maxStack)
            throw new InvalidDataException("Typed temporal stack limit.");
        return true;
    }

    // Compute a public result without creating an operand wrapper or
    // modifying the live inline backing. Nonpublic cells use the existing
    // reference-producing route, preserving its confidentiality contract.
    internal bool TryPrepareInlineScalar(int pc, ManagedInlineOperandStack stack, int maxStack,
        out int remove, out RuntimeCellValue result)
    {
        var step = steps[pc];
        remove = 0;
        result = default;
        if (step.Kind is not (Kind.Scalar or Kind.Power)) return false;
        bool unary = step.Kind == Kind.Scalar && RuntimeCellOperand.IsUnary(step.Opcode);
        remove = unary ? 1 : 2;
        if (stack.Count < remove) return false;
        var right = stack.ReadScalar(stack.Count - 1);
        var left = unary ? right : stack.ReadScalar(stack.Count - 2);
        if (left.Visibility != PortableEventVisibility.Public ||
            right.Visibility != PortableEventVisibility.Public) return false;
        if (step.Kind == Kind.Power)
            result = RuntimeCellOperand.PowerValue(left, right, left.Type);
        else
        {
            var type = RuntimeOperandTypes.ScalarResult(step.Opcode, left.Type, right.Type);
            if (unary) result = RuntimeCellOperand.UnaryValue(step.Opcode, right, type);
            else if (!RuntimeCellOperand.TryBinaryValue(step.Opcode, left, right, type, out result))
                throw new InvalidDataException("Typed reference scalar trap.");
        }
        if (stack.Count - remove + 1 > maxStack)
            throw new InvalidDataException("Typed temporal stack limit.");
        return true;
    }

    // Movement receipts reference positions, never materialized wrappers.
    // A zero copy count denotes NIP (remove the second cell from the top).
    internal bool TryPrepareInlineMovement(int pc, int stackCount, int maxStack, out int depth, out int count)
    {
        var step = steps[pc];
        (depth, count) = step.Kind == Kind.Stack ? step.Opcode switch
        {
            0x13 => (1, 1),
            0x16 => (2, 1),
            0x19 => (2, 2),
            0x1C => (4, 2),
            0x17 => (2, 0),
            0x1D when (uint)step.Argument < (uint)stackCount => (step.Argument + 1, 1),
            _ => (0, 0)
        } : (0, 0);
        return depth != 0 && stackCount >= depth &&
            stackCount - (count == 0 ? 1 : 0) + count <= maxStack;
    }

    internal bool TryPrepareInlineBranch(int pc, ManagedInlineOperandStack stack, int maxStack,
        out int next, out int? reentry)
    {
        var step = steps[pc];
        next = pc + 1;
        reentry = null;
        if (step.Kind != Kind.BranchFalse || stack.Count == 0) return false;
        if (stack.ReadScalar(stack.Count - 1).UnsignedBits == 0)
        {
            next = step.Argument;
            reentry = step.TakenReentry;
        }
        if (stack.Count - 1 > maxStack)
            throw new InvalidDataException("Typed temporal stack limit.");
        return true;
    }

    internal bool TryPrepareRotation(int pc, int stackCount, int maxStack, out int depth, out int count)
    {
        var step = steps[pc];
        (depth, count) = step.Kind == Kind.Stack ? step.Opcode switch
        {
            0x14 => (2, 1),
            0x15 => (3, 1),
            0x1A => (4, 2),
            0x1B => (6, 2),
            0x1E when step.Argument is >= 1 and <= 5 => (step.Argument + 1, 1),
            _ => (0, 0)
        } : (0, 0);
        // Keep invalid extent and limit behavior in the general evaluator.
        return depth != 0 && stackCount >= depth && stackCount <= maxStack;
    }

    internal bool TryPrepareIndexedEdit(int pc, int stackCount, int maxStack, out int depth, out bool move)
    {
        var step = steps[pc];
        depth = 0;
        move = false;
        if (step.Kind != Kind.Stack || (uint)step.Argument >= (uint)stackCount)
            return false;
        if (step.Opcode == 0x18 && stackCount - 1 <= maxStack)
        {
            depth = step.Argument + 1;
            return true;
        }
        if (step.Opcode == 0x1E && (step.Argument == 0 || step.Argument >= 6) &&
            stackCount <= maxStack)
        {
            depth = step.Argument + 1;
            move = true;
            return true;
        }
        return false;
    }

    internal int Apply(int pc, IList<Operand> stack, int maxStack, out int? reenter)
    {
        var step = steps[pc];
        reenter = null; // fallthrough cannot reenter an iteration
        switch (step.Kind)
        {
            case Kind.Nop: break;
            case Kind.Push: stack.Add(step.Literal!); break;
            case Kind.Stack:
                new CoreInstruction(CoreInstructionKind.Stack, step.Argument, step.Opcode).Apply(stack, 0, maxStack);
                break;
            case Kind.Scalar:
            {
                var right = RuntimeCellOperand.Scalar(stack[^1]);
                var left = RuntimeCellOperand.IsUnary(step.Opcode) ? right : RuntimeCellOperand.Scalar(stack[^2]);
                var type = RuntimeOperandTypes.ScalarResult(step.Opcode, left.Type, right.Type);
                if (!RuntimeCellOperand.TryApplyScalar(stack, step.Opcode, type, publicBooleanMemo))
                    throw new InvalidDataException("Typed reference scalar trap.");
                break;
            }
            case Kind.Power:
            {
                var right = CoreInstruction.Pop(stack);
                var left = CoreInstruction.Pop(stack);
                stack.Add(RuntimeCellOperand.Power(left, right, RuntimeCellOperand.Scalar(left).Type));
                break;
            }
            case Kind.BranchFalse:
                if (RuntimeCellOperand.Bits(CoreInstruction.Pop(stack)) != 0) break;
                reenter = step.TakenReentry;
                return step.Argument;
            case Kind.Jump:
                reenter = step.TakenReentry;
                return step.Argument;
            default: throw new InvalidOperationException("Instruction is not in the specialized region.");
        }
        return pc + 1;
    }
}

 // Session/activation-local bounded heat cache. Evictions only discard
 // optimization opportunities; identities and execution never depend on heat.
internal sealed class PortableTypedRegionHeat
{
    private const int Capacity = 16;
    private readonly (int Start, byte Visits)[] slots = new (int, byte)[Capacity];

    private static int Slot(int start) => (int)((uint)start % Capacity);

    internal bool Observe(int start)
    {
        ref var slot = ref slots[Slot(start)];
        if (slot.Visits == 0 || slot.Start != start) slot = (start, 1);
        else if (slot.Visits < 2) slot.Visits++;
        return slot.Visits == 2;
    }

    internal bool IsHot(int start)
    {
        var slot = slots[Slot(start)];
        return slot.Start == start && slot.Visits == 2;
    }
}


// A candidate describes exactly one completed, contiguous local visit.
// It is not a proof of future independence or a scheduling authority.
// Value storage is owned by a single execution context; no graph walk.
internal struct PortableCausalRegionObservation
{
    private PortableActivationId activation;
    private PortableTypedRegionPlan.Region region;
    private int nextPc;
    private ulong lastSequence;
    private bool active;

    internal void Reset() => this = default;

    internal bool Observe(PortableActivationId owner, PortableTypedRegionPlan.Region candidate,
        int pc, PortableRuntimeEventId occurrence, PortableCausalContinuation evidence)
    {
        if (evidence != PortableCausalContinuation.StableLocalBase ||
            occurrence.Context != owner.Context || occurrence.Sequence == 0 ||
            !candidate.HasInterior || !candidate.Contains(pc))
        {
            Reset();
            return false;
        }
        if (pc == candidate.Start)
        {
            activation = owner;
            region = candidate;
            active = true;
        }
        else if (!active || activation != owner || region != candidate || pc != nextPc ||
            lastSequence == ulong.MaxValue || occurrence.Sequence != lastSequence + 1)
        {
            Reset();
            return false;
        }
        nextPc = pc + 1;
        lastSequence = occurrence.Sequence;
        if (nextPc != candidate.End) return false;
        Reset();
        return true;
    }
}

// Bounded, exact static-region history, shared only within an admitted
// plan. Entries contain no session, occurrence, counter, or authority.
// The marker is a hint to warm immutable site metadata, not to skip a
// causal check. Collisions discard hints rather than alias regions.
internal sealed class PortableCausalRegionHistory
{
    private const int Capacity = 16;
    private readonly PortableTypedRegionPlan.Region[] entries = new PortableTypedRegionPlan.Region[Capacity];
    private static int Slot(PortableTypedRegionPlan.Region region) => (int)((uint)region.Start % Capacity);

    internal bool Contains(PortableTypedRegionPlan.Region region) =>
        region.HasInterior && entries[Slot(region)] == region;

    internal void Record(PortableTypedRegionPlan.Region region)
    {
        if (!region.HasInterior) throw new ArgumentOutOfRangeException(nameof(region));
        entries[Slot(region)] = region;
    }
}
