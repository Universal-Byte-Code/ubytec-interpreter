using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableCausalBoundaryCompactPageTests
{
    [Fact]
    public void PackedRootTableSharesDigestDictionaryAndUsesAdaptiveBitLanes()
    {
        var a = new JournalStorageReference(JournalStorageKind.Public, 100, new string('A', 64));
        var b = new JournalStorageReference(JournalStorageKind.Public, 200, new string('B', 64));
        var pins = Enumerable.Range(0, 40)
            .Select(i => new PortableCausalBoundary.PublicPagePin(i < 20 ? a : b, i % 20)).ToArray();
        byte[] packed = MediumJournalBoundaryArchive.EncodePackedRoots(new byte[44], pins);
        Assert.True(packed.AsSpan(0, 4).SequenceEqual("VBP1"u8));
        Assert.Equal(7, packed[48]);
        Assert.Equal(49 + 2 * 34 + 35, packed.Length);
        Assert.True(packed.Length < 44 + pins.Length * 40);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactPagesMixLegacyReferencesAndPreservePointQueries(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-compact-pages-").FullName;
        try
        {
            var session = Guid.NewGuid();
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var store = new FileJournalBlockStore(directory, access);
            var original = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 128; ++i) original = original.Tick(i * 2);
            original = original.Tick(ulong.MaxValue).Tick(ulong.MaxValue);
            var legacy = new PortableCausalBoundary.PublicPageWriter(store, session).StoreClassifiedPublic(original);
            var writer = new PortableCausalBoundary.PublicPageWriter(store, session, compact: true);
            var restored = writer.RestoreClassifiedPublic(legacy);
            var changed = restored.Tick(0).Tick(ulong.MaxValue);
            var pin = writer.StoreClassifiedPublic(changed);
            Assert.True(store.Read(pin.Page).Bytes[..4].SequenceEqual("UCP1"u8));
            Assert.Equal(changed.ToVector().Encode(),
                PortableCausalBoundary.RestoreClassifiedPublicPages(store, session, pin).ToVector().Encode());
            foreach (ulong lane in new ulong[] { 0, 1, 2, 80, 254, 255, ulong.MaxValue })
                Assert.Equal(changed.Counter(lane),
                    PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, pin, lane));
            var compactOnly = new PortableCausalBoundary.PublicPageWriter(store, session, compact: true);
            var uniform = PortableCausalBoundary.Empty(session);
            for (ulong i = 0; i < 4096; ++i) uniform = uniform.Tick(i);
            var small = compactOnly.StoreClassifiedPublic(uniform);
            Assert.True(small.Page.Length < 40);
            Assert.Equal(1UL, PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, small, 4095));
            Assert.Equal(0UL, PortableCausalBoundary.ReadClassifiedPublicPageCounter(store, session, small, 4096));
            Assert.Throws<InvalidDataException>(() =>
                PortableCausalBoundary.RestoreClassifiedPublicPages(store, session, new(small.Page, 39)));
            byte[] invalid = store.Read(small.Page).Bytes.ToArray();
            invalid[25] = 0; invalid[26] = 0;
            var malformed = JournalStorageBlock.FromPublic(invalid);
            store.Put(malformed);
            Assert.Throws<InvalidDataException>(() => PortableCausalBoundary.ReadClassifiedPublicPageCounter(
                store, session, new(malformed.Reference, 0), 0));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
