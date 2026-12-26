using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Elio.Core;

namespace Elio.Connections;

/// <summary>
/// How the encrypted connections are made. Many servers only take a connection for a file that goes on with the session
/// of the login it belongs to, and what it takes for that is not the same everywhere.
/// </summary>
/// <param name="OwnName">Under a name that is made up, where the server is known by its address alone: a session that has no name is not found again on every system.</param>
/// <param name="Older">With TLS 1.2 at most.</param>
/// <param name="WithoutSystem">Made by Elio, for systems that go on with no session.</param>
internal readonly record struct FtpWay(bool OwnName = false, bool Older = false, bool WithoutSystem = false);

/// <summary>What an FTP server says about itself once somebody has logged in, and what it was seen to do. All logins to it share this.</summary>
internal sealed class FtpFacts
{
    private readonly ConcurrentDictionary<string, string> _offers = new(StringComparer.OrdinalIgnoreCase);
    private bool? _showsAll, _renames;
    private TimeSpan? _ahead;

    /// <param name="offers">The lines of its answer to FEAT, each with a command it knows.</param>
    public FtpFacts(IEnumerable<string> offers)
    {
        foreach (string line in offers)
        {
            string[] words = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length > 0) _offers[words[0]] = words.Length > 1 ? words[1] : string.Empty;
        }
    }

    public string Home { get; set; } = "/";

    public bool Has(string command) => _offers.ContainsKey(command);

    /// <summary>What it says about a command it knows, or null for one it does not know.</summary>
    public string? About(string command) => _offers.GetValueOrDefault(command);

    /// <summary>It does not know the command after all.</summary>
    public void Forget(string command) => _offers.TryRemove(command, out _);

    // What follows is not said but seen, with one file or folder, and then holds for the others.

    /// <summary>Whether "LIST -a" shows what is hidden as well. Null until it is known whether the server takes that for an option.</summary>
    public bool? ShowsAll
    {
        get { lock (_offers) return _showsAll; }
        set { lock (_offers) _showsAll = value; }
    }

    /// <summary>How far the clock that the lists of the older kind go by is ahead of UTC. Null until it was compared.</summary>
    public TimeSpan? Ahead
    {
        get { lock (_offers) return _ahead; }
        set { lock (_offers) _ahead = value; }
    }

    /// <summary>Whether a file that was sent can be given another name. Null is not known yet.</summary>
    public bool? Renames
    {
        get { lock (_offers) return _renames; }
        set { lock (_offers) _renames = value; }
    }

    public bool SetsTimes { get; set; } = true;

    public bool SetsModes { get; set; } = true;
}

/// <summary>
/// One login to an FTP server: the connection over which it is told what to do. Whatever a file or a folder's list holds
/// comes over another one, which is made for it alone.
/// </summary>
/// <remarks>It does one thing at a time, for one caller at a time.</remarks>
internal sealed partial class FtpLine : IDisposable
{
    private const int LongestLine = 64 * 1024;
    private const int MostLines = 4096;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    // How long the server may take to end what was given up halfway, and to say what went wrong with a file.
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(3);

    // A system keeps one encrypted session under each name: that of the last login. So each login that is open goes by a
    // name of its own, which is the server's in other capitals. To the server and to its certificate they are the same.
    private static readonly HashSet<int> NamesInUse = [];

    private readonly FtpTarget _target;
    private readonly FtpText _text;
    private readonly TcpClient _client;
    private readonly IPAddress _address;
    private readonly int _number;
    private readonly string _name;
    private readonly byte[] _buffer = new byte[LongestLine];

    private Stream _stream;
    private int _start;
    private int _end;
    private byte[]? _certificate;
    private TlsMemory? _session;
    private Task<FtpReply>? _coming;

    // How many commands have not been answered to the end. The first thing a server says is nobody's answer, but waited for as well.
    private int _owed = 1;

