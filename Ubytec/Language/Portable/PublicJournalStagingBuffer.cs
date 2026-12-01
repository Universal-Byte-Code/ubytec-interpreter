using System.IO.MemoryMappedFiles;

namespace Ubytec.Language.Portable;

/// <summary>Single-owner, fixed-extent PUBLIC staging shared by journal
/// row and vector segment writers. Mapped bytes are disposable working
/// storage, not published history. No implicit downgrade or confidential
/// plaintext custody. Borrowed spans must not outlive this owner.</summary>
internal sealed unsafe class PublicJournalStagingBuffer : IDisposable
{
    private readonly int extent;
    private byte[]? buffer;
    private FileStream? file;
    private MemoryMappedFile? mapping;
    private MemoryMappedViewAccessor? view;
    private byte* pointer;
    private bool acquired, disposed;

    internal PublicJournalStagingBuffer(string? directory, JournalStorageAccess access, int extent)
    {
        if (extent <= 0 || extent > JournalStorageReference.MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(extent));
        this.extent = extent;
        try
        {
            switch (access)
            {
                case JournalStorageAccess.Buffered:
                    buffer = new byte[extent];
                    break;
                case JournalStorageAccess.Mapped:
                    ArgumentException.ThrowIfNullOrEmpty(directory);
                    Directory.CreateDirectory(directory);
                    string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".staging");
                    file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                        bufferSize: 4096, FileOptions.DeleteOnClose);
                    file.SetLength(extent);
                    mapping = MemoryMappedFile.CreateFromFile(file, null, 0,
                        MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                    view = mapping.CreateViewAccessor(0, extent, MemoryMappedFileAccess.ReadWrite);
                    view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                    acquired = true;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(access));
            }
        }
        catch { Dispose(); throw; }
    }

    internal Span<byte> Bytes
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return buffer is not null ? buffer :
                new Span<byte>(pointer + view!.PointerOffset, extent);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (acquired)
        {
            view!.SafeMemoryMappedViewHandle.ReleasePointer();
            acquired = false;
        }
        pointer = null;
        view?.Dispose(); mapping?.Dispose(); file?.Dispose();
        buffer = null;
    }
}
