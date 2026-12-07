using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

internal enum NativeMediumJournalMode : ulong
{
    Public = 0, Confidential = 1, PublicReplay = 2, ConfidentialReplay = 3
}

/// <summary>Trusted host bridge to the UBC native calling convention.
/// The invoker is synchronous, does not retain arguments, and must dispatch
/// only the named trusted runtime entry points. This is not a C ABI or a
/// guest-callable interface. Caller owns the admitted session allocations
/// and keeps them alive and exclusive for the entire driver lifetime.</summary>
internal sealed unsafe class NativeMediumJournalSession
{
    internal delegate ulong InvokeEntry(string entry, ReadOnlySpan<ulong> arguments);
    private const int Width = PublicMediumJournalBridge.Width;
    private readonly InvokeEntry invoke;
    private readonly nint control, window;
    private readonly ulong[] schedule;
    private readonly int windowRows;
    private NativeMediumJournalMode mode;
    private MediumJournalReplayDriver? recovery;
    private MediumCheckpointStore? suffixCheckpoint;
    private JournalHeadCheckpoint? suffixManifest;
    private FileJournalHeadStore? suffixSource;
    private bool rootRepairOnly;
    private Guid publicationJournal;
    private Func<JournalHeadCheckpoint>? publicationFrontier;
    private MediumJournalPublicationDriver? publicationDriver;

    private static bool SameCheckpoint(JournalHeadCheckpoint a, JournalHeadCheckpoint b) =>
        a.Generation == b.Generation && a.LastOrdinal == b.LastOrdinal && a.Digest == b.Digest &&
        a.Root.Kind == b.Root.Kind && a.Root.Length == b.Root.Length && a.Root.Digest == b.Root.Digest;

    // A native ordinal alone is not a storage identity. Bind exactly one
    // publication bridge for the lifetime of this session.
    private MediumJournalPublicationDriver BindPublication(MediumJournalPublicationDriver driver,
        Guid journal, Func<JournalHeadCheckpoint> cleanFrontier)
    {
        if (publicationFrontier is not null || journal == Guid.Empty)
        {
            driver.Dispose();
            throw new InvalidOperationException("Native publication already bound or invalid journal identity.");
        }
        publicationJournal = journal;
        publicationFrontier = cleanFrontier;
        publicationDriver = driver;
        return driver;
    }

    internal void RequirePublicationDriver(MediumJournalPublicationDriver driver)
    {
        if (!ReferenceEquals(publicationDriver, driver))
            throw new InvalidOperationException("Maintenance requires the native session's bound publication driver.");
    }

