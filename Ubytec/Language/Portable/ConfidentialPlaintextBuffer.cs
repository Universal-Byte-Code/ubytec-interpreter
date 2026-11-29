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
    {
        if (length is < 1 or > PortableConfidentialEnvelope.MaxPayloadBytes)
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
            return new Span<byte>((void*)pages!.Payload, length);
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
        pages?.Dispose();
        pages = null;
    }

    // Whole-page allocation: inaccessible guard pages, read/write non-executable
    // payload, explicit erase before releasing the mapping. The OS can still
    // expose memory to trusted process code or privileged observers.
    private sealed class GuardedPages : SafeHandleZeroOrMinusOneIsInvalid
    {
        private readonly bool windows;
        private readonly int page, payloadBytes, totalBytes;
        private bool writable, locked;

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
            catch { Dispose(); throw; }
        }

        protected override bool ReleaseHandle()
        {
            if (writable)
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)Payload, payloadBytes));
            if (locked)
            {
                if (windows) _ = VirtualUnlock(Payload, (nuint)payloadBytes);
                else _ = munlock(Payload, (nuint)payloadBytes);
            }
            return windows ? VirtualFree(handle, 0, 0x8000) : munmap(handle, (nuint)totalBytes) == 0;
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