    // The first half of something was said: a place in a file and not the file yet, or an old name and not the new one.
    private bool _halfSaid;
    private bool _isIn;
    private bool _extended;

    // A file went over an encrypted connection, to its end or until it was given up.
    private bool _hadFile;
    private int _disposed;
    private volatile bool _broken;

    private FtpLine(FtpTarget target, FtpText text, FtpWay way, TcpClient client)
    {
        _target = target;
        _text = text;
        Way = way;
        _client = client;
        _stream = client.GetStream();

        // Of a name with several addresses, it is this one the files have to come from.
        IPAddress address = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
        _address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        lock (NamesInUse)
        {
            while (!NamesInUse.Add(_number)) _number++;
        }

        _name = NameFor(target.Host, _number, way.OwnName);
    }

    public FtpWay Way { get; }

    public FtpFacts Facts { get; private set; } = new([]);

    /// <summary>The certificate the server showed, or null if nothing is encrypted.</summary>
    public HostKeyInfo? Certificate { get; private set; }

    private bool IsEncrypted => _certificate is not null;

    /// <summary>Whether it can be used for something else: it is there, and everything it was told before has been answered.</summary>
    public bool IsReady => Listens && !IsForgotten;

    private bool Listens => !_broken && _owed == 0 && !_halfSaid && _coming is null or { IsCompleted: false };

    public bool IsBroken => _broken;

    /// <summary>The server has taken files that go on with its session and does not know that any more. Another login has a new one.</summary>
    public bool IsForgotten { get; private set; }

    /// <summary>When it was last used, on the clock of <see cref="Environment.TickCount64"/>.</summary>
    public long UsedAt { get; private set; }

    /// <param name="facts">What the server has said about itself over another login, or null for the first one.</param>
    /// <exception cref="HostKeyRejectedException">Nobody vouches for the server's certificate.</exception>
    /// <exception cref="FtpUnencryptedException">The server offers no encryption.</exception>
    /// <exception cref="LoginRefusedException">The server does not take the user or the password.</exception>
    public static async Task<FtpLine> OpenAsync(FtpTarget target, FtpText text, FtpWay way, FtpFacts? facts, CancellationToken cancellation)
    {
        var client = new TcpClient { NoDelay = true };
        FtpLine? line = null;
        try
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                limit.CancelAfter(ConnectTimeout);
                try
                {
                    await client.ConnectAsync(target.Host, target.Port, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                {
                    throw new TimeoutException(L.T("{0}:{1} did not answer in {2:0} seconds.", target.Host, target.Port, ConnectTimeout.TotalSeconds));
                }
            }

            KeepAwake(client.Client);
            line = new FtpLine(target, text, way, client);
            await line.GreetAsync(cancellation).ConfigureAwait(false);
            await line.LogInAsync(cancellation).ConfigureAwait(false);
            await line.SetUpAsync(facts, cancellation).ConfigureAwait(false);
            return line;
        }
        catch
        {
            line?.Dispose();
            client.Dispose();
            throw;
        }
    }

    // Nothing goes over a login for as long as a file takes, and what is between the two forgets a connection that is
    // quiet for long. The system can keep it from that without the server noticing anything.
    private static void KeepAwake(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
        {
            // Then it is as often as the system has it.
        }
    }

    private async Task GreetAsync(CancellationToken cancellation)
    {
        if (_target.Encryption == FtpEncryption.FromTheStart) await EncryptAsync(cancellation).ConfigureAwait(false);

        // A server that is about to be ready says so first.
        FtpReply greeting;
        do greeting = await NextAsync(cancellation).ConfigureAwait(false);
        while (greeting.IsOpening);
        if (!greeting.IsDone) throw greeting.Refusal();

        if (_target.Encryption is FtpEncryption.WhenOffered or FtpEncryption.Required)
        {
            if ((await AskAsync("AUTH TLS", cancellation).ConfigureAwait(false)) is { IsDone: true } or { WantsMore: true }) await EncryptAsync(cancellation).ConfigureAwait(false);
            else if (_target.Encryption == FtpEncryption.Required) throw new FtpException(L.T("This server offers no encryption."));
            else if (!_target.AllowUnencrypted) throw new FtpUnencryptedException();
        }
    }

