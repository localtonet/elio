using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Elio.Core;
using Elio.Terminal;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>A proxy that makes the connection to the first server of a path on this computer's behalf.</summary>
/// <param name="Command">For a proxy command: the command line, before its tokens are filled in.</param>
public sealed record SshProxy(ProxyKind Kind, string Host, int Port, string? User = null, string? Password = null, string? Command = null)
{
    // As for SshEndpoint below: the password must never be what gets printed.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Kind = ").Append(Kind).Append(", Host = ").Append(Host).Append(", Port = ").Append(Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return true;
    }
}

/// <summary>The proxy did not make the connection: it refused, wanted another login, or did not answer.</summary>
public sealed class ProxyFailedException(string message, Exception inner) : IOException(message, inner);

/// <summary>One server along the way, with what is needed to log in to it.</summary>
/// <param name="PrivateKeyText">A private key as the text of a key file, for a key that is kept in the vault and not in a file.</param>
/// <param name="Proxy">The proxy to reach this server through. Only looked at on the first server of a path: the others are reached through the one before them.</param>
/// <param name="KeepAlive">How often a quiet connection sends a keep-alive. Null uses the usual interval.</param>
/// <param name="OneTimeKey">The key this login's one-time codes are worked out from, as the vault keeps it. Null when none is saved for it.</param>
/// <param name="Asker">Who is asked for a one-time code that no key is saved for. Null where there is nobody to ask, and a login in which the server wants such a code is then refused.</param>
/// <param name="UseKerberos">Whether to try the Kerberos ticket this computer has, before anything else.</param>
public sealed record SshEndpoint(string Host, int Port, string User, string? Password = null, string? PrivateKeyPath = null, string? KeyPassphrase = null, bool UseAgent = false, string? PrivateKeyText = null, SshProxy? Proxy = null, TimeSpan? KeepAlive = null, string? OneTimeKey = null, LoginAsker? Asker = null, bool UseKerberos = false)
{
    // What a record prints by default is every member, and this one travels on exceptions, which end up in logs
    // and messages. So only what says which server it is gets printed, and never the password, the passphrase
    // or the key for one-time codes.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Host = ").Append(Host).Append(", Port = ").Append(Port.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(", User = ").Append(User);
        return true;
    }

    /// <summary>
    /// True where the address is not a name the user chose and the policy holds the server to one key it was given
    /// beforehand, as on the private port a Localtonet link is reached through. No certificate authority is asked
    /// about such a server: a certificate vouches for a name, and here there is no name of the user's to vouch for,
    /// so only the key that was given may open the connection.
    /// </summary>
    public bool KeyIsPinned { get; init; }
}

/// <summary>The public key a server showed, by the name of its type and by its fingerprint as OpenSSH prints it.</summary>
public sealed record HostKeyInfo(string Algorithm, string Fingerprint)
{
    /// <summary>
    /// Why a certificate the server showed with this key did not make it trusted, in words for the user. Null where
    /// it showed none, and where the user trusts no certificate authority at all. The key is then judged like that of
    /// any server without a certificate, and this only explains why it came to that.
    /// </summary>
    public string? CertificateNote { get; init; }
}

/// <summary>
/// Decides whether to go on with this server key. Asked before anything secret is sent, unless the server showed a
/// certificate that an authority the user trusts stands behind: then it is not asked at all (see <see cref="HostKeyGate"/>).
/// </summary>
public delegate bool HostKeyPolicy(SshEndpoint endpoint, HostKeyInfo key);

/// <summary>The server's key was not accepted, so the connection stopped before any credentials were sent.</summary>
public sealed class HostKeyRejectedException(SshEndpoint endpoint, HostKeyInfo key) : Exception(L.T("The server's key was not accepted."))
{
    public SshEndpoint Endpoint { get; } = endpoint;
    public HostKeyInfo Key { get; } = key;

    /// <summary>
    /// What to tell whoever cannot ask the user about the key, such as a command run on many servers or for an AI
    /// tool. Where the server showed a certificate that did not count, it says why.
    /// </summary>
    public string NotKnownMessage =>
        Key.CertificateNote is { Length: > 0 } note ? L.T("The host key is not known. Connect once first.") + " " + note : L.T("The host key is not known. Connect once first.");
}

/// <summary>The server refused the login. The message says which methods it would have taken.</summary>
/// <param name="codeSent">Whether a one-time code was among what the server was given.</param>
/// <param name="kerberosProblem">Why the login with Kerberos came to nothing, for the user. Null where none was wanted, or where it was accepted.</param>
public sealed class LoginRefusedException(SshEndpoint endpoint, string message, bool codeSent = false, string? kerberosProblem = null) : Exception(message)
{
    public SshEndpoint Endpoint { get; } = endpoint;

