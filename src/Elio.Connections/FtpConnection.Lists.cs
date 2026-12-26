using System.Globalization;
using Elio.Core;

namespace Elio.Connections;

public sealed partial class FtpConnection
{
    // A list longer than this is no list any more.
    private const int LongestList = 128 * 1024 * 1024;

    // Whether a link leads to a folder is only told by trying, one after the other.
    private const int MostLinks = 100;
    private static readonly TimeSpan LongestForLinks = TimeSpan.FromSeconds(5);

    // Clocks are apart by whole quarters of an hour.
    private const double ClockStep = 15;
    private const double LargestShift = 14 * 60;

    private async Task<List<RemoteEntry>> ListAsync(FtpLine line, string path, CancellationToken cancellation)
    {
        // The list is asked for without the name of the folder, which some servers would take for a pattern or for options.
        await line.DoAsync("CWD " + path, cancellation).ConfigureAwait(false);

        List<RemoteEntry> entries;
        FtpFacts facts = _logins.Facts;
        if (facts.Has("MLST") || facts.Has("MLSD"))
        {
            try
            {
                IEnumerable<string> lines = await ReadListAsync(line, "MLSD", cancellation).ConfigureAwait(false);
                entries = [.. lines.Select(l => FtpListing.ReadFacts(l, path)).OfType<RemoteEntry>()];
                return await FollowLinksAsync(line, entries, cancellation).ConfigureAwait(false);
            }
            catch (FtpException ex) when (ex.Code is 500 or 501 or 502 or 504)
            {
                facts.Forget("MLST");
                facts.Forget("MLSD");
            }
        }

        entries = FtpListing.Read(await ReadOldListAsync(line, cancellation).ConfigureAwait(false), path, DateTime.UtcNow)
            ?? throw new FtpException(L.T("The server lists the folder in a way that Elio cannot read."));
        entries = await SetClockAsync(line, entries, cancellation).ConfigureAwait(false);
        return await FollowLinksAsync(line, entries, cancellation).ConfigureAwait(false);
    }

    private async Task<List<string>> ReadOldListAsync(FtpLine line, CancellationToken cancellation)
    {
        FtpFacts facts = _logins.Facts;
        if (facts.ShowsAll != false)
        {
            try
            {
                List<string> all = await ReadListAsync(line, "LIST -a", cancellation).ConfigureAwait(false);
                if (all.Count > 0) facts.ShowsAll = true;
                if (facts.ShowsAll == true) return all;
            }
            catch (FtpException) when (facts.ShowsAll is null)
            {
                // Most likely it looks for a file of that name.
            }
        }

        try
        {
            List<string> usual = await ReadListAsync(line, "LIST", cancellation).ConfigureAwait(false);
            if (usual.Count > 0) facts.ShowsAll = false;
            return usual;
        }
        catch (FtpException ex) when (ex.Code is 450 or 550 && ex.Message == L.T("No such file or folder."))
        {
            // The folder is there, since the server has gone into it. So it is what would be in it that is not.
            return [];
        }
    }

    private async Task<List<string>> ReadListAsync(FtpLine line, string command, CancellationToken cancellation)
    {
        var all = new MemoryStream();
        await line.TransferAsync(command, from: 0, sends: false, async data =>
        {
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = await data.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                if (all.Length + read > LongestList) throw new FtpException(L.T("The server lists the folder in a way that Elio cannot read."));
                all.Write(buffer, 0, read);
            }
        }, cancellation).ConfigureAwait(false);