    private async Task LogInAsync(CancellationToken cancellation)
    {
        // Who logs in as anyone may is asked for an address by custom, and some servers look for the sign in it.
        bool anyone = _target.User.Length == 0;
        FtpReply reply = await AskAsync("USER " + (anyone ? "anonymous" : _target.User), cancellation).ConfigureAwait(false);
        if (reply.WantsMore) reply = await AskAsync("PASS " + (anyone ? "anonymous@example.com" : _target.Password), cancellation).ConfigureAwait(false);
        if (reply.IsDone)
        {
            _isIn = true;
            return;
        }

        // A server that is too busy, or has no room for another login, says nothing about this one.
        if (reply.Code is >= 400 and < 500 and not 430) throw reply.Refusal();
        throw new LoginRefusedException(_target.Endpoint, L.T("The sign-in was not accepted. Check the user name, password or key.") + " (" + reply + ")");
    }

    private async Task SetUpAsync(FtpFacts? facts, CancellationToken cancellation)
    {
        if (IsEncrypted)
        {
            // Without the second of these the files would go in the clear, and only the login would not. The first says
            // nothing with TLS, and has to come before it all the same.
            await AskAsync("PBSZ 0", cancellation).ConfigureAwait(false);
            await DoAsync("PROT P", cancellation).ConfigureAwait(false);
        }

        if (facts is null)
        {
            // Asked only now, since some servers tell those who are not logged in about encryption and nothing else.
            FtpReply offers = await AskAsync("FEAT", cancellation).ConfigureAwait(false);
            facts = new FtpFacts(offers.IsDone ? offers.Lines.Skip(1).SkipLast(1) : []);
        }

        Facts = facts;
        if (facts.Has("UTF8") && !_text.IsChosen)
        {
            _text.IsUtf8Promised = true;
            await AskAsync("OPTS UTF8 ON", cancellation).ConfigureAwait(false);
        }

        // A list holds what is marked with a star in the answer, and permissions often are not.
        if (facts.About("MLST") is { } told && told.Split(';').Contains("UNIX.mode", StringComparer.OrdinalIgnoreCase))
            await AskAsync("OPTS MLST type;size;modify;UNIX.mode;", cancellation).ConfigureAwait(false);

        // The files as they are, and not as text whose line ends are to be changed.
        await DoAsync("TYPE I", cancellation).ConfigureAwait(false);
    }

    /// <summary>The folder the server has put this login in.</summary>
    public async Task<string> FindHomeAsync(CancellationToken cancellation)
    {
        // 257 "/home/user" is the current directory. A quotation mark in the name is there twice.
        FtpReply reply = await AskAsync("PWD", cancellation).ConfigureAwait(false);
        string words = reply.IsDone && reply.Lines.Count > 0 ? reply.Lines[0] : string.Empty;
        int from = words.IndexOf('"');
        if (from < 0) return "/";

        var path = new System.Text.StringBuilder();
        for (int i = from + 1; i < words.Length; i++)
        {
            if (words[i] == '"' && (i + 1 == words.Length || words[++i] != '"')) break;
            path.Append(words[i]);
        }

        return path.Length > 0 && path[0] == '/' ? _text.ReadName(path.ToString()) : "/";
    }

    /// <summary>Tells the server something and waits for how it went.</summary>
    /// <exception cref="FtpLostException">There is no answer to be had.</exception>
    public async Task<FtpReply> AskAsync(string command, CancellationToken cancellation)
    {
        await SendAsync(command).ConfigureAwait(false);
        return await NextAsync(cancellation).ConfigureAwait(false);
    }

