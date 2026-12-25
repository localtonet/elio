using Elio.Core;
using Microsoft.Win32.SafeHandles;

namespace Elio.Connections;

/// <summary>A file that is about to be written to a server, wherever it is now.</summary>
internal abstract class CopySource : IAsyncDisposable
{
    /// <summary>How many bytes are copied. What is added to the file after it was opened is not.</summary>
    public abstract long Size { get; }

    /// <summary>When the file was last changed, or <see cref="DateTime.MinValue"/> where nobody knows.</summary>
    public abstract DateTime ModifiedUtc { get; }

    /// <summary>The file's permissions as the digits of chmod, or null where that means nothing.</summary>
    public virtual short? Mode => null;

    /// <summary>Fills a buffer with the bytes from this place on. Reading on where the last call ended costs least.</summary>
    /// <exception cref="EndOfStreamException">There are not that many bytes any more.</exception>
    public abstract ValueTask ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellation);

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private protected static EndOfStreamException GotShorter() => new(L.T("The file got shorter during the transfer."));
}

/// <summary>A file on this computer.</summary>
internal sealed class LocalFile : CopySource
{
    private readonly string _path;
    private readonly SafeFileHandle _file;

    public LocalFile(string path)
    {
        _path = path;
        _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
        Size = RandomAccess.GetLength(_file);

        // On Windows a file has no permissions of this kind.
        if (OperatingSystem.IsWindows()) return;
        int bits = (int)File.GetUnixFileMode(path);
        Mode = (short)((((bits >> 6) & 7) * 100) + (((bits >> 3) & 7) * 10) + (bits & 7));
    }

    public override long Size { get; }

    // Looked at when it is asked for, which is at the end: that is the time of what was sent.
    public override DateTime ModifiedUtc => File.GetLastWriteTimeUtc(_path);

    public override short? Mode { get; }

    public override ValueTask ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellation) => ReadExactlyAsync(_file, buffer, offset, cancellation);

    public override ValueTask DisposeAsync()
    {
        _file.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static async ValueTask ReadExactlyAsync(SafeFileHandle file, Memory<byte> buffer, long offset, CancellationToken cancellation)
    {
        while (buffer.Length > 0)
        {
            int read = await RandomAccess.ReadAsync(file, buffer, offset, cancellation).ConfigureAwait(false);
            if (read == 0) throw GotShorter();
            buffer = buffer[read..];
            offset += read;
        }
    }
}

/// <summary>What is in memory, such as a text from the editor.</summary>
internal sealed class BytesInMemory(byte[] data) : CopySource
{
    public override long Size => data.Length;

    public override DateTime ModifiedUtc => DateTime.UtcNow;

    public override ValueTask ReadAsync(Memory<byte> buffer, long offset, CancellationToken cancellation)
    {
        data.AsMemory((int)offset, buffer.Length).CopyTo(buffer);
        return ValueTask.CompletedTask;
    }
}
