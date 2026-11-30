using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Ubytec.Language.Portable;

/// <summary>Host-side plaintext staging policy. Guarded modes require
/// Windows or Linux and do not silently downgrade. Not a TEE.</summary>
public enum ConfidentialPlaintextMemory
{
    Managed = 0, Guarded = 1, GuardedLocked = 2
}

/// <summary>Private owner of one authenticated payload. Spans are borrowed
/// synchronously by trusted code only; never share with Dispose or retain
/// beyond the owner's lifetime.</summary>
internal sealed unsafe class ConfidentialPlaintextBuffer : IDisposable
{
    private byte[]? managed;
    private GuardedPages? pages;
    private readonly int length;
    private bool disposed;

    internal ConfidentialPlaintextBuffer(int length, ConfidentialPlaintextMemory mode)
        : this(length, mode, PortableConfidentialEnvelope.MaxPayloadBytes) { }

    // A reconstructed PMF may include a directory and body, each independently
    // bounded by the envelope limit. Keep that limit for decrypted envelopes.
    internal static ConfidentialPlaintextBuffer CreateModuleImage(int length, ConfidentialPlaintextMemory mode) =>
        new(length, mode, PortableModuleFormat.MaxModuleBytes);

    private ConfidentialPlaintextBuffer(int length, ConfidentialPlaintextMemory mode, int maximumLength)
    {
        if (length < 1 || length > maximumLength)
            throw new ArgumentOutOfRangeException(nameof(length));
        this.length = length;
        switch (mode)
        {
            case ConfidentialPlaintextMemory.Managed:
                managed = new byte[length];
                break;
            case ConfidentialPlaintextMemory.Guarded:
            case ConfidentialPlaintextMemory.GuardedLocked:
                pages = new GuardedPages(length, mode == ConfidentialPlaintextMemory.GuardedLocked);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(mode));
        }
    }

    internal Span<byte> Span
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (managed is not null) return managed;
            if (pages!.IsReadOnly) throw new InvalidOperationException("Plaintext pages are sealed.");
            return new Span<byte>((void*)pages.Payload, length);
        }
    }

    // Seal only guarded allocations. Any writable borrow must have ended before
    // sealing; all future reads must finish before disposal.
    internal void SealReadOnly()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (pages is null) throw new InvalidOperationException("Managed plaintext cannot be page-sealed.");
        pages.SealReadOnly();
    }

    internal ReadOnlySpan<byte> ReadOnlySpan
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (managed is not null) return managed;
            return new ReadOnlySpan<byte>((void*)pages!.Payload, length);
        }
    }

    internal byte[] DetachManaged()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        byte[] result = managed ?? throw new InvalidOperationException("Native plaintext cannot be detached.");
        managed = null;
        disposed = true;
        return result;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (managed is not null) CryptographicOperations.ZeroMemory(managed);
        managed = null;
        var owner = pages;
        pages = null;
        owner?.Retire();
    }

    // Whole-page allocation: inaccessible guard pages, read/write non-executable
    // payload, explicit erase before releasing the mapping. The OS can still
    // expose memory to trusted process code or privileged observers.
    private sealed class GuardedPages : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly bool windows;
        private readonly int page, payloadBytes, totalBytes;
        private bool writable, locked, readOnly;
        private bool releaseAttempted;
        private int restoreError, unlockError, releaseError;
        private bool restored = true, unlocked = true, released;

        // Explicit disposal checks the result of SafeHandle's nonthrowing
        // release callback. Finalization remains nonthrowing and best effort.
        // No DangerousAddRef borrows are permitted by this private owner.
        internal void Retire()
        {
            Dispose();
            if (!releaseAttempted || !restored || !unlocked || !released)
                throw new IOException($"Guarded plaintext retirement failed: " +
                    $"restore={restored} ({restoreError}), unlock={unlocked} ({unlockError}), " +
                    $"release={released} ({releaseError}).");
        }

        internal bool IsReadOnly => readOnly;

        internal nint Payload => handle + page;

        internal GuardedPages(int length, bool requireLock) : base(true)
        {
            windows = OperatingSystem.IsWindows();
            if (!windows && !OperatingSystem.IsLinux())
                throw new PlatformNotSupportedException("Guarded plaintext requires Windows or Linux.");
            page = Environment.SystemPageSize;
            payloadBytes = checked((length + page - 1) / page * page);
            totalBytes = checked(payloadBytes + 2 * page);
            nint address = windows
                ? VirtualAlloc(0, (nuint)totalBytes, 0x3000, 0x01)
                : mmap(0, (nuint)totalBytes, 0, 0x22, -1, 0);
            if (address == 0 || address == -1)
                throw Failure("Allocate guarded plaintext");
            SetHandle(address);
            try
            {
                if (!(windows ? VirtualProtect(Payload, (nuint)payloadBytes, 0x04, out _)
                    : mprotect(Payload, (nuint)payloadBytes, 3) == 0))
                    throw Failure("Enable plaintext pages");
                writable = true;
                if (requireLock)
                {
                    if (!(windows ? VirtualLock(Payload, (nuint)payloadBytes)
                        : mlock(Payload, (nuint)payloadBytes) == 0))
                        throw Failure("Lock plaintext pages");
                    locked = true;
                    // Linux MADV_DONTDUMP; Windows has no equivalent guarantee
                    // in this adapter. Locking alone is not dump exclusion.
                    if (!windows && madvise(Payload, (nuint)payloadBytes, 16) != 0)
                        throw Failure("Exclude plaintext pages from Linux core dumps");
                }
            }
            catch (Exception admission)
            {
                try { Retire(); }
                catch (Exception retirement) { throw new AggregateException(admission, retirement); }
                throw;
            }
        }

        internal void SealReadOnly()
        {
            if (readOnly) return;
            if (!(windows ? VirtualProtect(Payload, (nuint)payloadBytes, 0x02, out _)
                : mprotect(Payload, (nuint)payloadBytes, 1) == 0))
                throw Failure("Seal plaintext pages read-only");
            readOnly = true;
        }

        protected override bool ReleaseHandle()
        {
            // Restore write permission only during retirement, with no live
            // readers. If the OS refuses, release the mapping without writing
            // through read-only pages and report unsuccessful cleanup.
            releaseAttempted = true;
            restored = !readOnly || (windows
                ? VirtualProtect(Payload, (nuint)payloadBytes, 0x04, out _)
                : mprotect(Payload, (nuint)payloadBytes, 3) == 0);
            if (!restored) restoreError = Marshal.GetLastPInvokeError();
            if (writable && restored)
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)Payload, payloadBytes));

            // Do not explicitly unlock unerased plaintext: successful unmap
            // releases the lock with the mapping. If unmap fails, retain the
            // lock and attempt to make the abandoned mapping inaccessible.
            if (locked && restored)
            {
                unlocked = windows ? VirtualUnlock(Payload, (nuint)payloadBytes)
                    : munlock(Payload, (nuint)payloadBytes) == 0;
                if (!unlocked) unlockError = Marshal.GetLastPInvokeError();
            }
            released = windows ? VirtualFree(handle, 0, 0x8000) : munmap(handle, (nuint)totalBytes) == 0;
            if (!released)
            {
                releaseError = Marshal.GetLastPInvokeError();
                if (windows) _ = VirtualProtect(Payload, (nuint)payloadBytes, 0x01, out _);
                else _ = mprotect(Payload, (nuint)payloadBytes, 0);
            }
            return restored && unlocked && released;
        }

        private static Exception Failure(string operation) =>
            new Win32Exception(Marshal.GetLastPInvokeError(), operation + " failed.");

        [DllImport("kernel32", SetLastError = true)] private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protection);
        [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualProtect(nint address, nuint size, uint protection, out uint oldProtection);
        [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualFree(nint address, nuint size, uint freeType);
        [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualLock(nint address, nuint size);
        [DllImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualUnlock(nint address, nuint size);
        [DllImport("libc", SetLastError = true)] private static extern nint mmap(nint address, nuint length, int protection, int flags, int fd, nint offset);
        [DllImport("libc", SetLastError = true)] private static extern int mprotect(nint address, nuint length, int protection);
        [DllImport("libc", SetLastError = true)] private static extern int munmap(nint address, nuint length);
        [DllImport("libc", SetLastError = true)] private static extern int mlock(nint address, nuint length);
        [DllImport("libc", SetLastError = true)] private static extern int munlock(nint address, nuint length);
        [DllImport("libc", SetLastError = true)] private static extern int madvise(nint address, nuint length, int advice);
    }
}