    /// <summary>Tells the server something it has to do.</summary>
    /// <exception cref="FtpException">It would not.</exception>
    public async Task<FtpReply> DoAsync(string command, CancellationToken cancellation)
    {
        FtpReply reply = await AskAsync(command, cancellation).ConfigureAwait(false);
        return reply.IsDone ? reply : throw reply.Refusal();
    }

    /// <summary>Gives a file or a folder another name.</summary>
    /// <exception cref="FtpException">The server would not.</exception>
    public async Task RenameAsync(string from, string to, CancellationToken cancellation)
    {
        FtpReply reply = await BeginRenamingAsync(from, to, cancellation).ConfigureAwait(false);
        if (reply.WantsMore) reply = await EndRenamingAsync(to, cancellation).ConfigureAwait(false);
        if (!reply.IsDone) throw reply.Refusal();
    }

    /// <summary>Whether the server would give a file another name. It keeps the one it has.</summary>
    public async Task<bool> RenamesAsync(string path, CancellationToken cancellation)
    {
        if (!(await BeginRenamingAsync(path, path, cancellation).ConfigureAwait(false)).WantsMore) return false;

        await EndRenamingAsync(path, cancellation).ConfigureAwait(false);
        return true;
    }

    // Some servers take nothing else from now on until they have been told the new name.
    private async Task<FtpReply> BeginRenamingAsync(string from, string to, CancellationToken cancellation)
    {
        // So it is seen first whether that can be said at all.
        Encode("RNTO " + to);
        byte[] bytes = Encode("RNFR " + from);
        _halfSaid = true;
        await SendAsync(bytes).ConfigureAwait(false);
        FtpReply reply = await NextAsync(cancellation).ConfigureAwait(false);
        if (!reply.WantsMore) _halfSaid = false;
        return reply;
    }

    private async Task<FtpReply> EndRenamingAsync(string to, CancellationToken cancellation)
    {
        await SendAsync("RNTO " + to).ConfigureAwait(false);
        _halfSaid = false;
        return await NextAsync(cancellation).ConfigureAwait(false);
    }

    private byte[] Encode(string command) =>
        // The rest of such a name would be a command of its own.
        command.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0 ? throw new IOException(L.T("That name is not valid.")) : [.. _text.Write(command), (byte)'\r', (byte)'\n'];

    private Task SendAsync(string command) => SendAsync(Encode(command));

    // Half a command would be read together with the next one. So it is sent whole, also when it is given up on meanwhile.
    private async Task SendAsync(byte[] bytes)
    {
        _owed++;
        try
        {
            await _stream.WriteAsync(bytes, CancellationToken.None).AsTask().WaitAsync(_target.Patience).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or SocketException or ObjectDisposedException)
        {
            throw Lost(ex);
        }
    }

    private Task<FtpReply> NextAsync(CancellationToken cancellation) => NextAsync(_target.Patience, cancellation);

    private async Task<FtpReply> NextAsync(TimeSpan patience, CancellationToken cancellation)
    {
        // The reading goes on when nobody waits for it any more, since what was not read then would be taken for the answer to something else.
        Task<FtpReply> coming = _coming ??= ReadReplyAsync();
        FtpReply reply;
        try
        {
            reply = await coming.WaitAsync(patience, cancellation).ConfigureAwait(false);
        }
        catch (FtpException)
        {
            // Nothing that an FTP server would say.
            _broken = true;
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or SocketException or ObjectDisposedException)
        {
            throw Lost(ex);
        }

        _coming = null;
        if (!reply.IsOpening) _owed--;
        if (reply.Code != 421) return reply;

        // With this number it says goodbye, whatever it was asked: it may just have been quiet for too long. To somebody
        // who is not logged in yet it says why it takes nobody else.
        throw _isIn ? Lost(new IOException(reply.ToString())) : reply.Refusal();
    }

    private FtpLostException Lost(Exception cause)
    {
        _broken = true;
        return new FtpLostException(cause is TimeoutException ? L.T("The server stopped answering.") : L.T("The other side closed the connection."), cause);
    }

