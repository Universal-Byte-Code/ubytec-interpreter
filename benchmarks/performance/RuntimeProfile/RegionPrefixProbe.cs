using System.Diagnostics;
using Ubytec.Language.Portable;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Op = Ubytec.Language.Portable.PortableTypedOperation;

// Differential research probe for the exact public LongLoop fixture. Outside
// the measured publication kernel the reference owns admission and lifecycle.
internal static class RegionPrefixProbe
{
    private const int Period = 97;

    private readonly record struct Segment(PortableRuntimeContextId Context, ulong CommitOrigin,
        ulong Sequence, ulong Clock, ulong Round, PortableTypedEventData[] Sites, int Count, int StartPc = 0)
    {
        // The caller supplies the first external boundary relative to this
        // position. No progress can cross a fuel, capacity or observation cut.
        internal Segment Commit(int remainingFuel, int capacity, int beforeObservation)
        {
            int length = Math.Min(remainingFuel, Math.Min(capacity, beforeObservation));
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            if (length > 0)
            {
                ulong last = (uint)(length - 1);
                _ = checked(Sequence + last);
                _ = checked(Clock + last);
                _ = checked(CommitOrigin + last);
                _ = checked(Round + last);
            }
            return this with { Count = length };
        }

        internal int PcAt(int offset) => (int)(((long)StartPc + offset) % Sites.Length);

        internal Coordinates At(int index)
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            ulong i = (uint)index;
            return new(Sequence + i, CommitOrigin + i, Clock + i, Round + i, PcAt(index));
        }

