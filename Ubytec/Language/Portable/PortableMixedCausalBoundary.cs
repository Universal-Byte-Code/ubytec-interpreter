namespace Ubytec.Language.Portable;

// Exact max overlay of a persistent radix and a bounded symbolic surface.
// Overflow need not expand retained lattices. Experimental, not a wire format.
internal readonly struct PortableMixedCausalBoundary
{
    private readonly PortableCausalBoundary radix;
    private readonly PortableCompositeCausalBoundary symbolic;

    private PortableMixedCausalBoundary(PortableCausalBoundary radix, PortableCompositeCausalBoundary symbolic)
    {
        this.radix = radix;
        this.symbolic = symbolic;
    }

    internal static PortableMixedCausalBoundary Empty(Guid session) =>
        new(PortableCausalBoundary.Empty(session), PortableCompositeCausalBoundary.Empty(session));

    internal int SymbolicComponents => symbolic.Single is { } single && single.Runs.Length == 0
        ? 0 : symbolic.ComponentCount;
    internal long RadixRegions => radix.RegionCount;
    internal ulong Counter(ulong dimension) => Math.Max(radix.Counter(dimension), symbolic.Counter(dimension));

    internal PortableMixedCausalBoundary JoinRadix(PortableCausalBoundary incoming) =>
        new(radix.Join(incoming), symbolic);

    internal PortableMixedCausalBoundary? TryRetain(PortableSymbolicCausalBoundary incoming)
    {
        if (incoming.Session != radix.Session) throw new InvalidOperationException("Incompatible causal sessions.");
        return symbolic.TryJoin(new PortableCompositeCausalBoundary(incoming)) is { } next
            ? new PortableMixedCausalBoundary(radix, next) : null;
    }

    // Initial heuristic only. Bound sparse expansion; a failed admission
    // leaves the original state unchanged and never silently drops history.
    internal PortableMixedCausalBoundary? TryJoin(PortableSymbolicCausalBoundary incoming)
    {
        if (incoming.Session != radix.Session) throw new InvalidOperationException("Incompatible causal sessions.");
        if (incoming.Stride == 1 && incoming.Runs.Length >= 8)
            return new PortableMixedCausalBoundary(incoming.JoinIntoRadix(radix), symbolic);
        if (TryRetain(incoming) is { } retained) return retained;
        if (incoming.Stride != 1)
        {
            UInt128 lanes = 0;
            foreach (var run in incoming.Runs)
            {
                lanes += run.End - run.Start;
                if (lanes > 65536) return null;
            }
        }
        return new PortableMixedCausalBoundary(incoming.JoinIntoRadix(radix), symbolic);
    }

    internal PortableMixedCausalBoundary Tick(ulong dimension)
    {
        ulong value = checked(Counter(dimension) + 1);
        return new PortableMixedCausalBoundary(radix.JoinSymbolic(1, 0,
            [new(dimension, (UInt128)dimension + 1, value)]), symbolic);
    }

    internal PortableCausalBoundary ToRadix() => radix.Join(symbolic.ToRadix());
}
