using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Elio.Connections;
using Elio.Core;
using Org.BouncyCastle.Tls;

namespace Elio.Tests;

/// <summary>Something on an <see cref="FtpServer"/>.</summary>
internal sealed class FtpNode
{
    public bool IsDirectory { get; init; }

    /// <summary>Where a link leads.</summary>
    public string? LeadsTo { get; init; }

    public byte[] Content { get; set; } = [];
    public DateTime ModifiedUtc { get; set; } = new(2026, 11, 5, 14, 30, 20, DateTimeKind.Utc);
    public int Mode { get; set; } = 0b110_100_100;
}

/// <summary>An encrypted connection for a file, as the server has seen it begin.</summary>
/// <param name="Name">The name the client asked for.</param>
/// <param name="Resumed">Whether it goes on with a session from before.</param>
/// <param name="Login">Which login it belongs to, counted from 1.</param>
internal sealed record FtpHandshake(string Name, bool Resumed, SslProtocols Protocol, int Login = 0);

/// <summary>
/// An FTP server with its files in memory, for one test. It can have the habits of many a real one: what it knows, what it
/// allows, how it lists folders and when it hangs up.
/// </summary>
internal sealed class FtpServer : IDisposable
{
    public const string User = "deploy", Password = "s3cret pass";

    /// <summary>A certificate for localhost that nobody vouches for. All tests share it, since a key takes its time to make.</summary>
    public static X509Certificate2 OwnCertificate => Made.Value;

    private static readonly Lazy<X509Certificate2> Made = new(RdpConnectorTests.MakeCertificate);

    private readonly List<TcpListener> _listeners = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly List<string> _commands = [];
    private readonly HashSet<Login> _logins = [];
    private readonly Dictionary<string, FtpNode> _nodes = new(StringComparer.Ordinal) { ["/"] = new FtpNode { IsDirectory = true, Mode = 0b111_101_101 } };

    // One for all connections: sessions are only found again by whoever has the one they were begun with.
    private readonly Lazy<SslStreamCertificateContext> _identity, _otherIdentity;
    private readonly TlsSessions _sessions = new();
    private int _loginsSoFar;

    public FtpServer()
    {
        _identity = new(() => SslStreamCertificateContext.Create(Certificate!, null));
        _otherIdentity = new(() => SslStreamCertificateContext.Create(OtherCertificate!, null));
        var first = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        Port = ((IPEndPoint)first.LocalEndpoint).Port;
        _listeners.Add(first);
        try
        {
            // A name such as localhost stands for this one as well, and is tried there first.
            var second = new TcpListener(IPAddress.IPv6Loopback, Port);
            second.Start();
            _listeners.Add(second);
        }
        catch (SocketException)
        {
            // There is no IPv6 here.
        }

        foreach (TcpListener listener in _listeners) _ = AcceptAsync(listener);
    }

    public int Port { get; }

    /// <summary>The certificate it encrypts with. Without one it offers no encryption.</summary>
    public X509Certificate2? Certificate { get; init; }

    /// <summary>What it encrypts the files with, where that is another one.</summary>
    public X509Certificate2? OtherCertificate { get; init; }

    public bool EncryptsFromTheStart { get; init; }

    /// <summary>Encrypts without the system, and so that others can go on with a session wherever this runs. It has a certificate of its own for that.</summary>
    public bool KeepsSessions { get; init; }

    /// <summary>What it encrypts with. None is whatever the system has.</summary>
    public SslProtocols Speaks { get; init; }

    /// <summary>Encrypts a file before it says that it is about to come, as ProFTPD does. Others do it after.</summary>
    public bool EncryptsBeforeItSaysSo { get; init; }

    /// <summary>Whether it is gone at once when a file is through, where others wait for the client to hang up.</summary>
    public bool ClosesAtOnce { get; init; }

    /// <summary>Whether it takes an encrypted connection for a file. Null takes every one.</summary>
    public Func<FtpHandshake, bool>? Takes { get; init; }