    /// <summary>
    /// Whether the server was given a one-time code. A refusal then does not say whether it was the code or the
    /// password the server did not take, so neither is known to be wrong.
    /// </summary>
    public bool CodeSent { get; } = codeSent;

    /// <summary>
    /// Why the login with Kerberos came to nothing, for the user. The message says it as well. It is here by itself for
    /// whoever goes on to ask for a password, since the user expected not to need one.
    /// </summary>
    public string? KerberosProblem { get; } = kerberosProblem;
}

/// <summary>The private key is encrypted and needs its passphrase, or the one given was wrong.</summary>
public sealed class KeyPassphraseNeededException(SshEndpoint endpoint, string message) : Exception(message)
{
    public SshEndpoint Endpoint { get; } = endpoint;
}

/// <summary>A live connection to the last server in a path, through any jump hosts before it.</summary>
internal sealed class SshChain : IDisposable
{
    // An idle shell sends nothing, so without this a server that went away would go unnoticed.
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(20);

    private readonly List<BaseClient> _clients = [];

    // A proxy command that carries the first connection, ended with the chain.
    private ProxyCommandBridge? _bridge;

    private string _path = string.Empty;

    /// <summary>Whether a path is the one this connection was made along.</summary>
    public bool IsAlong(IReadOnlyList<SshEndpoint> path) => _path == SshConnectionPool.KeyOf(path);

    public SshClient Last => (SshClient)_clients[^1];

    /// <summary>The last server's file client, when the chain was opened for files.</summary>
    public SftpClient Files => (SftpClient)_clients[^1];