        return ReadLines(all.GetBuffer().AsSpan(0, (int)all.Length));
    }

    private List<string> ReadLines(ReadOnlySpan<byte> bytes)
    {
        _logins.Text.LookAt(bytes);
        var lines = new List<string>();
        foreach (Range range in bytes.Split((byte)'\n'))
        {
            ReadOnlySpan<byte> line = bytes[range].TrimEnd((byte)'\r');
            if (line.Length > 0) lines.Add(_logins.Text.Read(line));
        }

        return lines;
    }

    /// <summary>Turns the times of a list, which are those of a clock somewhere, into UTC. One file that the server is asked about says how far the two are apart.</summary>
    private async Task<List<RemoteEntry>> SetClockAsync(FtpLine line, List<RemoteEntry> entries, CancellationToken cancellation)
    {
        if (_logins.Facts.Ahead is null && entries.Find(e => e is { IsDirectory: false, IsSymbolicLink: false } && e.ModifiedUtc != DateTime.MinValue && e.TimeOff <= TimeSpan.FromMinutes(1)) is { } sample)
        {
            double minutes = await FindTimeAsync(line, sample.FullPath, cancellation).ConfigureAwait(false) is { } exact ? (sample.ModifiedUtc - exact).TotalMinutes : 0;
            double whole = Math.Round(minutes / ClockStep) * ClockStep;

            // Seconds are cut off in the list. Something else that is between the two is no difference of clocks.
            _logins.Facts.Ahead = Math.Abs(minutes - whole) <= 1.1 && Math.Abs(whole) <= LargestShift ? TimeSpan.FromMinutes(whole) : TimeSpan.Zero;
        }

        if (_logins.Facts.Ahead is not { } ahead || ahead == TimeSpan.Zero) return entries;

        // A clock that is not at UTC may have been an hour further or less far in the other half of the year.
        return [.. entries.Select(e => e.ModifiedUtc == DateTime.MinValue ? e : e with { ModifiedUtc = e.ModifiedUtc - ahead, TimeOff = e.TimeOff + TimeSpan.FromHours(1) })];
    }

    /// <summary>Finds out which links lead to a folder, and how large the files are that the others lead to.</summary>
    private static async Task<List<RemoteEntry>> FollowLinksAsync(FtpLine line, List<RemoteEntry> entries, CancellationToken cancellation)
    {
        long until = Environment.TickCount64 + (long)LongestForLinks.TotalMilliseconds;
        int followed = 0;
        for (int i = 0; i < entries.Count && followed < MostLinks && Environment.TickCount64 < until; i++)
        {
            RemoteEntry entry = entries[i];
            if (!entry.IsSymbolicLink || entry.IsDirectory) continue;

            followed++;
            if ((await line.AskAsync("CWD " + entry.FullPath, cancellation).ConfigureAwait(false)).IsDone) entries[i] = entry with { IsDirectory = true, Size = 0 };
            else if (await FindSizeAsync(line, entry.FullPath, cancellation).ConfigureAwait(false) is { } size) entries[i] = entry with { Size = size };
        }

        return entries;
    }

    /// <summary>What is at a path, or null if nothing is, or nothing that this user may know of.</summary>
    private async Task<RemoteEntry?> LookAsync(FtpLine line, string path, CancellationToken cancellation)
    {
        path = path.Length > 1 ? path.TrimEnd('/') : path;
        if (path.Length <= 1) return new RemoteEntry("/", "/", 0, DateTime.MinValue, true, false, string.Empty);

        if (_logins.Facts.Has("MLST"))
        {
            FtpReply reply = await line.AskAsync("MLST " + path, cancellation).ConfigureAwait(false);
            if (reply.IsDone)
            {
                // The line about it begins with a space, and has others before it and after it.
                RemoteEntry? told = reply.Lines.Where(l => l.Contains('=')).Select(l => FtpListing.ReadFacts(l.TrimStart(' '), RemotePath.Parent(path), path)).FirstOrDefault(e => e is not null);
                if (told is { IsSymbolicLink: false }) return told;
            }
            else if (!reply.IsUnknownCommand)
            {
                return null;
            }
        }

        // The older way: only a folder can be gone into. That comes first, since some servers have a size for folders as well.
        if ((await line.AskAsync("CWD " + path, cancellation).ConfigureAwait(false)).IsDone)
            return new RemoteEntry(RemotePath.NameOf(path), path, 0, DateTime.MinValue, true, false, string.Empty);

        if (await FindSizeAsync(line, path, cancellation).ConfigureAwait(false) is { } size)
        {
            DateTime modified = await FindTimeAsync(line, path, cancellation).ConfigureAwait(false) ?? DateTime.MinValue;
            return new RemoteEntry(RemotePath.NameOf(path), path, size, modified, false, false, string.Empty);
        }

        if (_logins.Facts.Has("SIZE")) return null;

        // It does not say how large a file is, so it says nothing about one that is there either.
        try
        {
            return (await ListAsync(line, RemotePath.Parent(path), cancellation).ConfigureAwait(false)).Find(e => e.Name == RemotePath.NameOf(path));
        }
        catch (FtpException)
        {
            return null;
        }
    }

    private static async Task<long?> FindSizeAsync(FtpLine line, string path, CancellationToken cancellation)
    {
        FtpReply reply = await line.AskAsync("SIZE " + path, cancellation).ConfigureAwait(false);
        return reply.Code == 213 && long.TryParse(reply.Words, NumberStyles.None, CultureInfo.InvariantCulture, out long size) ? size : null;
    }

    private static async Task<DateTime?> FindTimeAsync(FtpLine line, string path, CancellationToken cancellation)
    {
        FtpReply reply = await line.AskAsync("MDTM " + path, cancellation).ConfigureAwait(false);
        return reply.Code == 213 ? FtpListing.TimeOf(reply.Words) : null;
    }
}