    private async Task<FtpReply> ReadReplyAsync()
    {
        string line = await ReadLineAsync().ConfigureAwait(false);
        if (CodeOf(line) is not int code) throw Strange(line);

        var lines = new List<string> { WordsOf(line) };
        if (line.Length == 3 || line[3] != '-') return new FtpReply(code, lines);

        // The answer goes on until a line that has the same number and no dash after it.
        while (lines.Count < MostLines)
        {
            line = await ReadLineAsync().ConfigureAwait(false);
            bool numbered = CodeOf(line) == code;
            lines.Add(numbered ? WordsOf(line) : line);
            if (numbered && (line.Length == 3 || line[3] == ' ')) return new FtpReply(code, lines);
        }

        throw Strange(line);
    }

    private static int? CodeOf(string line) =>
        line.Length >= 3 && (line.Length == 3 || line[3] is ' ' or '-') && line[0] is >= '1' and <= '6' && char.IsAsciiDigit(line[1]) && char.IsAsciiDigit(line[2])
            ? int.Parse(line.AsSpan(0, 3), CultureInfo.InvariantCulture)
            : null;

    private static string WordsOf(string line) => line.Length > 4 ? line[4..] : string.Empty;

    private static FtpException Strange(string line) => new(
        line.StartsWith("SSH-", StringComparison.Ordinal)
            ? L.T("This is an SSH server. Add it as one, and its files open over SFTP.")
            : L.T("The server at this address does not speak FTP."));

    private async Task<string> ReadLineAsync()
    {
        int looked = _start;
        while (true)
        {
            int length = _buffer.AsSpan(looked, _end - looked).IndexOf((byte)'\n');
            if (length >= 0)
            {
                int end = looked + length;
                string line = _text.Read(_buffer.AsSpan(_start, end - _start).TrimEnd((byte)'\r'));
                _start = end + 1;
                return line;
            }

            if (_start > 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                (_start, _end) = (0, _end - _start);
            }

            looked = _end;
            if (_end == _buffer.Length) throw Strange(string.Empty);
            int read = await _stream.ReadAsync(_buffer.AsMemory(_end)).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException(L.T("The other side closed the connection."));
            _end += read;
        }
    }

    private async Task EncryptAsync(CancellationToken cancellation)
    {
        // What came before the encryption and was not read yet could be anybody's, and would be taken for the server's later.
        if (_start != _end) throw new AuthenticationException();

        byte[]? shown = null;
        string? problem = null;
        _stream = await EncryptAsync(_stream, (certificate, errors) =>
        {
            shown = certificate?.GetRawCertData();
            problem = ProblemWith(certificate, errors, _target.Host);

            // Judged below, where the answer can be to go and ask.
            return true;
        }, cancellation).ConfigureAwait(false);

        if (shown is null) throw new AuthenticationException();
        var key = new HostKeyInfo("ftp-tls", "SHA256:" + Convert.ToBase64String(SHA256.HashData(shown)).TrimEnd('=')) { CertificateNote = problem };
        if (problem is not null && _target.Trust?.Invoke(_target.Endpoint, key) != true) throw new HostKeyRejectedException(_target.Endpoint, key);
        (_certificate, Certificate) = (shown, key);
    }