    public string NotTaken { get; init; } = "522 SSL connection failed; session reuse required: see require_ssl_reuse option in vsftpd.conf man page";

    public bool KnowsMlsd { get; init; } = true;
    public bool KnowsFeat { get; init; } = true;
    public bool KnowsSize { get; init; } = true;

    /// <summary>Whether it has a size for folders as well.</summary>
    public bool MeasuresFolders { get; init; }

    public bool KnowsPasv { get; init; } = true;
    public bool KnowsChmod { get; init; } = true;

    /// <summary>Whether it sends a file from a place in the middle.</summary>
    public bool KnowsRest { get; init; } = true;

    /// <summary>What it says in place of a list with nothing in it, as some do.</summary>
    public string? NothingToList { get; init; }

    /// <summary>The command that sets the time of a file, MFMT or MDTM, or neither.</summary>
    public string SetsTimesWith { get; init; } = "MFMT";

    /// <summary>What it has its names in, and whether it says that this is UTF-8.</summary>
    public Encoding Charset { get; init; } = new UTF8Encoding(false);
    public bool SaysUtf8 { get; init; } = true;

    /// <summary>What it says to everybody who comes, and what that is written in where it is not what the names are in.</summary>
    public string Greeting { get; init; } = "Welcome to a server for tests";
    public Encoding? GreetsIn { get; init; }

    /// <summary>A line of the older kind of list. The usual one is that of <c>ls -l</c>.</summary>
    public Func<string, FtpNode, string>? Lists { get; init; }

    /// <summary>What it does with "LIST -a": everything, or looking for a file of that name.</summary>
    public bool KnowsAll { get; init; } = true;

    /// <summary>How far its clock is ahead of UTC in the lists of the older kind.</summary>
    public TimeSpan Ahead { get; init; }

    public int MostLogins { get; init; } = int.MaxValue;
    public bool Renames { get; init; } = true;
    public bool RenamesOver { get; init; } = true;

    /// <summary>Whether it takes nothing but the new name once it was told the old one. Others forget about it then.</summary>
    public bool InsistsOnTheNewName { get; init; }

    /// <summary>What it waits for before it answers a command.</summary>
    public Func<string, Task>? Before { get; init; }

    public bool Deletes { get; init; } = true;
    public bool Overwrites { get; init; } = true;
    public bool Appends { get; init; } = true;
    public bool Reads { get; init; } = true;

    /// <summary>Names it does not take a file under.</summary>
    public Func<string, bool> Forbids { get; init; } = static _ => false;

    /// <summary>What happens to the next connection for a file once so many bytes went over it.</summary>
    public (long After, FtpAccident What)? Accident { get; set; }

    /// <summary>Somebody had a whole file and did not hang up.</summary>
    public bool LeftWaiting { get; private set; }

    /// <summary>Everything it was told, with the password left out.</summary>
    public string[] Commands
    {
        get
        {
            lock (_gate) return [.. _commands];
        }
    }

    public int LoginCount
    {
        get
        {
            lock (_gate) return _logins.Count;
        }
    }

    public FtpTarget Target => Aim();

    public FtpTarget Aim(string host = "127.0.0.1", FtpEncryption encryption = FtpEncryption.WhenOffered, string user = User, string? password = Password, bool trusts = true, Encoding? charset = null, FtpWay[]? ways = null) => new()
    {
        Host = host,
        Port = Port,
        User = user,
        Password = password,
        Encryption = encryption,
        AllowUnencrypted = true,
        Charset = charset,
        Trust = trusts ? (_, _) => true : null,
        Ways = ways,
        Patience = TimeSpan.FromSeconds(10),
    };

    public FtpNode? this[string path]
    {
        get
        {
            lock (_gate) return _nodes.GetValueOrDefault(path);
        }
    }