    public static Task<SshChain> OpenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation) =>
        OpenAsync(path, policy, info => new SshClient(info), cancellation);

    public static Task<SshChain> OpenForFilesAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation) =>
        OpenAsync(path, policy, info => new SftpClient(info), cancellation);

    /// <param name="timeout">How long each step of connecting may take. Null for SSH.NET's usual half minute; tests give less.</param>
    internal static Task<SshChain> OpenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, TimeSpan? timeout, CancellationToken cancellation) =>
        OpenAsync(path, policy, info => new SshClient(info), cancellation, timeout);

    private static async Task<SshChain> OpenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, Func<ConnectionInfo, BaseClient> createLast, CancellationToken cancellation, TimeSpan? timeout = null)
    {
        var chain = new SshChain { _path = SshConnectionPool.KeyOf(path) };
        try
        {
            string host = path[0].Host;
            int port = path[0].Port;

            for (int i = 0; i < path.Count; i++)
            {
                bool last = i + 1 == path.Count;

                // Only the first server is reached from this computer, so it is the only one a proxy can stand in front of.
                SshProxy? proxy = i == 0 ? path[0].Proxy : null;

                // A proxy command is reached on a port of this computer's own, and SSH.NET is told nothing of a proxy.
                if (proxy is { Kind: ProxyKind.Command, Command: { Length: > 0 } command })
                {
                    chain._bridge = await ProxyCommand.StartAsync(command, host, port, path[i].User, cancellation).ConfigureAwait(false);
                    (host, port, proxy) = ("127.0.0.1", chain._bridge.Port, null);
                }

                // What this server asks while logging in is answered by this, for this one attempt. When the attempt
                // is over, however it ends, whoever is still being asked on its behalf is let go.
                using var answers = new LoginAnswers(path[i], cancellation);

                ConnectionInfo info = InfoFor(host, port, path[i], proxy, answers);
                if (timeout is TimeSpan limit) info.Timeout = limit;
                try
                {
                    await chain.ConnectHopAsync(path[i], last ? createLast(info) : new SshClient(info), policy, proxy, answers, cancellation).ConfigureAwait(false);
                }
                catch (Exception ex) when (i == 0 && chain._bridge is { } bridge && ex is SshConnectionException or SshOperationTimeoutException or SocketException)
                {
                    // What the command said on its way out explains more than the connection that went nowhere.
                    string said = bridge.ErrorOutput;
                    throw new ProxyFailedException(said.Length > 0 ? L.T("The command to connect through ended: {0}", said) : L.T("The command to connect through did not make the connection."), ex);
                }
                if (last) break;

                // The next server is reached through a private local port on this one, and proves who it is as usual.
                SshEndpoint next = path[i + 1];
                var tunnel = new ForwardedPortLocal("127.0.0.1", next.Host, (uint)next.Port);
                chain.Last.AddForwardedPort(tunnel);
                tunnel.Start();
                (host, port) = ("127.0.0.1", (int)tunnel.BoundPort);
            }

            return chain;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    // SSH.NET speaks SOCKS5 and HTTP CONNECT itself, so the proxy is only described to it here. It sends the server's
    // name to the proxy as it is, without looking it up first: the proxy may know names this computer does not.
    private static ConnectionInfo InfoFor(string host, int port, SshEndpoint endpoint, SshProxy? proxy, LoginAnswers answers)
    {
        AuthenticationMethod[] methods = AuthenticationMethods(endpoint, answers);
        if (proxy is null || proxy.Kind == ProxyKind.None) return new ConnectionInfo(host, port, endpoint.User, methods);

        // Empty and not null where there is no login: a SOCKS proxy that asks for one anyway is then told so by
        // a login that fails, where a null would end in an error that says nothing.
        return new ConnectionInfo(
            host,
            port,
            endpoint.User,
            proxy.Kind == ProxyKind.Http ? ProxyTypes.Http : ProxyTypes.Socks5,
            proxy.Host,
            proxy.Port,
            proxy.User ?? string.Empty,
            proxy.Password ?? string.Empty,
            methods);
    }

    private async Task ConnectHopAsync(SshEndpoint endpoint, BaseClient client, HostKeyPolicy policy, SshProxy? proxy, LoginAnswers answers, CancellationToken cancellation)
    {
        client.KeepAliveInterval = endpoint.KeepAlive ?? KeepAlive;
        _clients.Add(client);

        // Every connection of Elio's is made here, so this is where the server's key is decided on for all of them:
        // first by a certificate and the authorities the user trusts, and failing that by the caller's policy.
        var gate = new HostKeyGate(endpoint, policy);
        bool reachedServer = false;
        bool loggedIn = false;
        client.HostKeyReceived += (_, e) =>
        {
            reachedServer = true;

            // A login that was given up ends here, before anything secret is sent for it. A connection that is up does
            // not: keys are exchanged again every so often, and by then it says nothing any more that whoever waited
            // for the login has stopped waiting.
            e.CanTrust = (loggedIn || !cancellation.IsCancellationRequested) && gate.Accepts(e);
        };

        // Not ConnectAsync: the socket it sets up is several times slower once there is any latency
        // (measured at 20 ms: 10 MB/s, against 57 MB/s for the same transfer after Connect).
        Task connecting = Task.Run(client.Connect, CancellationToken.None);
        _ = connecting.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        try
        {
            await connecting.WaitAsync(cancellation).ConfigureAwait(false);
            loggedIn = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Connect cannot be told to stop, and goes on by itself. A client that was disposed of by then would keep
            // the connection it still gets: logged in, kept alive, and with nobody left to close it. So this one is
            // taken out of the chain, which is disposed of now, and closed once Connect is through.
            _clients.Remove(client);
            _ = connecting.ContinueWith(_ => Close(client), TaskScheduler.Default);
            throw;
        }
        catch (SshConnectionException) when (gate.Rejected is HostKeyInfo rejected)
        {
            throw new HostKeyRejectedException(endpoint, rejected);
        }
        catch (SshConnectionException ex) when (answers.Asking)
        {
            // The server stopped waiting for an answer that nobody typed. The transfer queue takes up a connection
            // that dropped by itself, and would put the question on screen again and again with nobody there, and
            // leave the server with a login broken off each time. So this ends as a question that was closed does.
            throw new OperationCanceledException(ErrorText.Of(ex), ex);
        }
        catch (SshConnectionException ex) when (answers.CodeSent)
        {
            // A server may also refuse a login by hanging up, as OpenSSH does once it has counted enough wrong
            // answers. So a connection that ends right after a one-time code went out counts as refused, even
            // though the network may be to blame now and then: a dropped connection is tried again by itself for
            // as long as it takes, and a wrong key would then have the server lock the account.
            throw Refused(endpoint, answers, ex);
        }
        catch (SshAuthenticationException ex)
        {
            throw Refused(endpoint, answers, ex);
        }
        catch (ProxyException ex) when (proxy is not null)
        {
            throw new ProxyFailedException(L.T("The proxy {0} did not make the connection: {1}", $"{proxy.Host}:{proxy.Port}", ErrorText.Of(ex)), ex);
        }
        catch (SshOperationTimeoutException ex) when (proxy is not null && !reachedServer)
        {
            // Nothing of the server was seen yet, so the wait was for the proxy or for what lies behind it.
            throw new ProxyFailedException(L.T("No answer came through the proxy {0} in time.", $"{proxy.Host}:{proxy.Port}"), ex);
        }
        finally
        {
            // However it ended: refused, cut off, or without another word from the server.
            if (!loggedIn && answers.CodeSent) endpoint.Asker?.CodeFailed?.Invoke();
        }
    }

    /// <summary>
    /// A login the server refused, in words for the user. A server does not say what it did not like, so what is known
    /// on this side is told instead: where a one-time code was part of the login, to look at that as well, and where
    /// Kerberos was to be used, what became of it.
    /// </summary>
    private static LoginRefusedException Refused(SshEndpoint endpoint, LoginAnswers answers, Exception ex)
    {
        string? kerberos = answers.Kerberos?.Problem;

        // With the ticket as the only thing to log in with, the usual advice to check the password or the key is no help.
        bool ticketOnly = kerberos is not null && endpoint is { Password: null, PrivateKeyPath: null, PrivateKeyText: null, UseAgent: false };
        string? refusal = answers.Refusal ?? (ticketOnly ? null : ErrorText.Of(ex));
        return new LoginRefusedException(endpoint, string.Join(' ', new[] { refusal, kerberos }.OfType<string>()), answers.CodeSent, kerberos);
    }

    /// <summary>
    /// The ways of logging in that a server is offered, in the order they are tried. Not private, so that the
    /// tests can hold the order to what it was for every login without a key for one-time codes.
    /// </summary>
    internal static AuthenticationMethod[] AuthenticationMethods(SshEndpoint endpoint, LoginAnswers answers)
    {
        var methods = new List<AuthenticationMethod>();

        // The ticket comes first, as it does in OpenSSH: it is what a server in a domain expects, and where there is
        // none this ends here, without a word to the server that it could count as a failed login.
        if (answers.Kerberos is { } kerberos) methods.Add(kerberos.Method);

        var keys = new List<IPrivateKeySource>();
        if (endpoint.UseAgent) keys.AddRange(SshAgent.KeySources());
        if (endpoint.PrivateKeyText is not null || endpoint.PrivateKeyPath is not null) keys.Add(LoadKey(endpoint));
        if (keys.Count > 0) methods.Add(new PrivateKeyAuthenticationMethod(endpoint.User, [.. keys]));

        PasswordAuthenticationMethod? password = endpoint.Password is null ? null : new PasswordAuthenticationMethod(endpoint.User, Encoding.UTF8.GetBytes(endpoint.Password));

        // The server's questions are taken where there is something to answer them with: a password, as before;
        // a key for one-time codes; or someone to ask for a code once a private key or a Kerberos ticket has been
        // accepted, which is how a server asks that wants both. With nothing at all to log in with they are left
        // alone, so that a login without a password still ends the way it did and the user is asked for the
        // password first.
        KeyboardInteractiveAuthenticationMethod? interactive = null;
        if (password is not null || answers.HasKey || (endpoint.Asker is not null && (keys.Count > 0 || answers.Kerberos is not null)))
        {
            interactive = new KeyboardInteractiveAuthenticationMethod(endpoint.User);
            interactive.AuthenticationPrompt += answers.Answer;
        }

        // Without a key for one-time codes the order is what it always was: the plain password first, then the
        // questions. A server that a key is saved for is known to ask for a code, and such a server turns the
        // plain password down, having no way to ask for the code with it, and counts that as a failed login
        // each time. So there the questions come first, and the plain password is only what is left to try.
        if (answers.HasKey)
        {
            if (interactive is not null) methods.Add(interactive);
            if (password is not null) methods.Add(password);
        }
        else
        {
            if (password is not null) methods.Add(password);
            if (interactive is not null) methods.Add(interactive);
        }

        // ConnectionInfo needs at least one, and "none" lets the server say what it wants.
        if (methods.Count == 0) methods.Add(new NoneAuthenticationMethod(endpoint.User));
        return [.. methods];
    }

    private static IPrivateKeySource LoadKey(SshEndpoint endpoint)
    {
        string? passphrase = endpoint.KeyPassphrase;

        try
        {
            // A key from the keychain is text out of the vault. It comes first: an identity stands in for the
            // server's own key file.
            if (endpoint.PrivateKeyText is string text) return SshKeys.Load(text, passphrase);

            string path = endpoint.PrivateKeyPath!;
            string certificate = path + "-cert.pub";
            if (File.Exists(certificate)) return new PrivateKeyFile(path, passphrase, certificate);
            return passphrase is null ? new PrivateKeyFile(path) : new PrivateKeyFile(path, passphrase);
        }
        catch (SecurityKeyFileException ex)
        {
            // The file only points at a credential on a security key. The device does the signing.
            return SecurityKeys.Source(ex.File);
        }
        catch (SshPassPhraseNullOrEmptyException ex)
        {
            throw new KeyPassphraseNeededException(endpoint, ex.Message);
        }
        catch (SshException ex) when (passphrase is not null)
        {
            throw new KeyPassphraseNeededException(endpoint, ex.Message);
        }
    }

    private static void Close(BaseClient client)
    {
        try
        {
            client.Dispose();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException or SshException)
        {
            // The connection was already gone.
        }
    }

    public void Dispose()
    {
        for (int i = _clients.Count - 1; i >= 0; i--) Close(_clients[i]);
        _bridge?.Dispose();
    }
}

/// <summary>A shell on a server over SSH, with any port forwards that go with it.</summary>
public sealed class SshTransport : ISshTerminal
{
    private const int ShellBufferSize = 64 * 1024;

    private readonly SshChain _chain;

    // What closing this terminal lets go of: the whole connection, or its hold on a shared one.
    private readonly IDisposable _release;
    private readonly ShellStream _shell;
    private readonly Lazy<ShellConnection> _files;
    private readonly List<string> _forwardProblems = [];
    private readonly bool _windows;
    private int _openForwards;
    private volatile bool _lost;

    private SshTransport(SshChain chain, IDisposable release, ShellStream shell)
    {
        (_chain, _release, _shell) = (chain, release, shell);
        _windows = RunsWindows(chain.Last);
        _files = new Lazy<ShellConnection>(() => ShellConnection.Over(chain));
        chain.Last.ErrorOccurred += OnConnectionError;
        shell.ErrorOccurred += OnConnectionError;
    }

    /// <inheritdoc />
    public bool ConnectionLost => _lost || !_chain.Last.IsConnected;

    /// <summary>OpenSSH for Windows gives its shells the same console as a local one has, and what that writes is what arrives here.</summary>
    public bool KeepsScreen => _windows;

    /// <summary>OpenSSH for Windows runs its shell through ConPTY, which drops Kitty keyboard escape codes on input.</summary>
    public bool PlainKeyboard => _windows;

    /// <summary>Whether the server says that it is OpenSSH for Windows.</summary>
    internal static bool RunsWindows(BaseClient client) => client.ConnectionInfo.ServerVersion?.Contains("for_Windows", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Which system the server runs, asked over the connection already open. Opening the channel waits for the server on
    /// the thread that calls this, so it is not for the UI thread.
    /// </summary>
    public async Task<ServerSystem> ReadSystemAsync(CancellationToken cancellation) =>
        _windows ? ServerSystem.Windows : ServerSystems.Read(await AnswerOfAsync(ServerSystems.Command, 64 * 1024, cancellation).ConfigureAwait(false));

    private void OnConnectionError(object? sender, ExceptionEventArgs e)
    {
        _lost = true;

        // A connection that dies without saying goodbye leaves the shell's reader waiting forever. Closing the shell
        // wakes it, but not from here: this runs on the thread that delivers the replies closing would wait for.
        _ = Task.Run(_shell.Dispose);
    }

    /// <inheritdoc />
    public string Description
    {
        get
        {
            ConnectionInfo info = _chain.Last.ConnectionInfo;
            string forwards = _openForwards == 0 ? string.Empty : "  ·  " + L.T("{0} port forwards", _openForwards);
            return $"{info.CurrentClientEncryption}  ·  {info.CurrentKeyExchangeAlgorithm}{forwards}";
        }
    }

    /// <summary>
    /// The server's files, worked on by commands beside the shell, as the user who is logged in here and without another
    /// login. It ends with this terminal. Nothing is run before it is used.
    /// </summary>
    public ShellConnection Files => _files.Value;

    IShellFiles ISshTerminal.Files => Files;

    /// <summary>Forwards that could not be set up, for example because the port is taken.</summary>
    public IReadOnlyList<string> ForwardProblems => _forwardProblems;

    /// <summary>Opens a shell at the end of a path whose earlier servers are jump hosts.</summary>
    public static Task<SshTransport> ConnectAsync(IReadOnlyList<SshEndpoint> path, int columns, int rows, HostKeyPolicy policy, IReadOnlyList<PortForward>? forwards, CancellationToken cancellation) =>
        ConnectAsync(path, columns, rows, policy, forwards, null, cancellation);

    /// <summary>Opens a shell at the end of a path whose earlier servers are jump hosts.</summary>
    public static async Task<SshTransport> ConnectAsync(IReadOnlyList<SshEndpoint> path, int columns, int rows, HostKeyPolicy policy, IReadOnlyList<PortForward>? forwards, SshShellOptions? options, CancellationToken cancellation)
    {
        // X11 forwarding checks a cookie of each terminal's own, which one shared connection cannot hold for several.
        bool share = options is { ShareConnection: true, ForwardX11: false };
        SshConnectionPool.Lease? lease = share ? await SshConnectionPool.AcquireAsync(path, policy, cancellation).ConfigureAwait(false) : null;
        SshChain chain = lease?.Chain ?? await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false);
        IDisposable release = lease ?? (IDisposable)chain;
        try
        {
            SshClient client = chain.Last;
            var requests = new ShellRequests { AgentForwarding = options?.ForwardAgent == true };
            foreach ((string name, string value) in options?.Environment ?? new Dictionary<string, string>()) requests.Environment[name] = value;

            // The agent is only ever reached through channels the server opens after this session asked for them.
            if (requests.AgentForwarding) client.AcceptChannels(ShellRequests.AgentChannel, AgentRelay.Serve);

            if (options?.ForwardX11 == true && X11Display.Find() is X11Display display)
            {
                string cookie = X11Relay.NewCookie();
                requests.X11Cookie = cookie;
                requests.X11Screen = (uint)display.Screen;
                client.AcceptChannels(ShellRequests.X11Channel, channel => X11Relay.Serve(channel, display, cookie));
            }

            // The name may be one a server file brought along, so it goes through the one rule for such names first.
            var transport = new SshTransport(chain, release, client.CreateShellStream(TerminalTypes.For(options?.TerminalType), (uint)columns, (uint)rows, 0, 0, ShellBufferSize, requests));
            if (requests.AgentForwarding && !requests.AgentForwardingAccepted) transport._forwardProblems.Add(L.T("The server refused to forward the SSH agent."));
            if (requests.X11Cookie is not null && !requests.X11Accepted) transport._forwardProblems.Add(L.T("The server refused to forward X11."));
            // On a shared connection the forwards belong to the connection, set up by the terminal that opened it.
            if (lease is { Opened: false } && forwards is { Count: > 0 }) transport._forwardProblems.Add(L.T("The port forwards are kept by the first terminal of this shared connection."));
            else foreach (PortForward forward in forwards ?? []) transport.StartForward(forward);
            return transport;
        }
        catch
        {
            // Only this terminal's hold goes: other terminals may be using a shared connection.
            release.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The names of the commands on the server's path, one to a line, read over the connection already open. Empty if
    /// the server did not answer in time or does not let commands be run.
    /// </summary>
    public async Task<string> ReadCommandNamesAsync(CancellationToken cancellation)
    {
        try
        {
            using SshCommand read = _chain.Last.CreateCommand(Elio.Terminal.CommandIndex.ListCommand);
            read.CommandTimeout = TimeSpan.FromSeconds(15);
            await read.ExecuteAsync(cancellation).ConfigureAwait(false);
            return read.ExitStatus == 0 ? read.Result : string.Empty;
        }
        catch (Exception ex) when (ex is SshException or SocketException or TimeoutException or IOException or InvalidOperationException or OperationCanceledException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// The last commands the user's shell on the server remembers, oldest first. Read over the connection already
    /// open, without a second login. Empty if the server keeps none where they are usually kept.
    /// </summary>
    public async Task<string[]> ReadShellHistoryAsync(int lines, CancellationToken cancellation)
    {
        try
        {
            using SshCommand read = _chain.Last.CreateCommand($"cat ~/.bash_history ~/.zsh_history 2>/dev/null | tail -n {lines}");
            read.CommandTimeout = TimeSpan.FromSeconds(10);
            await read.ExecuteAsync(cancellation).ConfigureAwait(false);
            return read.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (Exception ex) when (ex is SshException or SocketException or TimeoutException or IOException or InvalidOperationException or OperationCanceledException)
        {
            return [];
        }
    }

    // How long a server gets to say how it is doing. One that is too busy to answer in this time is not helped by
    // being kept waiting on.
    private static readonly TimeSpan StatusPatience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How the server is doing, asked with <see cref="ServerStatus.Command"/> over the connection already open: a
    /// second channel beside the shell's, without another login. Null if the server did not answer in time, does not
    /// let commands be run, or printed nothing that can be read, as a Windows server does.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The command goes to the last server of the path, the one the shell is on. A jump host on the way is never asked.
    /// </para>
    /// <para>
    /// Opening the channel waits for the server on the thread that calls this, so it is not for the UI thread.
    /// </para>
    /// </remarks>
    public async Task<ServerStatus?> ReadStatusAsync(CancellationToken cancellation) =>
        ServerStatus.Parse(await AnswerOfAsync(ServerStatus.Command, ServerStatus.LongestAnswer, cancellation).ConfigureAwait(false));

    /// <summary>
    /// Whether this terminal is where a path leads now. The saved server may have been changed since it was opened, and what
    /// is meant for the server as it is saved must not go to the one it was.
    /// </summary>
    public bool IsAlong(IReadOnlyList<SshEndpoint> path) => _chain.IsAlong(path);

    /// <summary>Runs a command beside the shell, on a channel of its own. The shell in the terminal knows nothing of it.</summary>
    /// <param name="most">How much of what it prints is kept, in bytes, of its output and of its errors each.</param>
    /// <returns>Null if the server did not let it be started. Nothing of it has run then, so it can be run in another way.</returns>
    public Task<CommandResult?> RunCommandAsync(string command, int most, CancellationToken cancellation) =>
        SshCommandRunner.RunOnAsync(_chain.Last, command, most, cancellation);

    /// <summary>
    /// What a command of Elio's own printed, run beside the shell on a channel of its own. Null if it could not be
    /// run, did not end in time, or printed more than <paramref name="longest"/> bytes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What comes back is whatever the server chooses to send, and it may send without end. A command keeps
    /// everything it is sent until someone reads it, so both of its streams are emptied as they fill and nothing
    /// past the limit is kept. A server that sends more than the limit on either stream has the channel closed on
    /// it there and then, which stops it, and nothing of what it sent is used. What comes on the error stream is
    /// not looked at: a shell that complains while starting up may still answer.
    /// </para>
    /// <para>
    /// The command is only ever a constant. It is handed in so that a test can run one that misbehaves.
    /// </para>
    /// </remarks>
    internal async Task<string?> AnswerOfAsync(string command, int longest, CancellationToken cancellation)
    {
        try
        {
            using SshCommand run = _chain.Last.CreateCommand(command);
            run.CommandTimeout = StatusPatience;
            Stream output = run.OutputStream;
            Stream errors = run.ExtendedOutputStream;
            Task ended = run.ExecuteAsync(cancellation);

            var tooMuch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<byte[]> answer = Task.Run(() => Drain(output, longest, keep: true, () => tooMuch.TrySetResult()));
            _ = Task.Run(() => Drain(errors, longest, keep: false, () => tooMuch.TrySetResult()));

            if (await Task.WhenAny(ended, tooMuch.Task).ConfigureAwait(false) != ended)
            {
                // Leaving here closes the channel. The command then ends with an error that nobody waits for, and
                // an error nobody has looked at would be written down as one of Elio's own, so it is looked at here.
                _ = ended.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return null;
            }

            await ended.ConfigureAwait(false);

            // The streams close as the command ends, so this is there at once. The wait is only so that nothing
            // unforeseen could leave this, and with it whoever asked, waiting for good.
            return Encoding.UTF8.GetString(await answer.WaitAsync(StatusPatience, cancellation).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is SshException or SocketException or TimeoutException or IOException or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads a stream of a running command until the command is over, which is when the stream ends, however that
    /// came about. Gives back the first bytes of it up to a limit, or none of it. What comes after the limit is read
    /// too and thrown away, and <paramref name="tooMuch"/> is told, once, that the limit was passed.
    /// </summary>
    internal static byte[] Drain(Stream stream, int most, bool keep, Action tooMuch)
    {
        var kept = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        long seen = 0;
        try
        {
            for (int count; (count = stream.Read(buffer, 0, buffer.Length)) > 0;)
            {
                if (keep && seen < most) kept.Write(buffer, 0, (int)Math.Min(count, most - seen));

                bool within = seen <= most;
                seen += count;
                if (within && seen > most) tooMuch();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // A stream closed under its reader has ended too, whichever way it says so. Nobody waits for the one
            // that reads the errors, so nothing may be thrown from here.
        }

        return kept.ToArray();
    }

    // A forward that does not start is told about and costs the terminal nothing else. It stays until the connection
    // closes, which stops every forward on it.
    private void StartForward(PortForward forward)
    {
        try
        {
            SshPortForwards.KeepForTerminal(_chain.Last, SshPortForwards.Start(_chain.Last, forward));
            _openForwards++;
        }
        catch (Exception ex) when (ex is SshException or SocketException or InvalidOperationException)
        {
            _forwardProblems.Add($"{SshPortForwards.Written(forward)}: {ErrorText.Of(ex)}");
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
        await _shell.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        await _shell.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        await _shell.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken)
    {
        _shell.ChangeWindowSize((uint)columns, (uint)rows, 0, 0);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        // A shared connection lives on after this terminal, and must not call back into it.
        _chain.Last.ErrorOccurred -= OnConnectionError;
        _shell.Dispose();
        _release.Dispose();
        if (_files.IsValueCreated) _files.Value.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>What a command did on one server.</summary>
public sealed record CommandResult(int? ExitCode, string Output, string Error, TimeSpan Duration, string? Failure)
{
    public bool Succeeded => Failure is null && ExitCode == 0;

    /// <summary>The login that was turned down on the way to the server, where that is the failure.</summary>
    public LoginRefusedException? Refused { get; init; }
}

public static class SshCommandRunner
{
    /// <summary>Runs one command and collects its output, without opening a shell.</summary>
    public static async Task<CommandResult> RunAsync(IReadOnlyList<SshEndpoint> path, string command, HostKeyPolicy policy, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using SshChain chain = await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false);
            using SshCommand run = chain.Last.CreateCommand(command);
            await run.ExecuteAsync(cancellation).ConfigureAwait(false);
            return new CommandResult(run.ExitStatus, run.Result, run.Error, clock.Elapsed, null);
        }
        catch (HostKeyRejectedException rejected)
        {
            return new CommandResult(null, string.Empty, string.Empty, clock.Elapsed, rejected.NotKnownMessage);
        }
        catch (Exception ex) when (ex is LoginRefusedException or KeyPassphraseNeededException or SshException or SocketException or TimeoutException or IOException or OperationCanceledException or InvalidOperationException)
        {
            return new CommandResult(null, string.Empty, string.Empty, clock.Elapsed, ErrorText.Of(ex)) { Refused = ex as LoginRefusedException };
        }
    }

    /// <summary>
    /// Runs a command on a connection that is open. A command may print without end, so only the beginning of that is
    /// kept, with a note of how much more there was.
    /// </summary>
    /// <param name="most">How many bytes are kept, of its output and of its errors each.</param>
    /// <returns>Null if the server did not let it be started. Nothing of it has run then.</returns>
    /// <exception cref="OperationCanceledException">It was given up on. What it had printed until then is in <see cref="CommandStoppedException"/>.</exception>
    internal static async Task<CommandResult?> RunOnAsync(SshClient client, string command, int most, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        SshCommand? run = null;
        try
        {
            Task ended;
            try
            {
                // Opening the channel waits for the server on the thread that asks for it.
                (run, ended) = await Task.Run(() =>
                {
                    SshCommand made = client.CreateCommand(command);
                    try
                    {
                        return (made, made.ExecuteAsync(cancellation));
                    }
                    catch
                    {
                        made.Dispose();
                        throw;
                    }
                }, cancellation).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SshException or SocketException or IOException or InvalidOperationException)
            {
                return null;
            }

            Task<string> output = KeepAsync(run.OutputStream, most);
            Task<string> errors = KeepAsync(run.ExtendedOutputStream, most);
            try
            {
                await ended.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                run.Dispose();
                throw new CommandStoppedException(await output.ConfigureAwait(false), await errors.ConfigureAwait(false), cancellation);
            }
            catch (Exception ex) when (ex is SshException or SocketException or IOException or InvalidOperationException)
            {
                run.Dispose();
                return new CommandResult(null, await output.ConfigureAwait(false), await errors.ConfigureAwait(false), clock.Elapsed, ErrorText.Of(ex));
            }

            return new CommandResult(run.ExitStatus, await output.ConfigureAwait(false), await errors.ConfigureAwait(false), clock.Elapsed, null);
        }
        finally
        {
            run?.Dispose();
        }
    }

    // Reads a stream of a command until the command is over, which is when the stream ends, however that came about.
    private static Task<string> KeepAsync(Stream stream, int most) => Task.Run(() =>
    {
        var kept = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        long left = 0;
        try
        {
            for (int count; (count = stream.Read(buffer, 0, buffer.Length)) > 0;)
            {
                int room = (int)Math.Min(count, most - kept.Length);
                kept.Write(buffer, 0, room);
                left += count - room;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // A stream closed under its reader has ended too, whichever way it says so.
        }

        string text = Encoding.UTF8.GetString(kept.GetBuffer(), 0, (int)kept.Length);
        return left == 0 ? text : $"{text}\n[{left} more bytes not shown]";
    });
}

/// <summary>A command was given up on before it ended.</summary>
/// <param name="output">What it had printed until then.</param>
/// <param name="error">What it had said on its other stream.</param>
public sealed class CommandStoppedException(string output, string error, CancellationToken cancellation) : OperationCanceledException(cancellation)
{
    public string Output { get; } = output;

    public string Error { get; } = error;
}

/// <summary>A connection to a server for running commands and nothing else, for whoever has several to run one after the other.</summary>
public sealed class SshCommandConnection : IDisposable
{
    private readonly SshChain _chain;
    private volatile bool _disposed;

    private SshCommandConnection(SshChain chain) => _chain = chain;

    /// <summary>Logs in to the last server of a path. What stands in the way of that is thrown, for the caller to ask the user about.</summary>
    public static async Task<SshCommandConnection> ConnectAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation) =>
        new(await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false));

    public bool IsConnected => !_disposed && _chain.Last.IsConnected;

    /// <inheritdoc cref="SshTransport.IsAlong"/>
    public bool IsAlong(IReadOnlyList<SshEndpoint> path) => _chain.IsAlong(path);

    /// <inheritdoc cref="SshTransport.RunCommandAsync"/>
    public Task<CommandResult?> RunAsync(string command, int most, CancellationToken cancellation) =>
        SshCommandRunner.RunOnAsync(_chain.Last, command, most, cancellation);

    public void Dispose()
    {
        _disposed = true;
        _chain.Dispose();
    }
}
