using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ubytec.Language.Portable;

/// <summary>Derived classified-public causal surfaces in a dedicated
/// append-only directory. UCP0 pages are published before authenticated
/// root tables. The event journal remains authoritative. Never attach
/// this directory to the legacy journal retirement walker.</summary>
internal sealed partial class MediumJournalBoundaryArchive : IDisposable
{
    private const int ArchiveWidth = 19, HeaderBytes = 44, PinBytes = 40;
    private readonly FileJournalHeadStore source, heads;
    private readonly JournalHeadCheckpoint sourcePin;
    private readonly IJournalBlockStore pages;
    private readonly SegmentedCausalPageStore? segments;
    private readonly PortableCausalBoundary.PublicPageWriter writer;
    private readonly bool enableMetaRoots, enableHierarchy, enableGeometry;
    private bool faulted;
    private JournalHeadCheckpoint? verifiedSourceAnchor;
    internal JournalHeadCheckpoint Checkpoint { get; private set; }

    private MediumJournalBoundaryArchive(FileJournalHeadStore source, JournalHeadCheckpoint sourcePin,
        FileJournalHeadStore heads, IJournalBlockStore pages, JournalHeadCheckpoint checkpoint, bool enableMetaRoots, bool enableHierarchy, bool enableGeometry)
    {
        this.source = source; this.sourcePin = sourcePin; this.heads = heads; this.pages = pages;
        Checkpoint = checkpoint;
        this.enableMetaRoots = enableMetaRoots;
        this.enableHierarchy = enableHierarchy;
        this.enableGeometry = enableGeometry;
        segments = pages as SegmentedCausalPageStore;
        writer = new(pages, source.JournalId, compact: true);
        RequireAnchor(checkpoint);
    }

