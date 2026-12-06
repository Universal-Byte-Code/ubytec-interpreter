using System.Diagnostics;

namespace Ubytec.Language.Portable;

// Opt-in, calling-thread diagnostic only. Never records event payloads,
// changes execution order or participates in semantic decisions. Nested
// phase measurements are inclusive; do not sum overlapping phases.
internal sealed class PortableExecutionPhaseProfile : IDisposable
{
    internal enum Phase
    {
        Session, Round, Frontier, Prepare, Order, Validate, Commit,
        Publish, Capture, CaptureTrace, ResultProjection,
        TurnPlanning, WorkspaceOpen, WorkspaceCommit, OpcodeEvaluation, ApplyState,
        BindingLookup, EntityAuthority, NominalAuthority, LexicalScope, ActivationEnter,
        MediumResolution, PipeCommit, PublicationCausality, PublicationProjection,
        PublicationEncryption, PublicationStorage, VectorTick, VectorJoin, VectorCompare,
        BoundaryTick, BoundaryJoin, BoundaryCompare
    }

    [ThreadStatic] private static PortableExecutionPhaseProfile? current;
    private readonly long[] calls = new long[System.Enum.GetValues<Phase>().Length];
    private readonly long[] ticks = new long[System.Enum.GetValues<Phase>().Length];
    private readonly long[] bytes = new long[System.Enum.GetValues<Phase>().Length];
    private bool disposed;

    internal PortableExecutionPhaseProfile()
    {
        if (current is not null) throw new InvalidOperationException("Nested phase profile.");
        current = this;
    }

    internal static Measurement Enter(Phase phase) => new(current, phase);

    internal readonly struct Measurement : IDisposable
    {
        private readonly PortableExecutionPhaseProfile? owner;
        private readonly int phase;
        private readonly long start, allocated;

        internal Measurement(PortableExecutionPhaseProfile? owner, Phase phase)
        {
            this.owner = owner;
            this.phase = (int)phase;
            start = owner is null ? 0 : Stopwatch.GetTimestamp();
            allocated = owner is null ? 0 : GC.GetAllocatedBytesForCurrentThread();
        }

        public void Dispose()
        {
            if (owner is null) return;
            long delta = GC.GetAllocatedBytesForCurrentThread() - allocated;
            long elapsed = Stopwatch.GetTimestamp() - start;
            owner.calls[phase]++;
            owner.ticks[phase] += elapsed;
            owner.bytes[phase] += delta;
        }
    }

    internal IEnumerable<(Phase Name, long Calls, long Ticks, long Bytes)> Rows()
    {
        foreach (Phase phase in System.Enum.GetValues<Phase>())
            yield return (phase, calls[(int)phase], ticks[(int)phase], bytes[(int)phase]);
    }

    public void Dispose()
    {
        if (disposed) return;
        if (!ReferenceEquals(current, this))
            throw new InvalidOperationException("Profile must close on its owning thread.");
        current = null;
        disposed = true;
    }
}