    internal NativeMediumJournalSession(InvokeEntry invoke, NativeMediumJournalMode mode,
        nint run, ulong fuel, nint states, ulong stateExtent,
        nint queue, ulong queueExtent, ulong queueCapacity, nint effect, ulong effectExtent,
        nint window, int windowRows, nint control)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        if (mode is not (NativeMediumJournalMode.Public or NativeMediumJournalMode.Confidential or
            NativeMediumJournalMode.PublicReplay or NativeMediumJournalMode.ConfidentialReplay) ||
            run == 0 || states == 0 || queue == 0 || effect == 0 || control == 0 ||
            window == 0 || windowRows < 1 || windowRows > 128)
            throw new ArgumentException("Invalid trusted native session binding.");
        this.invoke = invoke; this.mode = mode; this.control = control;
        this.window = window; this.windowRows = windowRows;
        schedule = [Address(run), fuel, Address(states), stateExtent, Address(queue), queueExtent,
            queueCapacity, Address(effect), effectExtent, Address(window), (ulong)(windowRows * Width),
            Address(control), 20];
        string init = mode switch
        {
            NativeMediumJournalMode.Public => "TemporalTypedMediumPagedInit",
            NativeMediumJournalMode.Confidential => "TemporalTypedMediumPagedInitConfidential",
            NativeMediumJournalMode.PublicReplay => "TemporalTypedMediumPagedInitReplay",
            _ => "TemporalTypedMediumPagedInitConfidentialReplay"
        };
        if (invoke(init, [Address(control), 20]) != 1)
            throw new InvalidOperationException("Native continuation initialization failed.");
        _ = Snapshot();
    }

    private static ulong Address(nint address) => unchecked((ulong)(nuint)address);
    private ulong Cell(int index) => unchecked((ulong)Marshal.ReadInt64(control, index * 8));

    internal MediumReplayState Snapshot()
    {
        if (Cell(16) != 1 || Cell(19) != (ulong)mode)
            throw new InvalidDataException("Native continuation policy changed.");
        var state = new MediumReplayState(Cell(0), Cell(1), Cell(18));
        if (state.Status is 4 or 5)
        {
            if (Cell(17) != Address(window) || state.Count == 0 || state.Count > (ulong)windowRows)
                throw new InvalidDataException("Native pending window differs from admitted buffer.");
        }
        else if (Cell(17) != 0 || state.Count != 0)
            throw new InvalidDataException("Unexpected native pending window.");
        return state;
    }

    internal const int CheckpointFrontierCells = 11;

    // Partial semantic capture only: not a restorable checkpoint or a
    // pruning receipt. Exclusive trusted session ownership is required.
    // No address or pending effect is copied to the output.
    internal ConfidentialPlaintextBuffer CaptureCheckpointFrontier(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory) =>
        CaptureCheckpointPart(heads, pin, memory, 0);

    internal ConfidentialPlaintextBuffer CaptureCheckpointContexts(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory) =>
        CaptureCheckpointPart(heads, pin, memory, 1);

    internal ConfidentialPlaintextBuffer CaptureCheckpointActivations(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory) =>
        CaptureCheckpointPart(heads, pin, memory, 2);

    internal ConfidentialPlaintextBuffer CaptureCheckpointOperands(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory, ulong context) =>
        CaptureCheckpointPart(heads, pin, memory, 3, context);

    internal ConfidentialPlaintextBuffer CaptureCheckpointIndividuals(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory, ulong context) =>
        CaptureCheckpointPart(heads, pin, memory, 4, context);

    internal ConfidentialPlaintextBuffer CaptureCheckpointSharedStatic(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory) =>
        CaptureCheckpointPart(heads, pin, memory, 5, 0);

    internal ConfidentialPlaintextBuffer CaptureCheckpointSharedDynamic(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory) =>
        CaptureCheckpointPart(heads, pin, memory, 6, 1);

    internal ConfidentialPlaintextBuffer CaptureCheckpointLoans(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory, ulong context) =>
        CaptureCheckpointPart(heads, pin, memory, 7, context);

    // Chunk zero is the header (and admitted edges); subsequent chunks
    // hold capacity-sized pages, including canonical vacant rows.
    internal ConfidentialPlaintextBuffer CaptureCheckpointQueueChunk(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory, bool designations, ulong chunk) =>
        CaptureCheckpointPart(heads, pin, memory, designations ? 9 : 8, chunk);

    internal ConfidentialPlaintextBuffer CaptureCheckpointTypes(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory) =>
        CaptureCheckpointPart(heads, pin, memory, 10);

    // Direct roots of the future causal graph. The role and membership
    // are private even when the ordinal/clock projection is public.
    internal enum CheckpointCausalRole : ulong
    {
        ContextLast = 1, Wait = 2, StaticWriterOrRetirement = 3,
        DynamicWriter = 4, DynamicRetirement = 5, ScalarSend = 6, DesignationSend = 7
    }

    // Borrow one guarded triple (ordinal, expected clock or zero, role).
    // Trusted synchronous non-reentrant consumer only. Repeated roots are
    // intentional; no history-sized managed set or private export.
    internal delegate void CheckpointCausalRootVisitor(ReadOnlySpan<ulong> root);

    internal void VisitCheckpointCausalRoots(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory, CheckpointCausalRootVisitor visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        using var scratch = new ConfidentialPlaintextBuffer(3 * sizeof(ulong), memory);
        void Emit(ulong ordinal, ulong clock, CheckpointCausalRole role)
        {
            if (ordinal == 0) return;
            if (ordinal > pin.LastOrdinal)
                throw new InvalidDataException("Causal root exceeds checkpoint frontier.");
            var cells = MemoryMarshal.Cast<byte, ulong>(scratch.Span);
            cells[0] = ordinal; cells[1] = clock; cells[2] = (ulong)role;
            visit(cells);
            cells.Clear();
        }
        // Every last-local event is retained, including closed contexts
        // that may become the source of a later closed-peer dependency.
        using (var contexts = CaptureCheckpointContexts(heads, pin, memory))
        {
            var cells = MemoryMarshal.Cast<byte, ulong>(contexts.ReadOnlySpan);
            for (int i = 0; i < cells.Length; i += 11)
            {
                Emit(cells[i + 10], cells[i + 3], CheckpointCausalRole.ContextLast);
                Emit(cells[i + 7], cells[i + 3], CheckpointCausalRole.Wait);
            }
        }
        using (var medium = CaptureCheckpointSharedStatic(heads, pin, memory))
        {
            var cells = MemoryMarshal.Cast<byte, ulong>(medium.ReadOnlySpan);
            int locations = checked((int)cells[3]);
            for (int i = 0; i < locations; i++)
                Emit(cells[5 + i * 6 + 5], 0, CheckpointCausalRole.StaticWriterOrRetirement);
        }
        using (var medium = CaptureCheckpointSharedDynamic(heads, pin, memory))
        {
            var cells = MemoryMarshal.Cast<byte, ulong>(medium.ReadOnlySpan);
            int issued = checked((int)cells[3]);
            for (int i = 0; i < issued; i++)
            {
                int row = 8 + i * 7;
                Emit(cells[row + 5], 0, CheckpointCausalRole.DynamicWriter);
                Emit(cells[row + 6], 0, CheckpointCausalRole.DynamicRetirement);
            }
        }
        // Queue watermarks and the lifetime watermark are numeric
        // monotonicity checks, not references read from historical rows.
        // Visit all capacity pages, one guarded lease at a time.
        for (int section = 0; section <= 1; section++)
        {
            bool designation = section == 1;
            ulong capacity;
            using (var header = CaptureCheckpointQueueChunk(heads, pin, memory, designation, 0))
            {
                var cells = MemoryMarshal.Cast<byte, ulong>(header.ReadOnlySpan);
                if (designation && cells.Length == 1 && cells[0] == 0) continue;
                capacity = cells[designation ? 4 : 2];
            }
            ulong pages = (capacity + 65535) / 65536;
            int width = designation ? 5 : 7;
            for (ulong page = 1; page <= pages; page++)
            {
                using var buffer = CaptureCheckpointQueueChunk(heads, pin, memory, designation, page);
                var cells = MemoryMarshal.Cast<byte, ulong>(buffer.ReadOnlySpan);
                for (int i = 0; i < cells.Length; i += width)
                    if (cells[i] == 1)
                        Emit(cells[i + width - 1], cells[i + width - 2],
                            designation ? CheckpointCausalRole.DesignationSend : CheckpointCausalRole.ScalarSend);
            }
        }
        // Detect a changed boundary before a caller accepts the complete
        // enumeration. Consumers must discard provisional work on error.
        using var finalBoundary = CaptureCheckpointFrontier(heads, pin, memory);
    }

    internal void VisitCheckpointCausalEvidence(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory,
        MediumJournalVectorArchive archive, MediumCheckpointCausalEvidence.Visitor visit)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(visit);
        if (mode != NativeMediumJournalMode.Public)
            throw new UnauthorizedAccessException("Public causal evidence requires a public session.");
        archive.RequireCheckpointSource(heads, pin);
        int capacity = checked((int)Cell(15));
        VisitCheckpointCausalRoots(heads, pin, memory, root =>
            MediumCheckpointCausalEvidence.VisitPublic(heads, pin, archive, root, capacity, memory, visit, invoke));
    }

    internal void VisitCheckpointCausalEvidence(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory,
        ConfidentialMediumVectorArchive archive, MediumCheckpointCausalEvidence.Visitor visit)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(visit);
        if (mode != NativeMediumJournalMode.Confidential)
            throw new UnauthorizedAccessException("Protected causal evidence requires a confidential session.");
        archive.RequireCheckpointSource(heads, pin, memory);
        VisitCheckpointCausalRoots(heads, pin, memory, root =>
            MediumCheckpointCausalEvidence.VisitConfidential(heads, pin, archive, root, memory, visit));
    }

    internal JournalHeadCheckpoint BuildCheckpointCausalEvidence(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory,
        MediumJournalVectorArchive archive, MediumCheckpointEvidenceStore store)
    {
        store.RequireBinding(heads.JournalId, pin, archive.Checkpoint, false, memory);
        return store.Build(visit => VisitCheckpointCausalEvidence(heads, pin, memory, archive, visit));
    }

    internal JournalHeadCheckpoint BuildCheckpointCausalEvidence(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory,
        ConfidentialMediumVectorArchive archive, MediumCheckpointEvidenceStore store,
        IConfidentialKemEncapsulator sender)
    {
        store.RequireBinding(heads.JournalId, pin, archive.Checkpoint, true, memory);
        return store.Build(visit => VisitCheckpointCausalEvidence(heads, pin, memory, archive, visit), sender);
    }

    internal void RequireCheckpointVisibility(bool confidential)
    {
        if (mode != (confidential ? NativeMediumJournalMode.Confidential : NativeMediumJournalMode.Public))
            throw new UnauthorizedAccessException("Checkpoint storage visibility differs from the native session.");
    }

    // Derive the exact required directory independently of the stored
    // image, using only fresh trusted admission and host resource sizes.
    // No historical state or uninitialized scalar queue header is read.
    internal MediumCheckpointLayout DescribeFreshCheckpointLayout()
    {
        if (rootRepairOnly || mode is not (NativeMediumJournalMode.Public or NativeMediumJournalMode.Confidential) ||
            Snapshot().Status != 0 || Cell(1) != 0)
            throw new InvalidOperationException("Checkpoint staging requires a fresh prepared admission.");
        static ulong Read(ulong address, int index) =>
            unchecked((ulong)Marshal.ReadInt64(unchecked((nint)(nuint)address), checked(index * 8)));
        ulong run = schedule[0];
        if (Read(run, 0) != 1)
            throw new InvalidDataException("Fresh checkpoint run is not prepared.");
        ulong receipt = Read(run, 1);
        ulong contexts = Read(run, 2);
        if (receipt == 0 || Read(receipt, 0) != 4 || contexts is 0 or > 128 ||
            contexts > schedule[3] / 11 || schedule[1] is 0 or > 1_000_000 ||
            schedule[8] < 24 || schedule[6] is 0 or > 1_000_000)
            throw new InvalidDataException("Invalid fresh checkpoint resource binding.");
        int Size(ulong cells)
        {
            if (cells == 0 || cells > int.MaxValue)
                throw new InvalidDataException("Invalid fresh checkpoint section extent.");
            return checked((int)cells);
        }
        ulong frames = Read(run, 4), individuals = Read(run, 6), loans = Read(run, 8), operands = Read(run, 10);
        if (frames is < 9 or > 517 || (frames - 5) % 4 != 0 ||
            invoke("TemporalTypedOperandCells", [(frames - 5) / 4]) != operands ||
            individuals < 10 || (individuals - 4) % 6 != 0 ||
            invoke("TemporalTypedIndividualCells", [(individuals - 4) / 6]) != individuals ||
            loans < 11 || (loans - 4) % 7 != 0 ||
            invoke("TemporalTypedLoanCells", [(loans - 4) / 7]) != loans ||
            invoke("TemporalTypedPipeCells", [schedule[6]]) is 0 ||
            5 + schedule[6] * 7 > schedule[5])
            throw new InvalidDataException("Fresh checkpoint storage strides differ from admission.");
        ulong table = Read(receipt, 12), dynamic = Read(receipt, 13),
            pipes = Read(receipt, 14), pool = Read(receipt, 15);
        if (table == 0 || dynamic == 0 || pool == 0 || Read(table, 0) != 1 ||
            Read(dynamic, 0) != 1 || Read(dynamic, 1) != table || Read(pool, 0) != 1 ||
            Read(table, 1) != contexts)
            throw new InvalidDataException("Invalid fresh checkpoint shared admission.");
        ulong locations = Read(table, 3), dynamicCapacity = Read(dynamic, 2);
        int staticCells = Size(invoke("TemporalTypedMediumCells", [locations, Read(table, 4)]));
        int dynamicCells = Size(invoke("TemporalTypedDynamicCells", [dynamicCapacity, Read(dynamic, 4), Read(dynamic, 5)]));
        ulong designationCapacity = 0;
        int designationHeader = 1;
        if (pipes != 0)
        {
            ulong edges = Read(pipes, 3);
            designationCapacity = Read(pipes, 4);
            if (Read(pipes, 0) != 1 || Read(pipes, 1) != table || Read(pipes, 2) != dynamic ||
                invoke("TemporalTypedDesignationPipeCells", [edges, designationCapacity]) == 0)
                throw new InvalidDataException("Invalid fresh designation transport.");
            designationHeader = checked((int)(7 + edges * 9));
        }
        int typeCells = Size(invoke("TemporalTypedInternCheckpointCells", [Read(pool, 1), Read(pool, 3)]));
        return new(checked((int)contexts), Size(checked(contexts * frames)), Size(operands),
            Size(individuals), Size(loans), staticCells, dynamicCells, locations, dynamicCapacity,
            schedule[6], designationHeader, designationCapacity, typeCells);
    }


    // Exact admitted wire identity, not merely the dimensions of the
    // runtime's mutable state. Recheck the immutable bytes against the
    // native admission receipt before copying the digest into a fixed
    // guarded section. The receipt contains SHA-256 in cells 3..6.
    // In a confidential checkpoint this section is encrypted with all
    // other state; its digest never enters the public layout or marker.
    private ConfidentialPlaintextBuffer CaptureAdmissionIdentity(ConfidentialPlaintextMemory memory)
    {
        if (rootRepairOnly || mode is not (NativeMediumJournalMode.Public or NativeMediumJournalMode.Confidential) ||
            Snapshot().Status is not (0 or 1) ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidOperationException("Checkpoint admission identity requires a prepared or durable session.");
        nint run = unchecked((nint)(nuint)schedule[0]);
        nint receipt = unchecked((nint)Marshal.ReadInt64(run, 8));
        if (Marshal.ReadInt64(run) != 1 || receipt == 0 || Marshal.ReadInt64(receipt) != 4)
            throw new InvalidDataException("Missing native admission receipt.");
        nint address = unchecked((nint)Marshal.ReadInt64(receipt, 8));
        long length = Marshal.ReadInt64(receipt, 16);
        // Same extent as TemporalTypedAdmitMediumBatch; no extra limit.
        if (address == 0 || length is < 16 or > 16_777_216)
            throw new InvalidDataException("Invalid admitted executable extent.");
        var result = new ConfidentialPlaintextBuffer(32, memory);
        try
        {
            SHA256.HashData(new ReadOnlySpan<byte>((void*)address, (int)length), result.Span);
            if (!CryptographicOperations.FixedTimeEquals(result.ReadOnlySpan,
                new ReadOnlySpan<byte>((void*)(receipt + 3 * sizeof(ulong)), 32)))
                throw new InvalidDataException("Admitted executable bytes no longer match their receipt.");
            result.SealReadOnly();
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal ConfidentialPlaintextBuffer CaptureCheckpointAdmission(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory)
    {
        using var boundary = CaptureCheckpointFrontier(heads, pin, memory);
        return CaptureAdmissionIdentity(memory);
    }

    // First restore components only. The candidate remains permanently
    // non-executable through all existing session APIs, even on success.
    // The remaining sections and causal proof must precede activation.
    internal void StageCheckpointScheduler(MediumCheckpointStore store, JournalHeadCheckpoint pin)
    {
        ArgumentNullException.ThrowIfNull(store);
        var fresh = DescribeFreshCheckpointLayout();
        store.RequireRestoreLayout(fresh, mode == NativeMediumJournalMode.Confidential);
        using var admission = CaptureAdmissionIdentity(store.RestoreMemory);
        ulong run = schedule[0];
        nint runAddress = unchecked((nint)(nuint)run);
        ulong receipt = unchecked((ulong)Marshal.ReadInt64(runAddress, 8));
        nint receiptAddress = unchecked((nint)(nuint)receipt);
        ulong pool = unchecked((ulong)Marshal.ReadInt64(receiptAddress, 15 * 8));
        nint poolAddress = unchecked((nint)(nuint)pool);
        ulong capacity = unchecked((ulong)Marshal.ReadInt64(poolAddress, 8));
        ulong wire = unchecked((ulong)Marshal.ReadInt64(poolAddress, 3 * 8));
        ulong poolExtent = invoke("TemporalTypedInternCells", [capacity, wire]);
        if (poolExtent == 0 || invoke("TemporalTypedMediumCheckpointStageBegin",
                [run, Address(control), 20, (ulong)mode]) != 1)
            throw new InvalidDataException("Could not lock fresh checkpoint staging.");
        // The native run and continuation are already invalid for normal
        // execution. Any exception requires discarding the candidate.
        int imported = 0;
        ulong nextOperand = 1, nextIndividual = 1, nextLoan = 1;
        bool staticRestored = false, dynamicRestored = false;
        ulong nextScalarChunk = 0;
        ulong scalarChunks = 1 + (schedule[6] + 65535) / 65536;
        nint designationQueue = unchecked((nint)Marshal.ReadInt64(receiptAddress, 14 * 8));
        ulong designationCapacity = designationQueue == 0 ? 0 : unchecked((ulong)Marshal.ReadInt64(designationQueue, 4 * 8));
        ulong nextDesignationChunk = 0;
        ulong designationChunks = 1 + (designationCapacity + 65535) / 65536;
        store.Visit(pin, (section, bytes) =>
        {
            fixed (byte* image = bytes)
            {
                ulong address = Address((nint)image);
                ulong cells = (ulong)section.Cells;
                ulong status;
                switch (section.Kind)
                {
                    case MediumCheckpointSectionKind.Admission when imported == 0 && section.Index == 0:
                        if (!CryptographicOperations.FixedTimeEquals(admission.ReadOnlySpan, bytes))
                            throw new InvalidDataException("Checkpoint executable identity differs from fresh admission.");
                        status = 1;
                        break;
                    case MediumCheckpointSectionKind.Types when imported == 1:
                        status = invoke("TemporalTypedInternCheckpointRebuild",
                            [pool, poolExtent, address, cells]);
                        break;
                    case MediumCheckpointSectionKind.Frontier when imported == 2:
                        status = invoke("TemporalTypedMediumCheckpointStageFrontier",
                            [run, Address(control), 20, address, cells, store.SourceOrdinal,
                             schedule[1], schedule[2], schedule[3], schedule[4], schedule[5],
                             schedule[6], schedule[7], schedule[8]]);
                        break;
                    case MediumCheckpointSectionKind.Contexts when imported == 3:
                        status = invoke("TemporalTypedMediumCheckpointStageContexts",
                            [run, Address(control), 20, address, cells]);
                        break;
                    case MediumCheckpointSectionKind.Activations when imported == 4:
                        status = invoke("TemporalTypedMediumCheckpointStageActivations",
                            [run, Address(control), 20, address, cells]);
                        break;
                    case MediumCheckpointSectionKind.Operands when imported >= 5 &&
                        section.Index == nextOperand && nextOperand <= (ulong)fresh.Contexts:
                        status = invoke("TemporalTypedMediumCheckpointStageOperands",
                            [run, Address(control), 20, section.Index, address, cells]);
                        if (status == 1) ++nextOperand;
                        break;
                    case MediumCheckpointSectionKind.Individuals when section.Index == nextIndividual &&
                        nextIndividual < nextOperand && nextIndividual <= (ulong)fresh.Contexts:
                        ulong workCells = invoke("TemporalTypedMediumCheckpointIndividualWorkCells",
                            [run, Address(control), 20]);
                        if (workCells == 0 || workCells > 65536 + 128 * 64)
                            throw new InvalidDataException("Invalid checkpoint individual scratch extent.");
                        using (var work = new ConfidentialPlaintextBuffer(
                            checked((int)workCells * sizeof(ulong)), store.RestoreMemory))
                        {
                            fixed (byte* scratch = work.Span)
                                status = invoke("TemporalTypedMediumCheckpointStageIndividuals",
                                    [run, Address(control), 20, section.Index, address, cells,
                                     Address((nint)scratch), workCells]);
                        }
                        if (status == 1) ++nextIndividual;
                        break;
                    case MediumCheckpointSectionKind.Loans when section.Index == nextLoan &&
                        nextLoan < nextIndividual && nextLoan <= (ulong)fresh.Contexts:
                        ulong loanWorkCells = invoke("TemporalTypedMediumCheckpointLoanWorkCells",
                            [run, Address(control), 20]);
                        if (loanWorkCells == 0 || loanWorkCells > 2 * 65536)
                            throw new InvalidDataException("Invalid checkpoint loan scratch extent.");
                        using (var work = new ConfidentialPlaintextBuffer(
                            checked((int)loanWorkCells * sizeof(ulong)), store.RestoreMemory))
                        {
                            fixed (byte* scratch = work.Span)
                                status = invoke("TemporalTypedMediumCheckpointStageLoans",
                                    [run, Address(control), 20, section.Index, address, cells,
                                     Address((nint)scratch), loanWorkCells]);
                        }
                        if (status == 1) ++nextLoan;
                        break;
                    case MediumCheckpointSectionKind.SharedStatic when !staticRestored &&
                        section.Index == 0 && nextLoan == (ulong)fresh.Contexts + 1:
                        status = invoke("TemporalTypedMediumCheckpointStageSharedStatic",
                            [run, Address(control), 20, address, cells]);
                        staticRestored = status == 1;
                        break;
                    case MediumCheckpointSectionKind.SharedDynamic when staticRestored && !dynamicRestored &&
                        section.Index == 0:
                        ulong dynamicWorkCells = invoke("TemporalTypedMediumCheckpointDynamicWorkCells",
                            [run, Address(control), 20]);
                        if (dynamicWorkCells == 0 || dynamicWorkCells > 16384 + 4096 + 65536)
                            throw new InvalidDataException("Invalid checkpoint dynamic medium scratch extent.");
                        using (var work = new ConfidentialPlaintextBuffer(
                            checked((int)dynamicWorkCells * sizeof(ulong)), store.RestoreMemory))
                        {
                            fixed (byte* scratch = work.Span)
                                status = invoke("TemporalTypedMediumCheckpointStageSharedDynamic",
                                    [run, Address(control), 20, address, cells, Address((nint)scratch), dynamicWorkCells]);
                        }
                        dynamicRestored = status == 1;
                        break;
                    case MediumCheckpointSectionKind.ScalarQueue when dynamicRestored &&
                        section.Index == nextScalarChunk && nextScalarChunk < scalarChunks:
                        status = invoke("TemporalTypedMediumCheckpointStageScalarQueue",
                            [run, Address(control), 20, section.Index, address, cells]);
                        if (status == 1) ++nextScalarChunk;
                        break;
                    case MediumCheckpointSectionKind.DesignationQueue when nextScalarChunk == scalarChunks &&
                        section.Index == nextDesignationChunk && nextDesignationChunk < designationChunks:
                        status = invoke("TemporalTypedMediumCheckpointStageDesignationQueue",
                            [run, Address(control), 20, section.Index, address, cells]);
                        if (status == 1) ++nextDesignationChunk;
                        break;
                    case MediumCheckpointSectionKind.Admission or MediumCheckpointSectionKind.Frontier or MediumCheckpointSectionKind.Contexts
                        or MediumCheckpointSectionKind.Activations or MediumCheckpointSectionKind.Types
                        or MediumCheckpointSectionKind.Operands or MediumCheckpointSectionKind.Individuals
                        or MediumCheckpointSectionKind.Loans or MediumCheckpointSectionKind.SharedStatic
                        or MediumCheckpointSectionKind.SharedDynamic or MediumCheckpointSectionKind.ScalarQueue
                        or MediumCheckpointSectionKind.DesignationQueue:
                        throw new InvalidDataException("Unexpected checkpoint staging order.");
                    default:
                        return; // authenticated read, not restored yet
                }
                if (status != 1)
                    throw new InvalidDataException("Native checkpoint scheduler/type/operand/individual/loan/shared-medium/transport staging failed.");
                ++imported;
            }
        }, typesFirst: true);
        if ((ulong)imported != 7UL + 3UL * (ulong)fresh.Contexts + scalarChunks + designationChunks || nextScalarChunk != scalarChunks || nextDesignationChunk != designationChunks || !staticRestored || !dynamicRestored || nextOperand != (ulong)fresh.Contexts + 1 ||
            nextIndividual != (ulong)fresh.Contexts + 1 || nextLoan != (ulong)fresh.Contexts + 1 ||
            invoke("TemporalTypedMediumCheckpointStageResults", [run, Address(control), 20]) != 1)
            throw new InvalidDataException("Incomplete checkpoint scheduler/type/operand/individual/loan/shared-medium/transport staging or invalid terminal result.");
        ulong scalarCapacity = schedule[6];
        if (scalarCapacity == 0 || scalarCapacity > 1_000_000 || designationCapacity > 1_000_000)
            throw new InvalidDataException("Invalid checkpoint transport scratch extent.");
        ulong transportCells = checked(scalarCapacity + designationCapacity);
        using (var work = new ConfidentialPlaintextBuffer(
            checked((int)transportCells * sizeof(ulong)), store.RestoreMemory))
        {
            fixed (byte* scratch = work.Span)
                if (invoke("TemporalTypedMediumCheckpointTransportProof",
                    [run, Address(control), 20, Address((nint)scratch), transportCells]) != 1)
                    throw new InvalidDataException("Duplicate or invalid checkpoint transport send identity.");
        }
        ValidateStagedCheckpointFlow(store.RestoreMemory);
        ValidateStagedCheckpointOrigins(store.RestoreMemory);
        ValidateStagedCheckpointEvidence(store, pin);
    }


    // Match the exact ordered root stream to the locked native state.
    // Verify direct event payloads as well as vector frontier consistency.
    // Non-consumption, exact creation/delivery history and full closure
    // still require additional proof before execution or pruning.
    internal void ValidateStagedCheckpointEvidence(MediumCheckpointStore store, JournalHeadCheckpoint pin)
    {
        if (Snapshot().Status != 3 || Snapshot().LastOrdinal != store.SourceOrdinal)
            throw new InvalidOperationException("Checkpoint evidence requires the locked source frontier.");
        static ulong Read(nint address, int cell) => unchecked((ulong)Marshal.ReadInt64(address, checked(cell * 8)));
        static nint Ptr(ulong value) => unchecked((nint)(nuint)value);
        int contexts = checked((int)Cell(15));
        nint states = Ptr(Cell(6)), scalar = Ptr(Cell(7));
        nint receipt = Ptr(Cell(14));
        nint table = Ptr(Read(receipt, 12)), dynamicTable = Ptr(Read(receipt, 13)), pipes = Ptr(Read(receipt, 14));
        if (contexts is < 1 or > 128 || states == 0 || scalar == 0 || table == 0 || dynamicTable == 0)
            throw new InvalidDataException("Missing staged causal state.");
        int locations = checked((int)Read(table, 3));
        int issued = checked((int)Read(dynamicTable, 3));
        int scalarCount = checked((int)Read(scalar, 3));
        int designationCount = pipes == 0 ? 0 : checked((int)Read(pipes, 5));
        int edgeCount = pipes == 0 ? 0 : checked((int)Read(pipes, 3));
        if (locations is < 1 or > 1024 || issued < 0 || issued > 16384 ||
            (ulong)scalarCount > Cell(12) || designationCount < 0 || designationCount > 1_000_000 ||
            edgeCount < 0 || edgeCount > 1024)
            throw new InvalidDataException("Invalid staged causal root extent.");
        using var root = new ConfidentialPlaintextBuffer(6 * sizeof(ulong), store.RestoreMemory);
        using var frontier = new ConfidentialPlaintextBuffer(checked(contexts * contexts * sizeof(ulong)), store.RestoreMemory);
        frontier.Span.Clear();
        int section = 0, index = 0, part = 0, established = 0;
        // Exact same order as VisitCheckpointCausalRoots; zero references
        // are omitted. Only the current root and public-size frontier
        // matrix are retained in guarded storage, not a managed root list.
        bool Next(Span<ulong> result)
        {
            result.Clear();
            while (section < 5)
            {
                if (section == 0 && index < contexts)
                {
                    int offset = index * 11;
                    result[0] = Read(states, offset + (part == 0 ? 10 : 7));
                    result[1] = Read(states, offset + 3);
                    result[2] = part == 0 ? (ulong)CheckpointCausalRole.ContextLast : (ulong)CheckpointCausalRole.Wait;
                    result[3] = (ulong)index + 1;
                    result[4] = Read(states, offset + 2);
                    result[5] = (ulong)offset;
                    if (++part == 2) { part = 0; ++index; }
                }
                else if (section == 1 && index < locations)
                {
                    result[5] = (ulong)(5 + index++ * 6);
                    result[0] = Read(table, checked((int)result[5] + 5));
                    result[2] = (ulong)CheckpointCausalRole.StaticWriterOrRetirement;
                }
                else if (section == 2 && index < issued)
                {
                    result[5] = (ulong)(8 + index * 7);
                    result[0] = Read(dynamicTable, checked((int)result[5] + (part == 0 ? 5 : 6)));
                    result[2] = part == 0 ? (ulong)CheckpointCausalRole.DynamicWriter : (ulong)CheckpointCausalRole.DynamicRetirement;
                    if (++part == 2) { part = 0; ++index; }
                }
                else if (section == 3 && index < scalarCount)
                {
                    int offset = 5 + index++ * 7;
                    result[5] = (ulong)offset;
                    result[0] = Read(scalar, offset + 6);
                    result[1] = Read(scalar, offset + 5);
                    result[2] = (ulong)CheckpointCausalRole.ScalarSend;
                    result[3] = Read(scalar, offset + 1);
                }
                else if (section == 4 && index < designationCount)
                {
                    int offset = 7 + edgeCount * 9 + index++ * 5;
                    result[5] = (ulong)offset;
                    result[0] = Read(pipes, offset + 4);
                    result[1] = Read(pipes, offset + 3);
                    result[2] = (ulong)CheckpointCausalRole.DesignationSend;
                    ulong edge = Read(pipes, offset + 1);
                    if (edge == 0 || edge > (ulong)edgeCount)
                        throw new InvalidDataException("Invalid staged causal designation edge.");
                    result[3] = Read(pipes, 7 + checked((int)(edge - 1)) * 9);
                }
                else { ++section; index = part = 0; continue; }
                if (result[0] != 0) return true;
                result.Clear();
            }
            return false;
        }
        store.VisitRestoreEvidence(pin, evidence =>
        {
            var expected = MemoryMarshal.Cast<byte, ulong>(root.Span);
            if (!Next(expected) || evidence[0] != expected[0] || evidence[2] != expected[2] ||
                (expected[1] != 0 && evidence[1] != expected[1]) ||
                (expected[3] != 0 && evidence[3] != expected[3]) ||
                (expected[4] != 0 && evidence[4] != expected[4]) ||
                evidence[3] == 0 || evidence[3] > (ulong)contexts ||
                evidence[1] > evidence[0] || evidence[4] > evidence[1])
                throw new InvalidDataException("Checkpoint evidence differs from the staged causal root.");

            var row = MediumCheckpointCausalEvidence.Event(evidence);
            int offset = checked((int)expected[5]);
            static bool MatchesWrite(ReadOnlySpan<ulong> row, nint address, int location, ulong identity)
            {
                return row[5] == 19 && row[16] == 4 && row[25] == 13 &&
                    row[26] == identity && row[27] == Read(address, location + 1) &&
                    row[28] == Read(address, location + 2) && row[35] == 1 &&
                    row[32] == Read(address, location + 4) &&
                    (Read(address, location) == 0 || row[30] == Read(address, location + 3)) &&
                    row[37] == row[4];
            }
            static bool MatchesRetirement(ReadOnlySpan<ulong> row, nint address, int location, ulong identity, bool dynamicLocation)
            {
                return row[5] == 22 && row[16] == 7 && row[25] == 6 &&
                    row[26] == identity && row[27] == Read(address, location + 1) &&
                    row[28] == Read(address, location + 2) && row[29] == Read(address, location + 4) &&
                    (!dynamicLocation || row[30] == Read(address, location + 5)) && row[31] == row[4];
            }

            bool semantic = (CheckpointCausalRole)evidence[2] switch
            {
                CheckpointCausalRole.ContextLast => row[9] == Read(states, offset + 1) &&
                    (Read(states, offset) != 2 || (row[5] == 4 &&
                        row[10] == Read(states, offset + 4) && row[11] == Read(states, offset + 5))) &&
                    (Read(states, offset) switch
                    {
                        1 => row[5] is 1 or 2 or 3 or 8 or >= 16 and <= 24,
                        2 => row[5] == 4,
                        3 => row[5] is 5 or 6 or 25,
                        5 => row[5] == 7,
                        6 => row[5] == 12,
                        7 => row[5] is 13 or 14,
                        _ => false
                    }),
                CheckpointCausalRole.Wait => row[5] == 12 && row[15] == Read(states, offset + 9) &&
                    row[17] == Read(states, offset + 6),
                CheckpointCausalRole.StaticWriterOrRetirement => Read(table, offset) == 0
                    ? MatchesRetirement(row, table, offset, (ulong)((offset - 5) / 6 + 1), false)
                    : MatchesWrite(row, table, offset, (ulong)((offset - 5) / 6 + 1)),
                CheckpointCausalRole.DynamicWriter => Read(dynamicTable, offset + 4) == 0
                    ? row[5] == 21 && row[16] == 6 && row[25] == 5 &&
                        row[26] == (ulong)locations + (ulong)((offset - 8) / 7 + 1) &&
                        row[27] == Read(dynamicTable, offset + 1) && row[28] == Read(dynamicTable, offset + 2) &&
                        (Read(dynamicTable, offset) == 0 || row[29] == Read(dynamicTable, offset + 3)) &&
                        row[30] == row[4]
                    : MatchesWrite(row, dynamicTable, offset, (ulong)locations + (ulong)((offset - 8) / 7 + 1)),
                CheckpointCausalRole.DynamicRetirement => MatchesRetirement(row, dynamicTable, offset,
                    (ulong)locations + (ulong)((offset - 8) / 7 + 1), true),
                CheckpointCausalRole.ScalarSend => row[5] == 16 && row[16] == 1 &&
                    row[17] == Read(scalar, offset + 2) && row[18] == Read(scalar, offset + 3) &&
                    row[19] == Read(scalar, offset + 4) && row[23] == row[4],
                CheckpointCausalRole.DesignationSend => row[5] == 23 && row[16] == 8 &&
                    row[17] == Read(pipes, 7 + checked((int)(Read(pipes, offset + 1) - 1)) * 9 + 1) &&
                    row[18] == Read(pipes, 7 + checked((int)(Read(pipes, offset + 1) - 1)) * 9 + 2) &&
                    row[19] == Read(pipes, offset + 2) && row[23] == row[4],
                _ => false
            };
            if (!semantic)
                throw new InvalidDataException("Checkpoint causal root differs from its authenticated event payload.");
            int emitter = checked((int)evidence[3] - 1);
            int state = emitter * 11;
            if (evidence[0] > Read(states, state + 10) ||
                evidence[1] > Read(states, state + 3) || evidence[4] > Read(states, state + 2))
                throw new InvalidDataException("Checkpoint evidence exceeds the emitter frontier.");
            bool isLast = evidence[2] == (ulong)CheckpointCausalRole.ContextLast;
            if (isLast ? emitter != established : emitter >= established)
                throw new InvalidDataException("Unexpected checkpoint causal frontier order.");
            var matrix = MemoryMarshal.Cast<byte, ulong>(frontier.Span);
            var vector = matrix.Slice(emitter * contexts, contexts);
            bool sameEvent = evidence[0] == Read(states, state + 10);
            if (sameEvent && (evidence[1] != Read(states, state + 3) || evidence[4] != Read(states, state + 2)))
                throw new InvalidDataException("Conflicting last-event evidence.");
            int laneCount = checked((int)evidence[5]);
            if (laneCount > contexts)
                throw new InvalidDataException("Checkpoint vector exceeds admitted contexts.");
            int nonzero = 0;
            if (!isLast && sameEvent)
                foreach (ulong counter in vector) if (counter != 0) ++nonzero;
            if (!isLast && sameEvent && laneCount != nonzero)
                throw new InvalidDataException("Conflicting last-event vector extent.");
            for (int lane = 0; lane < laneCount; lane++)
            {
                ulong dimension = evidence[6 + lane * 2], counter = evidence[7 + lane * 2];
                if (dimension == 0 || dimension > (ulong)contexts || counter > evidence[1])
                    throw new InvalidDataException("Checkpoint vector lane outside its causal frontier.");
                int column = checked((int)dimension - 1);
                if (counter > Read(states, column * 11 + 2))
                    throw new InvalidDataException("Checkpoint vector refers to a future local event.");
                if (isLast) vector[column] = counter;
                else if (counter > vector[column] || (sameEvent && counter != vector[column]))
                    throw new InvalidDataException("Checkpoint root is not dominated by the emitter's last vector.");
            }
            if (isLast) ++established;
            expected.Clear();
        });
        if (established != contexts || Next(MemoryMarshal.Cast<byte, ulong>(root.Span)))
            throw new InvalidDataException("Missing checkpoint causal evidence.");
        // The last vector of each context must itself be dominated by
        // the restored global per-context sequence frontier (checked
        // above). Keep the candidate locked; no retention receipt here.
    }

    // Trusted staging-only validation. Scratch extents depend on public
    // admitted function and type capacities; neither allocation scales
    // with the number of historical events or private active frames.
    internal void ValidateStagedCheckpointFlow(ConfidentialPlaintextMemory memory)
    {
        if (Snapshot().Status != 3 ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidOperationException("Checkpoint flow validation requires locked guarded staging.");
        ulong run = schedule[0];
        ulong workCells = invoke("TemporalTypedMediumCheckpointFlowCells", [run, Address(control), 20]);
        if (workCells == 0 || workCells > 4096 * 69 + 65)
            throw new InvalidDataException("Invalid checkpoint flow scratch extent.");
        nint runAddress = unchecked((nint)(nuint)run);
        nint receipt = unchecked((nint)Marshal.ReadInt64(runAddress, 8));
        nint pool = unchecked((nint)Marshal.ReadInt64(receipt, 15 * 8));
        if (pool == 0)
            throw new InvalidDataException("Missing checkpoint type pool.");
        ulong capacity = unchecked((ulong)Marshal.ReadInt64(pool, 8));
        ulong wire = unchecked((ulong)Marshal.ReadInt64(pool, 3 * 8));
        ulong poolCells = invoke("TemporalTypedInternCells", [capacity, wire]);
        if (poolCells == 0 || poolCells > 5 + 8192 + 65536 * 9)
            throw new InvalidDataException("Invalid checkpoint flow interner scratch extent.");
        using var work = new ConfidentialPlaintextBuffer(checked((int)workCells * sizeof(ulong)), memory);
        using var clone = new ConfidentialPlaintextBuffer(checked((int)poolCells * sizeof(ulong)), memory);
        fixed (byte* workAddress = work.Span, cloneAddress = clone.Span)
            if (invoke("TemporalTypedMediumCheckpointStageFlow",
                [run, Address(control), 20, Address((nint)workAddress), workCells,
                 Address((nint)cloneAddress), poolCells]) != 1)
                throw new InvalidDataException("Restored stack differs from admitted static flow.");
    }


    internal void ValidateStagedCheckpointOrigins(ConfidentialPlaintextMemory memory)
    {
        if (Snapshot().Status != 3 ||
            memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidOperationException("Checkpoint origin validation requires locked guarded staging.");
        ulong run = schedule[0];
        ulong flowCells = invoke("TemporalTypedMediumCheckpointFlowCells", [run, Address(control), 20]);
        ulong originCells = invoke("TemporalTypedMediumCheckpointOriginCells", [run, Address(control), 20]);
        if (flowCells == 0 || flowCells > 4096 * 69 + 65 ||
            originCells == 0 || originCells > 2_000_000 + 4096 + 64 + 65536)
            throw new InvalidDataException("Invalid checkpoint provenance scratch extent.");
        nint receipt = unchecked((nint)Marshal.ReadInt64(unchecked((nint)(nuint)run), 8));
        nint pool = unchecked((nint)Marshal.ReadInt64(receipt, 15 * 8));
        if (pool == 0)
            throw new InvalidDataException("Missing checkpoint type pool.");
        ulong poolCells = invoke("TemporalTypedInternCells",
            [unchecked((ulong)Marshal.ReadInt64(pool, 8)), unchecked((ulong)Marshal.ReadInt64(pool, 24))]);
        if (poolCells == 0 || poolCells > 5 + 8192 + 65536 * 9)
            throw new InvalidDataException("Invalid checkpoint provenance interner extent.");
        using var flow = new ConfidentialPlaintextBuffer(checked((int)flowCells * sizeof(ulong)), memory);
        using var clone = new ConfidentialPlaintextBuffer(checked((int)poolCells * sizeof(ulong)), memory);
        using var work = new ConfidentialPlaintextBuffer(checked((int)originCells * sizeof(ulong)), memory);
        fixed (byte* flowAddress = flow.Span, cloneAddress = clone.Span, workAddress = work.Span)
            if (invoke("TemporalTypedMediumCheckpointStageOrigins",
                [run, Address(control), 20, Address((nint)flowAddress), flowCells,
                 Address((nint)cloneAddress), poolCells, Address((nint)workAddress), originCells]) != 1)
                throw new InvalidDataException("Restored initialization or designation origin differs from admitted provenance.");
    }

    internal MediumCheckpointLayout DescribeCheckpointLayout(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory)
    {
        using var frontier = CaptureCheckpointFrontier(heads, pin, memory);
        var f = MemoryMarshal.Cast<byte, ulong>(frontier.ReadOnlySpan);
        int contexts = checked((int)f[9]);
        ulong scalarCapacity = f[7];
        int Size(ConfidentialPlaintextBuffer buffer)
        {
            using (buffer) return buffer.ReadOnlySpan.Length / sizeof(ulong);
        }
        int activations = Size(CaptureCheckpointActivations(heads, pin, memory));
        int operands = Size(CaptureCheckpointOperands(heads, pin, memory, 1));
        int individuals = Size(CaptureCheckpointIndividuals(heads, pin, memory, 1));
        int loans = Size(CaptureCheckpointLoans(heads, pin, memory, 1));
        ulong locations, dynamicCapacity, designationCapacity;
        int staticCells, dynamicCells, designationHeader;
        using (var buffer = CaptureCheckpointSharedStatic(heads, pin, memory))
        {
            var cells = MemoryMarshal.Cast<byte, ulong>(buffer.ReadOnlySpan);
            locations = cells[3]; staticCells = cells.Length;
        }
        using (var buffer = CaptureCheckpointSharedDynamic(heads, pin, memory))
        {
            var cells = MemoryMarshal.Cast<byte, ulong>(buffer.ReadOnlySpan);
            dynamicCapacity = cells[2]; dynamicCells = cells.Length;
        }
        using (var buffer = CaptureCheckpointQueueChunk(heads, pin, memory, true, 0))
        {
            var cells = MemoryMarshal.Cast<byte, ulong>(buffer.ReadOnlySpan);
            designationHeader = cells.Length;
            designationCapacity = cells.Length == 1 ? 0 : cells[4];
        }
        int types = Size(CaptureCheckpointTypes(heads, pin, memory));
        return new(contexts, activations, operands, individuals, loans, staticCells,
            dynamicCells, locations, dynamicCapacity, scalarCapacity, designationHeader,
            designationCapacity, types);
    }

    // Section order and lengths are independently derived from the
    // admitted profile. Borrow exactly one sealed component at a time.
    // The consumer must stage all sections and abandon partial work.
    internal delegate void CheckpointSectionVisitor(MediumCheckpointSection section, ReadOnlySpan<byte> bytes);

    internal void VisitCheckpointSections(FileJournalHeadStore heads, JournalHeadCheckpoint pin,
        ConfidentialPlaintextMemory memory, MediumCheckpointLayout layout, CheckpointSectionVisitor visit)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(visit);
        var actual = DescribeCheckpointLayout(heads, pin, memory);
        if (!actual.Digest().AsSpan().SequenceEqual(layout.Digest()))
            throw new InvalidDataException("Checkpoint section layout differs from admission.");
        for (int i = 0; i < actual.Count; i++)
        {
            var section = actual[i];
            using var buffer = section.Kind switch
            {
                MediumCheckpointSectionKind.Admission => CaptureCheckpointAdmission(heads, pin, memory),
                MediumCheckpointSectionKind.Frontier => CaptureCheckpointFrontier(heads, pin, memory),
                MediumCheckpointSectionKind.Contexts => CaptureCheckpointContexts(heads, pin, memory),
                MediumCheckpointSectionKind.Activations => CaptureCheckpointActivations(heads, pin, memory),
                MediumCheckpointSectionKind.Operands => CaptureCheckpointOperands(heads, pin, memory, section.Index),
                MediumCheckpointSectionKind.Individuals => CaptureCheckpointIndividuals(heads, pin, memory, section.Index),
                MediumCheckpointSectionKind.Loans => CaptureCheckpointLoans(heads, pin, memory, section.Index),
                MediumCheckpointSectionKind.SharedStatic => CaptureCheckpointSharedStatic(heads, pin, memory),
                MediumCheckpointSectionKind.SharedDynamic => CaptureCheckpointSharedDynamic(heads, pin, memory),
                MediumCheckpointSectionKind.ScalarQueue => CaptureCheckpointQueueChunk(heads, pin, memory, false, section.Index),
                MediumCheckpointSectionKind.DesignationQueue => CaptureCheckpointQueueChunk(heads, pin, memory, true, section.Index),
                MediumCheckpointSectionKind.Types => CaptureCheckpointTypes(heads, pin, memory),
                _ => throw new InvalidDataException("Unknown checkpoint section.")
            };
            if (buffer.ReadOnlySpan.Length != checked(section.Cells * sizeof(ulong)))
                throw new InvalidDataException("Checkpoint section extent changed.");
            visit(section, buffer.ReadOnlySpan);
        }
        using var finalBoundary = CaptureCheckpointFrontier(heads, pin, memory);
    }


    // Independent historical shared medium projection. The original
    // admitted bytes remain immutable; no live table is modified.
    internal sealed class CheckpointMediumHistory : IDisposable
    {
        private readonly InvokeEntry invoke;
        private readonly ulong receipt;
        private readonly ConfidentialPlaintextBuffer table, dynamicTable, work;
        private const int InitCells = 69894;
        private bool staticSeeded, dynamicSeeded, applied, seeding;

        internal CheckpointMediumHistory(InvokeEntry invoke, ulong receipt,
            int staticCells, int dynamicCells, ConfidentialPlaintextMemory memory)
        {
            this.invoke = invoke; this.receipt = receipt;
            table = new(checked(staticCells * sizeof(ulong)), memory);
            try
            {
                dynamicTable = new(checked(dynamicCells * sizeof(ulong)), memory);
                try { work = new(InitCells * sizeof(ulong), memory); }
                catch { dynamicTable.Dispose(); throw; }
            }
            catch { table.Dispose(); throw; }
            try
            {
                fixed (byte* a = table.Span)
                fixed (byte* b = dynamicTable.Span)
                fixed (byte* scratch = work.Span)
                    if (invoke("TemporalTypedMediumHistoryInit", [receipt,
                        Address((nint)a), (ulong)staticCells, Address((nint)b), (ulong)dynamicCells,
                        Address((nint)scratch), InitCells]) != 1)
                        throw new InvalidDataException("Could not reconstruct admitted shared medium genesis.");
                work.Span.Clear();
            }
            catch { Dispose(); throw; }
        }


        // The image must come from the verified predecessor manifest,
        // under its complete-state authority. Check its immutable
        // admission against genesis, never import a pointer or a grant.
        // On any failure discard this entire disposable projection.
        internal void SeedSection(MediumCheckpointSection section, ReadOnlySpan<byte> bytes, ulong ordinal)
        {
            if (applied || ordinal == 0 || section.Index != 0 ||
                bytes.Length != checked(section.Cells * sizeof(ulong)))
                throw new InvalidDataException("Invalid incremental shared medium seed.");
            seeding = true;
            var image = MemoryMarshal.Cast<byte, ulong>(bytes);
            if (section.Kind == MediumCheckpointSectionKind.SharedStatic)
            {
                var target = MemoryMarshal.Cast<byte, ulong>(table.Span);
                if (staticSeeded || dynamicSeeded || image.Length != target.Length ||
                    !image[..5].SequenceEqual(target[..5]))
                    throw new InvalidDataException("Static seed differs from admitted medium.");
                int locations = checked((int)target[3]);
                int grants = checked(5 + locations * 6);
                if (!image[grants..].SequenceEqual(target[grants..]))
                    throw new InvalidDataException("Static seed differs from admitted grants.");
                for (int i = 0; i < locations; ++i)
                {
                    int at = 5 + i * 6;
                    var row = image.Slice(at, 6);
                    if ((row[0] != 0 && row[0] != (ulong)i + 1) ||
                        row[1] != target[at + 1] || row[2] != target[at + 2] ||
                        row[5] > ordinal ||
                        (row[0] == 0
                            ? row[3] != 0 || row[5] == 0 || row[4] >= row[5]
                            : row[4] > row[5] ||
                              (row[4] == 0 && (row[5] != 0 || row[3] != target[at + 3]))))
                        throw new InvalidDataException("Invalid static lifetime seed.");
                }
                for (int i = 0; i < locations; ++i)
                {
                    int at = 5 + i * 6;
                    target[at] = image[at];
                    image.Slice(at + 3, 3).CopyTo(target.Slice(at + 3, 3));
                }
                staticSeeded = true;
                return;
            }
            if (section.Kind != MediumCheckpointSectionKind.SharedDynamic || !staticSeeded || dynamicSeeded)
                throw new InvalidDataException("Invalid incremental shared section order.");
            var dynamic = MemoryMarshal.Cast<byte, ulong>(dynamicTable.Span);
            if (image.Length != dynamic.Length || image[0] != 1 || image[1] != 0 ||
                image[2] != dynamic[2] || image[4] != dynamic[4] || image[5] != dynamic[5] ||
                image[3] > image[2] || image[6] > image[5] || image[6] < image[3] ||
                image[7] > ordinal || (image[3] == 0) != (image[7] == 0))
                throw new InvalidDataException("Dynamic seed differs from admitted medium.");
            int capacity = checked((int)dynamic[2]), issued = checked((int)image[3]);
            int authorities = checked((int)dynamic[4]), resolved = checked((int)image[6]);
            int authorityBase = checked(8 + capacity * 7);
            int resolutionBase = checked(authorityBase + authorities * 8);
            ulong staticCount = MemoryMarshal.Cast<byte, ulong>(table.ReadOnlySpan)[3];
            ulong consumed = 0;
            for (int i = 0; i < capacity; ++i)
            {
                var row = image.Slice(8 + i * 7, 7);
                if (i >= issued)
                {
                    foreach (ulong value in row)
                        if (value != 0) throw new InvalidDataException("Dirty vacant dynamic location.");
                    continue;
                }
                if ((row[0] != 0 && row[0] != staticCount + (ulong)i + 1) ||
                    row[1] == 0 || row[2] == 0 || row[5] == 0 || row[5] > ordinal ||
                    row[4] >= row[5] ||
                    (row[0] == 0 ? row[3] != 0 || row[6] <= row[5] || row[6] > image[7] : row[6] != 0))
                    throw new InvalidDataException("Invalid dynamic lifetime seed.");
            }
            for (int i = 0; i < authorities; ++i)
            {
                int at = authorityBase + i * 8;
                if (!image.Slice(at, 6).SequenceEqual(dynamic.Slice(at, 6)) ||
                    image[at + 7] != dynamic[at + 7] || image[at + 6] > dynamic[at + 6])
                    throw new InvalidDataException("Dynamic seed differs from admitted creation authority.");
                consumed += dynamic[at + 6] - image[at + 6];
            }
            if (consumed != (ulong)issued)
                throw new InvalidDataException("Dynamic seed violates lifetime quota conservation.");
            for (int i = 0; i < checked((int)dynamic[5]); ++i)
            {
                var row = image.Slice(resolutionBase + i * 5, 5);
                if (i >= resolved)
                {
                    foreach (ulong value in row)
                        if (value != 0) throw new InvalidDataException("Dirty vacant dynamic resolution.");
                }
                else if (row[0] == 0 || row[0] > MemoryMarshal.Cast<byte, ulong>(table.ReadOnlySpan)[1] ||
                    row[1] <= staticCount || row[1] - staticCount > (ulong)issued ||
                    (row[2] == 0 && row[3] == 0) || row[4] > 15)
                    throw new InvalidDataException("Invalid retained dynamic resolution.");
            }
            // Exact resolution lineage is certified by the predecessor's
            // historical verification. Do not invent a new authority.
            // Copy only mutable cells, preserving the fresh native link.
            image.Slice(8, capacity * 7).CopyTo(dynamic.Slice(8, capacity * 7));
            for (int i = 0; i < authorities; ++i)
                dynamic[authorityBase + i * 8 + 6] = image[authorityBase + i * 8 + 6];
            image[resolutionBase..].CopyTo(dynamic[resolutionBase..]);
            dynamic[3] = image[3]; dynamic[6] = image[6]; dynamic[7] = image[7];
            dynamicSeeded = true;
        }

        internal void RequireCompleteSeed()
        {
            if (!staticSeeded || !dynamicSeeded)
                throw new InvalidDataException("Incomplete incremental shared medium seed.");
        }

        internal void Apply(ReadOnlySpan<ulong> row)
        {
            if (seeding) RequireCompleteSeed();
            applied = true;
            fixed (byte* a = table.Span)
            fixed (byte* b = dynamicTable.Span)
            fixed (byte* scratch = work.Span)
            fixed (ulong* input = row)
                if (invoke("TemporalTypedMediumHistoryApply", [receipt, Address((nint)a),
                    Address((nint)b), Address((nint)input), Address((nint)scratch), 13]) != 1)
                    throw new InvalidDataException("Shared medium history differs from authenticated event.");
        }

        internal void Compare(MediumCheckpointSection section, ReadOnlySpan<byte> bytes)
        {
            bool equal = section.Kind == MediumCheckpointSectionKind.SharedStatic
                ? bytes.SequenceEqual(table.ReadOnlySpan)
                : section.Kind == MediumCheckpointSectionKind.SharedDynamic &&
                    bytes.Length == dynamicTable.ReadOnlySpan.Length &&
                    bytes[..8].SequenceEqual(dynamicTable.ReadOnlySpan[..8]) &&
                    BinaryIsZero(bytes[8..16]) &&
                    bytes[16..].SequenceEqual(dynamicTable.ReadOnlySpan[16..]);
            if (!equal) throw new InvalidDataException("Captured shared medium differs from reconstructed history.");
        }

        private static bool BinaryIsZero(ReadOnlySpan<byte> bytes)
        {
            foreach (byte value in bytes) if (value != 0) return false;
            return true;
        }

        public void Dispose()
        {
            try { work.Dispose(); }
            finally { try { dynamicTable.Dispose(); } finally { table.Dispose(); } }
        }
    }

    internal CheckpointMediumHistory CreateCheckpointMediumHistory(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory)
    {
        using var a = CaptureCheckpointSharedStatic(heads, pin, memory);
        using var b = CaptureCheckpointSharedDynamic(heads, pin, memory);
        return new(invoke, Cell(14), a.ReadOnlySpan.Length / sizeof(ulong),
            b.ReadOnlySpan.Length / sizeof(ulong), memory);
    }

    // Capacity-derived policy; callers need not guess the number of roots.
    // The archive capacity determines the encrypted evidence lane extent.
    internal MediumCheckpointEvidenceStore CreateCheckpointEvidenceStore(string directory,
        IJournalBlockStore blocks, Guid evidenceId, FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, MediumJournalVectorArchive archive, ReadOnlySpan<byte> masterKey,
        ConfidentialPlaintextMemory memory, IJournalDirectoryBarrier? barrier = null)
    {
        if (mode != NativeMediumJournalMode.Public)
            throw new UnauthorizedAccessException("Public evidence requires public admission.");
        archive.RequireCheckpointSource(heads, pin);
        var layout = DescribeCheckpointLayout(heads, pin, memory);
        return new(directory, blocks, evidenceId, heads.JournalId, pin, archive.Checkpoint,
            layout.Contexts, layout.EvidenceSlots, masterKey, memory, barrier: barrier);
    }

    internal MediumCheckpointEvidenceStore CreateCheckpointEvidenceStore(string directory,
        IJournalBlockStore blocks, Guid evidenceId, FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialMediumVectorArchive archive, ReadOnlySpan<byte> masterKey,
        ConfidentialPlaintextMemory memory, ConfidentialMediumReplayAuthority access,
        IJournalDirectoryBarrier? barrier = null)
    {
        if (mode != NativeMediumJournalMode.Confidential)
            throw new UnauthorizedAccessException("Confidential evidence requires confidential admission.");
        archive.RequireCheckpointSource(heads, pin, memory);
        archive.RequireEvidenceAuthority(access);
        var layout = DescribeCheckpointLayout(heads, pin, memory);
        return new(directory, blocks, evidenceId, heads.JournalId, pin, archive.Checkpoint,
            archive.LaneCapacity, layout.EvidenceSlots, masterKey, memory, access, barrier);
    }

    private ConfidentialPlaintextBuffer CaptureCheckpointPart(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, ConfidentialPlaintextMemory memory, int part, ulong context = 0)
    {
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(pin);
        if (rootRepairOnly || mode is not (NativeMediumJournalMode.Public or NativeMediumJournalMode.Confidential) ||
            heads.RowWidth != Width || memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidOperationException("Checkpoint capture requires an admitted publication session and guarded memory.");
        var state = Snapshot();
        if (state.Status != 1 || state.LastOrdinal == 0 || state.LastOrdinal != pin.LastOrdinal ||
            state.Count != 0)
            throw new InvalidOperationException("Checkpoint capture requires an acknowledged durable boundary.");
        if (publicationFrontier is null || heads.JournalId != publicationJournal ||
            !SameCheckpoint(publicationFrontier(), pin))
            throw new InvalidOperationException("Checkpoint capture requires the exact bound publication frontier.");
        var admitted = heads.OpenCheckpoint(pin.Generation, pin.Digest);
        if (!SameCheckpoint(admitted, pin) || admitted.LastOrdinal != state.LastOrdinal ||
            heads.ReadNext(admitted) is not null)
            throw new InvalidOperationException("Checkpoint capture requires the latest admitted journal head.");
        // Verify the live continuation still belongs to this exact
        // host binding. Addresses are used only for validation.
        for (int i = 0; i < 9; i++)
        {
            // Control 5..13: run, states, queue, effect, fuel, extents.
            int scheduleIndex = i switch
            {
                0 => 0, 1 => 2, 2 => 4, 3 => 7, 4 => 1,
                5 => 3, 6 => 5, 7 => 6, _ => 8
            };
            if (Cell(5 + i) != schedule[scheduleIndex])
                throw new InvalidDataException("Checkpoint continuation binding changed.");
        }
        ulong contextCount = Cell(15);
        if (contextCount is 0 or > 128 || contextCount > schedule[3] / 11)
            throw new InvalidDataException("Invalid checkpoint context extent.");
        // Frame stride is an admitted public resource extent, not the
        // private current depth. Keep the output allocation fixed.
        int ActivationCells()
        {
            nint run = unchecked((nint)(nuint)schedule[0]);
            ulong stride = unchecked((ulong)Marshal.ReadInt64(run, 4 * sizeof(ulong)));
            if (stride is < 9 or > 517 || (stride - 5) % 4 != 0)
                throw new InvalidDataException("Invalid checkpoint activation stride.");
            return checked((int)(contextCount * stride));
        }
        int OperandCells()
        {
            if (context == 0 || context > contextCount)
                throw new ArgumentOutOfRangeException(nameof(context));
            int frameStride = ActivationCells() / checked((int)contextCount);
            return checked((frameStride - 5) / 4 * (130 + 384));
        }
        int IndividualCells()
        {
            if (context == 0 || context > contextCount)
                throw new ArgumentOutOfRangeException(nameof(context));
            nint run = unchecked((nint)(nuint)schedule[0]);
            ulong stride = unchecked((ulong)Marshal.ReadInt64(run, 6 * sizeof(ulong)));
            if (stride is < 10 or > 393220 || (stride - 4) % 6 != 0)
                throw new InvalidDataException("Invalid checkpoint individual stride.");
            return checked((int)stride);
        }
        int SharedCells()
        {
            ulong count = invoke("TemporalTypedMediumCheckpointSharedCells",
                [Address(control), 20, admitted.LastOrdinal, context]);
            if (count == 0 || count > (context == 0 ? 30725UL : 475144UL))
                throw new InvalidDataException("Invalid checkpoint shared medium extent.");
            return checked((int)count);
        }
        int LoanCells()
        {
            if (context == 0 || context > contextCount)
                throw new ArgumentOutOfRangeException(nameof(context));
            nint run = unchecked((nint)(nuint)schedule[0]);
            ulong stride = unchecked((ulong)Marshal.ReadInt64(run, 8 * sizeof(ulong)));
            if (stride is < 11 or > 458756 || (stride - 4) % 7 != 0)
                throw new InvalidDataException("Invalid checkpoint loan stride.");
            return checked((int)stride);
        }
        int QueueCells()
        {
            if (context > 16) throw new ArgumentOutOfRangeException(nameof(context));
            ulong count = invoke("TemporalTypedMediumCheckpointQueueCells",
                [Address(control), 20, admitted.LastOrdinal, (ulong)(part - 8), context]);
            if (count == 0 || count > 458752)
                throw new InvalidDataException("Invalid checkpoint queue chunk extent.");
            return checked((int)count);
        }
        int TypeCells()
        {
            ulong count = invoke("TemporalTypedMediumCheckpointTypesCells",
                [Address(control), 20, admitted.LastOrdinal]);
            if (count == 0 || count > 466948)
                throw new InvalidDataException("Invalid checkpoint type extent.");
            return checked((int)count);
        }
        var (entry, cells) = part switch
        {
            0 => ("TemporalTypedMediumCheckpointFrontier", CheckpointFrontierCells),
            1 => ("TemporalTypedMediumCheckpointContexts", checked((int)contextCount * 11)),
            2 => ("TemporalTypedMediumCheckpointActivations", ActivationCells()),
            3 => ("TemporalTypedMediumCheckpointOperands", OperandCells()),
            4 => ("TemporalTypedMediumCheckpointIndividuals", IndividualCells()),
            5 or 6 => ("TemporalTypedMediumCheckpointShared", SharedCells()),
            7 => ("TemporalTypedMediumCheckpointLoans", LoanCells()),
            8 or 9 => ("TemporalTypedMediumCheckpointQueue", QueueCells()),
            10 => ("TemporalTypedMediumCheckpointTypes", TypeCells()),
            _ => throw new ArgumentOutOfRangeException(nameof(part))
        };
        var result = new ConfidentialPlaintextBuffer(cells * sizeof(ulong), memory);
        try
        {
            fixed (byte* destination = result.Span)
            {
                ulong status = part switch
                {
                    8 or 9 => invoke(entry, [Address(control), 20, admitted.LastOrdinal, (ulong)(part - 8), context, Address((nint)destination), (ulong)cells]),
                    3 or 4 or 5 or 6 or 7 => invoke(entry, [Address(control), 20, admitted.LastOrdinal, context, Address((nint)destination), (ulong)cells]),
                    _ => invoke(entry, [Address(control), 20, admitted.LastOrdinal, Address((nint)destination), (ulong)cells])
                };
                if (status != 1)
                    throw new InvalidDataException("Native checkpoint component capture failed.");
            }
            result.SealReadOnly();
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal ulong Advance()
    {
        if (rootRepairOnly || Snapshot().Status is not (0 or 1))
            throw new InvalidOperationException("Native session is suspended.");
        return invoke("TemporalTypedScheduleMediumPaged", schedule);
    }

    internal ulong Route()
    {
        if (Snapshot().Status != 5 || mode is NativeMediumJournalMode.PublicReplay or NativeMediumJournalMode.ConfidentialReplay)
            return 0;
        return invoke("TemporalTypedJournalProviderRoute", [Address(control), 20]);
    }

    internal void ReadEdges(Span<ulong> ordinals)
    {
        if (ordinals.Length != 4 || Snapshot().Status != 4)
            throw new InvalidOperationException("No provisional causal window.");
        var row = new ReadOnlySpan<ulong>((void*)window, Width);
        ordinals[0] = row[12]; ordinals[1] = row[14];
        ordinals[2] = row[21]; ordinals[3] = row[22];
    }

    internal bool Resolve(ReadOnlySpan<ulong> rows)
    {
        if (rows.Length != 4 * Width || Snapshot().Status != 4) return false;
        fixed (ulong* ptr = rows)
        {
            Span<ulong> args = stackalloc ulong[7];
            args[0] = Address(control); args[1] = 20; args[2] = Address(window);
            for (int i = 0; i < 4; i++)
                args[i + 3] = rows[i * Width + 4] == 0 ? 0 : Address((nint)(ptr + i * Width));
            return invoke("TemporalTypedMediumPagedResolve", args) == 5;
        }
    }

    internal void ReadWindow(Span<ulong> destination)
    {
        var s = Snapshot();
        if (s.Status != 5 || destination.Length != (int)s.Count * Width)
            throw new InvalidOperationException("No exact admitted publication window.");
        new ReadOnlySpan<ulong>((void*)window, destination.Length).CopyTo(destination);
    }

    // Trusted caller supplies the session identity and exact protected
    // predecessors from its admitted archive. No export to managed
    // lane arrays, no acknowledgement and no execution advancement.
    internal ConfidentialVectorLanes ProjectConfidentialPending(Guid session, ulong index,
        ReadOnlySpan<ConfidentialVectorLanes?> parents, int publicCapacity,
        ConfidentialPlaintextMemory memory)
    {
        if (rootRepairOnly || mode is not (NativeMediumJournalMode.Confidential or NativeMediumJournalMode.ConfidentialReplay))
            throw new InvalidOperationException("Protected projection requires an admitted confidential session.");
        var state = Snapshot();
        if (state.Status != 5 || index >= state.Count)
            throw new InvalidOperationException("No resolved pending vector event.");
        var row = new ReadOnlySpan<ulong>((void*)(window + checked((int)index * Width * 8)), Width);
        return ConfidentialMediumVectorProjector.Project(invoke, session, row, parents,
            publicCapacity, memory, control, index);
    }

    private bool Compare(string entry, ReadOnlySpan<ulong> expected, ulong last)
    {
        var s = Snapshot();
        if (s.Status != 5 || s.LastOrdinal != last || expected.Length != (int)s.Count * Width)
            return false;
        // The native ABI borrows the exact protected span directly.
        // No secret bytes are marshalled into arrays, strings or files.
        fixed (ulong* ptr = expected)
            return invoke(entry, [Address(control), 20, Address((nint)ptr), (ulong)expected.Length, last]) == 1;
    }

    internal bool AcknowledgePublic(ReadOnlySpan<ulong> expected, ulong last) =>
        Route() == 1 && Compare("TemporalTypedJournalProviderAcknowledgePublicRows", expected, last);

    internal bool AcknowledgeSecret(ReadOnlySpan<ulong> expected, ulong last) =>
        Route() == 2 && Compare("TemporalTypedJournalProviderAcknowledgeSecret", expected, last);

    internal bool MatchReplay(ReadOnlySpan<ulong> expected, ulong last) =>
        !rootRepairOnly && (mode is NativeMediumJournalMode.PublicReplay or NativeMediumJournalMode.ConfidentialReplay) &&
        Compare("TemporalTypedMediumPagedReplayMatch", expected, last);

    internal MediumJournalPublicationDriver Publish(PublicMediumJournalBridge bridge)
    {
        if (mode != NativeMediumJournalMode.Public) throw new InvalidOperationException("Wrong native mode.");
        return BindPublication(new(bridge, Snapshot, Advance, Route, ReadEdges, Resolve, ReadWindow, AcknowledgePublic),
            bridge.JournalId, () => bridge.CleanCheckpoint);
    }

    internal MediumJournalPublicationDriver Publish(MixedMediumJournalBridge bridge, ConfidentialJournalRoute route)
    {
        if (mode != NativeMediumJournalMode.Confidential) throw new InvalidOperationException("Wrong native mode.");
        return BindPublication(new(bridge, route, Snapshot, Advance, Route, ReadEdges, Resolve, ReadWindow,
            AcknowledgePublic, AcknowledgeSecret), bridge.JournalId, () => bridge.CleanCheckpoint);
    }

    internal MediumJournalReplayDriver Replay(PublicMediumJournalReplay cursor)
    {
        if (mode != NativeMediumJournalMode.PublicReplay || rootRepairOnly) throw new InvalidOperationException("Wrong native mode.");
        return new(cursor, Snapshot, Advance, ReadEdges, Resolve, MatchReplay);
    }

    internal MediumJournalReplayDriver Replay(ConfidentialMediumJournalReplay cursor)
    {
        if (mode != NativeMediumJournalMode.ConfidentialReplay || rootRepairOnly) throw new InvalidOperationException("Wrong native mode.");
        return new(cursor, Snapshot, Advance, ReadEdges, Resolve, MatchReplay);
    }
    // Repair uses a disposable, freshly admitted replay session solely to
    // regenerate the initial public root window. It never executes a turn,
    // acknowledges the window or promotes this session. Re-admit after
    // success or failure; recover the latest durable head before retry.
    internal JournalHeadCheckpoint RepairInitialRoots(FileJournalHeadStore heads,
        JournalHeadCheckpoint pin, string stagingDirectory, JournalStorageAccess access)
    {
        if (mode is not (NativeMediumJournalMode.PublicReplay or NativeMediumJournalMode.ConfidentialReplay) ||
            rootRepairOnly || recovery is not null || Snapshot().Status != 0)
            throw new InvalidOperationException("Root repair requires a fresh replay session.");
        rootRepairOnly = true;
        if (invoke("TemporalTypedScheduleMediumPaged", schedule) != 5)
            throw new InvalidDataException("Cannot regenerate admitted root window.");
        var state = Snapshot();
        if (state.Status != 5 || Cell(2) != 0 || Cell(4) != 0 ||
            state.Count != Cell(15) || state.LastOrdinal != state.Count)
            throw new InvalidDataException("Only initial public roots may be repaired.");
        // The entire initial root metadata must already be admitted public,
        // including for confidential sessions. Never export execution rows.
        var roots = new ReadOnlySpan<ulong>((void*)window, checked((int)state.Count * Width));
        return MediumJournalRecovery.RepairInitialRoots(heads, pin, roots, stagingDirectory, access);
    }

    internal MediumJournalReplayDriver Recover(PublicMediumJournalReplay cursor)
    {
        if (mode != NativeMediumJournalMode.PublicReplay || rootRepairOnly || recovery is not null || Snapshot().Status != 0)
            throw new InvalidOperationException("Recovery requires a fresh replay session.");
        return recovery = new(cursor, Snapshot, Advance, ReadEdges, Resolve, MatchReplay, stopAtPrefix: true);
    }

    internal MediumJournalReplayDriver Recover(ConfidentialMediumJournalReplay cursor)
    {
        if (mode != NativeMediumJournalMode.ConfidentialReplay || rootRepairOnly || recovery is not null || Snapshot().Status != 0)
            throw new InvalidOperationException("Recovery requires a fresh confidential replay session.");
        return recovery = new(cursor, Snapshot, Advance, ReadEdges, Resolve, MatchReplay, stopAtPrefix: true);
    }

    // Only the exact cursor owned by this session may authorize the change.
    // The writer must have independently reopened the identical head and
    // exclusive journal custody. No ordinal-only or guest-issued receipt.
    private ulong Promote(Guid journal, JournalHeadCheckpoint current, NativeMediumJournalMode expected)
    {
        if (mode != expected || recovery is not { PrefixMatched: true } proof)
            throw new InvalidOperationException("No completed prefix recovery.");
        var pin = proof.Checkpoint;
        var s = Snapshot();
        if (proof.JournalId != journal || !SameCheckpoint(pin, current) || proof.Matched != current.LastOrdinal ||
            s.LastOrdinal != current.LastOrdinal || s.Count != 0 ||
            (s.LastOrdinal == 0 ? s.Status != 0 : s.Status != 1))
            throw new InvalidOperationException("Recovered continuation and writer checkpoint differ.");
        if (invoke("TemporalTypedMediumPagedPromoteRecovery", [Address(control), 20, s.LastOrdinal]) != 1)
            throw new InvalidOperationException("Native recovery promotion failed.");
        mode = expected == NativeMediumJournalMode.PublicReplay
            ? NativeMediumJournalMode.Public : NativeMediumJournalMode.Confidential;
        recovery = null;
        return s.LastOrdinal;
    }

    internal MediumJournalPublicationDriver Resume(PublicMediumJournalBridge bridge)
    {
        var frontier = bridge.CleanCheckpoint;
        var dependency = suffixCheckpoint?.BindDescendantClockReader(suffixManifest!, suffixSource!,
            bridge.JournalId, frontier, null, bridge.TryReadDependency);
        ulong ordinal = Promote(bridge.JournalId, frontier, NativeMediumJournalMode.PublicReplay);
        return BindPublication(new(bridge, Snapshot, Advance, Route, ReadEdges, Resolve, ReadWindow,
            AcknowledgePublic, ordinal, dependency), bridge.JournalId, () => bridge.CleanCheckpoint);
    }

    internal MediumJournalPublicationDriver Resume(MixedMediumJournalBridge bridge, ConfidentialJournalRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route.Memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidOperationException("Confidential recovery requires protected memory.");
        var frontier = bridge.CleanCheckpoint;
        var dependency = suffixCheckpoint?.BindDescendantClockReader(suffixManifest!, suffixSource!,
            bridge.JournalId, frontier, route, bridge.TryReadDependency);
        ulong ordinal = Promote(bridge.JournalId, frontier, NativeMediumJournalMode.ConfidentialReplay);
        return BindPublication(new(bridge, route, Snapshot, Advance, Route, ReadEdges, Resolve, ReadWindow,
            AcknowledgePublic, AcknowledgeSecret, ordinal, dependency), bridge.JournalId, () => bridge.CleanCheckpoint);
    }


    // Direct restoration trusts the authenticated, publication-bound
    // checkpoint produced by this runtime under exclusive host custody.
    // Structural and causal staging checks are not independent replay
    // of arbitrary historical instructions. No guest or untrusted
    // checkpoint signer is authorized to call this host boundary.
    // All checks and activation occur in one synchronous operation:
    // no separately reusable staging receipt and no intervening caller.
    private ulong ActivateCheckpoint(MediumCheckpointStore checkpoint, JournalHeadCheckpoint pin,
        JournalHeadCheckpoint frontier, Func<JournalHeadCheckpoint> cleanFrontier,
        NativeMediumJournalMode expected, bool replayMode = false)
    {
        if (mode != expected || publicationFrontier is not null || rootRepairOnly ||
            recovery is not null || Snapshot().Status != 0)
            throw new InvalidOperationException("Checkpoint activation requires a fresh prepared session.");
        StageCheckpointScheduler(checkpoint, pin);
        // Recheck the manifest authority and exact writer head after the
        // complete import, immediately before changing the native markers.
        _ = checkpoint.OpenComplete(pin);
        var staged = Snapshot();
        if (!SameCheckpoint(frontier, cleanFrontier()) || staged.Status != 3 ||
            staged.LastOrdinal != frontier.LastOrdinal || staged.Count != 0 ||
            invoke(replayMode ? "TemporalTypedMediumCheckpointActivateReplay" : "TemporalTypedMediumCheckpointActivate",
                [schedule[0], Address(control), 20, frontier.LastOrdinal, (ulong)mode]) != 1)
            throw new InvalidOperationException("Checkpoint activation frontier differs from the validated state.");
        if (replayMode)
            mode = expected == NativeMediumJournalMode.Public
                ? NativeMediumJournalMode.PublicReplay : NativeMediumJournalMode.ConfidentialReplay;
        return frontier.LastOrdinal;
    }

    internal MediumJournalPublicationDriver RestoreFromCheckpoint(PublicMediumJournalBridge bridge,
        MediumCheckpointStore checkpoint, JournalHeadCheckpoint pin)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(checkpoint);
        var frontier = bridge.CleanCheckpoint;
        var dependency = checkpoint.BindRetainedClockReader(pin, bridge.JournalId,
            frontier, null, bridge.TryReadDependency);
        ulong ordinal = ActivateCheckpoint(checkpoint, pin, frontier, () => bridge.CleanCheckpoint,
            NativeMediumJournalMode.Public);
        return BindPublication(new(bridge, Snapshot, Advance, Route, ReadEdges, Resolve, ReadWindow,
            AcknowledgePublic, ordinal, dependency), bridge.JournalId, () => bridge.CleanCheckpoint);
    }

    internal MediumJournalPublicationDriver RestoreFromCheckpoint(MixedMediumJournalBridge bridge,
        ConfidentialJournalRoute route, MediumCheckpointStore checkpoint, JournalHeadCheckpoint pin)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(checkpoint);
        var frontier = bridge.CleanCheckpoint;
        var dependency = checkpoint.BindRetainedClockReader(pin, bridge.JournalId,
            frontier, route, bridge.TryReadDependency);
        ulong ordinal = ActivateCheckpoint(checkpoint, pin, frontier, () => bridge.CleanCheckpoint,
            NativeMediumJournalMode.Confidential);
        return BindPublication(new(bridge, route, Snapshot, Advance, Route, ReadEdges, Resolve, ReadWindow,
            AcknowledgePublic, AcknowledgeSecret, ordinal, dependency), bridge.JournalId, () => bridge.CleanCheckpoint);
    }

    // Restore the authenticated semantic prefix, then compare only the
    // committed suffix. A fresh publication-mode admission is needed for
    // staging; activation changes the policy to comparison-only atomically.
    // The cursor cannot publish. Normal Resume requires PrefixMatched and
    // rebinds old dependencies to the retained checkpoint automatically.
    internal MediumJournalReplayDriver RecoverFromCheckpoint(FileJournalHeadStore sourceHeads,
        JournalHeadCheckpoint target, MediumCheckpointStore checkpoint, JournalHeadCheckpoint pin,
        ConfidentialMediumReplayAuthority? authority = null)
    {
        ArgumentNullException.ThrowIfNull(sourceHeads);
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (mode != (authority is null ? NativeMediumJournalMode.Public : NativeMediumJournalMode.Confidential) ||
            recovery is not null || rootRepairOnly || Snapshot().Status != 0)
            throw new InvalidOperationException("Checkpoint suffix recovery requires fresh admission.");
        PublicMediumJournalReplay? clear = authority is null ? new(sourceHeads, target) : null;
        ConfidentialMediumJournalReplay? secret = authority is null ? null : new(sourceHeads, target, authority);
        if (!SameCheckpoint(clear?.Checkpoint ?? secret!.Checkpoint, target))
            throw new InvalidDataException("Checkpoint replay target differs.");
        JournalHeadCheckpoint basis;
        var dependency = clear is not null
            ? clear.BeginCheckpointSuffix(checkpoint, pin, out basis)
            : secret!.BeginCheckpointSuffix(checkpoint, pin, out basis);
        ulong ordinal = ActivateCheckpoint(checkpoint, pin, basis,
            () => checkpoint.RequireReplayAncestor(pin, sourceHeads, target), mode, replayMode: true);
        suffixCheckpoint = checkpoint;
        suffixManifest = pin;
        suffixSource = sourceHeads;
        return recovery = clear is not null
            ? new(clear, Snapshot, Advance, ReadEdges, Resolve, MatchReplay, stopAtPrefix: true,
                initialMatched: ordinal, retainedDependency: dependency)
            : new(secret!, Snapshot, Advance, ReadEdges, Resolve, MatchReplay, stopAtPrefix: true,
                initialMatched: ordinal, retainedDependency: dependency);
    }

    // The full-prefix replay alternative remains available. Bind the
    // retained reader before changing native mode, and keep the supplied
    // checkpoint/evidence stores alive for the publication driver's life.
    internal MediumJournalPublicationDriver Resume(PublicMediumJournalBridge bridge,
        MediumCheckpointStore checkpoint, JournalHeadCheckpoint checkpointPin)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (suffixCheckpoint is not null)
        {
            if (!ReferenceEquals(checkpoint, suffixCheckpoint) || !SameCheckpoint(checkpointPin, suffixManifest!))
                throw new InvalidOperationException("Cannot replace the suffix recovery anchor.");
            return Resume(bridge);
        }
        var frontier = bridge.CleanCheckpoint;
        var dependency = checkpoint.BindRetainedClockReader(checkpointPin, bridge.JournalId,
            frontier, null, bridge.TryReadDependency);
        ulong ordinal = Promote(bridge.JournalId, frontier, NativeMediumJournalMode.PublicReplay);
        return BindPublication(new(bridge, Snapshot, Advance, Route, ReadEdges, Resolve, ReadWindow,
            AcknowledgePublic, ordinal, dependency), bridge.JournalId, () => bridge.CleanCheckpoint);
    }

    internal MediumJournalPublicationDriver Resume(MixedMediumJournalBridge bridge, ConfidentialJournalRoute route,
        MediumCheckpointStore checkpoint, JournalHeadCheckpoint checkpointPin)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        ArgumentNullException.ThrowIfNull(route);
        if (route.Memory is not (ConfidentialPlaintextMemory.Guarded or ConfidentialPlaintextMemory.GuardedLocked))
            throw new InvalidOperationException("Confidential recovery requires protected memory.");
        if (suffixCheckpoint is not null)
        {
            if (!ReferenceEquals(checkpoint, suffixCheckpoint) || !SameCheckpoint(checkpointPin, suffixManifest!))
                throw new InvalidOperationException("Cannot replace the suffix recovery anchor.");
            return Resume(bridge, route);
        }
        var frontier = bridge.CleanCheckpoint;
        var dependency = checkpoint.BindRetainedClockReader(checkpointPin, bridge.JournalId,
            frontier, route, bridge.TryReadDependency);
        ulong ordinal = Promote(bridge.JournalId, frontier, NativeMediumJournalMode.ConfidentialReplay);
        return BindPublication(new(bridge, route, Snapshot, Advance, Route, ReadEdges, Resolve, ReadWindow,
            AcknowledgePublic, AcknowledgeSecret, ordinal, dependency), bridge.JournalId, () => bridge.CleanCheckpoint);
    }
}