    // Dedicated provider is owned here, not passed in by a caller sharing
    // legacy retirement custody. Directory must be reserved exclusively
    // for this archive by the trusted host.
    internal static MediumJournalBoundaryArchive Open(string directory, JournalStorageAccess access,
        FileJournalHeadStore source, JournalHeadCheckpoint sourcePin, Guid archiveId,
        string sourceGenesisDigest, ReadOnlySpan<byte> masterKey, JournalHeadCheckpoint? minimum = null,
        IJournalDirectoryBarrier? barrier = null, bool segmentedPages = false, bool enableMetaRoots = true, bool enableHierarchy = true, bool enableGeometry = true, bool collectSelectionStatistics = false, bool enableReadModelCache = true, bool enableSymbolicProjection = false)
    {
        if (source.RowWidth != PublicMediumJournalBridge.Width || archiveId == Guid.Empty ||
            archiveId == source.JournalId || masterKey.Length != 32)
            throw new ArgumentException("Invalid boundary archive binding.");
        var genesis = source.OpenCheckpoint(0, sourceGenesisDigest);
        var admitted = source.OpenCheckpoint(sourcePin.Generation, sourcePin.Digest);
        Span<byte> binding = stackalloc byte[64];
        Span<byte> key = stackalloc byte[32];
        source.JournalId.TryWriteBytes(binding[..16]);
        archiveId.TryWriteBytes(binding[16..32]);
        Convert.FromHexString(genesis.Digest).CopyTo(binding[32..]);
        var blocks = new FileJournalBlockStore(Path.Combine(directory, "blocks"), access);
        string segmentDirectory = Path.Combine(directory, "segments");
        // Reopening an existing segmented archive must not silently fall
        // back to loose-file writes. Old loose pages remain addressable.
        IJournalBlockStore pages = segmentedPages || Directory.Exists(segmentDirectory)
            ? new SegmentedCausalPageStore(segmentDirectory, blocks, access, barrier) : blocks;
        FileJournalHeadStore? heads = null;
        try
        {
            using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, masterKey);
            mac.AppendData("UBYTEC-PUBLIC-BOUNDARY-ARCHIVE-V0\0"u8);
            mac.AppendData(binding);
            if (!mac.TryGetHashAndReset(key, out int written) || written != 32)
                throw new CryptographicException("Cannot derive boundary archive key.");
            heads = new(Path.Combine(directory, "heads"), blocks, archiveId, ArchiveWidth, key, barrier);
            var current = minimum is null ? heads.Create() :
                heads.OpenCheckpoint(minimum.Generation, minimum.Digest);
            // Recover only from the independently pinned minimum.
            var result = new MediumJournalBoundaryArchive(source, admitted, heads, pages, current, enableMetaRoots, enableHierarchy, enableGeometry);
            if (collectSelectionStatistics) result.Selection = new();
            result.enableReadModelCache = enableReadModelCache;
            result.enableSymbolicProjection = enableSymbolicProjection && enableGeometry;
            while (heads.ReadNext(result.Checkpoint) is { } next)
            {
                result.RequireAnchor(next);
                result.Checkpoint = next;
            }
            return result;
        }
        catch { heads?.Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(binding); }
    }

    private static (ulong Generation, string Digest) DecodeAnchor(ReadOnlySpan<byte> bytes,
        JournalRangeReference range)
    {
        ulong count = range.Last - range.First + 1;
        if (bytes.Length < HeaderBytes)
            throw new InvalidDataException("Invalid boundary root table.");
        if (bytes[..4].SequenceEqual("VBPD"u8)) _ = DecodeLatticePeriodicTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBPC"u8)) _ = DecodeLatticeTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBPB"u8)) _ = DecodePeriodicTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBPA"u8)) _ = DecodeResidualExtent(bytes, count);
        else if (bytes[..4].SequenceEqual("VBP9"u8)) _ = ValidatePiecewiseTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBP8"u8)) _ = DecodeStripTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBP7"u8)) _ = DecodeAffineTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBP6"u8)) ValidateHierarchyTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBP5"u8)) ValidateClusterTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBP4"u8)) ValidateMetaTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBP2"u8) || bytes[..4].SequenceEqual("VBP3"u8)) ValidateDeltaRootTable(bytes, count);
        else if (bytes[..4].SequenceEqual("VBP1"u8)) ValidatePackedRoots(bytes, count);
        else if (!bytes[..4].SequenceEqual("VBP0"u8) ||
            (bytes.Length - HeaderBytes) % PinBytes != 0 ||
            count != (ulong)((bytes.Length - HeaderBytes) / PinBytes))
            throw new InvalidDataException("Invalid boundary root table.");
        return (BinaryPrimitives.ReadUInt64LittleEndian(bytes[4..12]), Convert.ToHexString(bytes[12..44]));
    }

    private void RequireAnchor(JournalHeadCheckpoint checkpoint)
    {
        if (checkpoint.LastOrdinal > sourcePin.LastOrdinal)
            throw new InvalidDataException("Boundary archive exceeds source frontier.");
        if (checkpoint.LastOrdinal == 0) return;
        var range = heads.FindRange(checkpoint, checkpoint.LastOrdinal)
            ?? throw new InvalidDataException("Missing boundary root range.");
        var (generation, digest) = heads.ReadPublic(range.Block, bytes => DecodeAnchor(bytes, range));
        // Most tables share a source anchor. Reuse its previously
        // authenticated ancestry within this immutable source snapshot.
        // Never skip the per-range coverage check.
        if (verifiedSourceAnchor is { } saved && saved.Generation == generation && saved.Digest == digest)
        {
            if (saved.LastOrdinal < range.Last)
                throw new InvalidDataException("Boundary source anchor does not cover range.");
            return;
        }
        var anchor = source.OpenCheckpoint(generation, digest);
        var admittedAnchor = anchor;
        if (anchor.LastOrdinal < range.Last || anchor.Generation > sourcePin.Generation)
            throw new InvalidDataException("Invalid boundary source anchor.");
        while (anchor.Generation < sourcePin.Generation)
            anchor = source.ReadNext(anchor)
                ?? throw new InvalidDataException("Missing boundary source ancestry.");
        if (anchor.Digest != sourcePin.Digest)
            throw new CryptographicException("Boundary source lineage mismatch.");
        verifiedSourceAnchor = admittedAnchor;
    }

    private RootRecipe ReadRoot(ulong ordinal) =>
        ReadRootOrCounter(ordinal, null).Recipe!;

    private RootRead ReadRootOrCounter(ulong ordinal, ulong? dimension)
    {
        var range = heads.FindRange(Checkpoint, ordinal)
            ?? throw new InvalidDataException("Missing committed boundary root.");
        ulong count = range.Last - range.First + 1, index = ordinal - range.First;
        CachedGeometry? prepared = null;
        var result = heads.ReadPublic(range.Block, bytes =>
        {
            if (bytes.Length < HeaderBytes || index >= count)
                throw new InvalidDataException("Invalid boundary root table.");
            if (IsModelTable(bytes))
            {
                var saved = enableReadModelCache ? System.Threading.Volatile.Read(ref cachedGeometry) : null;
                GeometryModel model;
                if (saved is not null && saved.Count == count && saved.Length == range.Block.Length &&
                    saved.Digest == range.Block.Digest)
                    model = saved.Model;
                else
                {
                    model = DecodeGeometryModel(bytes, count);
                    if (enableReadModelCache)
                        prepared = new(range.Block.Digest, range.Block.Length, count, model);
                }
                return dimension is ulong lane ? new RootRead(null, model.Counter(index, lane))
                    : new RootRead(model.Recipe(index));
            }
            return new RootRead(DecodePageOrPieceRecipe(bytes, range, count, index));
        });
        if (prepared is not null) System.Threading.Volatile.Write(ref cachedGeometry, prepared);
        return result;
    }

    private static RootRecipe DecodePageOrPieceRecipe(ReadOnlySpan<byte> bytes,
        JournalRangeReference range, ulong count, ulong index)
    {
        if (bytes.Length < HeaderBytes || index >= count)
            throw new InvalidDataException("Invalid boundary root table.");
        // Piecewise and residual readers already validate their
        // directory and selected payload. Avoid decoding them twice.
        if (bytes[..4].SequenceEqual("VBPA"u8))
            return ReadResidualRoot(bytes, count, index);
        if (bytes[..4].SequenceEqual("VBP9"u8))
            return ReadPiecewiseRoot(bytes, count, index);

        _ = DecodeAnchor(bytes, range);
        if (bytes[..4].SequenceEqual("VBP6"u8))
            return ReadHierarchyRoot(bytes, count, index);
        if (bytes[..4].SequenceEqual("VBP5"u8))
            return ReadClusterRoot(bytes, count, index);
        if (bytes[..4].SequenceEqual("VBP4"u8))
            return ReadMetaRoot(bytes, count, index);
        if (bytes[..4].SequenceEqual("VBP2"u8) || bytes[..4].SequenceEqual("VBP3"u8))
            return ReadDeltaRoot(bytes, count, index);
        if (bytes[..4].SequenceEqual("VBP1"u8))
            return new RootRecipe(ReadPackedRoot(bytes, index), null);
        var record = bytes.Slice(checked(HeaderBytes + (int)index * PinBytes), PinBytes);
        int length = BinaryPrimitives.ReadInt32LittleEndian(record);
        int slot = BinaryPrimitives.ReadInt32LittleEndian(record[4..]);
        return new RootRecipe(new PortableCausalBoundary.PublicPagePin(new JournalStorageReference(
            JournalStorageKind.Public, length, Convert.ToHexString(record[8..])), slot), null);
    }

    internal PortableCausalBoundary Read(ulong ordinal)
    {
        if (ordinal == 0 || ordinal > Checkpoint.LastOrdinal)
            throw new ArgumentOutOfRangeException(nameof(ordinal));
        var recipe = ReadRoot(ordinal);
        if (recipe.Lattice is { } lattice) return lattice.Restore(source.JournalId);
        if (recipe.Strips is { } strips) return recipe.Apply(PortableCausalBoundary.FromUniformIntervals(source.JournalId, strips));
        if (recipe.Geometry is { } geometry) return PortableCausalBoundary.FromUniformInterval(source.JournalId, geometry);
        return recipe.Apply(PortableCausalBoundary.RestoreClassifiedPublicPages(pages, source.JournalId, recipe.Basis!));
    }

    internal ulong ReadCounter(ulong ordinal, ulong dimension)
    {
        if (ordinal == 0 || ordinal > Checkpoint.LastOrdinal)
            throw new ArgumentOutOfRangeException(nameof(ordinal));
        var read = ReadRootOrCounter(ordinal, dimension);
        return read.Recipe is { } recipe ? EvaluateRecipeCounter(recipe, dimension) : read.Counter;
    }

    private ulong EvaluateRecipeCounter(RootRecipe recipe, ulong dimension)
    {
        if (recipe.Lattice is { } lattice) return lattice.Counter(dimension);
        if (recipe.Strips is { } strips) return recipe.Counter(StripCounter(strips, dimension), dimension);
        if (recipe.Geometry is { } geometry) return GeometricCounter(geometry, dimension);
        // Authenticate the anchor path even if the patch overrides it.
        ulong baseline = PortableCausalBoundary.ReadClassifiedPublicPageCounter(pages, source.JournalId,
            recipe.Basis!, dimension);
        return recipe.Counter(baseline, dimension);
    }

    // Batch size is a working-set policy, not a history/event quota.
    // Keep only the current and preceding batch of roots, permitting
    // structural sharing across adjacent ranges. Cold parents use pages.
    internal JournalHeadCheckpoint Extend(ulong through, int recordsPerChunk, int byteBudget)
    {
        if (faulted) throw new InvalidOperationException("Reopen faulted boundary archive.");
        if (through < Checkpoint.LastOrdinal || through > sourcePin.LastOrdinal ||
            recordsPerChunk < 1 || byteBudget < HeaderBytes + PinBytes ||
            byteBudget > JournalStorageReference.MaximumBytes)
            throw new ArgumentException("Invalid boundary extension.");
        if (heads.ReadNext(Checkpoint) is not null)
            throw new InvalidOperationException("Reopen latest boundary head.");
        int batch = Math.Min(recordsPerChunk, (byteBudget - HeaderBytes) / PinBytes);
        var previous = new Dictionary<ulong, CausalBoundaryPredecessor>();
        var symbolicPrevious = new Dictionary<ulong, SymbolicParent>();
        var edgeFields = NativeMediumVectorProjector.EdgeFields;
        var incoming = new CausalBoundaryPredecessor[edgeFields.Length];
        var symbolic = new ColdPredecessor[edgeFields.Length];
        var stagedEdges = new ulong[checked(Math.Min(batch, ColdWindowRows) * edgeFields.Length)];
        var cold = new Dictionary<ulong, ColdPredecessor>();
        var requested = new HashSet<ulong>();
        JournalRangeReference? sourceRange = null;
        PublicJournalSegment.Reader? sourceReader = null;
        Span<ulong> row = stackalloc ulong[PublicMediumJournalBridge.Width];
        Span<byte> anchor = stackalloc byte[HeaderBytes];
        try
        {
            while (Checkpoint.LastOrdinal < through)
            {
                ulong first = Checkpoint.LastOrdinal + 1;
                int count = (int)Math.Min((ulong)batch, through - Checkpoint.LastOrdinal);
                var pending = new PortableCausalBoundary[count];
                var symbolicPending = enableSymbolicProjection ? new PortableCompositeCausalBoundary?[count] : null;
                var identities = new PortableRuntimeEventId[count];
                // Stage only a small window of source identities and edges.
                // The rest of the batch is still built in causal order.
                for (int window = 0; window < count;)
                {
                    int length = Math.Min(ColdWindowRows, count - window);
                    cold.Clear();
                    requested.Clear();
                    for (int offset = 0; offset < length; ++offset)
                    {
                        int i = window + offset;
                        ulong ordinal = first + (ulong)i;
                        if (sourceRange is null || ordinal > sourceRange.Last)
                        {
                            sourceRange = source.FindRange(sourcePin, ordinal)
                                ?? throw new InvalidDataException("Missing source boundary range.");
                            var block = source.ReadBlock(sourceRange.Block);
                            if (block.Reference.Kind != JournalStorageKind.Public ||
                                ConfidentialJournalRange.IsDescriptor(block))
                                throw new InvalidOperationException("Confidential causality requires protected custody.");
                            sourceReader = new PublicJournalSegment.Reader(block, row.Length, sourceRange.First,
                                sourceRange.Last - sourceRange.First + 1);
                        }
                        if (!sourceReader!.TryRead(ordinal, row) || row[4] != ordinal ||
                            row[1] == 0 || row[2] == 0 || row[3] == 0 ||
                            (row[2] == 1 ? row[13] != 0 : row[13] == 0))
                            throw new InvalidDataException("Invalid source boundary event.");
                        identities[i] = new(new(source.JournalId, row[1]), row[2]);
                        for (int j = 0; j < edgeFields.Length; ++j)
                        {
                            ulong edge = row[edgeFields[j]];
                            if (edge >= ordinal) throw new InvalidDataException("Future boundary dependency.");
                            stagedEdges[offset * edgeFields.Length + j] = edge;
                            if (edge != 0 && edge < first && !previous.ContainsKey(edge) &&
                                !symbolicPrevious.ContainsKey(edge))
                                requested.Add(edge);
                        }
                    }

                    if (requested.Count != 0)
                        ResolveColdPredecessors(requested, cold);

                    for (int offset = 0; offset < length; ++offset)
                    {
                        int i = window + offset;
                        var id = identities[i];
                        var edges = stagedEdges.AsSpan(offset * edgeFields.Length, edgeFields.Length);
                        if (symbolicPending is not null &&
                            TryProjectSymbolically(id, first, edges, edgeFields, identities,
                                symbolicPending, symbolicPrevious) is { } symbolicState)
                        {
                            symbolicPending[i] = symbolicState;
                            ++SymbolicRows;
                            if (symbolicState.ComponentCount > 1) ++CompositeRows;
                            continue;
                        }
                        int parentCount = 0, symbolicCount = 0;
                        for (int j = 0; j < edgeFields.Length; ++j)
                        {
                            ulong edge = stagedEdges[offset * edgeFields.Length + j];
                            if (edge == 0) continue;
                            CausalBoundaryPredecessor parent;
                            if (edge >= first)
                            {
                                int index = checked((int)(edge - first));
                                parent = new(pending[index] ??= symbolicPending![index]!.Value.ToRadix(), identities[index]);
                            }
                            else if (previous.TryGetValue(edge, out var saved)) parent = saved;
                            else if (symbolicPrevious.TryGetValue(edge, out var savedSymbolic))
                            {
                                parent = new(savedSymbolic.State.ToRadix(), savedSymbolic.Id);
                                previous.Add(edge, parent);
                            }
                            else continue; // defer cold edges until hot roots are available
                            if (edgeFields[j] == 13 && parent.Boundary.Counter(id.Context.Ordinal) != id.Sequence - 1)
                                throw new InvalidDataException("Inconsistent local boundary predecessor.");
                            incoming[parentCount++] = parent;
                        }
                        if (cold.Count != 0)
                            for (int j = 0; j < edgeFields.Length; ++j)
                            {
                                ulong edge = stagedEdges[offset * edgeFields.Length + j];
                                if (!cold.TryGetValue(edge, out var remote)) continue;
                                // Validate the original local edge even if
                                // its contribution is already represented.
                                if (edgeFields[j] == 13 && remote.Counter(this, id.Context.Ordinal) != id.Sequence - 1)
                                    throw new InvalidDataException("Inconsistent local boundary predecessor.");
                                if (remote.IsSymbolic) symbolic[symbolicCount++] = remote;
                                else incoming[parentCount++] = remote.Restore(this);
                            }
                        // Validate all admitted emitting identities and
                        // reduce the materialized antichain before folding
                        // the page-free symbolic contributions into its join.
                        var combined = PortableCausalBoundary.JoinMaxima(id.Context.Session,
                            incoming.AsSpan(0, parentCount));
                        for (int j = 0; j < symbolicCount; ++j)
                            combined = symbolic[j].JoinInto(this, combined);
                        pending[i] = combined.CommitJoined(id);
                        incoming.AsSpan(0, parentCount).Clear();
                        symbolic.AsSpan(0, symbolicCount).Clear();
                    }
                    window += length;
                }
                cold.Clear();
                requested.Clear();
                "VBP0"u8.CopyTo(anchor);
                BinaryPrimitives.WriteUInt64LittleEndian(anchor[4..], sourcePin.Generation);
                Convert.FromHexString(sourcePin.Digest).CopyTo(anchor[12..]);
                var probe = BeginSelection();
                byte[]? symbolicTable = symbolicPending is not null
                    ? TryEncodeSymbolicBatch(anchor, symbolicPending) : null;
                if (symbolicTable is not null)
                {
                    ++SymbolicTables;
                }
                else if (symbolicPending is not null)
                    for (int i = 0; i < count; ++i)
                        if (pending[i] is null)
                            pending[i] = symbolicPending[i]!.Value.ToRadix();
                byte[] table = symbolicTable ?? EncodeRootTable(anchor, pending);
                EndSelection(SelectionStage.TableEncode, probe, table.Length);
                // No root becomes durable before all of its page locators.
                probe = BeginSelection();
                segments?.Flush();
                Checkpoint = heads.Append(Checkpoint, first, (ulong)count, JournalStorageBlock.FromPublic(table));
                EndSelection(SelectionStage.Publish, probe, table.Length);
                Selection?.Published(table, count);
                // The selected model is exact for every row. Recover
                // symbolic states only after a successful publication,
                // never by speculative repeated radix extraction.
                if (symbolicPending is not null && symbolicTable is null)
                    ReenterSymbolicBatch(table, symbolicPending);
                previous.Clear();
                symbolicPrevious.Clear();
                for (int i = 0; i < count; ++i)
                {
                    ulong ordinal = first + (ulong)i;
                    if (pending[i] is not null)
                        previous.Add(ordinal, new(pending[i], identities[i]));
                    if (symbolicPending?[i] is { } state)
                        symbolicPrevious.Add(ordinal, new(state, identities[i]));
                }
            }
            return Checkpoint;
        }
        catch { faulted = true; throw; }
    }

    public void Dispose() => heads.Dispose();
}