    public FtpNode Put(string path, FtpNode node)
    {
        lock (_gate)
        {
            for (string folder = RemotePath.Parent(path); !_nodes.ContainsKey(folder); folder = RemotePath.Parent(folder))
                _nodes[folder] = new FtpNode { IsDirectory = true, Mode = 0b111_101_101 };
            _nodes[path] = node;
        }

        return node;
    }

    public FtpNode Put(string path, string text) => Put(path, new FtpNode { Content = Encoding.UTF8.GetBytes(text) });

    public string TextOf(string path) => Encoding.UTF8.GetString(this[path]?.Content ?? throw new FileNotFoundException(path));

    public string[] Names(string folder)
    {
        lock (_gate) return [.. _nodes.Keys.Where(k => k != "/" && RemotePath.Parent(k) == folder).Select(RemotePath.NameOf).Order(StringComparer.Ordinal)];
    }

    /// <summary>Ends every login, as a server does with those that have been quiet for too long.</summary>
    public void HangUp()
    {
        Login[] logins;
        lock (_gate) logins = [.. _logins];
        foreach (Login login in logins) login.HangUp();
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        try
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(_stop.Token);
                _ = Task.Run(() => new Login(this, client).RunAsync());
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The test is over.
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (TcpListener listener in _listeners) listener.Dispose();
        lock (_gate)
            foreach (Login login in _logins) login.Close();
    }

    private sealed class Login(FtpServer server, TcpClient client)
    {
        private readonly int _number = Interlocked.Increment(ref server._loginsSoFar);
        private Stream _stream = client.GetStream();
        private TcpListener? _passive;
        private bool _in, _encrypted, _protected;
        private string _folder = "/";
        private string? _from;
        private bool _renaming;
        private long _at;

        public void Close() => client.Dispose();

        public void HangUp()
        {
            _ = SayAsync("421 Timeout.").ContinueWith(_ => client.Dispose(), TaskScheduler.Default);
        }

        public async Task RunAsync()
        {
            try
            {
                if (server.EncryptsFromTheStart) await EncryptAsync();
                bool full;
                lock (server._gate)
                {
                    full = server._logins.Count >= server.MostLogins;
                    if (!full) server._logins.Add(this);
                }

                if (full)
                {
                    await SayAsync("421 There are too many connected users, please try later.");
                    return;
                }

                await _stream.WriteAsync((server.GreetsIn ?? server.Charset).GetBytes($"220-{server.Greeting}\r\n220-  and one more line\r\n220 \r\n"), server._stop.Token);
                while (await ReadLineAsync() is { } line)
                {
                    int space = line.IndexOf(' ');
                    string command = (space < 0 ? line : line[..space]).ToUpperInvariant();
                    lock (server._gate) server._commands.Add(command == "PASS" ? "PASS" : line);
                    if (command == "QUIT") break;
                    if (server.Before is { } before) await before(line);
                    if (_renaming && server.InsistsOnTheNewName && command != "RNTO") await SayAsync("503 Incorrect sequence of commands: RNTO required after RNFR");
                    else await AnswerAsync(command, space < 0 ? string.Empty : line[(space + 1)..]);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException or AuthenticationException)
            {
                // The client is gone.
            }
            finally
            {
                lock (server._gate) server._logins.Remove(this);
                _passive?.Dispose();
                client.Dispose();
            }
        }

        private async Task EncryptAsync()
        {
            if (server.KeepsSessions)
            {
                _stream = (await server._sessions.AcceptAsync(_stream)).Secure.Stream;
            }
            else
            {
                var secure = new SslStream(_stream);
                await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = server._identity.Value, EnabledSslProtocols = server.Speaks }, server._stop.Token);
                _stream = secure;
            }

            _encrypted = true;
        }

        private async Task SayAsync(string line) => await _stream.WriteAsync(server.Charset.GetBytes(line + "\r\n"), server._stop.Token);

