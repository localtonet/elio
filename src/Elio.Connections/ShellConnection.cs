using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Elio.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>Why a shell file source could not do what it was asked, where the one who asked can do something about it.</summary>
public enum ShellFailure
{
    Other,

    /// <summary>sudo asks for a password and none was given.</summary>
    SudoPasswordNeeded,

    /// <summary>sudo did not take the password. It is not sent again.</summary>
    SudoPasswordWrong,

    SudoMissing,
    SudoNotAllowed,

    /// <summary>sudo only runs from a terminal here (<c>requiretty</c>).</summary>
    SudoNeedsTerminal,

    SudoUnknownUser,

    /// <summary>The shell the user logs in with does not read a command line the way <c>sh</c> does.</summary>
    LoginShell,
}

/// <summary>Something a shell file source could not do. The message is for the user.</summary>
public sealed class ShellFilesException(ShellFailure kind, string message) : IOException(message)
{
    public ShellFailure Kind { get; } = kind;
}

/// <summary>
/// The user a shell file source works as through sudo, and the password that takes. One of these belongs to one files
/// pane and lives as long as it does: the password is kept here in memory and nowhere else.
/// </summary>
public sealed class ShellSudo
{
    private const int LongestUser = 32;

    private readonly object _gate = new();
    private string? _password;
    private string? _accepted;
    private string? _refused;
    private ShellFailure _refusedAs;
    private string _refusedWith = string.Empty;

    /// <exception cref="ArgumentException">The name is not one that may be used.</exception>
    public ShellSudo(string user) => User = Checked(user);

    public string User { get; }

    private int _tries;

    /// <summary>How often a password was given. It tells one that was typed again from one that is only still there.</summary>
    internal int Tries
    {
        get
        {
            lock (_gate) return _tries;
        }
    }

    public bool HasPassword
    {
        get
        {
            lock (_gate) return _password is not null;
        }
    }

    /// <summary>
    /// Whether a name can be the user to work as: letters, digits, <c>_</c>, <c>-</c> and <c>.</c>, at most 32 of them, and
    /// not a dash first. It is quoted wherever it is used as well; this keeps out what sudo itself would read as
    /// something other than a name, such as an option or <c>#0</c>.
    /// </summary>
    public static bool IsValidUser(string? name)
    {
        if (name is null || name.Length is 0 or > LongestUser || name[0] == '-') return false;

        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')) return false;
        }

        return true;
    }

    /// <summary>
    /// Gives the password sudo is to be given from now on. This is the user trying, so a password that was refused
    /// before is tried once more, even the same one.
    /// </summary>
    public void UsePassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        lock (_gate)
        {
            _password = password;
            _refused = null;
            _tries++;
        }
    }

    internal static string Checked(string user) =>
        IsValidUser(user) ? user : throw new ArgumentException(L.T("This is not a user name that can be used here."), nameof(user));

    internal string? Password
    {
        get
        {
            lock (_gate) return _password;
        }
    }

    /// <summary>Held while a password that sudo has not yet taken is being tried, so that it is tried by one command only.</summary>
    internal SemaphoreSlim Untried { get; } = new(1, 1);

    internal bool WasAccepted(string password)
    {
        lock (_gate) return _accepted is not null && _accepted == password;
    }

    internal void Accepted(string password)
    {
        lock (_gate)
        {
            _accepted = password;
            if (_refused == password) _refused = null;
        }
    }

    /// <summary>
    /// What sudo said when it was given this very password and did not run the command, or null. Such a password is not
    /// sent again by itself: a server locks an account after a few wrong ones, and every command would be another.
    /// </summary>
    internal ShellFilesException? RefusalOf(string password)
    {
        lock (_gate) return _refused is not null && _refused == password ? new ShellFilesException(_refusedAs, _refusedWith) : null;
    }

    internal void Refused(string password, ShellFilesException why)
    {
        lock (_gate)
        {
            _refused = password;
            _refusedAs = why.Kind;
            _refusedWith = why.Message;
            if (_accepted == password) _accepted = null;
        }
    }
}

/// <summary>What a shell file source found out about the server when it started.</summary>
/// <param name="User">Who the commands run as, as the server names them.</param>
/// <param name="StartPath">Where to begin: the folder a login starts in, or the home of the user worked as.</param>
public sealed record ShellFacts(string User, string StartPath)
{
    internal LsForm Form { get; init; } = LsForm.Posix;
}

/// <summary>The size and time of something on a server, as <c>ls</c> gave them.</summary>
public readonly record struct ShellStat(long Size, DateTime ModifiedUtc, bool IsDirectory);

/// <summary>
/// Files on a server through its own shell commands, each run on a channel of one SSH connection: for a server that has
/// no SFTP, and, with a <see cref="ShellSudo"/>, for working as another user.
/// </summary>
/// <remarks>
/// <para>
/// Every command line comes from <see cref="ShellCommandLine"/> and every script from <see cref="ShellScripts"/>. A name
/// never becomes part of a command other than as a quoted argument, and every path is checked by <see cref="ShellPath"/> first.
/// </para>
/// <para>
/// The sudo password is written to the input of a command that runs <c>sudo -S</c>, followed by a line break, and to
/// nothing else. It is in no command line and no message. Whether sudo wants one is found out first with <c>sudo -n</c>,
/// and where it wants none, none is sent. A password that sudo did not run a command with is not sent a second time.
/// No file's content goes to the input of a sudo command: see <see cref="UploadAsync"/>.
/// </para>
/// <para>
/// What a server prints is not trusted. It is read as bytes with a limit on how much is kept, a listing is read by
/// <see cref="LsFolder"/>, and what is shown of an error is cut short and has its control characters taken out.
/// </para>
/// </remarks>
public sealed class ShellConnection : IShellFiles
{
    /// <summary>What <c>dd</c> reads at a time. A place in a file is counted in these.</summary>
    internal const int Block = 64 * 1024;

    // The same under a speed limit, where little is asked for at a time and one block of it is there already.
    private const int SmallBlock = 4 * 1024;

    // A file of at most this size is not looked at once more when it is here. For a folder full of them that would take
    // about as long again as the files do.
    private const int SmallFile = 1024 * 1024;

    // What is asked for in one command when reading a file. It bounds what is held in memory if this computer's disk is
    // slower than the network: the SSH library takes whatever a server sends as fast as it comes.
    private const int MostBlocks = 256;

    // More commands than this at once could meet a server's limit on the channels of one connection, which is ten by default.
    private const int MostAtOnce = 6;

    // Each upload with sudo has one command waiting beside the one that does the work. Were there as many of them as there
    // are channels, every one would wait for a channel that another holds.
    private const int MostUploadsAtOnce = 2;

    // How many bytes of names, with their quotes, are asked about in one command. The servers without SFTP are often
    // small ones that run Dropbear, and it takes no command longer than 9000 bytes.
    private const int MostNameBytesAtOnce = 6 * 1024;

    private const int MostErrorBytes = 64 * 1024;
    private const int MostBeforeMarker = 64 * 1024;
    private const long MostListingBytes = 96L * 1024 * 1024;
    private const long MostCommandBytes = 8L * 1024 * 1024;

