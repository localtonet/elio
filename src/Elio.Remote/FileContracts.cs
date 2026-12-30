using Elio.Connections;
using Elio.Core;

namespace Elio.Remote;

// Where a file is being asked about, and what is to be done there. One shape for all, so that there is little of it.
internal sealed class FileDto
{
    public string Path { get; set; } = string.Empty;

    /// <summary>For an operation that has two places, or the temporary name of a transfer.</summary>
    public string? To { get; set; }

    public int Mode { get; set; }
    public long Offset { get; set; }
    public int Count { get; set; }
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public short? Permissions { get; set; }

    /// <summary>A file being read, by the number its reader was given.</summary>
    public int Source { get; set; }

    /// <summary>A file of another server connection to copy from, or 0 when the browser holds it.</summary>
    public int From { get; set; }

    public EntryDto? Entry { get; set; }
}

internal sealed class EntryDto
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public bool IsDirectory { get; set; }
    public bool IsSymbolicLink { get; set; }
    public string Permissions { get; set; } = string.Empty;
    public double TimeOffSeconds { get; set; }

    public static EntryDto Of(RemoteEntry entry) => new()
    {
        Name = entry.Name, FullPath = entry.FullPath, Size = entry.Size, ModifiedUtc = entry.ModifiedUtc,
        IsDirectory = entry.IsDirectory, IsSymbolicLink = entry.IsSymbolicLink, Permissions = entry.Permissions, TimeOffSeconds = entry.TimeOff.TotalSeconds,
    };

    public RemoteEntry ToEntry() => new(Name, FullPath, Size, ModifiedUtc, IsDirectory, IsSymbolicLink, Permissions) { TimeOff = TimeSpan.FromSeconds(TimeOffSeconds) };
}

internal sealed class FilesOpenedDto
{
    public int Handle { get; set; }
    public string Home { get; set; } = string.Empty;
    public int Parallel { get; set; }

    /// <summary>The certificate an FTP server showed, so that the browser can note it.</summary>
    public string? CertificateAlgorithm { get; set; }
    public string? CertificateFingerprint { get; set; }
}

internal sealed class FtpDto
{
    public int Attempt { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string User { get; set; } = string.Empty;
    public string? Password { get; set; }
    public FtpEncryption Encryption { get; set; }
    public string? Charset { get; set; }
    public bool AllowUnencrypted { get; set; }
}

internal sealed class ListingDto
{
    public List<EntryDto> Entries { get; set; } = [];
}

/// <summary>What is at a path, or that there is nothing.</summary>
internal sealed class StatDto
{
    public bool Found { get; set; }
    public long Size { get; set; }
    public DateTime ModifiedUtc { get; set; }
    public bool IsDirectory { get; set; }
}

internal sealed class ProgressDto
{
    public long? Position { get; set; }
    public long Added { get; set; }
}