        private async Task<string?> ReadLineAsync()
        {
            var bytes = new List<byte>();
            byte[] one = new byte[1];
            while (await _stream.ReadAsync(one, server._stop.Token) == 1)
            {
                if (one[0] == '\n') return server.Charset.GetString([.. bytes]).TrimEnd('\r');
                bytes.Add(one[0]);
            }

            return null;
        }

        private string Full(string path) => path.Length == 0 ? _folder : path[0] == '/' ? path : RemotePath.Combine(_folder, path);

        // With every link on the way followed, the last one too.
        private string Real(string path)
        {
            path = Full(path);
            string real = "/";
            foreach (string name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                real = RemotePath.Combine(real, name);
                if (server[real]?.LeadsTo is { } to) real = to.StartsWith('/') ? to : RemotePath.Combine(RemotePath.Parent(real), to);
            }

            return real;
        }

        private async Task AnswerAsync(string command, string rest)
        {
            if (!_in && command is not ("USER" or "PASS" or "AUTH" or "FEAT"))
            {
                await SayAsync("530 Please login with USER and PASS.");
                return;
            }

            FtpNode? node;
            string path;
            switch (command)
            {
                case "AUTH" when server.Certificate is not null:
                    await SayAsync("234 Proceed with negotiation.");
                    await EncryptAsync();
                    break;
                case "USER":
                    _from = rest;
                    await SayAsync("331 Please specify the password.");
                    break;
                case "PASS":
                    _in = (_from == User && rest == Password) || (_from == "anonymous" && rest.Contains('@'));
                    await SayAsync(_in ? "230 Login successful." : "530 Login incorrect.");
                    break;
                case "PBSZ":
                case "NOOP":
                case "OPTS" when rest is "UTF8 ON" && server.SaysUtf8:
                case "OPTS" when rest.StartsWith("MLST", StringComparison.Ordinal) && server.KnowsMlsd:
                case "TYPE" when rest is "I" or "A":
                    await SayAsync("200 OK.");
                    break;
                case "PROT":
                    _protected = _encrypted && rest == "P";
                    await SayAsync(_protected ? "200 PROT now Private." : "536 Only over an encrypted connection.");
                    break;
                case "FEAT" when server.KnowsFeat:
                    string[] offers =
                    [
                        .. server.Certificate is null ? Array.Empty<string>() : ["AUTH TLS", "PBSZ", "PROT"],
                        "EPSV", "MDTM", .. server.SetsTimesWith == "MFMT" ? ["MFMT"] : Array.Empty<string>(),
                        .. server.KnowsMlsd ? ["MLST type*;size*;modify*;UNIX.mode;"] : Array.Empty<string>(),
                        "PASV", "REST STREAM", .. server.KnowsSize ? ["SIZE"] : Array.Empty<string>(), "TVFS", .. server.SaysUtf8 ? ["UTF8"] : Array.Empty<string>(),
                    ];
                    await SayAsync("211-Features:\r\n" + string.Concat(offers.Select(o => " " + o + "\r\n")) + "211 End");
                    break;
                case "PWD":
                    await SayAsync($"257 \"{_folder.Replace("\"", "\"\"", StringComparison.Ordinal)}\" is the current directory");
                    break;
                case "CWD":
                    node = server[path = Real(rest)];
                    if (node is { IsDirectory: true }) _folder = path;
                    await SayAsync(node is { IsDirectory: true } ? "250 Directory successfully changed." : "550 Failed to change directory: No such file or directory");
                    break;
                case "PASV" when server.KnowsPasv:
                    int port = Listen();