    // For a file that is said to be empty and is not. No less of it can be asked for than all.
    private const long MostUntoldBytes = 1024L * 1024 * 1024;
    private const long MostAnswerBytes = 64 * 1024;
    private const int MostShownLength = 300;

    // The longest path Linux takes.
    private const int MostPathLength = 4096;
    private static readonly TimeSpan ProbePatience = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan UnfedPatience = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RemovalPatience = TimeSpan.FromSeconds(15);

    // Sent to the server and expected back unchanged: a shell that reads any of this differently than sh would also
    // read a file name differently, and then nothing here is safe to run.
    private const string EchoSample = "a\\'b\\\\c \"d\" $HOME `id` $(id) !! ~ * ? ; & | < > # % ^ { } [ ] = @\t\u00e9\nz";

    private static readonly byte[] MarkerLine = Encoding.ASCII.GetBytes("\n" + ShellScripts.Marker + "\n");
    private static readonly SearchValues<char> Letters = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789");

    private readonly SshChain _chain;

    // Not so for the files of a terminal, which come over its connection. That is the terminal's to close.
    private readonly bool _ownsChain;
    private readonly ShellSudo? _sudo;
    private readonly SemaphoreSlim _channels = new(MostAtOnce);
    private readonly SemaphoreSlim _uploads = new(MostUploadsAtOnce);

    // Ends the commands that still run when this is closed. The SSH library does so when the server goes, and not when
    // the connection is closed from here: they would wait for an answer that cannot come any more.
    private readonly CancellationTokenSource _closed = new();
    private readonly object _gate = new();
    private Task<ShellFacts>? _opening;
    private volatile bool _sendsPassword;
    private int _commands;
    private int _disposed;

    private ShellConnection(SshChain chain, ShellSudo? sudo, bool ownsChain = true)
    {
        _chain = chain;
        _sudo = sudo;
        _ownsChain = ownsChain;
    }

    /// <summary>
    /// Files over a connection that is open already, as the user who logged in on it. Closing this ends what it still runs,
    /// and leaves the connection to whoever opened it.
    /// </summary>
    internal static ShellConnection Over(SshChain chain) => new(chain, null, ownsChain: false);

    /// <summary>Only the tests set this, to use a form of <c>ls</c> other than the best one the server has.</summary>
    internal LsForm? OnlyForm { get; init; }

    /// <summary>How many blocks are asked for in one command when reading a file. The tests make it small, to read a small file in several stretches.</summary>
    internal int StretchBlocks { get; init; } = MostBlocks;

    /// <summary>How many commands were handed to the server so far. The tests count them, to see that nothing is tried twice.</summary>
    internal int Commands => Volatile.Read(ref _commands);

    /// <summary>The user worked as through sudo, or null when working as the user who logged in.</summary>
    public string? SudoUser => _sudo?.User;

    public bool IsConnected
    {
        get
        {
            try
            {
                return Volatile.Read(ref _disposed) == 0 && _chain.Last.IsConnected;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }

    /// <summary>Connects to the last server of a path whose earlier ones are jump hosts. Nothing is run yet.</summary>
    /// <param name="sudo">Who to work as, or null for the user who logs in.</param>
    public static async Task<ShellConnection> ConnectAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, ShellSudo? sudo, CancellationToken cancellation) =>
        new(await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false), sudo);

