using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class JournalCustodyTests
{
    // A synchronously waited Task.Run can execute inline on its waiter.
    // Custody intentionally allows owner-thread reads during a sweep.
    // Use a dedicated managed thread, never the task scheduler, to test
    // the foreign-thread rejection contract.
    internal static void AssertForeignThreadRejected(Action action)
    {
        int owner = Environment.CurrentManagedThreadId;
        int worker = 0;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            worker = Environment.CurrentManagedThreadId;
            failure = Record.Exception(action);
        }) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)),
            "Foreign custody operation did not terminate.");
        Assert.NotEqual(owner, worker);
        Assert.IsType<InvalidOperationException>(failure);
    }

    [Fact]
    public void SweepAllowsOwnerReadButRejectsForeignReadsAndMutations()
    {
        string path = Path.Combine(Path.GetTempPath(), "ubytec-custody-threads-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            var blocks = new CustodiedJournalBlockStore(
                new FileJournalBlockStore(Path.Combine(path, "blocks"), JournalStorageAccess.Buffered));
            using var heads = new FileJournalHeadStore(Path.Combine(path, "heads"), blocks,
                Guid.NewGuid(), PublicMediumJournalBridge.Width, new byte[32]);
            var pin = heads.Create();
            using (blocks.EnterSweep())
            {
                Assert.Equal(pin, heads.OpenCheckpoint(pin.Generation, pin.Digest));
                AssertForeignThreadRejected(() => heads.OpenCheckpoint(pin.Generation, pin.Digest));
                AssertForeignThreadRejected(() => blocks.Read(pin.Root));
                AssertForeignThreadRejected(() =>
                {
                    using var operation = blocks.EnterOperation();
                });
                Assert.Throws<InvalidOperationException>(() =>
                    blocks.Put(JournalStorageBlock.FromPublic("not during sweep"u8)));
                Assert.Throws<InvalidOperationException>(() => blocks.EnterSweep());
            }
            Assert.Equal(pin, heads.OpenCheckpoint(pin.Generation, pin.Digest));
            using (blocks.EnterOperation())
                Assert.Throws<InvalidOperationException>(() => blocks.EnterSweep());
        }
        finally { Directory.Delete(path, recursive: true); }
    }
}
