using System.Security.Cryptography;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public class PortableConfidentialProtectionTests
{
    // Test doubles, not a KEM implementation.
    private static byte[] Bytes(int length, byte value) => Enumerable.Repeat(value, length).ToArray();
    private static ConfidentialRecipient Device => new(Bytes(1184, 1));
    private static ConfidentialRecipient Authority => new(Bytes(1184, 2));
    private static ConfidentialProtectionContext Context(ConfidentialProtectionProfile profile = ConfidentialProtectionProfile.TpmDual) =>
        new(Bytes(32, 3), profile, Device, Authority);

    private sealed class TestSender : IConfidentialKemEncapsulator
    {
        internal readonly List<byte[]> Secrets = [];
        internal bool FailSecond;
        public ConfidentialEncapsulation Encapsulate(ConfidentialRecipient recipient)
        {
            if (FailSecond && Secrets.Count == 1) throw new CryptographicException("test failure");
            byte marker = recipient.ExportPublicKey()[0];
            byte[] secret = Bytes(32, (byte)(marker + 10));
            Secrets.Add(secret);
            return new(Bytes(1088, marker), secret);
        }
    }

    private sealed class TestReceiver : IConfidentialKemDecapsulator
    {
        internal readonly List<ConfidentialOpenAuthorization> Requests = [];
        public byte[] Decapsulate(ConfidentialOpenAuthorization authorization, ReadOnlyMemory<byte> ciphertext)
        {
            Requests.Add(authorization);
            byte marker = authorization.Recipient.ExportPublicKey()[0];
            if (ciphertext.Span[0] != marker) throw new CryptographicException("wrong recipient");
            return Bytes(32, (byte)(marker + 10));
        }
    }

    [Fact]
    public void RecipientIdentityIsStableAndPolicyBindsRolesAndProfile()
    {
        Assert.Equal(Device.KeyId, Device.KeyId);
        var key = Device;
        key.ExportPublicKey()[0] = 99;
        key.ExportKeyId()[0] ^= 1;
        Assert.Equal(Device.KeyId, key.KeyId);
        Assert.NotEqual(Context().Digest, Context(ConfidentialProtectionProfile.SoftwareDual).Digest);
        Assert.NotEqual(Context().Digest, new ConfidentialProtectionContext(Bytes(32, 3),
            ConfidentialProtectionProfile.TpmDual, Authority, Device).Digest);
        Assert.Throws<InvalidDataException>(() => new ConfidentialProtectionContext(Bytes(32, 3),
            ConfidentialProtectionProfile.TpmDual, Device, Device));
    }

    [Fact]
    public void BothRolesAreAuthorizedBeforeEitherProviderIsUsed()
    {
        var context = Context();
        var sender = new TestSender();
        byte[] image = PortableConfidentialProtection.Seal("content"u8, context, sender);
        Assert.All(sender.Secrets, x => Assert.All(x, b => Assert.Equal((byte)0, b)));
        var device = new TestReceiver();
        var authority = new TestReceiver();
        var authorized = new List<ConfidentialOpenAuthorization>();
        byte[] opened = PortableConfidentialProtection.Open(image, SHA256.HashData(image), context,
            device, authority, (request, provider) =>
            {
                Assert.Empty(device.Requests);
                Assert.Empty(authority.Requests);
                Assert.Same(request.Role == ConfidentialRecipientRole.Device ? device : authority, provider);
                authorized.Add(request);
                return true;
            });
        Assert.Equal("content"u8.ToArray(), opened);
        Assert.Equal(2, authorized.Count);
        Assert.Equal(ConfidentialProtectionProfile.TpmDual, authorized[0].Profile);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(image)), authorized[1].EnvelopeDigest);
        Assert.Equal(authorized[0], Assert.Single(device.Requests));
        Assert.Equal(authorized[1], Assert.Single(authority.Requests));
    }

    [Fact]
    public void DeniedAuthorityOrPolicyDowngradeNeverInvokesProviders()
    {
        var context = Context();
        byte[] image = PortableConfidentialProtection.Seal("content"u8, context, new TestSender());
        var device = new TestReceiver();
        var authority = new TestReceiver();
        Assert.ThrowsAny<CryptographicException>(() => PortableConfidentialProtection.Open(image,
            SHA256.HashData(image), context, device, authority, (request, _) => request.Role == ConfidentialRecipientRole.Device));
        Assert.Empty(device.Requests);
        Assert.Empty(authority.Requests);
        int gates = 0;
        Assert.Throws<InvalidDataException>(() => PortableConfidentialProtection.Open(image, SHA256.HashData(image),
            Context(ConfidentialProtectionProfile.SoftwareDual), device, authority, (_, _) => { gates++; return true; }));
        Assert.Equal(0, gates);
    }

    [Fact]
    public void SecretJournalBlocksBindDomainRangeAndPublicOrderWithoutExposingPayloadLength()
    {
        var journal = Guid.NewGuid();
        var domain = Guid.NewGuid();
        var context = Context();
        byte[] order = SHA256.HashData("public order"u8);
        byte[] payload = [0, 0, 0, 0, 17, 0, 255, 91];
        const int blockBytes = 256;
        var sender = new TestSender();
        byte[] envelope = ConfidentialJournalProtection.Seal(payload, journal, domain, 101, 2, 39,
            blockBytes, order, context, sender, ConfidentialPlaintextMemory.Managed);
        byte[] shorter = ConfidentialJournalProtection.Seal([42], journal, domain, 101, 2, 39,
            blockBytes, order, context, new TestSender(), ConfidentialPlaintextMemory.Managed);
        Assert.Equal(envelope.Length, shorter.Length);
        Assert.All(sender.Secrets, s => Assert.All(s, b => Assert.Equal((byte)0, b)));
        byte[] pin = SHA256.HashData(envelope);
        var device = new TestReceiver();
        var authority = new TestReceiver();
        ConfidentialJournalProtection.OpenedBlock Open(Guid j, Guid d, ulong first, ulong count,
            int width, int extent, byte[] publicOrder, ConfidentialProtectionContext policy,
            Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> authorize) =>
            ConfidentialJournalProtection.Open(envelope, pin, j, d, first, count, width, extent,
                publicOrder, policy, device, authority, authorize, ConfidentialPlaintextMemory.Managed);
        void Reject(Guid j, Guid d, ulong first, ulong count, int width, int extent,
            byte[] publicOrder, ConfidentialProtectionContext policy)
        {
            Assert.Throws<InvalidDataException>(() =>
            {
                using var denied = Open(j, d, first, count, width, extent, publicOrder, policy, (_, _) => true);
            });
            Assert.Empty(device.Requests);
            Assert.Empty(authority.Requests);
        }
        Reject(Guid.NewGuid(), domain, 101, 2, 39, blockBytes, order, context);
        Reject(journal, Guid.NewGuid(), 101, 2, 39, blockBytes, order, context);
        Reject(journal, domain, 102, 2, 39, blockBytes, order, context);
        Reject(journal, domain, 101, 3, 39, blockBytes, order, context);
        Reject(journal, domain, 101, 2, 17, blockBytes, order, context);
        Reject(journal, domain, 101, 2, 39, blockBytes + 1, order, context);
        Reject(journal, domain, 101, 2, 39, blockBytes, SHA256.HashData("different order"u8), context);
        Reject(journal, domain, 101, 2, 39, blockBytes, order, Context(ConfidentialProtectionProfile.SoftwareDual));
        Assert.ThrowsAny<CryptographicException>(() =>
        {
            using var denied = Open(journal, domain, 101, 2, 39, blockBytes, order, context,
                (request, _) => request.Role == ConfidentialRecipientRole.Device);
        });
        Assert.Empty(device.Requests);
        Assert.Empty(authority.Requests);
        var opened = Open(journal, domain, 101, 2, 39, blockBytes, order, context, (_, _) => true);
        using (opened)
        {
            Assert.Equal(payload, opened.Payload.ToArray());
            Assert.Single(device.Requests);
            Assert.Single(authority.Requests);
        }
        Assert.Throws<ObjectDisposedException>(() => { _ = opened.Payload.Length; });

        byte[] tampered = envelope.ToArray();
        tampered[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() =>
        {
            using var denied = ConfidentialJournalProtection.Open(tampered, pin, journal, domain, 101, 2, 39,
                blockBytes, order, context, device, authority, (_, _) => true, ConfidentialPlaintextMemory.Managed);
        });
        Assert.Single(device.Requests);
        Assert.Single(authority.Requests);
        Assert.Throws<InvalidDataException>(() => ConfidentialJournalProtection.Seal(payload, journal, domain,
            ulong.MaxValue, 2, 39, blockBytes, order, context, sender, ConfidentialPlaintextMemory.Managed));
    }

    [Fact]
    public void SecretJournalIdentityCodecPreservesOriginalBytesAndPublicBlockExtent()
    {
        Guid journal = Guid.NewGuid(), domain = Guid.NewGuid();
        var policy = Context();
        byte[] order = SHA256.HashData("codec order"u8);
        const int extent = 256;
        // Exact full-capacity input includes embedded and trailing zeros.
        byte[] dense = Enumerable.Range(0, extent - ConfidentialJournalProtection.LengthBytes)
            .Select(i => (byte)(i % 251)).ToArray();
        dense[^1] = 0;
        byte[] sparse = new byte[dense.Length];
        sparse[7] = 42;
        int? sealedLength = null;
        foreach (byte[] original in new[] { dense, sparse, new byte[] { 0 } })
        {
            byte[] envelope = ConfidentialJournalProtection.Seal(original, journal, domain,
                1, 1, 39, extent, order, policy, new TestSender(), ConfidentialPlaintextMemory.Managed);
            sealedLength ??= envelope.Length;
            Assert.Equal(sealedLength.Value, envelope.Length);
            using var opened = ConfidentialJournalProtection.Open(envelope, SHA256.HashData(envelope),
                journal, domain, 1, 1, 39, extent, order, policy, new TestReceiver(), new TestReceiver(),
                (_, _) => true, ConfidentialPlaintextMemory.Managed);
            Assert.True(opened.Payload.SequenceEqual(original));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalFileProviderPersistsOnlySealedBytesAndVerifiesIndependentPins(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-journal-").FullName;
        try
        {
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            IJournalBlockStore store = new FileJournalBlockStore(directory, access);
            byte[] publicBytes = [1, 2, 0, 4];
            var clear = JournalStorageBlock.FromPublic(publicBytes);
            publicBytes[0] = 99;
            store.Put(clear);
            store.Put(clear); // idempotent publication
            Assert.Equal(new byte[] { 1, 2, 0, 4 }, store.Read(clear.Reference).Bytes.ToArray());
            Guid journal = Guid.NewGuid(), domain = Guid.NewGuid();
            var policy = Context();
            byte[] order = SHA256.HashData("public timeline"u8);
            byte[] payload = "private journal mask and event payload"u8.ToArray();
            var sender = new TestSender();
            var secret = JournalStorageBlock.SealSecret(payload, journal, domain, 1, 1, 39,
                256, order, policy, sender, ConfidentialPlaintextMemory.Managed);
            store.Put(secret);
            Assert.Equal(JournalStorageKind.Confidential, secret.Reference.Kind);
            Assert.Equal(2, Directory.GetFiles(directory).Length);
            string path = Path.Combine(directory, secret.Reference.Digest + ".block");
            byte[] disk = File.ReadAllBytes(path);
            Assert.Equal(secret.Bytes.ToArray(), disk);
            Assert.True(disk.AsSpan(0, 4).SequenceEqual("UBCE"u8));
            Assert.Equal(-1, disk.AsSpan().IndexOf(payload));

            // Reopen with the other access backend and the same trusted pin.
            IJournalBlockStore reopened = new FileJournalBlockStore(directory,
                mapped ? JournalStorageAccess.Buffered : JournalStorageAccess.Mapped);
            var recovered = reopened.Read(secret.Reference);
            Assert.Equal(secret.Bytes.ToArray(), recovered.Bytes.ToArray());
            var device = new TestReceiver();
            var authority = new TestReceiver();
            using (var opened = ConfidentialJournalProtection.Open(recovered.Bytes,
                Convert.FromHexString(secret.Reference.Digest), journal, domain, 1, 1, 39, 256,
                order, policy, device, authority, (_, _) => true, ConfidentialPlaintextMemory.Managed))
                Assert.Equal(payload, opened.Payload.ToArray());

            disk[^1] ^= 1;
            File.WriteAllBytes(path, disk);
            Assert.Throws<CryptographicException>(() => reopened.Read(secret.Reference));
            Assert.Throws<CryptographicException>(() => store.Put(secret)); // no repair by overwrite
            File.WriteAllBytes(path, disk[..^1]);
            Assert.Throws<InvalidDataException>(() => reopened.Read(secret.Reference));
            Assert.Throws<InvalidDataException>(() =>
                new JournalStorageReference(JournalStorageKind.Public, 1, new string('/', 64)));
            Assert.Throws<FileNotFoundException>(() => reopened.Read(new JournalStorageReference(
                JournalStorageKind.Public, 1, new string('A', 64))));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class CountingJournalStore(IJournalBlockStore inner) : IJournalBlockStore
    {
        internal int Reads, Writes;
        internal bool FailWrite;
        internal JournalStorageBlock? Substitute;
        public void Put(JournalStorageBlock block)
        {
            Writes++;
            if (FailWrite) throw new IOException("Injected journal persistence failure.");
            inner.Put(block);
        }
        public void SynchronizePublished(IJournalDirectoryBarrier barrier) => inner.SynchronizePublished(barrier);
        public JournalStorageBlock Read(JournalStorageReference expected)
        {
            Reads++;
            return Substitute ?? inner.Read(expected);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalCacheEvictsOnlyResidencyAndReopensExactHistory(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-journal-cache-").FullName;
        try
        {
            var backing = new CountingJournalStore(new FileJournalBlockStore(directory,
                mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered));
            var cache = new CachedJournalBlockStore(backing, 8, maxEntries: 2);
            var first = JournalStorageBlock.FromPublic([1, 0, 0, 0]);
            var second = JournalStorageBlock.FromPublic([2, 0, 0, 0]);
            var third = JournalStorageBlock.FromPublic([3, 0, 0, 0]);
            cache.Put(first);
            cache.Put(second);
            Assert.Equal(0, backing.Reads);
            Assert.Equal(8L, cache.ResidentBytes);
            Assert.Equal(2, cache.ResidentCount);
            Assert.Same(first, cache.Read(first.Reference)); // first becomes MRU
            cache.Put(third); // evicts second, not first
            Assert.Equal(0, backing.Reads);
            Assert.Same(first, cache.Read(first.Reference));
            Assert.Equal(second.Bytes.ToArray(), cache.Read(second.Reference).Bytes.ToArray());
            Assert.Equal(1, backing.Reads);
            Assert.Equal(8L, cache.ResidentBytes);

            var oversized = JournalStorageBlock.FromPublic(new byte[9]);
            cache.Put(oversized);
            Assert.Equal(2, cache.ResidentCount);
            Assert.Equal(oversized.Bytes.ToArray(), cache.Read(oversized.Reference).Bytes.ToArray());
            Assert.Equal(2, backing.Reads);
            Assert.Equal(8L, cache.ResidentBytes);

            var neverPublished = JournalStorageBlock.FromPublic([99]);
            backing.FailWrite = true;
            Assert.Throws<IOException>(() => cache.Put(neverPublished));
            backing.FailWrite = false;
            Assert.Throws<FileNotFoundException>(() => cache.Read(neverPublished.Reference));
            Assert.Equal(8L, cache.ResidentBytes);

            cache.SetBudget(4);
            Assert.Equal(4L, cache.ResidentBytes);
            cache.SetBudget(0);
            Assert.Equal(0L, cache.ResidentBytes);
            Assert.Equal(0, cache.ResidentCount);
            Assert.Equal(5, backing.Writes);
            foreach (var original in new[] { first, second, third, oversized })
                Assert.Equal(original.Bytes.ToArray(), cache.Read(original.Reference).Bytes.ToArray());
            Assert.Equal(0, cache.ResidentCount);
            Assert.Equal(4, Directory.GetFiles(directory).Length);

            cache.SetBudget(8);
            backing.Substitute = second;
            Assert.Throws<CryptographicException>(() => cache.Read(first.Reference));
            Assert.Equal(0, cache.ResidentCount);
            backing.Substitute = null;

            // Cache only ciphertext; decryption never becomes a cache entry.
            var journal = Guid.NewGuid();
            var domain = Guid.NewGuid();
            var policy = Context();
            var order = SHA256.HashData("timeline"u8);
            byte[] payload = [71, 22, 99];
            var secret = JournalStorageBlock.SealSecret(payload, journal, domain, 1, 1, 39,
                256, order, policy, new TestSender(), ConfidentialPlaintextMemory.Managed);
            cache.SetBudget(secret.Reference.Length);
            cache.Put(secret);
            Assert.Same(secret, cache.Read(secret.Reference));
            Assert.Equal((long)secret.Reference.Length, cache.ResidentBytes);
            cache.DropResident();
            Assert.Equal(0L, cache.ResidentBytes);
            var reloaded = cache.Read(secret.Reference);
            Assert.Equal(JournalStorageKind.Confidential, reloaded.Reference.Kind);
            Assert.Equal(secret.Bytes.ToArray(), reloaded.Bytes.ToArray());
            using (var opened = ConfidentialJournalProtection.Open(reloaded.Bytes,
                Convert.FromHexString(secret.Reference.Digest), journal, domain, 1, 1, 39, 256,
                order, policy, new TestReceiver(), new TestReceiver(), (_, _) => true, ConfidentialPlaintextMemory.Managed))
                Assert.Equal(payload, opened.Payload.ToArray());
            Assert.Equal((long)secret.Reference.Length, cache.ResidentBytes);

            // Count limit independently bounds small-block metadata.
            var countBound = new CachedJournalBlockStore(backing, long.MaxValue, maxEntries: 1);
            _ = countBound.Read(first.Reference);
            _ = countBound.Read(second.Reference);
            Assert.Equal(1, countBound.ResidentCount);
            Assert.Equal(4L, countBound.ResidentBytes);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalPersistentDirectoryGrowsAndRetainsEveryPriorRoot(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-journal-root-").FullName;
        try
        {
            var backing = new CountingJournalStore(new FileJournalBlockStore(directory,
                mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered));
            var cache = new CachedJournalBlockStore(backing, 0);
            Guid journal = Guid.NewGuid();
            var index = new PersistentJournalDirectory(cache, journal, 39);
            var roots = new List<JournalStorageReference> { index.Create() };
            var blocks = new List<JournalStorageBlock>();
            Assert.Equal(0UL, index.LastOrdinal(roots[0]));
            Assert.Null(index.Find(roots[0], 1));
            for (int i = 0; i < 17; i++)
            {
                ulong first = (ulong)i * 3 + 1;
                var block = JournalStorageBlock.FromPublic([(byte)(i + 1), 42]);
                blocks.Add(block);
                roots.Add(index.Append(roots[^1], first, 3, block));
                Assert.Equal(first + 2, index.LastOrdinal(roots[^1]));
                Assert.Null(index.Find(roots[^1], first + 3));
            }
            // Reopen with the other provider, no in-memory index retained.
            var reopened = new PersistentJournalDirectory(new FileJournalBlockStore(directory,
                mapped ? JournalStorageAccess.Buffered : JournalStorageAccess.Mapped), journal, 39);
            foreach (int generation in new[] { 1, 2, 3, 8, 16, 17 })
            {
                Assert.Equal((ulong)generation * 3, reopened.LastOrdinal(roots[generation]));
                for (ulong ordinal = 1; ordinal <= (ulong)generation * 3; ordinal++)
                {
                    int slot = (int)((ordinal - 1) / 3);
                    var found = Assert.IsType<JournalRangeReference>(reopened.Find(roots[generation], ordinal));
                    Assert.Equal((ulong)slot * 3 + 1, found.First);
                    Assert.Equal((ulong)slot * 3 + 3, found.Last);
                    Assert.Equal(0, found.Level);
                    Assert.Equal(blocks[slot].Reference.Digest, found.Block.Digest);
                    Assert.Equal(blocks[slot].Bytes.ToArray(), cache.Read(found.Block).Bytes.ToArray());
                }
                Assert.Null(reopened.Find(roots[generation], (ulong)generation * 3 + 1));
            }
            Assert.Equal(0, cache.ResidentCount);
            Assert.Throws<InvalidDataException>(() => index.Append(roots[^1], 53, 1, blocks[0]));
            Assert.Throws<InvalidDataException>(() => index.Append(roots[^1], 51, 1, blocks[0]));
            Assert.Throws<InvalidDataException>(() => index.Append(roots[^1], 52, 0, blocks[0]));
            Assert.Throws<InvalidDataException>(() => new PersistentJournalDirectory(cache, Guid.NewGuid(), 39)
                .LastOrdinal(roots[^1]));
            Assert.Throws<InvalidDataException>(() => new PersistentJournalDirectory(cache, journal, 17)
                .LastOrdinal(roots[^1]));
            backing.FailWrite = true;
            Assert.Throws<IOException>(() => index.Append(roots[^1], 52, 1, blocks[0]));
            backing.FailWrite = false;
            Assert.Equal(51UL, index.LastOrdinal(roots[^1]));
            Assert.Null(index.Find(roots[^1], 52));

            var huge = index.Append(roots[0], 1, ulong.MaxValue, blocks[0]);
            Assert.Equal(ulong.MaxValue, index.LastOrdinal(huge));
            Assert.Equal(blocks[0].Reference.Digest,
                Assert.IsType<JournalRangeReference>(index.Find(huge, ulong.MaxValue)).Block.Digest);
            Assert.Throws<InvalidDataException>(() => index.Append(huge, 1, 1, blocks[0]));

            // Root pin is independent of the bytes on disk.
            string path = Path.Combine(directory, roots[^1].Digest + ".block");
            byte[] corrupt = File.ReadAllBytes(path);
            corrupt[^1] ^= 1;
            File.WriteAllBytes(path, corrupt);
            Assert.Throws<CryptographicException>(() => reopened.LastOrdinal(roots[^1]));
            Assert.Equal(48UL, reopened.LastOrdinal(roots[16]));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JournalHeadPublicationRecoversAuthenticatedSuccessorsAndRejectsRollbackOrCorruption(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-journal-head-").FullName;
        try
        {
            string headPath = Path.Combine(directory, "heads");
            string blockPath = Path.Combine(directory, "blocks");
            var backing = new CountingJournalStore(new FileJournalBlockStore(blockPath,
                mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered));
            Guid journal = Guid.NewGuid();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            using var writer = new FileJournalHeadStore(headPath, backing, journal, 39, key);
            var zero = writer.Create();
            Assert.Equal(0UL, zero.Generation);
            Assert.Equal(0UL, zero.LastOrdinal);
            Assert.Null(writer.ReadNext(zero));
            Assert.Throws<IOException>(() => writer.Create());
            var one = writer.Append(zero, 1, 2, JournalStorageBlock.FromPublic([42]));
            Assert.Equal(1UL, one.Generation);
            Assert.Equal(2UL, one.LastOrdinal);
            Assert.Throws<InvalidOperationException>(() => writer.Append(zero, 1, 1,
                JournalStorageBlock.FromPublic([99])));
            backing.FailWrite = true;
            Assert.Throws<IOException>(() => writer.Append(one, 3, 1, JournalStorageBlock.FromPublic([73])));
            backing.FailWrite = false;
            Assert.Null(writer.ReadNext(one));
            // An uncommitted temporary file never becomes a successor.
            File.WriteAllBytes(Path.Combine(headPath, "abandoned.pending"), [1, 2, 3]);
            Assert.Null(writer.ReadNext(one));
            var two = writer.Append(one, 3, 1, JournalStorageBlock.FromPublic([73]));
            Assert.Equal(2UL, two.Generation);
            Assert.Equal(3UL, two.LastOrdinal);

            using var reader = new FileJournalHeadStore(headPath,
                new FileJournalBlockStore(blockPath, mapped ? JournalStorageAccess.Buffered : JournalStorageAccess.Mapped),
                journal, 39, key);
            var reopened = reader.OpenCheckpoint(0, zero.Digest);
            var next = Assert.IsType<JournalHeadCheckpoint>(reader.ReadNext(reopened));
            Assert.Equal(one.Digest, next.Digest);
            var last = Assert.IsType<JournalHeadCheckpoint>(reader.ReadNext(next));
            Assert.Equal(two.Digest, last.Digest);
            Assert.Null(reader.ReadNext(last));
            Assert.Throws<CryptographicException>(() => reader.OpenCheckpoint(1, two.Digest));
            using var wrongKey = new FileJournalHeadStore(headPath, backing, journal, 39,
                key.Select(b => (byte)(b ^ 255)).ToArray());
            Assert.Throws<CryptographicException>(() => wrongKey.OpenCheckpoint(0, zero.Digest));
            using var wrongJournal = new FileJournalHeadStore(headPath, backing, Guid.NewGuid(), 39, key);
            Assert.Throws<InvalidDataException>(() => wrongJournal.OpenCheckpoint(0, zero.Digest));

            string secondHead = Path.Combine(headPath, "0000000000000002.head");
            byte[] bytes = File.ReadAllBytes(secondHead);
            var damaged = bytes.ToArray();
            damaged[^1] ^= 1;
            File.WriteAllBytes(secondHead, damaged);
            Assert.Throws<CryptographicException>(() => reader.ReadNext(one));
            File.WriteAllBytes(secondHead, bytes[..^1]);
            Assert.Throws<InvalidDataException>(() => reader.ReadNext(one));
            File.WriteAllBytes(secondHead, bytes);
            // Missing referenced root is corruption, not an absent successor.
            string rootPath = Path.Combine(blockPath, two.Root.Digest + ".block");
            File.Delete(rootPath);
            Assert.Throws<FileNotFoundException>(() => reader.ReadNext(one));
            Assert.Equal(one.Digest, reader.OpenCheckpoint(1, one.Digest).Digest);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MediumRecoveryBindsRunIdentityAndReopensOnlyAuthenticatedSuccessors(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-bound-recovery-").FullName;
        try
        {
            string headPath = Path.Combine(directory, "heads");
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var blocks = new CachedJournalBlockStore(
                new FileJournalBlockStore(Path.Combine(directory, "blocks"), access), 0);
            Guid journal = Guid.NewGuid();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            byte[] artifact = SHA256.HashData("admitted executable"u8);
            byte[] runtime = SHA256.HashData("trusted runtime build"u8);
            byte[] configuration = [1, 2, 0, 77, 255];
            FileJournalHeadStore Open(byte[] a, byte[] r, byte[] c, bool secret) =>
                MediumJournalRecovery.OpenBound(headPath, blocks, journal, key, a, r, c, secret);
            JournalHeadCheckpoint zero, one, last;
            using (var heads = Open(artifact, runtime, configuration, true))
            {
                zero = heads.Create();
                one = heads.Append(zero, 1, 1, JournalStorageBlock.FromPublic([11]));
                last = heads.Append(one, 2, 1, JournalStorageBlock.FromPublic([22]));
            }
            File.WriteAllBytes(Path.Combine(headPath, "abandoned.pending"), [1, 2, 3]);
            using (var reopened = Open(artifact, runtime, configuration, true))
            {
                Assert.Equal(last.Digest, MediumJournalRecovery.RecoverLatest(reopened, 0, zero.Digest).Digest);
                Assert.Equal(last.Digest, MediumJournalRecovery.RecoverLatest(reopened, 1, one.Digest).Digest);
                Assert.Throws<CryptographicException>(() =>
                    MediumJournalRecovery.RecoverLatest(reopened, 1, zero.Digest));
            }
            void Reject(byte[] a, byte[] r, byte[] c, bool secret)
            {
                using var wrong = Open(a, r, c, secret);
                Assert.Throws<CryptographicException>(() =>
                    MediumJournalRecovery.RecoverLatest(wrong, 0, zero.Digest));
            }
            Reject(SHA256.HashData("different program"u8), runtime, configuration, true);
            Reject(artifact, SHA256.HashData("different runtime"u8), configuration, true);
            Reject(artifact, runtime, [1, 2, 0, 78, 255], true);
            Reject(artifact, runtime, configuration, false);
            using var correct = Open(artifact, runtime, configuration, true);
            string secondHead = Path.Combine(headPath, "0000000000000002.head");
            byte[] damaged = File.ReadAllBytes(secondHead);
            damaged[^1] ^= 1;
            File.WriteAllBytes(secondHead, damaged);
            Assert.Throws<CryptographicException>(() =>
                MediumJournalRecovery.RecoverLatest(correct, 0, zero.Digest));
            Assert.Equal(0, blocks.ResidentCount);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class RecordingJournalBarrier : IJournalDirectoryBarrier
    {
        internal readonly List<string> Calls = [];
        internal string? FailAt;
        internal Action<string>? Observe;
        public void Synchronize(string directory)
        {
            Calls.Add(directory);
            Observe?.Invoke(directory);
            if (directory == FailAt) throw new IOException("Injected persistence barrier failure.");
        }
    }

    [Fact]
    public void JournalDurabilityOrdersBlocksBeforeHeadAndRecoversUncertainPublication()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-journal-durable-").FullName;
        try
        {
            string heads = Path.Combine(directory, "heads"), blocks = Path.Combine(directory, "blocks");
            var barrier = new RecordingJournalBarrier();
            var backing = new CachedJournalBlockStore(new FileJournalBlockStore(blocks,
                JournalStorageAccess.Buffered), 0);
            Guid journal = Guid.NewGuid();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            using var writer = new FileJournalHeadStore(heads, backing, journal, 39, key, barrier);
            string firstPath = Path.Combine(heads, "0000000000000000.head");
            string nextPath = Path.Combine(heads, "0000000000000001.head");
            barrier.Observe = path =>
            {
                if (path == blocks) Assert.False(File.Exists(firstPath));
                else Assert.True(File.Exists(firstPath));
            };
            var zero = writer.Create();
            Assert.Equal(new[] { blocks, heads }, barrier.Calls);
            barrier.Calls.Clear();
            barrier.Observe = path => Assert.Equal(path == heads, File.Exists(nextPath));

            var block = JournalStorageBlock.FromPublic([73]);
            barrier.FailAt = blocks;
            Assert.Throws<IOException>(() => writer.Append(zero, 1, 1, block));
            Assert.False(File.Exists(nextPath));
            Assert.Equal(new[] { blocks }, barrier.Calls);

            barrier.Calls.Clear();
            barrier.FailAt = heads;
            var uncertain = Assert.Throws<JournalPublicationUncertainException>(() =>
                writer.Append(zero, 1, 1, block));
            Assert.Equal(1UL, uncertain.Checkpoint.Generation);
            Assert.Equal(1UL, uncertain.Checkpoint.LastOrdinal);
            Assert.Equal(new[] { blocks, heads }, barrier.Calls);
            Assert.True(File.Exists(nextPath));

            barrier.Calls.Clear();
            barrier.FailAt = null;
            barrier.Observe = null;
            using var reader = new FileJournalHeadStore(heads, backing, journal, 39, key, barrier);
            var recovered = Assert.IsType<JournalHeadCheckpoint>(reader.ReadNext(zero));
            Assert.Equal(uncertain.Checkpoint.Digest, recovered.Digest);
            Assert.Equal(new[] { blocks, heads }, barrier.Calls);
            Assert.Throws<InvalidOperationException>(() => writer.Append(zero, 1, 1, block));
            Assert.Equal(recovered.Digest, reader.OpenCheckpoint(1, recovered.Digest).Digest);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void LinuxJournalDurabilitySynchronizesAnActualDirectory()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new LinuxJournalDirectoryBarrier());
            return;
        }
        string directory = Directory.CreateTempSubdirectory("ubytec-journal-fsync-").FullName;
        try
        {
            var barrier = new LinuxJournalDirectoryBarrier();
            var backing = new FileJournalBlockStore(Path.Combine(directory, "blocks"), JournalStorageAccess.Buffered);
            using var writer = new FileJournalHeadStore(Path.Combine(directory, "heads"), backing,
                Guid.NewGuid(), 39, RandomNumberGenerator.GetBytes(32), barrier);
            var initial = writer.Create();
            var next = writer.Append(initial, 1, 1, JournalStorageBlock.FromPublic([42]));
            Assert.Equal(next.Digest, writer.OpenCheckpoint(next.Generation, next.Digest).Digest);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicJournalActiveChunkMatchesAutonomousLayoutAndRotatesLosslessly(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-active-journal-").FullName;
        try
        {
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            const int width = 39, extent = 59;
            using var chunk = new PublicJournalSegment(directory, access, width, extent, 100);
            ulong[] Vector(ulong ordinal)
            {
                ulong[] row = new ulong[width];
                row[4] = ordinal;
                row[38] = ordinal ^ ulong.MaxValue;
                return row;
            }
            for (ulong ordinal = 100; ordinal < 117; ordinal++)
                Assert.True(chunk.TryAppend(Vector(ordinal)));
            Assert.False(chunk.TryAppend(Vector(117)));
            Assert.Equal(17, chunk.Count);
            var block = chunk.Seal();
            ulong Cell(int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(
                block.Bytes.Slice(offset * 8, 8));
            Assert.Equal(new ulong[] { 2, 39, 100, 17, 57, 59 },
                Enumerable.Range(0, 6).Select(Cell).ToArray());
            Assert.Equal((1UL << 4) | (1UL << 38), Cell(6));
            Assert.Equal(100UL, Cell(7));
            Assert.Equal(100UL ^ ulong.MaxValue, Cell(8));
            Assert.Equal(6UL, Cell(58));
            Assert.Equal(54UL, Cell(57));
            Assert.Throws<InvalidOperationException>(() => chunk.TryAppend(Vector(117)));
            var reader = new PublicJournalSegment.Reader(block, width, 100, 17);
            ulong[] restored = new ulong[width];
            foreach (ulong ordinal in new ulong[] { 116, 100, 108, 115 })
            {
                Assert.True(reader.TryRead(ordinal, restored));
                Assert.Equal(Vector(ordinal), restored);
            }
            Assert.False(reader.TryRead(117, restored));
            Assert.Equal(Vector(115), restored);
            using var next = new PublicJournalSegment(directory, access, width, extent, 117);
            Assert.True(next.TryAppend(Vector(117)));
            var second = next.Seal();
            Assert.True(new PublicJournalSegment.Reader(second, width, 117, 1).TryRead(117, restored));
            Assert.Equal(Vector(117), restored);
            byte[] corrupt = block.Bytes.ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(corrupt.AsSpan(57 * 8), 6);
            Assert.Throws<InvalidDataException>(() => new PublicJournalSegment.Reader(
                JournalStorageBlock.FromPublic(corrupt), width, 100, 17));
            Assert.Throws<InvalidDataException>(() => new PublicJournalSegment.Reader(block, width, 101, 17));
            using var terminal = new PublicJournalSegment(directory, access, width, extent, ulong.MaxValue);
            Assert.True(terminal.TryAppend(Vector(ulong.MaxValue)));
            Assert.Throws<InvalidDataException>(() => terminal.TryAppend(Vector(ulong.MaxValue)));
            Assert.True(new PublicJournalSegment.Reader(terminal.Seal(), width, ulong.MaxValue, 1)
                .TryRead(ulong.MaxValue, restored));
            Assert.Equal(Vector(ulong.MaxValue), restored);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicJournalWriterRotatesAndRetriesWithoutConsumingTheIncomingOrdinal(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-writer-journal-").FullName;
        try
        {
            string headPath = Path.Combine(directory, "heads"), blockPath = Path.Combine(directory, "blocks");
            string staging = Path.Combine(directory, "staging");
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var backing = new CountingJournalStore(new FileJournalBlockStore(blockPath, access));
            var cache = new CachedJournalBlockStore(backing, 0);
            var barrier = new RecordingJournalBarrier();
            Guid journal = Guid.NewGuid();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            using var heads = new FileJournalHeadStore(headPath, cache, journal, 39, key, barrier);
            var initial = heads.Create();
            using var writer = new PublicJournalWriter(heads, initial, staging, access, 59);
            ulong[] Vector(ulong ordinal)
            {
                ulong[] row = new ulong[39];
                row[4] = ordinal;
                row[38] = ordinal ^ ulong.MaxValue;
                return row;
            }
            ulong[] restored = new ulong[39];
            for (ulong i = 1; i <= 17; i++) writer.Append(Vector(i));
            Assert.Equal(17UL, writer.LastAccepted);
            Assert.Equal(0UL, writer.Published.LastOrdinal);
            Assert.True(writer.TryRead(16, restored));
            Assert.Equal(Vector(16), restored);
            Assert.Throws<InvalidOperationException>(() => writer.Dispose());
            backing.FailWrite = true;
            Assert.Throws<IOException>(() => writer.Append(Vector(18)));
            backing.FailWrite = false;
            Assert.Equal(17UL, writer.LastAccepted);
            Assert.Equal(initial.Digest, writer.Published.Digest);
            Assert.False(writer.TryRead(18, restored));
            Assert.True(writer.TryRead(1, restored));
            Assert.Equal(Vector(1), restored);

            // Publication happens but final persistence confirmation fails.
            barrier.FailAt = headPath;
            Assert.Throws<IOException>(() => writer.Append(Vector(18)));
            // ReadNext in strict mode may fail at the pre-publication
            // recovery barrier too; after restoring it the exact retry wins.
            Assert.Equal(17UL, writer.LastAccepted);
            barrier.FailAt = null;
            writer.Append(Vector(18));
            Assert.Equal(17UL, writer.Published.LastOrdinal);
            Assert.Equal(18UL, writer.LastAccepted);

            for (ulong i = 19; i <= 34; i++) writer.Append(Vector(i));
            // Fail only after the next head has actually been renamed.
            string nextPath = Path.Combine(headPath, "0000000000000002.head");
            barrier.Observe = path =>
            {
                if (path == headPath && File.Exists(nextPath))
                    throw new IOException("Injected post-rename failure.");
            };
            var uncertain = Assert.Throws<JournalPublicationUncertainException>(() => writer.Append(Vector(35)));
            Assert.Equal(34UL, writer.LastAccepted);
            Assert.Equal(17UL, writer.Published.LastOrdinal);
            barrier.Observe = null;
            writer.Append(Vector(35));
            Assert.Equal(uncertain.Checkpoint.Digest, writer.Published.Digest);
            Assert.Equal(35UL, writer.LastAccepted);
            Assert.Throws<InvalidDataException>(() => writer.Append(Vector(35)));
            var final = writer.Flush();
            Assert.Equal(3UL, final.Generation);
            Assert.Equal(35UL, final.LastOrdinal);
            Assert.Equal(final.Digest, writer.Flush().Digest);
            Assert.Equal(0, cache.ResidentCount);

            using var reopened = new FileJournalHeadStore(headPath,
                new FileJournalBlockStore(blockPath, mapped ? JournalStorageAccess.Buffered : JournalStorageAccess.Mapped),
                journal, 39, key);
            using var reader = new PublicJournalWriter(reopened, final, staging, access, 59);
            for (ulong i = 35; i > 0; i--)
            {
                Assert.True(reader.TryRead(i, restored));
                Assert.Equal(Vector(i), restored);
            }
            Assert.False(reader.TryRead(36, restored));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void ConfidentialJournalSegmentsRotateIndependentlyOfSparsityAndRecoverExactRows()
    {
        Guid journal = Guid.NewGuid(), domain = Guid.NewGuid();
        var policy = Context();
        var order = SHA256.HashData("public timeline"u8);
        var memory = ConfidentialPlaintextMemory.Managed;
        using var sparse = new ConfidentialJournalSegment(journal, domain, 39, 3, 1, policy, memory);
        using var dense = new ConfidentialJournalSegment(journal, domain, 39, 3, 1, policy, memory);
        ulong[] Row(ulong ordinal, bool full)
        {
            var row = new ulong[39];
            if (full) Array.Fill(row, ulong.MaxValue);
            row[4] = ordinal;
            return row;
        }
        for (ulong i = 1; i <= 3; i++)
        {
            Assert.True(sparse.TryAppend(Row(i, false)));
            Assert.True(dense.TryAppend(Row(i, true)));
        }
        Assert.False(sparse.TryAppend(Row(4, false)));
        Assert.False(dense.TryAppend(Row(4, true)));
        Assert.Equal(3, sparse.Count);
        Assert.Equal(3, dense.Count);
        var sender = new TestSender { FailSecond = true };
        Assert.ThrowsAny<CryptographicException>(() => dense.Seal(order, sender));
        Assert.Throws<InvalidOperationException>(() => dense.TryAppend(Row(4, true)));
        Assert.All(sender.Secrets, s => Assert.All(s, b => Assert.Equal((byte)0, b)));
        var a = sparse.Seal(order, new TestSender());
        var b = dense.Seal(order, new TestSender());
        Assert.Equal(a.Reference.Length, b.Reference.Length);
        Assert.Same(b, dense.Seal(order, new TestSender()));
        Assert.Throws<CryptographicException>(() => dense.Seal(SHA256.HashData("other timeline"u8), new TestSender()));
        ulong[] restored = new ulong[39];
        bool Read(JournalStorageBlock block, Guid d, ulong ordinal,
            Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> allow) =>
            ConfidentialJournalSegment.TryRead(block, block.Reference, journal, d, 39, 1, 3,
                dense.BlockBytes, order, policy, new TestReceiver(), new TestReceiver(),
                allow, memory, ordinal, restored);
        Assert.True(Read(a, domain, 2, (_, _) => true));
        Assert.Equal(Row(2, false), restored);
        Assert.True(Read(b, domain, 3, (_, _) => true));
        Assert.Equal(Row(3, true), restored);
        Assert.ThrowsAny<CryptographicException>(() => Read(a, domain, 1, (_, _) => false));
        Assert.Equal(Row(3, true), restored);
        Assert.Throws<InvalidDataException>(() => Read(a, Guid.NewGuid(), 1, (_, _) => true));
        Assert.Equal(Row(3, true), restored);
        Assert.False(Read(a, domain, 4, (_, _) => true));
        Assert.Equal(Row(3, true), restored);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedJournalKeepsPublicProjectionAndAuthorizedSecretRowsInOneOrdinalStream(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-mixed-journal-").FullName;
        try
        {
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            string blockPath = Path.Combine(directory, "blocks"), headPath = Path.Combine(directory, "heads");
            var backing = new CountingJournalStore(new FileJournalBlockStore(blockPath, access));
            Guid journal = Guid.NewGuid(), domain = Guid.NewGuid();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            var policy = Context();
            var sender = new TestSender();
            var route = new ConfidentialJournalRoute(domain, policy, sender, ConfidentialPlaintextMemory.Managed, 2);
            using var heads = new FileJournalHeadStore(headPath, backing, journal, 39, key);
            var initial = heads.Create();
            using var writer = new MixedJournalWriter(heads, initial, directory, access, 59);
            ulong[] Row(ulong ordinal, ulong payload)
            {
                var row = new ulong[39]; row[4] = ordinal; row[38] = payload; return row;
            }
            writer.AppendPublic(Row(1, 11));
            writer.AppendSecret(Row(2, 0), Row(2, 222), route);
            writer.AppendSecret(Row(3, 0), Row(3, 333), route);
            Assert.Equal(1UL, writer.Published.LastOrdinal);
            Assert.Equal(3UL, writer.LastAccepted);
            ulong[] restored = new ulong[39];
            Assert.True(writer.TryReadPublic(3, restored));
            Assert.Equal(Row(3, 0), restored);
            backing.FailWrite = true;
            Assert.Throws<IOException>(() => writer.AppendSecret(Row(4, 0), Row(4, 444), route));
            backing.FailWrite = false;
            Assert.Equal(3UL, writer.LastAccepted);
            Assert.Equal(2, sender.Secrets.Count); // sealed once before I/O
            writer.AppendSecret(Row(4, 0), Row(4, 444), route);
            Assert.Equal(2, sender.Secrets.Count);
            writer.AppendPublic(Row(5, 55));
            var final = writer.Flush();
            Assert.Equal(5UL, final.LastOrdinal);
            Assert.Equal(4UL, final.Generation);
            using var reopened = new FileJournalHeadStore(headPath,
                new FileJournalBlockStore(blockPath, mapped ? JournalStorageAccess.Buffered : JournalStorageAccess.Mapped),
                journal, 39, key);
            using var reader = new MixedJournalWriter(reopened, final, directory, access, 59);
            for (ulong i = 1; i <= 5; i++)
            {
                Assert.True(reader.TryReadPublic(i, restored));
                Assert.Equal(Row(i, i == 1 ? 11UL : i == 5 ? 55UL : 0UL), restored);
            }
            var device = new TestReceiver();
            var authority = new TestReceiver();
            bool Secret(ulong i, Guid d, Func<ConfidentialOpenAuthorization, IConfidentialKemDecapsulator, bool> allow) =>
                reader.TryReadSecret(i, d, policy, device, authority, allow,
                    ConfidentialPlaintextMemory.Managed, restored);
            Assert.False(Secret(1, domain, (_, _) => true));
            Assert.Throws<UnauthorizedAccessException>(() => Secret(2, Guid.NewGuid(), (_, _) => true));
            Assert.ThrowsAny<CryptographicException>(() => Secret(2, domain, (_, _) => false));
            Assert.Empty(device.Requests);
            Assert.Empty(authority.Requests);
            for (ulong i = 2; i <= 4; i++)
            {
                Assert.True(Secret(i, domain, (_, _) => true));
                Assert.Equal(Row(i, i * 111), restored);
            }
            var range = Assert.IsType<JournalRangeReference>(reopened.FindRange(final, 2));
            var descriptor = ConfidentialJournalRange.Decode(reopened.ReadBlock(range.Block), journal, 39, 2, 2);
            File.Delete(Path.Combine(blockPath, descriptor.Ciphertext.Digest + ".block"));
            Assert.True(reader.TryReadPublic(2, restored)); // public read never needs ciphertext
            Assert.Equal(Row(2, 0), restored);
            Assert.Throws<FileNotFoundException>(() => Secret(2, domain, (_, _) => true));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void PublicMediumBridgeRetriesExactWindowAcrossStorageFailureAndUncertainPublication()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-medium-bridge-").FullName;
        try
        {
            string headPath = Path.Combine(directory, "heads");
            var backing = new CountingJournalStore(new FileJournalBlockStore(
                Path.Combine(directory, "blocks"), JournalStorageAccess.Buffered));
            var barrier = new RecordingJournalBarrier();
            using var heads = new FileJournalHeadStore(headPath, backing, Guid.NewGuid(), 39,
                RandomNumberGenerator.GetBytes(32), barrier);
            using var writer = new PublicJournalWriter(heads, heads.Create(), directory,
                JournalStorageAccess.Buffered, 47);
            var bridge = new PublicMediumJournalBridge(writer);
            ulong[] Row(ulong ordinal)
            {
                var row = Enumerable.Repeat(1UL, 39).ToArray();
                row[3] = ordinal; row[4] = ordinal;
                return row;
            }
            ulong[] roots = [.. Row(1), .. Row(2)];
            backing.FailWrite = true;
            Assert.Throws<IOException>(() => bridge.Publish(roots, 2));
            backing.FailWrite = false;
            Assert.Equal(1UL, writer.LastAccepted);
            Assert.Equal(0UL, bridge.PublishedOrdinal);
            ulong[] restored = new ulong[39];
            Assert.False(bridge.TryReadDependency(1, restored));
            ulong[] altered = roots.ToArray();
            altered[38] = 77;
            Assert.Throws<CryptographicException>(() => bridge.Publish(altered, 2));
            Assert.Equal(2UL, bridge.Publish(roots, 2).LastOrdinal);
            Assert.True(bridge.TryReadDependency(1, restored));
            Assert.Equal(Row(1), restored);
            string thirdHead = Path.Combine(headPath, "0000000000000003.head");
            barrier.Observe = path =>
            {
                if (path == headPath && File.Exists(thirdHead)) throw new IOException("post-rename");
            };
            var uncertain = Assert.Throws<JournalPublicationUncertainException>(() => bridge.Publish(Row(3), 3));
            Assert.Equal(2UL, bridge.PublishedOrdinal);
            Assert.False(bridge.TryReadDependency(3, restored));
            barrier.Observe = null;
            Assert.Equal(uncertain.Checkpoint.Digest, bridge.Publish(Row(3), 3).Digest);
            Assert.Equal(uncertain.Checkpoint.Digest, bridge.Publish(Row(3), 3).Digest);
            Assert.True(bridge.TryReadDependency(3, restored));
            Assert.Equal(Row(3), restored);
            Assert.Throws<InvalidDataException>(() => bridge.Publish(Row(5), 5));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedMediumBridgePreservesSecretRetryIdentityAndPublicCausality(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-mixed-medium-").FullName;
        try
        {
            string headPath = Path.Combine(directory, "heads"), blockPath = Path.Combine(directory, "blocks");
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var backing = new CountingJournalStore(new FileJournalBlockStore(blockPath, access));
            var barrier = new RecordingJournalBarrier();
            using var heads = new FileJournalHeadStore(headPath, backing, Guid.NewGuid(), 39,
                RandomNumberGenerator.GetBytes(32), barrier);
            using var writer = new MixedJournalWriter(heads, heads.Create(), directory, access, 59);
            using var bridge = new MixedMediumJournalBridge(writer);
            var sender = new TestSender();
            var policy = Context();
            var route = new ConfidentialJournalRoute(Guid.NewGuid(), policy, sender,
                ConfidentialPlaintextMemory.Managed, 2);
            ulong[] Row(ulong ordinal)
            {
                var row = new ulong[39]; row[1] = 1; row[2] = ordinal;
                row[3] = ordinal; row[4] = ordinal; row[5] = 16;
                row[38] = 0x123456789ABCDEF0UL;
                return row;
            }
            var root = bridge.PublishPublic(Row(1), 1);
            Assert.Throws<InvalidOperationException>(() => bridge.ConfirmAcknowledged(2));
            Assert.Throws<CryptographicException>(() => bridge.PublishSecret(Row(2), 2, route));
            bridge.ConfirmAcknowledged(1);

            ulong[] secret = Row(2);
            secret[13] = 1;
            secret[21] = 1;
            backing.FailWrite = true;
            Assert.Throws<IOException>(() => bridge.PublishSecret(secret, 2, route));
            backing.FailWrite = false;
            Assert.Equal(1UL, bridge.PublishedOrdinal);
            Assert.Equal(2UL, writer.LastAccepted);
            Assert.Equal(2, sender.Secrets.Count);
            Assert.Throws<InvalidOperationException>(() => bridge.ConfirmAcknowledged(2));
            Assert.Throws<CryptographicException>(() => bridge.PublishPublic(secret, 2));
            Assert.Throws<CryptographicException>(() => bridge.PublishSecret(secret, 2, route with { Domain = Guid.NewGuid() }));
            ulong[] altered = secret.ToArray();
            altered[38] ^= 1;
            Assert.Throws<CryptographicException>(() => bridge.PublishSecret(altered, 2, route));
            ulong[] restored = Enumerable.Repeat(99UL, 39).ToArray();
            Assert.False(bridge.TryReadDependency(2, restored));
            Assert.All(restored, cell => Assert.Equal(99UL, cell));

            string secondHead = Path.Combine(headPath, "0000000000000002.head");
            barrier.Observe = path =>
            {
                if (path == headPath && File.Exists(secondHead)) throw new IOException("post-rename");
            };
            var uncertain = Assert.Throws<JournalPublicationUncertainException>(() => bridge.PublishSecret(secret, 2, route));
            barrier.Observe = null;
            var checkpoint = bridge.PublishSecret(secret, 2, route);
            Assert.Equal(uncertain.Checkpoint.Digest, checkpoint.Digest);
            Assert.Equal(checkpoint.Digest, bridge.PublishSecret(secret, 2, route).Digest);
            Assert.Equal(2, sender.Secrets.Count);
            Assert.True(bridge.TryReadDependency(2, restored));
            for (int i = 0; i < restored.Length; i++)
                Assert.Equal(i is 3 or 4 ? 2UL : 0UL, restored[i]);
            Assert.True(writer.TryReadPublic(2, restored));
            Assert.Equal(0UL, restored[5]);
            Assert.Equal(0UL, restored[38]);
            Assert.Equal(1UL, restored[13]);
            Assert.Equal(1UL, restored[21]);
            Assert.True(writer.TryReadSecret(2, route.Domain, policy,
                new TestReceiver(), new TestReceiver(), (_, _) => true, route.Memory, restored));
            Assert.Equal(secret, restored);
            Assert.Throws<InvalidOperationException>(() => bridge.AcknowledgeSecret(3, (_, _) => true));
            Assert.False(bridge.AcknowledgeSecret(2, (exact, ordinal) =>
            {
                Assert.Equal(2UL, ordinal);
                Assert.True(exact.SequenceEqual(secret));
                return false;
            }));
            Assert.Throws<CryptographicException>(() => bridge.PublishPublic(secret, 2));
            Assert.Equal(checkpoint.Digest, bridge.PublishSecret(secret, 2, route).Digest);
            Assert.True(bridge.AcknowledgeSecret(2, (exact, ordinal) =>
                ordinal == 2 && exact.SequenceEqual(secret)));
            Assert.Throws<InvalidOperationException>(() => bridge.AcknowledgeSecret(2, (_, _) => true));

            // Causal reads do not depend on decryption or ciphertext availability.
            var range = Assert.IsType<JournalRangeReference>(heads.FindRange(checkpoint, 2));
            var descriptor = ConfidentialJournalRange.Decode(heads.ReadBlock(range.Block), heads.JournalId, 39, 2, 1);
            File.Delete(Path.Combine(blockPath, descriptor.Ciphertext.Digest + ".block"));
            Assert.True(bridge.TryReadDependency(2, restored));
            Assert.Equal(2UL, restored[3]);
            Assert.Equal(2UL, restored[4]);
            Assert.Equal(3UL, bridge.PublishPublic(Row(3), 3).LastOrdinal);
            bridge.ConfirmAcknowledged(3);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfidentialMediumReplayRequiresOrdinalAndDualAuthorityWithoutLeakingDependencyPayload(bool mapped)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        string directory = Directory.CreateTempSubdirectory("ubytec-secret-replay-").FullName;
        try
        {
            var storage = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var blocks = new FileJournalBlockStore(Path.Combine(directory, "blocks"), storage);
            using var heads = new FileJournalHeadStore(Path.Combine(directory, "heads"), blocks,
                Guid.NewGuid(), 39, RandomNumberGenerator.GetBytes(32));
            using var writer = new MixedJournalWriter(heads, heads.Create(), directory, storage, 59);
            using var bridge = new MixedMediumJournalBridge(writer);
            var policy = Context();
            var route = new ConfidentialJournalRoute(Guid.NewGuid(), policy, new TestSender(),
                ConfidentialPlaintextMemory.Guarded, 2);
            ulong[] Row(ulong ordinal)
            {
                var row = new ulong[39]; row[3] = ordinal; row[4] = ordinal; row[38] = 123456789;
                return row;
            }
            bridge.PublishPublic(Row(1), 1); bridge.ConfirmAcknowledged(1);
            var pin = bridge.PublishSecret(Row(2), 2, route); bridge.ConfirmAcknowledged(2);
            bool allowOrdinal = false, allowBoth = false;
            var device = new TestReceiver(); var authority = new TestReceiver();
            var grant = new ConfidentialMediumReplayAuthority(route.Domain, policy, device, authority,
                ordinal => allowOrdinal && ordinal == 2,
                (request, _) => allowBoth || request.Role == ConfidentialRecipientRole.Device,
                ConfidentialPlaintextMemory.Guarded);
            var replay = new ConfidentialMediumJournalReplay(heads, pin, grant);
            Assert.True(replay.Match(1, false, (expected, last) => last == 1 && expected.SequenceEqual(Row(1))));
            Assert.Throws<UnauthorizedAccessException>(() => replay.Match(1, true, (_, _) => true));
            Assert.Empty(device.Requests); Assert.Empty(authority.Requests);
            Assert.Equal(1UL, replay.Matched);
            allowOrdinal = true;
            Assert.ThrowsAny<CryptographicException>(() => replay.Match(1, true, (_, _) => true));
            Assert.Empty(device.Requests); Assert.Empty(authority.Requests);
            allowBoth = true;
            Assert.True(replay.Match(1, true, (expected, last) => last == 2 && expected.SequenceEqual(Row(2))));
            Assert.Single(device.Requests); Assert.Single(authority.Requests);
            allowOrdinal = false;
            var range = Assert.IsType<JournalRangeReference>(heads.FindRange(pin, 2));
            var descriptor = ConfidentialJournalRange.Decode(heads.ReadBlock(range.Block), heads.JournalId, 39, 2, 1);
            File.Delete(Path.Combine(directory, "blocks", descriptor.Ciphertext.Digest + ".block"));
            ulong[] causal = new ulong[39];
            Assert.True(replay.TryReadDependency(2, causal));
            Assert.All(Enumerable.Range(0, 39), i => Assert.Equal(i is 3 or 4 ? 2UL : 0UL, causal[i]));
            Assert.Single(device.Requests); Assert.Single(authority.Requests);
            Assert.True(replay.Complete(2));
            var wrongRoute = new ConfidentialMediumJournalReplay(heads, pin, grant);
            Assert.False(wrongRoute.Match(1, true, (_, _) => true));
            Assert.True(wrongRoute.Diverged);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicMediumReplayPinsHistoryAndStopsAtFirstMismatch(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-replay-").FullName;
        try
        {
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var blocks = new CachedJournalBlockStore(
                new FileJournalBlockStore(Path.Combine(directory, "blocks"), access), 0);
            using var heads = new FileJournalHeadStore(Path.Combine(directory, "heads"), blocks,
                Guid.NewGuid(), 39, RandomNumberGenerator.GetBytes(32));
            using var writer = new PublicJournalWriter(heads, heads.Create(), directory, access, 47);
            ulong[] Row(ulong ordinal)
            {
                var row = new ulong[39]; row[3] = ordinal; row[4] = ordinal; row[38] = ordinal * 17;
                return row;
            }
            for (ulong i = 1; i <= 5; i++) writer.Append(Row(i));
            var pinned = writer.Flush();
            writer.Append(Row(6));
            var newer = writer.Flush();
            var replay = new PublicMediumJournalReplay(heads, pinned);
            ulong[] dependency = new ulong[39];
            Assert.False(replay.TryReadDependency(1, dependency));
            Assert.True(replay.Match(2, (expected, last) =>
                last == 2 && expected.SequenceEqual(Row(1).Concat(Row(2)).ToArray())));
            Assert.True(replay.TryReadDependency(1, dependency));
            Assert.Equal(Row(1), dependency);
            Assert.False(replay.TryReadDependency(3, dependency));
            Assert.False(replay.Match(1, (expected, last) => false));
            Assert.Equal(2UL, replay.Matched);
            Assert.True(replay.Diverged);
            Assert.Throws<InvalidOperationException>(() => replay.Match(1, (_, _) => true));
            var complete = new PublicMediumJournalReplay(heads, pinned);
            for (ulong i = 1; i <= 5; i++)
                Assert.True(complete.Match(1, (expected, last) => last == i && expected.SequenceEqual(Row(i))));
            Assert.True(complete.Complete(5));
            var extra = new PublicMediumJournalReplay(heads, pinned);
            Assert.True(extra.Match(5, (_, _) => true));
            Assert.False(extra.Match(1, (_, _) => true));
            var shortRun = new PublicMediumJournalReplay(heads, pinned);
            Assert.False(shortRun.Complete(0));
            Assert.Equal(newer.Digest, heads.ReadNext(pinned)!.Digest);
            Assert.Equal(0, blocks.ResidentCount);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void RecoveryOnlyRetiresNoAuditHistoryButNeverExceedsRecoveryOrCausalCoverage()
    {
        const ulong last = 100;
        var mode = MediumJournalRetention.RecoveryOnly;
        Assert.Equal(MediumJournalRetentionMode.RecoveryOnly, mode.Mode);
        Assert.Null(mode.TailEvents);
        Assert.Equal(last, mode.RequestedThrough(last));
        Assert.Equal(0UL, mode.PlanRetireThrough(last, 0, last));
        Assert.Equal(0UL, mode.PlanRetireThrough(last, last, 0));
        Assert.Equal(80UL, mode.PlanRetireThrough(last, 80, 95));
        Assert.Equal(60UL, mode.PlanRetireThrough(last, 80, 60));
        Assert.Equal(last, mode.PlanRetireThrough(last, last, last));
        Assert.Equal(70UL, MediumJournalRetention.Tail(30).PlanRetireThrough(last, 80, 95));
        Assert.Equal(0UL, MediumJournalRetention.Full.PlanRetireThrough(last, last, last));
        Assert.Equal(0UL, default(MediumJournalRetention).RequestedThrough(last));
        Assert.Equal(0UL, mode.PlanRetireThrough(0, 0, 0));
        Assert.Equal(ulong.MaxValue, mode.PlanRetireThrough(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => mode.PlanRetireThrough(last, 101, last));
        Assert.Throws<ArgumentOutOfRangeException>(() => mode.PlanRetireThrough(last, last, 101));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CausalArchiveRetainsOnlyClocksAndOrdinalsUnderIndependentPin(bool mapped)
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-causal-archive-").FullName;
        try
        {
            var access = mapped ? JournalStorageAccess.Mapped : JournalStorageAccess.Buffered;
            var blocks = new CachedJournalBlockStore(
                new FileJournalBlockStore(Path.Combine(directory, "blocks"), access), 0);
            using var heads = new FileJournalHeadStore(Path.Combine(directory, "source"), blocks,
                Guid.NewGuid(), 39, RandomNumberGenerator.GetBytes(32));
            var genesis = heads.Create();
            using var writer = new PublicJournalWriter(heads, genesis, directory, access, 47);
            for (ulong i = 1; i <= 7; i++)
            {
                var row = new ulong[39]; row[3] = i * 19; row[4] = i; row[38] = 123456;
                writer.Append(row);
            }
            var pinned = writer.Flush();
            Guid archiveId = Guid.NewGuid();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            using var archive = MediumJournalCausalArchive.OpenBound(Path.Combine(directory, "archive"),
                blocks, heads.JournalId, archiveId, Convert.FromHexString(genesis.Digest), key);
            var zero = archive.Create();
            Assert.Equal(0UL, MediumJournalRetention.Full.RequestedThrough(7));
            ulong through = MediumJournalRetention.Tail(3).RequestedThrough(7);
            Assert.Equal(4UL, through);
            var first = MediumJournalCausalArchive.Extend(heads, pinned, archive, zero, through,
                directory, access, 18);
            Assert.Equal(4UL, first.LastOrdinal);
            var rest = MediumJournalCausalArchive.Extend(heads, pinned, archive, first, 7,
                directory, access, 18);
            Assert.Equal(7UL, rest.LastOrdinal);
            var evidence = new ulong[39];
            Assert.False(MediumJournalCausalArchive.TryReadDependency(archive, first, 5, evidence));
            for (ulong i = 1; i <= 7; i++)
            {
                Assert.True(MediumJournalCausalArchive.TryReadDependency(archive, rest, i, evidence));
                for (int cell = 0; cell < evidence.Length; cell++)
                    Assert.Equal(cell == 3 ? i * 19 : cell == 4 ? i : 0UL, evidence[cell]);
            }
            Assert.Equal(rest.Digest, MediumJournalCausalArchive.Extend(heads, pinned, archive, rest,
                7, directory, access, 18).Digest);
            Assert.Null(archive.ReadNext(rest));
            Assert.Null(heads.ReadNext(pinned));
            using var wrong = MediumJournalCausalArchive.OpenBound(Path.Combine(directory, "archive"),
                blocks, Guid.NewGuid(), archiveId, Convert.FromHexString(genesis.Digest), key);
            Assert.Throws<CryptographicException>(() => wrong.OpenCheckpoint(0, zero.Digest));
            Assert.Equal(0, blocks.ResidentCount);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void PublicationDriverRetriesStorageBeforeAcknowledgingAndDoesNotAdvanceAgain()
    {
        string directory = Directory.CreateTempSubdirectory("ubytec-publication-driver-").FullName;
        try
        {
            var backing = new CountingJournalStore(new FileJournalBlockStore(Path.Combine(directory, "blocks"),
                JournalStorageAccess.Buffered));
            using var heads = new FileJournalHeadStore(Path.Combine(directory, "heads"), backing,
                Guid.NewGuid(), 39, RandomNumberGenerator.GetBytes(32));
            using var writer = new PublicJournalWriter(heads, heads.Create(), directory, JournalStorageAccess.Buffered, 47);
            var bridge = new PublicMediumJournalBridge(writer);
            var state = new MediumReplayState(0, 0, 0);
            ulong[] row = new ulong[39]; row[3] = 1; row[4] = 1; row[38] = 99;
            int advances = 0, reads = 0, acknowledgements = 0;
            using var driver = new MediumJournalPublicationDriver(bridge, () => state,
                () => { advances++; state = advances == 1 ? new(5, 1, 1) : new(2, 1, 0); return state.Status; },
                () => 1, _ => throw new InvalidOperationException(), _ => false,
                destination => { reads++; row.AsSpan().CopyTo(destination); },
                (expected, ordinal) =>
                {
                    Assert.Equal(1UL, bridge.PublishedOrdinal);
                    Assert.True(expected.SequenceEqual(row));
                    acknowledgements++; state = new(1, ordinal, 0); return true;
                });
            Assert.Equal(MediumPublicationProgress.Advanced, driver.Step());
            backing.FailWrite = true;
            Assert.Throws<IOException>(() => driver.Step());
            Assert.Equal(0UL, driver.Acknowledged);
            Assert.Equal(0, acknowledgements);
            Assert.Equal(1, advances);
            backing.FailWrite = false;
            Assert.Equal(MediumPublicationProgress.Advanced, driver.Step());
            Assert.Equal(1, reads);
            Assert.Equal(1, acknowledgements);
            Assert.Equal(1UL, driver.Acknowledged);
            Assert.Equal(MediumPublicationProgress.Advanced, driver.Step());
            Assert.Equal(MediumPublicationProgress.Complete, driver.Step());
            Assert.Throws<InvalidOperationException>(() => driver.Step());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void FirstContributionIsClearedWhenSecondEncapsulationFails()
    {
        var sender = new TestSender { FailSecond = true };
        Assert.ThrowsAny<CryptographicException>(() => PortableConfidentialProtection.Seal("content"u8, Context(), sender));
        Assert.All(Assert.Single(sender.Secrets), b => Assert.Equal((byte)0, b));
    }
}