                    // Not its own address, as a server behind a router has it.
                    await SayAsync($"227 Entering Passive Mode (10,20,30,40,{port >> 8},{port & 255}).");
                    break;
                case "EPSV":
                    await SayAsync($"229 Entering Extended Passive Mode (|||{Listen()}|)");
                    break;
                case "REST" when server.KnowsRest:
                    _at = long.Parse(rest, CultureInfo.InvariantCulture);
                    await SayAsync($"350 Restart position accepted ({_at}).");
                    break;
                case "SIZE" when server.KnowsSize:
                    node = server[Real(rest)];
                    await SayAsync(node is { IsDirectory: false } || (node is not null && server.MeasuresFolders) ? $"213 {node.Content.Length}" : "550 Could not get file size.");
                    break;
                case "MDTM" or "MFMT":
                    await TimeAsync(command, rest);
                    break;
                case "MLST" when server.KnowsMlsd:
                    path = Full(rest);
                    await SayAsync(server[path] is { } told ? $"250-Listing {path}\r\n {FactsOf(told)} {path}\r\n250 End" : "550 No such file or directory");
                    break;
                case "MLSD" when server.KnowsMlsd:
                    await ListAsync(_folder, (name, n) => $"{FactsOf(n)} {name}", all: true);
                    break;
                case "LIST":
                    await ListAsync(rest);
                    break;
                case "RETR":
                    node = server.Reads ? server[Real(rest)] : null;
                    if (node is not { IsDirectory: false }) await SayAsync("550 Failed to open file: No such file or directory");
                    else await SendAsync(node.Content[(int)Math.Min(_at, node.Content.Length)..]);
                    _at = 0;
                    break;
                case "STOR" or "APPE":
                    await StoreAsync(Real(rest), append: command == "APPE");
                    _at = 0;
                    break;
                case "MKD":
                    path = Full(rest);
                    if (server[path] is not null || server[RemotePath.Parent(path)] is null)
                    {
                        await SayAsync("550 Create directory operation failed.");
                        break;
                    }

