using System.Diagnostics;
using System.Globalization;
using Ubytec.Language.Portable;
using Xunit;
using Xunit.Abstractions;

namespace Ubytec.Tests;

public sealed class PortableCausalArchiveBenchmarkTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(true, true, true, true)]
    public void PublicArchiveComparison(bool mapped, bool churn, bool fanout, bool hierarchy)
    {
        int count = int.Parse(Environment.GetEnvironmentVariable("UBYTEC_CAUSAL_ARCHIVE_EVENTS") ?? "64",
            CultureInfo.InvariantCulture);
        Assert.True(count >= 2);
        var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-bench-").FullName;
        try
        {
            var blocks = new FileJournalBlockStore(Path.Combine(directory, "source-blocks"), access);
            using var source = new FileJournalHeadStore(Path.Combine(directory, "source"), blocks,
                Guid.NewGuid(), 39, new byte[32]);
            var genesis = source.Create();
            using var journal = new PublicJournalWriter(source, genesis, directory, access, 4096);
            int warmup = Math.Max(1, Math.Min(32, count / 4));
            for (int i = 1; i <= count; i++)
            {
                ulong ordinal = (ulong)i;
                var row = new ulong[39];
                row[1] = churn ? ordinal : 1;
                row[2] = churn ? 1UL : ordinal;
                row[3] = ordinal; row[4] = ordinal; row[5] = 8;
                if (i > 1)
                {
                    ulong parent = ordinal - 1;
                    if (hierarchy)
                    {
                        // Three four-event cluster bases share the initial
                        // history. Interleave five-event branch chains.
                        int baseEnd = warmup + 12;
                        if (i > warmup && i <= baseEnd && (i - warmup - 1) % 4 == 0)
                            parent = (ulong)warmup;
                        else if (i > baseEnd && (i - baseEnd - 1) % 5 == 0)
                            parent = (ulong)(warmup + 4 * (1 + ((i - baseEnd - 1) / 5) % 3));
                    }
                    else if (fanout && i > warmup && (i - warmup - 1) % 5 == 0)
                        parent = (ulong)warmup;
                    row[churn ? 12 : 13] = parent;
                }
                journal.Append(row);
            }
            var sourcePin = journal.Flush();
            const int records = 64, budget = 65536;
            var queries = Enumerable.Range(0, Math.Min(count, 64))
                .Select(i => 1UL + (ulong)i * ((ulong)count - 1) / (ulong)(Math.Min(count, 64) - 1)).ToArray();
            output.WriteLine($"pattern={(hierarchy ? "hierarchy" : fanout ? "fanout" : churn ? "churn" : "local")}; access={access}; events={count}; chunk_records={records}; byte_budget={budget}; queries={queries.Length}");
            output.WriteLine("backend,phase,elapsed_ns,thread_allocated_bytes,rss_after_bytes,files,logical_file_bytes");
            void Measure(string backend, string phase, string? files, Action action)
            {
                using var process = Process.GetCurrentProcess();
                long allocated = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp();
                action();
                long elapsed = Stopwatch.GetTimestamp() - start;
                long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                process.Refresh();
                string[] inventory = files is null ? [] : Directory.GetFiles(files, "*", SearchOption.AllDirectories);
                long disk = inventory.Sum(file => new FileInfo(file).Length);
                output.WriteLine(FormattableString.Invariant(
                    $"{backend},{phase},{elapsed * 1e9 / Stopwatch.Frequency:F0},{bytes},{process.WorkingSet64},{inventory.Length},{disk}"));
            }
            string legacyPath = Path.Combine(directory, "legacy");
            Guid legacyId = Guid.NewGuid();
            var legacyBlocks = new FileJournalBlockStore(Path.Combine(legacyPath, "blocks"), access);
            JournalHeadCheckpoint? legacyMinimum = null;
            var legacyValues = new ulong[queries.Length];
            var pagedValues = new ulong[queries.Length];
            var segmentedValues = new ulong[queries.Length];
            var directValues = new ulong[queries.Length];
            var flatValues = new ulong[queries.Length];
            var treeValues = new ulong[queries.Length];

            void Legacy()
            {
                using (var heads = MediumJournalVectorArchive.OpenBound(Path.Combine(legacyPath, "heads"),
                    legacyBlocks, source, legacyId, genesis.Digest, new byte[32]))
                {
                    legacyMinimum = heads.Create();
                    var archive = new MediumJournalVectorArchive(source, sourcePin, heads, legacyMinimum);
                    Measure("UVS0", "extend", legacyPath, () =>
                        Assert.Equal((ulong)count, archive.Extend((ulong)count, records, budget).LastOrdinal));
                }
                using var reopened = MediumJournalVectorArchive.OpenBound(Path.Combine(legacyPath, "heads"),
                    legacyBlocks, source, legacyId, genesis.Digest, new byte[32]);
                MediumJournalVectorArchive? recovered = null;
                Measure("UVS0", "recover", null, () =>
                    recovered = MediumJournalVectorArchive.Recover(source, sourcePin, reopened, legacyMinimum!));
                Measure("UVS0", "point_queries", null, () =>
                {
                    for (int i = 0; i < queries.Length; i++)
                    {
                        Assert.True(recovered!.TryRead(queries[i], out var saved));
                        legacyValues[i] = saved!.Counter(1);
                    }
                });
            }

            void Paged(bool segmented, ulong[] values, bool meta = true, bool hierarchical = true, bool geometry = true,
                bool symbolic = false)
            {
                string backend = symbolic ? "UCP-symbolic" : !meta ? "UCP-direct" : !hierarchical ? "UCP-flat" :
                    !geometry ? "UCP-tree" : segmented ? "UCP-segmented" : "UCP-loose";
                string pagedPath = Path.Combine(directory, backend);
                Guid pagedId = Guid.NewGuid();
                JournalHeadCheckpoint pagedMinimum;
                using (var archive = MediumJournalBoundaryArchive.Open(pagedPath, access,
                    source, sourcePin, pagedId, genesis.Digest, new byte[32], segmentedPages: segmented, enableMetaRoots: meta, enableHierarchy: hierarchical,
                    enableGeometry: meta && hierarchical && geometry, collectSelectionStatistics: true, enableSymbolicProjection: symbolic))
                {
                    pagedMinimum = archive.Checkpoint;
                    Measure(backend, "extend", pagedPath, () =>
                        Assert.Equal((ulong)count, archive.Extend((ulong)count, records, budget).LastOrdinal));
                    output.WriteLine($"symbolic,{backend},{archive.SymbolicRows},{archive.SymbolicTables},{archive.SymbolicReentries},{archive.CompositeRows}");
                    var cold = archive.ColdReads;
                    output.WriteLine($"cold,{backend},{cold.RequestedRoots},{cold.RangeLookups},{cold.TableBorrows},{cold.RestoredRoots},{cold.SymbolicElisions},{cold.SymbolicJoins}");
                    var selection = archive.Selection!;
                    Assert.Equal((long)count, selection.Formats.Values.Sum(f => f.Rows));
                    foreach (var (format, value) in selection.Formats)
                        output.WriteLine($"selected,{backend},{format},{value.Tables},{value.Rows},{value.Bytes}");
                    foreach (var stage in System.Enum.GetValues<MediumJournalBoundaryArchive.SelectionStage>())
                    {
                        var value = selection.Stage(stage);
                        if (value.Attempts == 0 && value.Pruned == 0) continue;
                        output.WriteLine(FormattableString.Invariant(
                            $"selector,{backend},{stage},{value.Attempts},{value.Fits},{value.Bytes},{value.Ticks * 1e9 / Stopwatch.Frequency:F0},{value.Allocated},{value.Pruned}"));
                    }
                    output.WriteLine($"analysis,{backend},{selection.ExtractedRows},{selection.ExtractedTransforms}");
                }
                MediumJournalBoundaryArchive? recovered = null;
                try
                {
                    Measure(backend, "recover", null, () =>
                        recovered = MediumJournalBoundaryArchive.Open(pagedPath, access,
                            source, sourcePin, pagedId, genesis.Digest, new byte[32], pagedMinimum));
                    Measure(backend, "point_queries", null, () =>
                    {
                        for (int i = 0; i < queries.Length; i++)
                            values[i] = recovered!.ReadCounter(queries[i], 1);
                    });
                    if (meta && hierarchical && geometry && !segmented)
                    {
                        var batchQueries = queries.Select(ordinal =>
                            new MediumJournalBoundaryArchive.CounterQuery(ordinal, 1)).ToArray();
                        Measure(backend, "point_queries_grouped", null, () =>
                            Assert.Equal(values, recovered!.ReadCounters(batchQueries)));

                        recovered!.Dispose();
                        recovered = MediumJournalBoundaryArchive.Open(pagedPath, access,
                            source, sourcePin, pagedId, genesis.Digest, new byte[32], pagedMinimum,
                            enableReadModelCache: false);
                        Measure(backend, "point_queries_uncached_model", null, () =>
                        {
                            for (int i = 0; i < queries.Length; ++i)
                                Assert.Equal(values[i], recovered.ReadCounter(queries[i], 1));
                        });
                    }
                }
                finally { recovered?.Dispose(); }
            }
            // Alternate order between workloads. No CI speed threshold.
            if (churn) { Paged(true, segmentedValues); Paged(false, pagedValues); Paged(false, directValues, false); Legacy(); }
            else { Legacy(); Paged(false, directValues, false); Paged(false, pagedValues); Paged(true, segmentedValues); }
            Assert.Equal(legacyValues, pagedValues);
            Assert.Equal(legacyValues, segmentedValues);
            Assert.Equal(legacyValues, directValues);
            var symbolicValues = new ulong[queries.Length];
            Paged(false, symbolicValues, symbolic: true);
            Assert.Equal(legacyValues, symbolicValues);
            if (!fanout)
            {
                Paged(false, treeValues, geometry: false);
                Assert.Equal(legacyValues, treeValues);
            }
            if (hierarchy)
            {
                Paged(false, flatValues, true, false);
                Assert.Equal(legacyValues, flatValues);
            }
            for (int i = 0; i < queries.Length; i++)
                Assert.Equal(churn ? 1UL : queries[i], pagedValues[i]);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