    internal static async Task<ShellConnection> ConnectAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, ShellSudo? sudo, LsForm? onlyForm, int stretchBlocks, CancellationToken cancellation) =>
        new(await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false), sudo) { OnlyForm = onlyForm, StretchBlocks = stretchBlocks };

    /// <summary>
    /// Runs the first command, once: it shows whether the login shell can be given these command lines, whether sudo
    /// lets this user work as the other one, and how the server's <c>ls</c> is to be asked. Everything else waits for it.
    /// </summary>
    /// <exception cref="ShellFilesException">sudo wants a password, did not take the one it was given, or cannot be used; or the login shell is not one that will do.</exception>
    public Task<ShellFacts> OpenAsync(CancellationToken cancellation)
    {
        lock (_gate)
        {
            // A failure is not kept: the next call tries again, which is how a password asked for in between gets used.
            if (_opening is null || _opening.IsFaulted || _opening.IsCanceled) _opening = ProbeAsync();
            return _opening.WaitAsync(cancellation);
        }
    }

    // Everyone waits for the one run of this, so it is not ended by whoever asked first giving up. It has its own patience.
    private async Task<ShellFacts> ProbeAsync()
    {
        using var patience = new CancellationTokenSource(ProbePatience);
        try
        {
            string script = ShellScripts.Probe();
            Ran? ran = null;
            if (_sudo is null)
            {
                ran = await ExecuteAsync(ShellCommandLine.Plain(script, EchoSample), Feed.Nothing, null, MostAnswerBytes, patience.Token).ConfigureAwait(false);
                if (!ran.Started) throw NotSh(ran);
            }
            else if (!_sendsPassword)
            {
                // Asked first in the way that cannot wait for a password. If that runs, sudo wants none, and none is ever sent.
                ran = await ExecuteAsync(ShellCommandLine.Sudo(_sudo.User, false, script, EchoSample), Feed.Nothing, null, MostAnswerBytes, patience.Token).ConfigureAwait(false);
                if (!ran.Started)
                {
                    ShellFilesException refused = SudoFailure(ran, passwordSent: false);
                    if (refused.Kind != ShellFailure.SudoPasswordNeeded) throw refused;

                    _sendsPassword = true;
                    ran = null;
                }
            }

            ran ??= await WithPasswordAsync(ShellCommandLine.Sudo(_sudo!.User, true, script, EchoSample), null, MostAnswerBytes, patience.Token).ConfigureAwait(false);

            Dictionary<string, byte[]> said = Fields(ran.Output);
            if (!said.TryGetValue("echo", out byte[]? echo) || !echo.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(EchoSample))) throw NotSh(ran);

            LsForm form = FormOf(said) ?? throw Unreadable();
            string user = Shown(Text(said, "user"), 64);
            string start = StartOf(Text(said, _sudo is null ? "start" : "home"));
            return new ShellFacts(user.Length > 0 ? user : _sudo?.User ?? string.Empty, start) { Form = form };
        }
        catch (OperationCanceledException) when (patience.IsCancellationRequested)
        {
            throw new IOException(L.T("The server stopped answering."));
        }
    }

    // The first form whose line about "/" is one that can be read. Nothing about the program is taken on trust for
    // this: a form only decides how exact the times are, and names never come from what ls prints.
    private LsForm? FormOf(Dictionary<string, byte[]> said)
    {
        foreach (LsForm form in LsForm.All)
        {
            if (OnlyForm is not null && form != OnlyForm) continue;
            if (!said.TryGetValue(form.Id, out byte[]? line)) continue;
            if (LsParser.TryParseLine(line, DateTime.UtcNow, out LsLine parsed, out ReadOnlySpan<byte> rest) && parsed.Kind == 'd' && rest.SequenceEqual("/"u8)) return form;
        }

        return null;
    }

    // Where a server says to start is its word only. Anything that is not a plain whole path gives way to the root.
    private static string StartOf(string path)
    {
        try
        {
            return path.Length is > 0 and <= 4096 && !path.Any(char.IsControl) ? ShellPath.Checked(path.Length > 1 ? path.TrimEnd('/') : path) : "/";
        }
        catch (IOException)
        {
            return "/";
        }
    }

    /// <summary>What a folder holds, without "." and "..".</summary>
    public async Task<ShellListing> ListAsync(string path, CancellationToken cancellation)
    {
        ShellFacts facts = await OpenAsync(cancellation).ConfigureAwait(false);
        string folder = ShellPath.Checked(path);
        Ran ran = await RunAsync(ShellScripts.List(facts.Form), [folder], MostListingBytes, cancellation).ConfigureAwait(false);
        Check(ran);

        LsFolder read = LsFolder.Read(ran.Output, folder, DateTime.UtcNow);
        if (read.Status is null || !read.Whole) throw new IOException(L.T("The list of files did not arrive whole."));

        // The names no line could be given to are asked about by themselves, some at a time. Each is a name the server
        // gave: it goes back as one quoted argument, and the script only ever looks at it inside this folder.
        IReadOnlyList<string> left = read.Unresolved;
        for (int next = 0; next < left.Count;)
        {
            var arguments = new List<string> { folder };
            int room = MostNameBytesAtOnce - ShellCommandLine.QuotedBytes(folder);
            do
            {
                arguments.Add(left[next]);
                room -= ShellCommandLine.QuotedBytes(left[next]);
                next++;
            }
            while (next < left.Count && room >= ShellCommandLine.QuotedBytes(left[next]));

            Ran some = await RunAsync(ShellScripts.ListSome(facts.Form), arguments.ToArray(), MostListingBytes, cancellation).ConfigureAwait(false);
            Check(some);
            read.ReadRecords(some.Output);
        }

        // ls goes on past a file it cannot look at, and that is no failure of the folder. With nothing to show, it is.
        ShellListing listing = read.Finish();
        if (read.Status != 0 && listing.Entries.Count == 0 && listing.NotShown == 0) throw new IOException(Said(ran, L.T("The folder could not be read.")));
        return listing;
    }

    /// <summary>The size and time of a path, following a link, or null if nothing is there.</summary>
    public async Task<ShellStat?> StatAsync(string path, CancellationToken cancellation)
    {
        ShellFacts facts = await OpenAsync(cancellation).ConfigureAwait(false);
        Ran ran = await RunAsync(ShellScripts.Stat(facts.Form), [ShellPath.Checked(path)], MostAnswerBytes, cancellation).ConfigureAwait(false);
        if (ran.Started && ran.ExitCode == ShellExit.NotThere) return null;
        Check(ran);

        return LsFolder.ReadOne(ran.Output, DateTime.UtcNow) is { } line
            ? new ShellStat(line.Size, line.ModifiedUtc, line.Kind == 'd')
            : throw Unreadable();
    }

    /// <summary>Makes a folder. Fails if the name is taken.</summary>
    public Task CreateDirectoryAsync(string path, CancellationToken cancellation) =>
        DoAsync(ShellScripts.MakeFolder, [ShellPath.CheckedBelowRoot(path)], cancellation);

    /// <summary>
    /// Makes a new folder with the server's other temporary files that only the user worked as can look into, and gives its
    /// path. The server clears such a folder away in its own time, as it does with whatever else is there.
    /// </summary>
    /// <param name="name">What to call it: letters, digits and dashes.</param>
    public async Task<string> CreatePrivateFolderAsync(string name, CancellationToken cancellation)
    {
        await OpenAsync(cancellation).ConfigureAwait(false);
        Ran ran = await RunAsync(ShellScripts.MakePrivateFolder, [name], MostAnswerBytes, cancellation).ConfigureAwait(false);
        Check(ran);

        // Where it is, is the server's word. It is taken for the folder that was asked for only if it is a whole path to one of that name.
        int end = ran.Output.AsSpan().IndexOf((byte)0);
        string path = (end > 0 ? LsParser.Text(ran.Output.AsSpan(0, end)) : null) ?? string.Empty;
        if (path.Length is 0 or > MostPathLength || path.Any(char.IsControl) || RemotePath.NameOf(path) != name) throw new IOException(L.T("The server did not say where it kept the file."));
        return ShellPath.CheckedBelowRoot(path);
    }

    /// <summary>
    /// The folder that the terminal is in whose connection this works over, as its server sees it. Null where the server
    /// cannot tell: it is no Linux, several terminals share the connection, or what runs there does not let it be seen.
    /// </summary>
    /// <param name="known">
    /// Where the terminal is thought to be. It is given back if that is so, by the name it has here: a folder reached
    /// through a link has another one for the server.
    /// </param>
    public async Task<string?> FolderOfTerminalAsync(string? known, CancellationToken cancellation)
    {
        await OpenAsync(cancellation).ConfigureAwait(false);
        Ran ran = await RunAsync(ShellScripts.FolderOfTerminal, [known is null ? string.Empty : ShellPath.Checked(known)], MostAnswerBytes, cancellation).ConfigureAwait(false);
        if (ran is { Started: true, ExitCode: ShellExit.NotKnown }) return null;
        Check(ran);
        if (ran.Output.Length == 0) return known;

        // A folder whose name cannot be shown here is one that cannot be gone to either.
        int end = ran.Output.AsSpan().IndexOf((byte)0);
        string? path = end > 0 ? LsParser.Text(ran.Output.AsSpan(0, end)) : null;
        return path is { Length: <= MostPathLength } && path[0] == '/' && !path.Any(char.IsControl) ? path : null;
    }

    /// <summary>
    /// Whether a shell waits for commands in the terminal whose connection this works over. It does not while it is still
    /// busy with the login, nor while another program is in front. Null where the server cannot tell, as with
    /// <see cref="FolderOfTerminalAsync"/>.
    /// </summary>
    public async Task<bool?> DoesShellWaitAsync(CancellationToken cancellation)
    {
        // Not opened first, which tries whether any file name can be given to the login shell. fish does not pass that, but
        // it can be asked this, where nothing has to be given to it.
        Ran ran = await ExecuteAsync(ShellCommandLine.Plain(ShellScripts.ShellWaits), Feed.Nothing, null, MostAnswerBytes, cancellation).ConfigureAwait(false);
        return ran is not { Started: true } ? null : ran.ExitCode switch
        {
            0 => true,
            ShellExit.NotWaiting => false,
            _ => null,
        };
    }

    /// <summary>Makes an empty file. Fails if the name is taken.</summary>
    public Task CreateFileAsync(string path, CancellationToken cancellation) =>
        DoAsync(ShellScripts.MakeFile, [ShellPath.CheckedBelowRoot(path)], cancellation);

    /// <summary>Renames or moves, refusing to replace something already there.</summary>
    public Task MoveAsync(string from, string to, CancellationToken cancellation) =>
        DoAsync(ShellScripts.Move, [ShellPath.CheckedBelowRoot(from), ShellPath.CheckedBelowRoot(to)], cancellation);

    /// <summary>
    /// Deletes a file or a link, or a folder with everything in it. A link is removed as a link whatever it points at,
    /// so the caller says "folder" only for a folder that is not a link.
    /// </summary>
    public Task DeleteAsync(string path, bool folderWithContents, CancellationToken cancellation) =>
        DoAsync(folderWithContents ? ShellScripts.DeleteFolder : ShellScripts.DeleteFile, [ShellPath.CheckedBelowRoot(path)], cancellation);

    /// <summary>
    /// Sets permissions to nine bits, such as 0b110_100_100 for 644. A folder keeps its set-user and set-group bits, and
    /// a link is changed through, as <c>chmod</c> does it.
    /// </summary>
    public Task ChangeModeAsync(string path, int mode, CancellationToken cancellation) =>
        DoAsync(ShellScripts.ChangeMode, [ShellCommandLine.ModeDigits(mode), ShellPath.CheckedBelowRoot(path)], cancellation);

    /// <summary>The first bytes of a file, or all of it if it is shorter.</summary>
    public async Task<byte[]> ReadAsync(string path, int limit, CancellationToken cancellation)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        using var kept = new MemoryStream();
        await DownloadAsync(path, kept, static _ => { }, null, cancellation, limit).ConfigureAwait(false);
        return kept.ToArray();
    }

    /// <summary>
    /// Copies a file into a stream, a stretch at a time, each asked for by a command of its own: that way no more
    /// arrives than was asked for, and a speed limit is kept.
    /// </summary>
    /// <remarks>
    /// What is copied is one version of the file, as long as it was when it was first opened: a log that goes on growing
    /// ends there. Where another version of it turns up meanwhile, the copy fails.
    /// </remarks>
    /// <param name="add">Told about bytes as they arrive.</param>
    /// <param name="limits">The speed limits to go by, or null for none.</param>
    /// <param name="atMost">Stops once this many bytes are here.</param>
    /// <returns>The size and time the file had when it was first opened.</returns>
    public async Task<ShellStat> DownloadAsync(string path, Stream target, Action<long> add, IReadOnlyList<TransferThrottle>? limits, CancellationToken cancellation, long atMost = long.MaxValue)
    {
        ShellFacts facts = await OpenAsync(cancellation).ConfigureAwait(false);
        string script = ShellScripts.Read(facts.Form);
        string file = ShellPath.Checked(path);
        var reading = new Reading(target, add, atMost);
        bool cameShort = false;
        while (true)
        {
            // Every stretch but the first begins with what came last before it, to be compared.
            (int block, int most) = StretchFor(limits);
            long before = reading.Position;
            long firstBlock = Math.Max(before - 1, 0) / block;
            int again = (int)(before - (firstBlock * block));
            long wanted = Math.Min(reading.End - before, most * (long)block) + again;
            long blocks = Math.Max((wanted + block - 1) / block, 1);

            reading.Begin(again, mayDiffer: cameShort && reading.End <= Block);
            Ran ran = await RunAsync(script, [file, ShellCommandLine.Number(block), ShellCommandLine.Number(firstBlock), ShellCommandLine.Number(blocks)], Math.Max(blocks * block, before == 0 ? MostUntoldBytes : 0) + MostAnswerBytes, cancellation, reading.Write).ConfigureAwait(false);
            Check(ran);

            ShellStat found = reading.Found ?? throw Unreadable();
            long came = reading.Position - before;
            await TransferThrottle.WaitAsync(limits, (int)Math.Min(came + again, int.MaxValue), cancellation).ConfigureAwait(false);

            // Once all of it is here it is looked at a last time, since it could have been written over while the last
            // stretch was on its way.
            if (found.Size == 0 || before == reading.End || (before == 0 && came == reading.End && came <= SmallFile)) return found;

            // Some files hold less than they are said to, such as the ones in /sys. One that has grown does not, and one that
            // is just being written anew is told by a second look.
            if (came == 0 && cameShort) return reading.HasGrown ? throw Changed() : found;

            cameShort = reading.Position < Math.Min(reading.End, before + (most * (long)block));
        }
    }

    private static IOException Changed() => new(L.T("The file changed while it was being sent."));

    private static IOException Unreadable() => new(L.T("The list of files this server prints cannot be read by Elio."));

    // The size of a block and how many of them are asked for in one command. That is about two seconds' worth under a speed
    // limit, so that a held-back transfer moves steadily, and never less than one of the usual blocks.
    private (int Block, int Blocks) StretchFor(IReadOnlyList<TransferThrottle>? limits)
    {
        long rate = 0;
        foreach (TransferThrottle limit in limits ?? [])
        {
            long one = limit.BytesPerSecond;
            if (one > 0 && (rate == 0 || one < rate)) rate = one;
        }

        return rate == 0 ? (Block, StretchBlocks) : (SmallBlock, (int)(Math.Clamp(rate * 2, Block, StretchBlocks * (long)Block) / SmallBlock));
    }

    /// <summary>Replaces a file with these bytes, or makes it. What was there is touched only once all of them have arrived.</summary>
    public async Task WriteAsync(string path, byte[] data, CancellationToken cancellation)
    {
        using var source = new MemoryStream(data, writable: false);
        await UploadAsync(source, data.Length, path, static _ => { }, null, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a file from a stream. As the login user the bytes go to a command's input, are kept beside the file until
    /// they are all there and counted, and are then put in place.
    /// </summary>
    /// <remarks>
    /// <para>
    /// With sudo they never go to the input of a sudo command, where a password that sudo did not need could end up in the
    /// file. One command, run as the login user, makes a temporary file that only that user can read and waits; a second,
    /// as the same user, fills it; and a third runs sudo with that file as its already opened output, and the script
    /// inside copies from there. So it works as any user, and root never opens a path in a folder everyone can write to.
    /// </para>
    /// <para>
    /// The first command removes the temporary file when its input ends. That is what happens at the end of this method
    /// however it went, and also when the connection breaks or this app is ended in the middle: the file never stays.
    /// </para>
    /// <para>Writing into a file that is there keeps its owner and permissions. Its old content is gone once that begins, so it is not stopped by cancelling.</para>
    /// </remarks>
    /// <param name="length">How many bytes the stream gives. The server checks that it got exactly these.</param>
    /// <param name="mode">
    /// The nine permission bits a new file gets, as for <see cref="ChangeModeAsync"/>, or null for the ones the server gives
    /// any new file. Until it is whole and has them, only its owner can read it. A file that is already there keeps its own.
    /// </param>
    public async Task UploadAsync(Stream source, long length, string path, Action<long> add, IReadOnlyList<TransferThrottle>? limits, CancellationToken cancellation, int? mode = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        await OpenAsync(cancellation).ConfigureAwait(false);
        string target = ShellPath.CheckedBelowRoot(path);
        string digits = ShellCommandLine.ModeDigits(mode);
        Feed content = length == 0 ? Feed.Nothing : Feed.Content(source, length, add, limits);

        if (_sudo is { User: string user })
        {
            await _uploads.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                await UploadThroughTemporaryFileAsync(user, content, length, target, digits, cancellation).ConfigureAwait(false);
            }
            finally
            {
                _uploads.Release();
            }

            return;
        }

        string beside = ".eliopart." + RandomNumberGenerator.GetHexString(16, lowercase: true);
        string script = length == 0 ? ShellScripts.WriteEmpty : ShellScripts.Write;
        Check(await ExecuteAsync(ShellCommandLine.Plain(script, target, RemotePath.Parent(target), ShellCommandLine.Number(length), beside, digits), content, null, MostAnswerBytes, cancellation).ConfigureAwait(false));
    }

    private async Task UploadThroughTemporaryFileAsync(string user, Feed content, long length, string target, string digits, CancellationToken cancellation)
    {
        var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var named = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var said = new MemoryStream();
        void Hear(ReadOnlySpan<byte> data)
        {
            said.Write(data);
            int end = said.GetBuffer().AsSpan(0, (int)said.Length).IndexOf((byte)0);
            if (end >= 0) named.TrySetResult(LsParser.Text(said.GetBuffer().AsSpan(0, end)));
        }

        // Cancelling does not end this command: it ends by itself once its input does, and removes the file first.
        Task<Ran> keeping = ExecuteAsync(ShellCommandLine.Plain(ShellScripts.Keep), Feed.Until(over.Task), Hear, MostAnswerBytes, CancellationToken.None);
        try
        {
            if (await Task.WhenAny(named.Task, keeping).WaitAsync(cancellation).ConfigureAwait(false) == keeping) Check(await keeping.ConfigureAwait(false));

            string? kept = named.Task.IsCompleted ? await named.Task.ConfigureAwait(false) : null;
            if (kept is null || !IsReceivedFile(kept)) throw new IOException(L.T("The server did not say where it kept the file."));

            if (length > 0) Check(await ExecuteAsync(ShellCommandLine.Plain(ShellScripts.Fill, kept, ShellCommandLine.Number(length + 1)), content, null, MostAnswerBytes, cancellation).ConfigureAwait(false));

            // The last moment to give up. A file that is being written over is not left half written.
            cancellation.ThrowIfCancellationRequested();
            Check(await AsSudoAsync(withPassword => ShellCommandLine.Install(user, withPassword, kept, target, digits), null, MostAnswerBytes, CancellationToken.None).ConfigureAwait(false));
        }
        finally
        {
            over.TrySetResult();
            await Task.WhenAny(keeping, Task.Delay(RemovalPatience, CancellationToken.None)).ConfigureAwait(false);

            // With the connection gone there is nobody left to hear how it ended. The server ends it all the same.
            _ = keeping.ContinueWith(static kept => _ = kept.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    // The name comes from the server. It is only ever used as the login user, quoted, to open and to remove that one file,
    // and only if it is what mktemp was asked to make: a whole path that ends in the name given and some letters and digits.
    internal static bool IsReceivedFile(string path)
    {
        const string Prefix = "elio-upload.";
        try
        {
            if (path.Length > 1024 || path.Any(char.IsControl)) return false;

            string name = RemotePath.NameOf(ShellPath.CheckedBelowRoot(path));
            return name.Length >= Prefix.Length + 6 && name.StartsWith(Prefix, StringComparison.Ordinal) && name.AsSpan(Prefix.Length).IndexOfAnyExcept(Letters) < 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Runs a command line that was put together elsewhere in this app for a server's shell, as the user this source works
    /// as: unpacking and packing archives, searching in files, copying and changing permissions on the server itself.
    /// </summary>
    /// <param name="commandLine">
    /// Run as it is. It must come from <see cref="Archives"/>, <see cref="ContentSearchCommand"/>,
    /// <see cref="PermissionCommand"/> or <see cref="CopyCommand"/>, which quote every name they put in it.
    /// </param>
    public async Task<CommandResult> RunCommandAsync(string commandLine, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        await OpenAsync(cancellation).ConfigureAwait(false);
        Ran ran = await RunAsync(ShellScripts.Around(commandLine), [], MostCommandBytes, cancellation).ConfigureAwait(false);
        if (!ran.Started) throw NotSh(ran);

        return new CommandResult(ran.ExitCode, Encoding.UTF8.GetString(ran.Output), ran.Error, clock.Elapsed, null);
    }

    private async Task DoAsync(string script, string[] arguments, CancellationToken cancellation)
    {
        await OpenAsync(cancellation).ConfigureAwait(false);
        Check(await RunAsync(script, arguments, MostAnswerBytes, cancellation).ConfigureAwait(false));
    }

    // Runs a script that takes nothing on its input, as whoever this source works as.
    private Task<Ran> RunAsync(string script, string[] arguments, long most, CancellationToken cancellation, Sink? sink = null) =>
        _sudo is not { User: string user }
            ? ExecuteAsync(ShellCommandLine.Plain(script, arguments), Feed.Nothing, sink, most, cancellation)
            : AsSudoAsync(withPassword => ShellCommandLine.Sudo(user, withPassword, script, arguments), sink, most, cancellation);

    // Only called once the first command has found out whether sudo wants a password here.
    private async Task<Ran> AsSudoAsync(Func<bool, string> commandLine, Sink? sink, long most, CancellationToken cancellation)
    {
        if (!_sendsPassword)
        {
            Ran ran = await ExecuteAsync(commandLine(false), Feed.Nothing, sink, most, cancellation).ConfigureAwait(false);
            if (ran.Started) return ran;

            ShellFilesException refused = SudoFailure(ran, passwordSent: false);
            if (refused.Kind != ShellFailure.SudoPasswordNeeded) throw refused;

            // sudo wanted none when it was first asked, and wants one now: what it remembered has run out. From here on
            // the password goes with every command.
            _sendsPassword = true;
        }

        return await WithPasswordAsync(commandLine(true), sink, most, cancellation).ConfigureAwait(false);
    }

    private async Task<Ran> WithPasswordAsync(string commandLine, Sink? sink, long most, CancellationToken cancellation)
    {
        ShellSudo sudo = _sudo!;
        string password = sudo.Password ?? throw PasswordNeeded();

        // sudo reads one line. A password that is more than one could not be right, and what is left of it would stay unread.
        if (password.AsSpan().IndexOfAny('\n', '\r', '\0') >= 0) throw new ShellFilesException(ShellFailure.SudoPasswordWrong, L.T("sudo did not accept the password."));

        // A password sudo has taken before goes with as many commands at once as there are. One it has not taken yet goes
        // with one command at a time, so that a wrong one is tried once, and not once for every command that was waiting.
        if (sudo.WasAccepted(password)) return await TryAsync().ConfigureAwait(false);

        await sudo.Untried.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await TryAsync().ConfigureAwait(false);
        }
        finally
        {
            sudo.Untried.Release();
        }

        async Task<Ran> TryAsync()
        {
            if (sudo.RefusalOf(password) is { } before) throw before;

            // An untried one counts as refused from the moment it is sent. Were this cut short, by a connection that breaks or
            // a pane that is closed, nobody would know what sudo made of it, and it is not sent again to find that out.
            if (!sudo.WasAccepted(password)) sudo.Refused(password, PasswordNeeded());

            Ran ran = await ExecuteAsync(commandLine, Feed.Secret(password), sink, most, cancellation).ConfigureAwait(false);
            if (ran.Started)
            {
                sudo.Accepted(password);
                return ran;
            }

            // Whatever the reason, sudo did not run the command with this password, so it is not sent again by itself:
            // servers lock an account after a few failures. The next try is the user's, with a password given anew.
            ShellFilesException failure = SudoFailure(ran, passwordSent: true);
            sudo.Refused(password, failure);
            throw failure;
        }
    }

    private static ShellFilesException PasswordNeeded() => new(ShellFailure.SudoPasswordNeeded, L.T("sudo asks for a password on this server."));

    private ShellFilesException SudoFailure(Ran ran, bool passwordSent) => SudoFailure(ran.Error, ran.ExitCode, passwordSent, _sudo?.User ?? string.Empty);

    /// <summary>
    /// Says why sudo did not run a script, from what it printed. sudo is run with <c>LC_ALL=C</c>, so these are its
    /// English words, and those of sudo-rs beside them; anything that is not known here is shown as it is, shortened.
    /// </summary>
    internal static ShellFilesException SudoFailure(string error, int? exitCode, bool passwordSent, string user)
    {
        bool Says(string words) => error.Contains(words, StringComparison.Ordinal);

        if (Says("you must have a tty"))
            return new ShellFilesException(ShellFailure.SudoNeedsTerminal, L.T("sudo on this server only works from a terminal (requiretty), so it cannot be used to open files."));
        if (Says("unknown user") || (Says("sudo: user '") && Says("' not found")))
            return new ShellFilesException(ShellFailure.SudoUnknownUser, L.T("There is no user {0} on this server.", user));
        if (Says("is not in the sudoers file") || Says("is not allowed to") || Says("may not run sudo") || Says("I'm afraid I can't do that"))
            return new ShellFilesException(ShellFailure.SudoNotAllowed, L.T("This account may not use sudo to work as {0} on this server.", user));
        if (passwordSent && (Says("incorrect password attempt") || Says("Sorry, try again") || Says("no password was provided") || Says("incorrect authentication attempt") || Says("uthentication fail")))
            return new ShellFilesException(ShellFailure.SudoPasswordWrong, L.T("sudo did not accept the password."));
        if (Says("a password is required") || Says("a terminal is required to read the password") || Says("interactive authentication is required"))
            return PasswordNeeded();

        // A login shell of the csh kind, which takes the first word of the command line for a program.
        if (Says("LC_ALL=C: Command not found")) return NotSh(error);

        // 127 is what a shell exits with when it has no such program.
        if (exitCode == 127 || Says("sudo: not found") || Says("sudo: command not found") || Says("command not found: sudo"))
            return new ShellFilesException(ShellFailure.SudoMissing, L.T("sudo was not found on this server."));

        string said = Shown(error, MostShownLength);
        return new ShellFilesException(ShellFailure.Other, said.Length > 0 ? L.T("sudo did not run the command: {0}", said) : L.T("sudo did not run the command."));
    }

    private static ShellFilesException NotSh(Ran ran) => NotSh(ran.Error);

    private static ShellFilesException NotSh(string error)
    {
        string said = Shown(error, MostShownLength);
        string message = L.T("The shell this account logs in with does not read commands the way sh does, so its files cannot be worked on through shell commands.");
        return new ShellFilesException(ShellFailure.LoginShell, said.Length > 0 ? message + " " + said : message);
    }

    // Turns what a script said with its exit status into words. Anything else is the server's own words, shortened.
    private static void Check(Ran ran)
    {
        if (!ran.Started) throw NotSh(ran);
        if (ran.ExitCode == 0) return;

        string? known = ran.ExitCode switch
        {
            ShellExit.NotThere => L.T("There is no such file or folder, or this user may not see it."),
            ShellExit.NotAFolder => L.T("This is not a folder."),
            ShellExit.CannotEnter => L.T("The server did not let this folder be opened."),
            ShellExit.NameTaken => L.T("A file or folder with that name already exists."),
            ShellExit.NotAFile => L.T("This is not a file, so it cannot be read."),
            ShellExit.NoTemporaryFile => L.T("The server could not make a temporary file."),
            ShellExit.FolderInTheWay => L.T("There is a folder with this name."),
            ShellExit.WrongSize => L.T("The file did not arrive whole."),
            ShellExit.NotARegularFile => L.T("There is something with this name that is not a file."),
            ShellExit.NotHandedOver => L.T("sudo on this server did not pass the file on. That happens where it records what commands print (log_output), and files cannot be written there."),
            _ => null,
        };
        if (known is not null) throw new IOException(known);

        if (ran.ExitCode is null) throw new IOException(L.T("The server stopped answering."));
        throw new IOException(Said(ran, ran.ExitCode == ShellExit.NotWritten ? L.T("The file could not be written.") : L.T("The command failed (exit code {0}).", ran.ExitCode)));
    }

    // What the server said went wrong, or these words where it said nothing.
    private static string Said(Ran ran, string otherwise)
    {
        string said = Shown(ran.Error, MostShownLength);
        return said.Length > 0 ? said : otherwise;
    }

    /// <summary>
    /// Text from a server made fit to show: its last two lines joined into one, without control characters or the
    /// characters that change how text is laid out, and cut short. What went wrong is said last; before it may come what
    /// sudo tells someone it sees for the first time. What <c>dd</c> prints about how much it copied is left out.
    /// </summary>
    internal static string Shown(string text, int longest)
    {
        var lines = new List<string>();
        foreach (string raw in text.Split('\n'))
        {
            string line = new string(raw.Where(IsShown).ToArray()).Trim();
            if (line.Length == 0 || line.Contains(" records in", StringComparison.Ordinal) || line.Contains(" records out", StringComparison.Ordinal) || (line.Contains(" bytes", StringComparison.Ordinal) && line.Contains(" copied", StringComparison.Ordinal))) continue;

            lines.Add(line);
        }

        string shown = string.Join("; ", lines.Skip(Math.Max(0, lines.Count - 2)));
        if (shown.Length <= longest) return shown;

        // Not in the middle of a character that takes two.
        if (longest > 0 && char.IsHighSurrogate(shown[longest - 1])) longest--;
        return shown[..longest] + "…";
    }

    private static bool IsShown(char c) => char.GetUnicodeCategory(c) is not
        (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned);

    private static Dictionary<string, byte[]> Fields(byte[] output)
    {
        var fields = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        ReadOnlySpan<byte> rest = output;
        while (!rest.IsEmpty)
        {
            int nul = rest.IndexOf((byte)0);
            if (nul < 0) break;

            ReadOnlySpan<byte> field = rest[..nul];
            rest = rest[(nul + 1)..];
            int equals = field.IndexOf((byte)'=');
            if (equals > 0) fields.TryAdd(Encoding.ASCII.GetString(field[..equals]), field[(equals + 1)..].ToArray());
        }

        return fields;
    }

    private static string Text(Dictionary<string, byte[]> fields, string key) =>
        fields.TryGetValue(key, out byte[]? value) ? Encoding.UTF8.GetString(value) : string.Empty;

    /// <summary>
    /// Runs one command on a channel of its own and reads what it prints as it comes, so that a server cannot fill this
    /// computer's memory: what is kept has a limit, and going over it ends the command.
    /// </summary>
    private async Task<Ran> ExecuteAsync(string commandLine, Feed feed, Sink? sink, long most, CancellationToken cancellation)
    {
        // The SSH library opens the channel and asks for the command by waiting for the server's answers. That must never
        // be on the thread this was called from, which can be the one that draws the window.
        await _channels.WaitAsync(cancellation).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closed.Token);
            using SshCommand command = _chain.Last.CreateCommand(commandLine);
            Task done = command.ExecuteAsync(stop.Token);
            Interlocked.Increment(ref _commands);

            // Both streams are read by waiting, so each has a thread of its own for as long as the command runs.
            var output = new OutputReader(command.OutputStream, sink, most, stop);
            Task reading = Task.Factory.StartNew(output.Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task<string> errors = Task.Factory.StartNew(() => ReadErrors(command.ExtendedOutputStream), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            Exception? here = null;
            Task<Exception?> feeding = feed.Start(command, stop.Token);
            if (await Task.WhenAny(feeding, done).ConfigureAwait(false) == feeding)
            {
                bool unfed = false;
                try
                {
                    here = await feeding.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SshException or IOException or InvalidOperationException or ObjectDisposedException)
                {
                    // The command ended before it took its input, or while taking it. What it said and exited with tells
                    // why, so it is given a moment to say it. A command that is still there after that is not taking its input.
                    unfed = true;
                }

                // What went wrong reading the file on this computer ends the command: nothing more is coming for it.
                if (here is not null || (unfed && await Task.WhenAny(done, Task.Delay(UnfedPatience, CancellationToken.None)).ConfigureAwait(false) != done))
                    await stop.CancelAsync().ConfigureAwait(false);
            }
            else
            {
                // The command ended while it was still being sent to. The sending may be waiting for a server that takes
                // no more, and nothing can wake it from here, so it is told to stop and left behind on its own thread.
                await stop.CancelAsync().ConfigureAwait(false);
                _ = feeding.ContinueWith(static sent => _ = sent.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            Exception? ended = null;
            try
            {
                await done.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SshException or IOException or ObjectDisposedException)
            {
                ended = ex;
            }

            // The command is over, and so are its streams. Nothing is written to where the output goes once this has returned.
            await reading.ConfigureAwait(false);
            string error = await errors.ConfigureAwait(false);

            cancellation.ThrowIfCancellationRequested();
            if (_closed.IsCancellationRequested) throw new IOException(L.T("Connection closed."));
            if (here is not null) ExceptionDispatchInfo.Capture(here).Throw();
            if (output.Failure is not null) ExceptionDispatchInfo.Capture(output.Failure).Throw();
            if (output.TooMuch) throw new IOException(L.T("The server sent more than it was asked for."));
            if (ended is not null and not OperationCanceledException) ExceptionDispatchInfo.Capture(ended).Throw();

            // The script that puts an upload in place has the uploaded file as its output, and says its marker here.
            const string Said = "\n" + ShellScripts.Marker + "\n";
            bool started = output.Started || error.Contains(Said, StringComparison.Ordinal);
            if (started) error = error.Replace(Said, "\n", StringComparison.Ordinal);

            // Stopped from here because it did not take its input, and it never said how it ended.
            if (ended is not null && command.ExitStatus is null) throw new IOException(L.T("The server stopped answering."));
            return new Ran(command.ExitStatus, output.Kept, error, started);
        }
        finally
        {
            _channels.Release();
        }
    }

    private static string ReadErrors(Stream stream)
    {
        var kept = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8 * 1024);
        try
        {
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                // The rest is read and dropped, so that the command is not held up by what nobody will look at.
                if (kept.Length < MostErrorBytes) kept.Write(buffer, 0, (int)Math.Min(read, MostErrorBytes - kept.Length));
            }
        }
        catch (ObjectDisposedException)
        {
            // The command is gone.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Encoding.UTF8.GetString(kept.GetBuffer(), 0, (int)kept.Length);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // In this order nothing waits: with the connection gone, a command that is ended has nobody to tell about it.
        if (_ownsChain) _chain.Dispose();
        _closed.Cancel();
    }

    /// <summary>What a command did.</summary>
    /// <param name="Output">What it printed after the marker.</param>
    /// <param name="Started">Whether the marker came, which is to say that the script itself ran.</param>
    internal sealed record Ran(int? ExitCode, byte[] Output, string Error, bool Started);

    /// <summary>Takes what a command prints as it comes, where it is not kept.</summary>
    private delegate void Sink(ReadOnlySpan<byte> data);

    /// <summary>
    /// A file on its way into a stream, by as many commands as it takes. Each of them opens the file anew by its name, and
    /// says what it found there with <see cref="ShellScripts.Read"/>. That has to be the file the first one found.
    /// </summary>
    private sealed class Reading(Stream target, Action<long> add, long atMost)
    {
        private readonly MemoryStream _said = new();

        // The last block that came, each byte at its place in the file.
        private readonly byte[] _last = new byte[Block];
        private bool _looked;
        private int _again;
        private bool _mayDiffer;

        // What came first is all there is, and what comes now is a new text.
        private bool _over;
        private string? _inode;

        /// <summary>How many bytes of the file are in the stream.</summary>
        public long Position { get; private set; }

        /// <summary>How many there will be.</summary>
        public long End { get; private set; } = atMost;

        /// <summary>The file as it was when it was first opened, or null if that is not known.</summary>
        public ShellStat? Found { get; private set; }

        /// <summary>Whether the file has become longer since.</summary>
        public bool HasGrown { get; private set; }

        /// <summary>Gets ready for what the next command prints.</summary>
        /// <param name="again">How many bytes it sends again that came last before.</param>
        /// <param name="mayDiffer">
        /// Whether that can be something else this time. What the system makes up as it is read, such as the files in /sys, is
        /// short, shorter still than it is said to be, and can be another text each time.
        /// </param>
        public void Begin(int again, bool mayDiffer)
        {
            _said.SetLength(0);
            _looked = false;
            _again = again;
            _mayDiffer = mayDiffer;
        }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (!_looked && !Look(ref data)) return;

            if (_again > 0)
            {
                // A log that has grown still has what it had. A file that something else was written over does not.
                int known = Math.Min(_again, data.Length);
                if (!data[..known].SequenceEqual(_last.AsSpan((int)((Position - _again) % Block), known)))
                {
                    if (!_mayDiffer || HasGrown) throw Changed();
                    _over = true;
                }

                _again -= known;
                data = data[known..];
            }

            data = data[..(int)Math.Min(data.Length, End - Position)];
            if (data.IsEmpty || _over) return;

            target.Write(data);
            for (int i = Math.Max(data.Length - Block, 0); i < data.Length;)
            {
                int place = (int)((Position + i) % Block);
                int some = Math.Min(data.Length - i, Block - place);
                data.Slice(i, some).CopyTo(_last.AsSpan(place));
                i += some;
            }

            Position += data.Length;
            add(data.Length);
        }

        // Reads the two lines that come before the content, and leaves the content.
        private bool Look(ref ReadOnlySpan<byte> data)
        {
            _said.Write(data);
            ReadOnlySpan<byte> said = _said.GetBuffer().AsSpan(0, (int)_said.Length);
            int first = said.IndexOf((byte)0);
            int second = first < 0 ? -1 : said[(first + 1)..].IndexOf((byte)0);
            if (second < 0) return said.Length > MostAnswerBytes ? throw Unreadable() : false;

            _looked = true;
            data = said[(first + second + 2)..];
            (string before, _) = Line(said[..first]);
            (string inode, LsLine file) = Line(said.Slice(first + 1, second));
            if (Found is not ShellStat found)
            {
                Found = found = new ShellStat(file.Size, file.ModifiedUtc, false);
                _inode = inode;
                if (found.Size > 0) End = Math.Min(End, found.Size);
            }

            if (before != _inode || inode != _inode || file.Size < found.Size || (file.Size == found.Size && file.ModifiedUtc != found.ModifiedUtc)) throw Changed();
            HasGrown = file.Size > found.Size;
            return true;
        }

        // The inode number, with spaces before it in some places, and what ls says of any file.
        private static (string Inode, LsLine File) Line(ReadOnlySpan<byte> line)
        {
            line = line.TrimStart((byte)' ');
            int end = Math.Max(line.IndexOf((byte)' '), 0);
            return LsFolder.ReadOne(line[end..].TrimStart((byte)' '), DateTime.UtcNow) is LsLine file
                ? (Encoding.ASCII.GetString(line[..end]), file)
                : throw Unreadable();
        }
    }

    // Reads what a command prints, on a thread of its own.
    private sealed class OutputReader(Stream stream, Sink? sink, long most, CancellationTokenSource stop)
    {
        private readonly MemoryStream _kept = new();

        public bool Started { get; private set; }

        public bool TooMuch { get; private set; }

        /// <summary>What went wrong writing to where the output goes, such as a full disk here.</summary>
        public Exception? Failure { get; private set; }

        public byte[] Kept => sink is null ? _kept.ToArray() : [];

        public void Run()
        {
            // Everything before the marker is what the login shell's own files printed, and is not the command's.
            var before = new MemoryStream();
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            long total = 0;
            try
            {
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ReadOnlySpan<byte> data = buffer.AsSpan(0, read);
                    if (!Started)
                    {
                        if (before.Length > MostBeforeMarker) continue;

                        before.Write(data);
                        int at = before.GetBuffer().AsSpan(0, (int)before.Length).IndexOf(MarkerLine);
                        if (at < 0) continue;

                        Started = true;
                        data = before.GetBuffer().AsSpan(at + MarkerLine.Length, (int)before.Length - at - MarkerLine.Length);
                    }

                    // Still read to its end, so that the command is not held up, but no longer kept.
                    if (TooMuch || Failure is not null) continue;

                    total += data.Length;
                    if (total > most)
                    {
                        TooMuch = true;
                        Stop();
                        continue;
                    }

                    if (sink is null)
                    {
                        _kept.Write(data);
                        continue;
                    }

                    try
                    {
                        sink(data);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ObjectDisposedException)
                    {
                        Failure = ex;
                        Stop();
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // The command is gone.
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private void Stop()
        {
            try
            {
                stop.Cancel();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or AggregateException)
            {
                // The command ended by itself in the meantime.
            }
        }
    }

    /// <summary>What a command is given on its input: nothing, the sudo password, or a file's content.</summary>
    private sealed class Feed
    {
        private static readonly byte[] LineBreak = [(byte)'\n'];

        private Task? _over;
        private string? _secret;
        private Stream? _source;
        private long _length;
        private Action<long>? _add;
        private IReadOnlyList<TransferThrottle>? _limits;

        // The input ends at once. A script that is given nothing takes its input from /dev/null and would not mind, but a
        // server may run something else in its place that waits for input, and that has to end for the user to hear of it.
        public static Feed Nothing { get; } = new() { _over = Task.CompletedTask };

        /// <summary>An input that stays open and empty until something is over. It also ends when the connection does.</summary>
        public static Feed Until(Task over) => new() { _over = over };

        public static Feed Secret(string password) => new() { _secret = password };

        public static Feed Content(Stream source, long length, Action<long> add, IReadOnlyList<TransferThrottle>? limits) =>
            new() { _source = source, _length = length, _add = add, _limits = limits };

        /// <summary>
        /// Sends. The result is what went wrong on this computer, reading what was to be sent, or null. What goes wrong
        /// on the way to the server is thrown.
        /// </summary>
        public Task<Exception?> Start(SshCommand command, CancellationToken cancellation)
        {
            if (_secret is { } secret)
            {
                return Task.Run(() =>
                {
                    SendSecret(command, secret);
                    return (Exception?)null;
                }, CancellationToken.None);
            }

            if (_over is not null) return EndAsync(command, _over);

            // Sending waits for the server to take what was sent, for as long as that takes, so it has a thread of its own.
            return Task.Factory.StartNew(() => SendContent(command, cancellation), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        // The SSH library only says that an input has ended if something was written to it, so a line break goes first.
        private static async Task<Exception?> EndAsync(SshCommand command, Task over)
        {
            await over.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            using Stream input = command.CreateInputStream();
            input.Write(LineBreak, 0, LineBreak.Length);
            return null;
        }

        // The password, a line break, and the end of the input, so that a sudo that wants to ask again finds nothing more
        // and gives up after the one attempt. The bytes are wiped once they are sent.
        private static void SendSecret(SshCommand command, string password)
        {
            byte[] line = new byte[Encoding.UTF8.GetByteCount(password) + 1];
            try
            {
                Encoding.UTF8.GetBytes(password, line);
                line[^1] = (byte)'\n';
                using Stream input = command.CreateInputStream();
                input.Write(line, 0, line.Length);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(line);
            }
        }

        private Exception? SendContent(SshCommand command, CancellationToken cancellation)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                // Closing this says that the input has ended. The script counts what it got, so an input that ends early
                // puts nothing in place.
                using Stream input = command.CreateInputStream();
                long left = _length;
                while (left > 0)
                {
                    if (cancellation.IsCancellationRequested) return null;

                    int read;
                    try
                    {
                        int piece = TransferThrottle.PieceFor(_limits, (int)Math.Min(left, buffer.Length));
                        read = _source!.Read(buffer, 0, piece);
                        if (read > 0) TransferThrottle.WaitAsync(_limits, read, cancellation).AsTask().GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        return null;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or NotSupportedException)
                    {
                        return ex;
                    }

                    if (read == 0) return new IOException(L.T("The file changed while it was being sent."));

                    input.Write(buffer, 0, read);
                    left -= read;
                    _add!(read);
                }

                return null;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
