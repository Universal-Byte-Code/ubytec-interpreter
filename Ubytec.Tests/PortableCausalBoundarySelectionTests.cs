using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundarySelectionTests
{
    [Fact]
    public void SharedAnalysisCachesSuccessfulAndFailedRowsAndTransforms()
    {
        var session = Guid.NewGuid();
        var dense = PortableCausalBoundary.FromUniformInterval(session, new(1, 200, 1));
        var sparse = PortableCausalBoundary.Empty(session);
        for (ulong i = 0; i < 32; ++i) sparse = sparse.Tick(i * 7 + 3);
        var cache = new MediumJournalBoundaryArchive.GeometryRows([dense, sparse]);
        Assert.Same(cache.Get(0), cache.Get(0));
        Assert.Null(cache.Get(1));
        Assert.Null(cache.Get(1));
        Assert.Equal(2, cache.ExtractedRows);
        Assert.False(cache.TryStride(0, out _, out _));
        Assert.False(cache.TryStride(0, out _, out _));
        Assert.True(cache.TryStride(1, out ulong stride, out ulong residue));
        Assert.Equal(7UL, stride);
        Assert.Equal(3UL, residue);
        Assert.True(cache.TryStride(1, out _, out _));
        Assert.Equal(2, cache.ExtractedTransforms);
    }
}