    private async Task<Stream> EncryptAsync(Stream stream, Func<X509Certificate2?, SslPolicyErrors, bool> judge, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(_target.Patience);
        if (Way.WithoutSystem)
        {
            try
            {
                // The first one is the login itself, and the others go on with its session.
                ResumingTlsStream made = await ResumingTlsStream.ConnectAsync(stream, IPAddress.TryParse(_target.Host, out _) ? null : AsciiName(_target.Host), _session, judge, limit.Token).ConfigureAwait(false);
                _session ??= made.Memory;
                return made;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw Lost(new TimeoutException());
            }
        }

        var secure = new SslStream(stream);
        try
        {
            await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = _name,
                EnabledSslProtocols = Way.Older ? SslProtocols.Tls12 : SslProtocols.None,
                RemoteCertificateValidationCallback = (_, certificate, _, errors) => judge(certificate as X509Certificate2, errors),
            }, limit.Token).ConfigureAwait(false);
            return secure;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            await secure.DisposeAsync().ConfigureAwait(false);
            throw Lost(new TimeoutException());
        }
        catch
        {
            await secure.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>What there is to say against a certificate, or null if it is the server's beyond doubt.</summary>
    /// <param name="errors">What the system has found. Whether the name is right is seen to here, since the connection may have been made under one of Elio's own.</param>
    /// <param name="host">The address that the user gave.</param>
    internal static string? ProblemWith(X509Certificate2? certificate, SslPolicyErrors errors, string host)
    {
        if (certificate is null) return string.Empty;
        if ((errors & ~SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return L.T("This device does not know who issued its certificate.");

        try
        {
            if (certificate.MatchesHostname(AsciiName(host))) return null;
        }
        catch (ArgumentException)
        {
            // Not a name that a certificate could be for.
        }

        return L.T("Its certificate is for another address.");
    }

    internal static string NameFor(string host, int number, bool ownName)
    {
        if (IPAddress.TryParse(host, out _)) return ownName ? $"login{number.ToString(CultureInfo.InvariantCulture)}.elio.invalid" : host;

        char[] name = AsciiName(host).ToCharArray();
        for (int i = 0; i < name.Length && number > 0; i++)
        {
            if (!char.IsAsciiLetter(name[i])) continue;

            // A capital is the same letter with one bit less.
            if ((number & 1) != 0) name[i] ^= ' ';
            number >>= 1;
        }

        return new string(name);
    }

    private static string AsciiName(string host)
    {
        try
        {
            return new IdnMapping().GetAscii(host);
        }
        catch (ArgumentException)
        {
            return host;
        }
    }

    /// <summary>Has the server send something, or take it, over a connection that is made for it.</summary>
    /// <param name="from">The place in the file to begin at.</param>
    /// <param name="sends">Whether it goes to the server.</param>
    /// <param name="work">Reads until the end, or writes everything there is.</param>
    /// <exception cref="FtpException">The server would not, or could not to the end.</exception>
    public async Task TransferAsync(string command, long from, bool sends, Func<FtpData, Task> work, CancellationToken cancellation)
    {
        using FtpData data = await BeginAsync(command, from, sends, cancellation).ConfigureAwait(false);
        try
        {
            await work(data).ConfigureAwait(false);
            await (sends ? data.EndSendingAsync() : data.EndReceivingAsync()).ConfigureAwait(false);
        }
        catch (FtpDataBrokenException broken)
        {
            throw await ReasonAsync(broken, cancellation).ConfigureAwait(false);
        }

        await EndAsync(data, cancellation).ConfigureAwait(false);
    }

    /// <summary>The first half of a transfer: everything until the file itself begins.</summary>
    public async Task<FtpData> BeginAsync(string command, long from, bool sends, CancellationToken cancellation)
    {
        int port = await FindPortAsync(cancellation).ConfigureAwait(false);
        var data = new FtpData(await ConnectAsync(port, cancellation).ConfigureAwait(false), _target.Patience, cancellation);
        try
        {
            if (from > 0)
            {
                // Holds for the next file, whichever that is. If this one is not asked for any more, the login cannot be used for another.
                _halfSaid = true;
                FtpReply placed = await AskAsync("REST " + from.ToString(CultureInfo.InvariantCulture), cancellation).ConfigureAwait(false);
                if (!placed.WantsMore)
                {
                    _halfSaid = false;
                    throw placed.Refusal();
                }
            }

            await SendAsync(command).ConfigureAwait(false);
            _halfSaid = false;

            // Some servers say that they will send once the connection is encrypted, and others before they begin with that.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            bool foreign = false;
            Task<Stream> encrypted = !IsEncrypted ? Task.FromResult(data.Stream) : EncryptAsync(
                data.Stream,
                (certificate, _) =>
                {
                    // Whoever was trusted with the password is trusted with the file, and nobody else.
                    foreign = certificate?.RawDataMemory.Span.SequenceEqual(_certificate) != true;
                    return !foreign;
                },
                stop.Token);
            try
            {
                FtpReply reply = await NextAsync(cancellation).ConfigureAwait(false);
                if (reply.IsDone)
                {
                    // Done already, without having said that it begins.
                    KeepForTheEnd(reply);
                }
                else if (!reply.IsOpening)
                {
                    throw IsAboutSession(reply) ? Unresumed() : reply.Refusal();
                }

                data.Stream = await encrypted.ConfigureAwait(false);
                return data;
            }
            catch (Exception ex)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await ((Task)encrypted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (foreign) throw new FtpException(L.T("The server showed another certificate on the connection for the files."));
                if (ex is FtpException or FtpLostException or FtpUnresumedException or OperationCanceledException) throw;

                // The server may have said what it did not like.
                FtpReply? said = await HearAsync(cancellation).ConfigureAwait(false);
                if (sends || said is not { IsDone: true }) throw said is null ? Lost(ex) : Judge(said, ex);

                // Nothing at all: there was nothing to send, such as the list of an empty folder, and no point in encrypting that.
                KeepForTheEnd(said);
                data.Stream = Stream.Null;
                return data;
            }
        }
        catch
        {
            data.Dispose();
            throw;
        }
    }

    /// <summary>The second half: the file is through, and the server says whether that was all right.</summary>
    public async Task EndAsync(FtpData data, CancellationToken cancellation)
    {
        FtpReply reply = await NextAsync(cancellation).ConfigureAwait(false);
        data.Dispose();
        if (!reply.IsDone) throw Judge(reply, null);
        _hadFile = true;
    }

    // An answer that came before its time. It is the only one there will be, so it is had again at the end.
    private void KeepForTheEnd(FtpReply reply)
    {
        _owed++;
        _coming = Task.FromResult(reply);
    }

    /// <summary>Why the connection for a file broke. The server may have had a reason, such as a full disk, and says so here.</summary>
    public async Task<Exception> ReasonAsync(Exception broken, CancellationToken cancellation) =>
        await HearAsync(cancellation).ConfigureAwait(false) is { } reply ? Judge(reply, broken) : Lost(broken);

    /// <summary>What the server has to say about a file that did not go through, or null if it says nothing.</summary>
    private async Task<FtpReply?> HearAsync(CancellationToken cancellation)
    {
        try
        {
            return await NextAsync(SettleTimeout, cancellation).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private Exception Judge(FtpReply reply, Exception? broken)
    {
        if (IsAboutSession(reply)) return Unresumed();

        // With these it says no more than that the connection for the file broke. That can be made again.
        return reply.IsDone || reply.Code is 425 or 426 ? Lost(broken ?? new IOException(reply.ToString())) : reply.Refusal();
    }

    private FtpUnresumedException Unresumed()
    {
        // Servers do not keep a session for ever, and some drop it when a file is given up halfway.
        IsForgotten = _hadFile;
        return new FtpUnresumedException();
    }

    // What servers say who want the session of the login to be gone on with: vsftpd, FileZilla and ProFTPD.
    private bool IsAboutSession(FtpReply reply) =>
        IsEncrypted && (reply.Code == 522 || (reply.Code is 425 or 426 or 435 && reply.Says("resum", "reuse", "session", "operation not permitted")));

    [GeneratedRegex(@"\((?<d>[^\d\s])\k<d>\k<d>(?<port>\d{1,5})\k<d>\)", RegexOptions.CultureInvariant)]
    private static partial Regex ExtendedAnswer();

    [GeneratedRegex(@"\d{1,3},\s*\d{1,3},\s*\d{1,3},\s*\d{1,3},\s*(?<high>\d{1,3}),\s*(?<low>\d{1,3})", RegexOptions.CultureInvariant)]
    private static partial Regex PassiveAnswer();

    // The server names a port of its own, and is connected to there. The other way round, which came first, there is a
    // firewall or a router in the way nearly everywhere. The address that comes with the port is not looked at: it is wrong
    // where the server does not know the one it is reached by, and could send Elio to any computer.
    private async Task<int> FindPortAsync(CancellationToken cancellation)
    {
        if (_address.AddressFamily == AddressFamily.InterNetwork && !_extended)
        {
            FtpReply reply = await AskAsync("PASV", cancellation).ConfigureAwait(false);
            if (reply.IsDone && PassiveAnswer().Match(reply.Words) is { Success: true } match)
                return (int.Parse(match.Groups["high"].ValueSpan, CultureInfo.InvariantCulture) << 8) + int.Parse(match.Groups["low"].ValueSpan, CultureInfo.InvariantCulture);
        }

        // Knows nothing of IPv4, and so there has to be another word for everything else.
        FtpReply extended = await DoAsync("EPSV", cancellation).ConfigureAwait(false);
        _extended = true;
        return ExtendedAnswer().Match(extended.Words) is { Success: true } found ? int.Parse(found.Groups["port"].ValueSpan, CultureInfo.InvariantCulture) : throw extended.Refusal();
    }

    private async Task<Socket> ConnectAsync(int port, CancellationToken cancellation)
    {
        if (port is 0 or > ushort.MaxValue) throw new FtpException(L.T("The server at this address does not speak FTP."));

        var socket = new Socket(_address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(_target.Patience < ConnectTimeout ? _target.Patience : ConnectTimeout);
            await socket.ConnectAsync(_address, port, limit.Token).ConfigureAwait(false);
            return socket;
        }
        catch (Exception ex)
        {
            socket.Dispose();
            if (ex is not SocketException && !(ex is OperationCanceledException && !cancellation.IsCancellationRequested)) throw;

            // The server may be gone altogether, which can be mended. If it answers, it is the port that is out of reach.
            await AskAsync("NOOP", cancellation).ConfigureAwait(false);
            throw new FtpException(L.T("The server opened port {0} for the files, but it cannot be reached. A firewall may be in the way.", port));
        }
    }

    /// <summary>Hears the server out about whatever was given up halfway.</summary>
    /// <returns>Whether it can be told something else now.</returns>
    public async Task<bool> SettleAsync()
    {
        try
        {
            if (_owed > 0) _hadFile = true;
            using var limit = new CancellationTokenSource(SettleTimeout);
            while (!_broken && !_halfSaid && _owed > 0) await NextAsync(limit.Token).ConfigureAwait(false);
            return IsReady;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Puts it aside until it is needed again. If the server hangs up meanwhile, that is noticed.</summary>
    public void Rest()
    {
        UsedAt = Environment.TickCount64;
        _coming ??= ReadReplyAsync();
    }

    /// <summary>Whether the server still answers, asked shortly.</summary>
    public async Task<bool> AnswersAsync(TimeSpan patience, CancellationToken cancellation)
    {
        if (!IsReady) return false;

        try
        {
            await SendAsync("NOOP").ConfigureAwait(false);
            await NextAsync(patience, cancellation).ConfigureAwait(false);
            return IsReady;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Says goodbye, so that the server counts one login less at once, and closes.</summary>
    public void Leave()
    {
        if (!Listens)
        {
            Dispose();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SendAsync("QUIT").WaitAsync(SettleTimeout).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                // It has left already.
            }
            finally
            {
                Dispose();
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _broken = true;
        _stream.Dispose();
        _client.Dispose();
        _ = _coming?.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        lock (NamesInUse) NamesInUse.Remove(_number);
    }
}
