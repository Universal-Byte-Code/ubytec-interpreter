using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryResidueDirectoryTests
{
    private static PortableSymbolicCausalBoundary Part(Guid session, ulong step, ulong residue,
        UInt128 length, ulong counter) =>
        PortableSymbolicCausalBoundary.Create(session, step, residue, [new(0, length, counter)]);

    [Fact]
    public void InterleavedDyadicAndOddStridesKeepExactSnapshots()
    {
        var session = Guid.NewGuid();
        var directory = PortableResidueCausalDirectory.Empty(session);
        var oracle = PortableCausalBoundary.Empty(session);
        var rng = new Random(71068);
        for (int i = 0; i < 128; ++i)
        {
            ulong stride = (ulong)rng.Next(1, 32) << rng.Next(0, 7);
            ulong residue = (ulong)rng.Next((int)stride);
            var part = Part(session, stride, residue, (UInt128)rng.Next(1, 40), (ulong)(i + 1));
            var previous = directory;
            ulong lane = (ulong)rng.Next(0, 2048);
            ulong old = oracle.Counter(lane);
            directory = directory.Join(part).Tick(lane);
            oracle = oracle.Join(part.ToRadix()).Tick(lane);
            Assert.Equal(old, previous.Counter(lane));
            Assert.Equal(CausalRelation.Equal, oracle.Compare(directory.ToRadix()));
            for (ulong probe = 0; probe < 2048; probe += 31)
                Assert.Equal(oracle.Counter(probe), directory.Counter(probe));
        }
    }

    [Fact]
    public void FullUnsignedDomainAndOverlappingPrefixBucketsDoNotExpand()
    {
        var session = Guid.NewGuid();
        var directory = PortableResidueCausalDirectory.Empty(session)
            .Join(Part(session, 1, 0, (UInt128)1 << 64, 2))
            .Join(Part(session, 2, 1, (UInt128)1 << 63, 3))
            .Join(Part(session, 65536, 65535, (UInt128)1 << 48, 7));
        Assert.Equal(2UL, directory.Counter(0));
        Assert.Equal(3UL, directory.Counter(1));
        Assert.Equal(7UL, directory.Counter(ulong.MaxValue));
        var next = directory.Tick(ulong.MaxValue);
        Assert.Equal(8UL, next.Counter(ulong.MaxValue));
        Assert.Equal(7UL, directory.Counter(ulong.MaxValue));
        Assert.Throws<InvalidOperationException>(() => directory.Join(Part(Guid.NewGuid(), 2, 0, 1, 1)));
    }
}