                    server.Put(path, new FtpNode { IsDirectory = true, Mode = 0b111_101_101 });
                    await SayAsync($"257 \"{path}\" created");
                    break;
                case "RMD":
                    path = Full(rest);
                    await RemoveAsync(path, server.Deletes && server[path] is { IsDirectory: true } && server.Names(path).Length == 0);
                    break;
                case "DELE":
                    path = Full(rest);
                    await RemoveAsync(path, server.Deletes && server[path] is { IsDirectory: false });
                    break;
                case "RNFR":
                    _from = Full(rest);
                    _renaming = server.Renames && server[_from] is not null;
                    await SayAsync(_renaming ? "350 Ready for RNTO." : "550 RNFR command failed.");
                    break;
                case "RNTO":
                    path = Full(rest);
                    _renaming = false;
                    bool may = server.Renames && !server.Forbids(path) && (server.RenamesOver || server[path] is null);
                    if (may) server.Move(_from!, path);
                    await SayAsync(may ? "250 Rename successful." : "550 Rename failed.");
                    break;
                case "SITE" when rest.StartsWith("CHMOD ", StringComparison.Ordinal) && server.KnowsChmod:
                    string[] words = rest.Split(' ', 3);
                    node = server[Real(words[2])];
                    if (node is not null) node.Mode = Convert.ToInt32(words[1], 8);
                    await SayAsync(node is null ? "550 SITE CHMOD command failed." : "200 SITE CHMOD command ok.");
                    break;
                default:
                    await SayAsync("500 Unknown command.");
                    break;
            }
        }

        private async Task RemoveAsync(string path, bool may)
        {
            if (may)
                lock (server._gate) server._nodes.Remove(path);
            await SayAsync(may ? "250 Delete operation successful." : "550 Delete operation failed.");
        }

        private async Task TimeAsync(string command, string rest)
        {
            const string Form = "yyyyMMddHHmmss";
            string[] words = rest.Split(' ', 2);
            if (words.Length == 2 && server.SetsTimesWith == command && DateTime.TryParseExact(words[0], Form, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime time) && server[Real(words[1])] is { } changed)
            {
                changed.ModifiedUtc = time;
                await SayAsync("213 File modification time set.");
                return;
            }

            FtpNode? node = command == "MDTM" ? server[Real(rest)] : null;
            await SayAsync(node is null ? "550 Could not get file modification time." : $"213 {node.ModifiedUtc.ToString(Form, CultureInfo.InvariantCulture)}");
        }

        private static string FactsOf(FtpNode node) =>
            $"type={(node.LeadsTo is not null ? "OS.unix=slink:" + node.LeadsTo : node.IsDirectory ? "dir" : "file")};{(node.IsDirectory ? "" : $"size={node.Content.Length};")}modify={node.ModifiedUtc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)};UNIX.mode=0{Convert.ToString(node.Mode, 8)};";

        private async Task ListAsync(string rest)
        {
            bool all = rest == "-a" && server.KnowsAll;
            string path = rest.Length == 0 || all ? _folder : Real(rest);
            Func<string, FtpNode, string> line = server.Lists ?? ((name, node) => LineOf(name, node, server.Ahead));
            if (server[path] is not { } node) await SayAsync("550 No such file or directory");
            else if (node.IsDirectory) await ListAsync(path, line, all);
            else await SendAsync(server.Charset.GetBytes(line(rest, node) + "\r\n"));
        }

        private async Task ListAsync(string folder, Func<string, FtpNode, string> line, bool all)
        {
            var text = new StringBuilder();
            foreach (string name in server.Names(folder))
            {
                if (!all && name[0] == '.') continue;
                text.Append(line(name, server[RemotePath.Combine(folder, name)]!)).Append("\r\n");
            }

            if (text.Length == 0 && server.NothingToList is { } nothing)
            {
                _passive?.Dispose();
                await SayAsync(nothing);
                return;
            }

            if (all && server.Lists is null && !server.KnowsMlsd) text.Insert(0, LineOf(".", new FtpNode { IsDirectory = true }, server.Ahead) + "\r\n" + LineOf("..", new FtpNode { IsDirectory = true }, server.Ahead) + "\r\n");
            await SendAsync(server.Charset.GetBytes(text.ToString()));
        }

        // As ls has it: the time of day for what is younger than half a year, and the year for what is older.
        private static string LineOf(string name, FtpNode node, TimeSpan ahead)
        {
            char kind = node.LeadsTo is not null ? 'l' : node.IsDirectory ? 'd' : '-';
            string mode = string.Concat(Enumerable.Range(0, 9).Select(i => (node.Mode & (0b100_000_000 >> i)) != 0 ? "rwx"[i % 3] : '-'));
            DateTime time = node.ModifiedUtc + ahead;
            string when = time.ToString(DateTime.UtcNow - node.ModifiedUtc < TimeSpan.FromDays(180) ? "MMM dd HH:mm" : "MMM dd  yyyy", CultureInfo.InvariantCulture);
            return $"{kind}{mode}    1 1000     1000     {node.Content.Length,8} {when} {name}{(node.LeadsTo is null ? "" : " -> " + node.LeadsTo)}";
        }

        private int Listen()
        {
            _passive?.Dispose();
            _passive = new TcpListener(((IPEndPoint)client.Client.LocalEndPoint!).Address, 0);
            _passive.Start();
            return ((IPEndPoint)_passive.LocalEndpoint).Port;
        }

        /// <summary>The connection for a file, encrypted if it was agreed to. Null if this server does not take it, which it has said then.</summary>
        private async Task<(TcpClient Client, Stream Stream, Func<Task>? SayGoodbye)?> OpenAsync()
        {
            if (_passive is not { } passive)
            {
                await SayAsync("425 Use PASV or EPSV first.");
                return null;
            }

            TcpClient data = await passive.AcceptTcpClientAsync(server._stop.Token);
            passive.Dispose();
            _passive = null;
            if (!_protected)
            {
                await SayAsync("150 Opening data connection.");
                return (data, data.GetStream(), null);
            }

            if (!server.EncryptsBeforeItSaysSo) await SayAsync("150 Opening data connection.");
            (Stream stream, Func<Task> sayGoodbye, FtpHandshake shake) = await EncryptAsync(data.GetStream());
            if (server.Takes?.Invoke(shake with { Login = _number }) == false)
            {
                data.Dispose();
                await SayAsync(server.NotTaken);
                return null;
            }

            if (server.EncryptsBeforeItSaysSo) await SayAsync("150 Opening data connection.");
            return (data, stream, sayGoodbye);
        }

        private async Task<(Stream Stream, Func<Task> SayGoodbye, FtpHandshake Shake)> EncryptAsync(Stream stream)
        {
            if (server.KeepsSessions)
            {
                (TlsServerProtocol protocol, FtpHandshake shake) = await server._sessions.AcceptAsync(stream);

                // It hangs up as well.
                return (protocol.Stream, () => Task.Run(protocol.Close), shake);
            }

            var watched = new WatchedStream(stream);
            var secure = new SslStream(watched);
            string name = string.Empty;
            await secure.AuthenticateAsServerAsync(
                (_, hello, _, _) =>
                {
                    name = hello.ServerName;
                    return ValueTask.FromResult(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = (server.OtherCertificate is null ? server._identity : server._otherIdentity).Value,
                        EnabledSslProtocols = server.Speaks,
                    });
                },
                null,
                server._stop.Token);
            return (secure, secure.ShutdownAsync, new FtpHandshake(name, watched.IsResumed(), secure.SslProtocol));
        }

        private bool Breaks(long passed, out FtpAccident what)
        {
            what = default;
            lock (server._gate)
            {
                if (server.Accident is not { } accident || passed < accident.After) return false;
                what = accident.What;
                server.Accident = null;
                return true;
            }
        }

        private async Task SendAsync(byte[] bytes)
        {
            if (await OpenAsync() is not var (data, stream, sayGoodbye)) return;
            using (data)
            {
                for (int at = 0; at < bytes.Length; at += 8192)
                {
                    if (Breaks(at, out FtpAccident what))
                    {
                        await HappenAsync(data, what);
                        return;
                    }

                    try
                    {
                        await stream.WriteAsync(bytes.AsMemory(at, Math.Min(8192, bytes.Length - at)), server._stop.Token);
                    }
                    catch (IOException)
                    {
                        await SayAsync("426 Failure writing network stream.");
                        return;
                    }
                }

                if (sayGoodbye is not null) await sayGoodbye();
                if (!server.ClosesAtOnce && !server.KeepsSessions) await SeeOffAsync(data, told: sayGoodbye is not null);
            }

            await SayAsync("226 Transfer complete.");
        }

        // Whoever was told by the encryption that this was all is not told in the other way as well, and hangs up all the same.
        private async Task SeeOffAsync(TcpClient data, bool told)
        {
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(server._stop.Token);
            patience.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                if (!told) data.Client.Shutdown(SocketShutdown.Send);
                while (await data.Client.ReceiveAsync(new byte[1024], patience.Token) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !server._stop.IsCancellationRequested))
            {
                // It is gone already, or waits for the same thing. The first is all right, and the second is worth knowing.
                if (ex is OperationCanceledException) server.LeftWaiting = true;
            }
        }

        private async Task HappenAsync(TcpClient data, FtpAccident what)
        {
            data.Client.LingerState = new LingerOption(true, 0);
            data.Dispose();
            if (what == FtpAccident.LosesEverything) client.Dispose();
            else await SayAsync(what == FtpAccident.IsFull ? "552 Exceeded storage allocation." : "426 Connection closed; transfer aborted.");
        }

        private async Task StoreAsync(string path, bool append)
        {
            FtpNode? before = server[path];
            if (server.Forbids(path) || before is { IsDirectory: true } || server[RemotePath.Parent(path)] is null || (append ? !server.Appends : before is not null && !server.Overwrites))
            {
                await SayAsync("553 Could not create file.");
                return;
            }

            FtpNode node = before ?? server.Put(path, new FtpNode());
            if (!append) node.Content = node.Content[..(int)Math.Min(_at, node.Content.Length)];
            if (await OpenAsync() is not var (data, stream, _)) return;

            using (data)
            {
                byte[] buffer = new byte[8192];
                long passed = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, server._stop.Token)) > 0)
                {
                    node.Content = [.. node.Content, .. buffer.AsSpan(0, read)];
                    passed += read;
                    if (!Breaks(passed, out FtpAccident what)) continue;

                    await HappenAsync(data, what);
                    return;
                }
            }

            node.ModifiedUtc = DateTime.UtcNow;
            await SayAsync("226 Transfer complete.");
        }
    }

    private void Move(string from, string to)
    {
        lock (_gate)
        {
            foreach (string path in _nodes.Keys.Where(k => k == from || k.StartsWith(from + "/", StringComparison.Ordinal)).ToList())
            {
                FtpNode node = _nodes[path];
                _nodes.Remove(path);
                _nodes[to + path[from.Length..]] = node;
            }
        }
    }

    /// <summary>Looks at what the server says while the encryption is set up, which nothing else tells about: whether the two know each other from before.</summary>
    internal sealed class WatchedStream(Stream inner) : Stream
    {
        private const byte Handshake = 22, ServerHello = 2, Certificate = 11;
        private const int PreSharedKey = 41;

        private readonly MemoryStream _said = new();

        /// <summary>In TLS 1.3 the first message says so. Before that, a server that has shown its certificate already does not show it again.</summary>
        public bool IsResumed()
        {
            bool certificate = false, shared = false;
            ReadOnlySpan<byte> records = _said.GetBuffer().AsSpan(0, (int)_said.Length);
            while (records.Length >= 5 && records[0] == Handshake)
            {
                int length = BinaryPrimitives.ReadUInt16BigEndian(records[3..]);
                if (records.Length < 5 + length) break;
                ReadOnlySpan<byte> messages = records.Slice(5, length);
                records = records[(5 + length)..];
                while (messages.Length >= 4)
                {
                    int size = (messages[1] << 16) | (messages[2] << 8) | messages[3];
                    if (messages.Length < 4 + size) break;
                    if (messages[0] == Certificate) certificate = true;
                    if (messages[0] == ServerHello) shared = Offers(messages.Slice(4, size), PreSharedKey);
                    messages = messages[(4 + size)..];
                }

                // The rest is encrypted in TLS 1.3, and looks like nothing.
                if (shared) return true;
            }

            return !certificate && !IsNewer;
        }

        private bool IsNewer { get; set; }

        private bool Offers(ReadOnlySpan<byte> hello, int wanted)
        {
            // Version, 32 random bytes, the session, the cipher and the compression come before what is offered besides.
            int at = 34 + 1 + hello[34] + 3;
            if (at + 2 > hello.Length) return false;
            ReadOnlySpan<byte> rest = hello.Slice(at + 2, BinaryPrimitives.ReadUInt16BigEndian(hello[at..]));
            bool found = false;
            while (rest.Length >= 4)
            {
                int kind = BinaryPrimitives.ReadUInt16BigEndian(rest), size = BinaryPrimitives.ReadUInt16BigEndian(rest[2..]);
                if (kind == 43) IsNewer = true;
                if (kind == wanted) found = true;
                rest = rest[(4 + size)..];
            }

            return found;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_said.Length < 65536) _said.Write(buffer.Span);
            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}

/// <summary>What can happen while a file is on its way.</summary>
internal enum FtpAccident
{
    /// <summary>The connection for the file breaks, and the login stays.</summary>
    LosesTheFile,

    /// <summary>Both are gone at once, as when the network is.</summary>
    LosesEverything,

    /// <summary>The server has no room for more.</summary>
    IsFull,
}
