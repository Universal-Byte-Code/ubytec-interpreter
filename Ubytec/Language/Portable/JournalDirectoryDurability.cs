using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Ubytec.Language.Portable;

/// <summary>Trusted host directory persistence policy. Implementations must
/// synchronize the directory and any newly created ancestor entries before
/// reporting success. No implicit fallback to process-only durability.</summary>
internal interface IJournalDirectoryBarrier
{
    void Synchronize(string directory);
}

/// <summary>Linux local-filesystem directory fsync. Assumes a trusted directory
/// hierarchy and a filesystem/device honoring flushes. Not a guarantee
/// against faulty hardware, remote storage or hostile filesystem rollback.</summary>
internal sealed class LinuxJournalDirectoryBarrier : IJournalDirectoryBarrier
{
    private const int Interrupted = 4; // Linux EINTR

    internal LinuxJournalDirectoryBarrier()
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Linux journal directory fsync requires Linux.");
    }

    public void Synchronize(string directory)
    {
        // Persist the directory entries themselves, then the ancestors that
        // make newly created directories reachable after power loss.
        for (DirectoryInfo? current = new(Path.GetFullPath(directory)); current is not null;
            current = current.Parent)
            SyncOne(current.FullName);
    }

    private static void SyncOne(string directory)
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException(directory);
        int fd;
        do { fd = Open(directory, 0); } // O_RDONLY; trusted existing directory
        while (fd < 0 && Marshal.GetLastPInvokeError() == Interrupted);
        if (fd < 0) throw Failure("Open journal directory", directory);
        try
        {
            int result;
            do { result = Fsync(fd); }
            while (result < 0 && Marshal.GetLastPInvokeError() == Interrupted);
            if (result != 0) throw Failure("Synchronize journal directory", directory);
        }
        finally
        {
            // On Linux close releases the descriptor even after EINTR.
            // Never retry close on an fd that could have been reused.
            _ = Close(fd);
        }
    }

    private static IOException Failure(string operation, string directory) =>
        new(operation + ": " + directory, new Win32Exception(Marshal.GetLastPInvokeError()));

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int fd);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fd);
}

/// <summary>The head rename succeeded but the final persistence barrier
/// did not. The caller must recover this exact generation before retrying,
/// rather than execute or publish the same event again.</summary>
internal sealed class JournalPublicationUncertainException(JournalHeadCheckpoint checkpoint, Exception cause)
    : IOException("Journal head was published but its durability is uncertain.", cause)
{
    internal JournalHeadCheckpoint Checkpoint { get; } = checkpoint;
}
