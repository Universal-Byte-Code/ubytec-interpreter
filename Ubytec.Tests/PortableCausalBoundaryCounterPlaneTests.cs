using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryCounterPlaneTests
{
    [Fact]
    public void AdaptiveCounterPlanesRoundTripAbsoluteMinimumAndSignedModes()
    {
        ulong[] absolute = [1, 2, 1, 3];
        ulong[] minimum = Enumerable.Range(0, 40).Select(i => ulong.MaxValue - (ulong)(i % 3)).ToArray();
        ulong[] signed = Enumerable.Range(0, 40).Select(i =>
            (i / 8 % 2 == 0 ? 100UL : ulong.MaxValue - 100UL) + (ulong)(i % 8 % 3)).ToArray();
        foreach (var (values, mode) in new[] { (absolute, (byte)0), (minimum, (byte)1), (signed, (byte)2) })
        {
            ulong mask = (1UL << values.Length) - 1;
            var plane = PortableCausalBoundary.EncodeCounterValues(mask, values);
            Assert.Equal(mode, plane[8]);
            PortableCausalBoundary.ValidateCounterPlane(plane, values.Length);
            for (int i = 0; i < values.Length; ++i)
                Assert.Equal(values[i], PortableCausalBoundary.ReadPlaneCounter(plane, i));
        }
        ulong[] extremes = [1, ulong.MaxValue, 1, ulong.MaxValue];
        var extreme = PortableCausalBoundary.EncodeCounterValues(15, extremes);
        PortableCausalBoundary.ValidateCounterPlane(extreme, 4);
        for (int i = 0; i < extremes.Length; ++i)
            Assert.Equal(extremes[i], PortableCausalBoundary.ReadPlaneCounter(extreme, i));
        UInt128 encoded = PortableVectorClock.EncodeSignedDifference(0, ulong.MaxValue);
        Span<byte> wide = stackalloc byte[9]; wide.Clear();
        CausalPackedBits.WriteWide(wide, 0, 65, encoded);
        Assert.Equal(ulong.MaxValue, PortableVectorClock.ApplyDifference(0,
            CausalPackedBits.ReadWide(wide, 0, 65), CausalDeltaMode.Signed));
    }

    [Fact]
    public void PagedCounterPlanePreservesColdReadsAndLegacyCompatibility()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-counter-plane-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var store = new FileJournalBlockStore(directory, JournalStorageAccess.Buffered);
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session, compact: true);
            var boundaries = Enumerable.Range(0, 40).Select(i => PortableCausalBoundary.FromVector(
                PortableVectorClock.FromNativePublicCells(session, new ulong[] { 1, ulong.MaxValue - (ulong)(i % 3) }))).ToArray();
            var pins = writer.StoreClassifiedPublicBatch(boundaries);
            Assert.True(store.Read(pins[0].Page).Bytes[..4].SequenceEqual("UCP2"u8));
            for (int i = 0; i < pins.Length; ++i)
            {
                Assert.Equal(boundaries[i].Counter(1),
                    PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, pins[i], 1));
                Assert.Equal(boundaries[i].ToVector().Encode(),
                    PortableCausalBoundary.RestoreClassifiedPublicPages(store, session, pins[i]).ToVector().Encode());
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