        internal PortablePublishedEvent Read(int index)
        {
            var row = At(index);
            var id = new PortableRuntimeEventId(Context, row.Sequence);
            var site = Sites[row.Site];
            var effect = new PortableTemporalEffect(id, PortableTemporalEffectKind.TypedInstruction,
                row.Round, (ulong)site.Instruction!.InstructionOrdinal, Array.Empty<PortableRuntimeEventId>(),
                site.Activation.ActivationOrdinal, Typed: site);
            return new(row.Commit, row.Clock, id, null, null, null, null,
                effect, PortableEventDomain.Semantic);
        }
    }

    internal static void Run()
    {
        var type = new PortableEntityTypeEntry(PrimitiveType.UInt64, TypeModifiers.None, 0);
        var code = Enumerable.Repeat(new PortableTypedInstruction(Op.Nop), Period - 1)
            .Append(new PortableTypedInstruction(Op.Jump, 0)).ToArray();
        PortableTypedFunction[] functions = [new([], 0, type, code)];
        foreach (int fuel in new[] { 1, 2, 95, 96, 97, 98, 193, 194, 195, 32768 })
        {
            var result = PortableTypedTemporal.Run(functions, [0], fuel: fuel, specializeRegions: false,
                causalMode: PortableLiveCausalMode.Verify);
            using var snapshot = result.Snapshot;
            var events = result.Events;
            int first = 0;
            while (first < events.Count && events[first].Effect?.Kind != PortableTemporalEffectKind.TypedInstruction) first++;
            if (first == events.Count || result.Results[0].Fault?.Message != "Typed temporal fuel exhausted." || result.Results[0].RemainingFuel != 0)
                throw new InvalidDataException("Missing prefix or expected fuel fault.");
            var start = events[first];
            var activation = start.Effect!.Typed!.Activation;
            var sites = Certify(code, activation);
            var origin = new Segment(start.Id.Context, start.CommitSequence, start.Id.Sequence,
                start.LogicalTime, start.Effect.Round, sites, 0);
            var segment = origin.Commit(fuel, int.MaxValue, int.MaxValue);
            // Every possible observed interior cut is also an independent restart.
            int cut = fuel / 2;
            var left = origin.Commit(fuel, int.MaxValue, cut);
            var rightOrigin = origin with { CommitOrigin = origin.CommitOrigin + (uint)cut,
                Clock = origin.Clock + (uint)cut, Sequence = origin.Sequence + (uint)cut,
                Round = origin.Round + (uint)cut, StartPc = left.PcAt(cut) };
            var right = rightOrigin.Commit(fuel, fuel - cut, int.MaxValue);
            if (left.Count + right.Count != fuel || origin.Commit(fuel, 0, fuel).Count != 0)
                throw new InvalidDataException("Cut lost its prefix.");
            for (int i = 0; i < fuel; i++)
            {
                var actual = segment.Read(i);
                var reference = events[first + i];
                var resumed = i < cut ? left.Read(i) : right.Read(i - cut);
                if (resumed != actual || actual != reference || actual.Id != reference.Id || PortableSnapshotTrace.Format(actual) != PortableSnapshotTrace.Format(reference))
                    throw new InvalidDataException($"Prefix differs at fuel {fuel}, offset {i}.");
            }
            if (events.Skip(first + fuel).Any(e => e.Effect?.Kind == PortableTemporalEffectKind.TypedInstruction))
                throw new InvalidDataException("Extra primary event.");
            foreach (int outside in new[] { -1, fuel })
            {
                try { segment.Read(outside); throw new InvalidDataException("Invalid offset accepted."); }
                catch (ArgumentOutOfRangeException) { }
            }
            Console.WriteLine($"verified,{fuel},{first},{events.Count - first - fuel},{sites.Length}");
            if (fuel == 32768)
            {
                var invalidCode = code.ToArray();
                invalidCode[0] = new(Op.Call, 0);
                try { Certify(invalidCode, activation); throw new Exception("Accepted a call."); }
                catch (InvalidDataException) { }
                try { (origin with { Sequence = ulong.MaxValue }).Commit(2, 2, 2); throw new Exception("Accepted overflow."); }
                catch (OverflowException) { }
                Benchmark(segment);
            }
        }
    }

    private static PortableTypedEventData[] Certify(PortableTypedInstruction[] code, PortableTypedActivationSite activation)
    {
        if (code.Length < 2 || code[^1] != new PortableTypedInstruction(Op.Jump, 0) ||
            code[..^1].Any(i => i != new PortableTypedInstruction(Op.Nop)))
            throw new InvalidDataException("Region requires a closed NOP cycle.");
        return code.Select((ins, pc) => new PortableTypedEventData(activation,
            new PortableTypedInstructionSite(activation, pc,
                Convert.ToHexString(PortableTypedOpcodeCatalog.Identity(ins.Operation, ins.Opcode).Encode())))).ToArray();
    }

    // Both treatments publish a fresh prefix into reserved storage. The
    // consumer reads the same unpredictable ordinal after publication.
    private readonly record struct Coordinates(ulong Sequence, ulong Commit, ulong Clock, ulong Round, int Site);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Fill(Coordinates[] rows, Segment source, int count)
    {
        for (int i = 0; i < count; i++)
            rows[i] = new(checked(source.Sequence + (uint)i), checked(source.CommitOrigin + (uint)i),
                checked(source.Clock + (uint)i), checked(source.Round + (uint)i), i % Period);
    }

    private static void Benchmark(Segment source)
    {
        var rows = new Coordinates[source.Count];
        var random = new Random(55);
        var sizes = Enumerable.Range(0, 256).Select(_ => random.Next(1, source.Count + 1)).ToArray();
        var offsets = sizes.Select(n => random.Next(n)).ToArray();
        Console.WriteLine("variant,block,elapsed_ns,allocated_bytes,checksum");
        for (int block = -4; block < 24; block++)
        {
            ulong? expected = null;
            for (int order = 0; order < 2; order++)
            {
                bool eager = ((block + order) & 1) == 0;
                ulong checksum = 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int r = 0; r < sizes.Length; r++)
                {
                    int i = offsets[r];
                    Coordinates row;
                    if (eager)
                    {
                        Fill(rows, source, sizes[r]);
                        row = rows[i];
                    }
                    else
                    {
                        var prefix = source.Commit(sizes[r], source.Count, int.MaxValue);
                        row = prefix.At(i);
                    }
                    checksum += row.Sequence + row.Commit + row.Clock + row.Round + (uint)row.Site;
                }
                var elapsed = Stopwatch.GetElapsedTime(start);
                bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
                if (expected is not null && checksum != expected) throw new InvalidDataException("Checksum differs.");
                expected = checksum;
                if (block >= 0) Console.WriteLine($"{(eager ? "rows" : "segment")},{block},{elapsed.TotalNanoseconds:F0},{bytes},{checksum}");
            }
        }
    }
}
