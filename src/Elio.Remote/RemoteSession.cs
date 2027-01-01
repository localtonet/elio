using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;

namespace Elio.Remote;

/// <summary>What the program lends to a browser that has logged in.</summary>
public sealed class RemoteServices
{
    public required IConnector Connector { get; init; }

    /// <summary>What the vault keeps under an id, or null. Asked for only while a connection is being made.</summary>
    public required Func<Guid, string?> Secret { get; init; }

    /// <summary>The saved servers and the rest of what the window shows. Null for a server that only makes connections.</summary>
    public IWebData? Data { get; init; }

    /// <summary>
    /// Whether the browser may have this computer run programs: a shell of its own, or a proxy command. Off unless
    /// the user turns it on, since it is more than reaching the saved servers.
    /// </summary>
    public Func<bool> RunsProgramsHere { get; init; } = () => false;

    /// <summary>
    /// Whether a saved server logs in with this key file of this computer. Such a file a browser may name; any other
    /// only where it may run programs here.
    /// </summary>
    public Func<string, Task<bool>> IsSavedKeyFile { get; init; } = _ => Task.FromResult(false);

    /// <summary>What turns a Mac's video into pictures on this computer, or null where it cannot.</summary>
    public Func<int, int, IVideoDecoder>? ScreenDecoders { get; init; }
}

/// <summary>What the server does with each tab that connects.</summary>
public static class RemoteTabs
{
    /// <summary>Serves one tab until its connection is over, and then closes what it had open.</summary>
    public static async Task ServeAsync(RemoteServices services, System.Net.WebSockets.WebSocket socket, CancellationToken cancellation)
    {
        RemoteSession? session = null;
        await using var channel = new RpcChannel(socket, (call, stop) => session!.HandleAsync(call, stop));
        await using var serving = new RemoteSession(services, channel);
        session = serving;

        // A tab that is told its copy is old asks for the new one; one that is gone is not told.
        using IDisposable? watching = services.Data?.Watch(() => _ = TellAsync(channel));
        await channel.RunAsync(cancellation).ConfigureAwait(false);
    }

    private static async Task TellAsync(RpcChannel channel)
    {
        try
        {
            await channel.NotifyAsync(Ask.DataChanged, 0, default).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // The tab went away. Nobody is left to tell.
        }
    }
}

/// <summary>One browser's connections. They end with the connection to the browser.</summary>
internal sealed class RemoteSession(RemoteServices services, RpcChannel channel) : IAsyncDisposable
{
    // How much of a terminal's output is read ahead of the browser asking for it, in reads and in bytes of one answer.
    private const int ReadAhead = 16;
    private const int LargestAnswer = 256 * 1024;
    private const int ReadSize = 64 * 1024;

    // More terminals than anyone opens. Past it, something is wrong with whoever is asking.
    private const int MostTerminals = 128;

    private readonly ConcurrentDictionary<int, Terminal> _terminals = new();
    private readonly SessionFiles _files = new(channel);
    private readonly SessionTunnels _tunnels = new(channel);
    private SessionShellFiles? _shellFiles;

    private SessionShellFiles ShellFiles => _shellFiles ??= new SessionShellFiles(channel, (value, stop) => RevealAsync(value, stop));
    private readonly SessionDesktops _desktops = new(channel);

    // One set of logins for each FTP server and way of logging in to it: many let a user in only a few times.
    private readonly ConcurrentDictionary<string, (FtpSharing Logins, HostKeyInfo? Certificate)> _ftp = new(StringComparer.Ordinal);
    private int _last;
    private volatile bool _over;

    public async Task<RpcReply> HandleAsync(RpcCall call, CancellationToken cancellation)
    {
        if (call.Method == Ask.FilesSftp)
        {
            SshOpenDto request = call.Read(RemoteJsonContext.Default.SshOpenDto);
            return _files.Keep(await LogInAsync(request, (path, policy) => services.Connector.SftpAsync(path, policy, cancellation), cancellation).ConfigureAwait(false));
        }

        if (call.Method == Ask.ShellOpen)
        {
            SshOpenDto request = call.Read(RemoteJsonContext.Default.SshOpenDto);
            ShellSudo? sudo = request.Command is { Length: > 0 } user ? new ShellSudo(user) : null;
            return ShellFiles.Keep(await LogInAsync(request, (path, policy) => services.Connector.ShellFilesAsync(path, policy, sudo, cancellation), cancellation).ConfigureAwait(false), sudo, owned: true);
        }

        if (call.Method == Ask.ShellOver) return ShellFiles.Keep(Ssh(call.Target).Files, null, owned: false);
        if (await ShellFiles.HandleAsync(call, cancellation).ConfigureAwait(false) is { } shelled) return shelled;

        if (call.Method == Ask.TunnelOpen)
        {
            SshOpenDto request = call.Read(RemoteJsonContext.Default.SshOpenDto);
            return await _tunnels.KeepAsync(await LogInAsync(request, (path, policy) => services.Connector.TunnelAsync(path, policy, cancellation), cancellation).ConfigureAwait(false)).ConfigureAwait(false);
        }

        if (await _tunnels.HandleAsync(call).ConfigureAwait(false) is { } tunneled) return tunneled;
        if (await _desktops.HandleAsync(call, cancellation).ConfigureAwait(false) is { } watched) return watched;
        if (await DesktopAsync(call, cancellation).ConfigureAwait(false) is { } opening) return opening;
        if (call.Method == Ask.FilesFtp) return await FtpAsync(call.Read(RemoteJsonContext.Default.FtpDto), cancellation).ConfigureAwait(false);
        if (await _files.HandleAsync(call, cancellation).ConfigureAwait(false) is { } answered) return answered;

        switch (call.Method)
        {
            case Ask.Ssh:
            {
                SshOpenDto request = call.Read(RemoteJsonContext.Default.SshOpenDto);
                // Forwarding the agent or X11 lends this computer's keys or its screen to the server, which can then act
                // here: that is for those who may run programs here.
                bool lends = services.RunsProgramsHere();
                var options = new SshShellOptions(request.ForwardAgent && lends, request.ForwardX11 && lends, request.Environment, request.ShareConnection, request.TerminalType);
                ISshTerminal opened = await LogInAsync(request, (path, policy) =>
                    services.Connector.SshTerminalAsync(path, request.Columns, request.Rows, policy, request.Forwards, options, cancellation), cancellation).ConfigureAwait(false);
                return await KeepAsync(opened, !lends && (request.ForwardAgent || request.ForwardX11)
                    ? L.T("Agent and X11 forwarding are off. To use them from a browser, allow browsers to run programs on the computer that runs Elio.")
                    : null).ConfigureAwait(false);
            }

            case Ask.SshRun:
            {
                SshOpenDto request = call.Read(RemoteJsonContext.Default.SshOpenDto);
                CommandResult result = await LogInAsync(request, async (path, policy) =>
                {
                    CommandResult ran = await services.Connector.RunSshAsync(path, request.Command ?? string.Empty, policy, cancellation).ConfigureAwait(false);
                    return ran.Refused is { } refused ? throw refused : ran;
                }, cancellation).ConfigureAwait(false);
                return Text(new TextDto { Result = Dto(result) });
            }

            case Ask.Telnet:
            {
                OpenDto request = call.Read(RemoteJsonContext.Default.OpenDto);
                return await KeepAsync(await services.Connector.TelnetAsync(request.Host, request.Port, request.Columns, request.Rows, request.TerminalType, cancellation).ConfigureAwait(false)).ConfigureAwait(false);
            }

            case Ask.RawTcp:
            {
                OpenDto request = call.Read(RemoteJsonContext.Default.OpenDto);
                return await KeepAsync(await services.Connector.RawTcpAsync(request.Host, request.Port, cancellation).ConfigureAwait(false)).ConfigureAwait(false);
            }

            case Ask.Serial:
            {
                OpenDto request = call.Read(RemoteJsonContext.Default.OpenDto);
                return await KeepAsync(await services.Connector.SerialAsync(request.Host, request.Serial ?? new SerialSettings(), cancellation).ConfigureAwait(false)).ConfigureAwait(false);
            }

            case Ask.Mosh:
            {
                OpenDto request = call.Read(RemoteJsonContext.Default.OpenDto);
                return await KeepAsync(await services.Connector.MoshAsync(request.Host, request.Port, request.Key ?? string.Empty, request.Columns, request.Rows, cancellation).ConfigureAwait(false)).ConfigureAwait(false);
            }

            case Ask.KeyNew:
            {
                TextDto request = call.Read(RemoteJsonContext.Default.TextDto);
                if (request.Lines is not [var type, var passphrase] || !Enum.TryParse(type, out SshKeyType kind)) throw new InvalidDataException("No kind of key was named.");
                GeneratedKey made = await services.Connector.GenerateKeyAsync(kind, request.Text ?? string.Empty, passphrase.Length == 0 ? null : passphrase, cancellation).ConfigureAwait(false);
                return Text(new TextDto { Lines = [made.PrivateKey, made.PublicKey] });
            }

            case Ask.KeyPublic:
            {
                TextDto request = call.Read(RemoteJsonContext.Default.TextDto);
                if (request.Lines is not [var secret, var passphrase]) throw new InvalidDataException("No key was given.");
                string line = await services.Connector.PublicKeyAsync(await RevealAsync(secret, cancellation, SecretUse.Local).ConfigureAwait(false) ?? string.Empty,
                    passphrase.Length == 0 ? null : await RevealAsync(passphrase, cancellation, SecretUse.Local).ConfigureAwait(false), request.Text ?? string.Empty, cancellation).ConfigureAwait(false);
                return Text(new TextDto { Text = line });
            }

            case Ask.Diagnose:
            {
                OpenDto request = call.Read(RemoteJsonContext.Default.OpenDto);
                List<DiagnosticStep> steps = await services.Connector.DiagnoseAsync(request.Host, request.Port, request.Key == "ssh", cancellation).ConfigureAwait(false);
                return RpcReply.Of(steps, RemoteJsonContext.Default.ListDiagnosticStep);
            }

            case Ask.Containers:
            {
                // What it lists is what shells of this computer can be opened into.
                if (!services.RunsProgramsHere())
                    throw new UnauthorizedAccessException(L.T("Opening a shell on the computer that runs Elio is turned off. Turn it on there first."));
                return RpcReply.Of(await services.Connector.ContainersAsync(call.Target == 1, cancellation).ConfigureAwait(false), RemoteJsonContext.Default.ListHostEntry);
            }

            case Ask.Shell:
            {
                // Whatever the browser asks to run, it runs on this computer.
                if (!services.RunsProgramsHere())
                    throw new UnauthorizedAccessException(L.T("Opening a shell on the computer that runs Elio is turned off. Turn it on there first."));
                OpenDto request = call.Read(RemoteJsonContext.Default.OpenDto);
                return await KeepAsync(await services.Connector.ShellAsync(request.Host, request.Columns, request.Rows, request.Directory, request.Environment ?? [], cancellation).ConfigureAwait(false)).ConfigureAwait(false);
            }

            case Ask.Read:
                return await Find(call.Target).ReadAsync(cancellation).ConfigureAwait(false);

            case Ask.Write:
            {
                Terminal terminal = Find(call.Target);
                await terminal.InTurn(() => terminal.Transport.WriteAsync(call.Payload, cancellation).AsTask()).ConfigureAwait(false);
                return default;
            }

            case Ask.Resize:
            {
                Terminal terminal = Find(call.Target);
                SizeDto size = call.Read(RemoteJsonContext.Default.SizeDto);
                await terminal.InTurn(() => terminal.Transport.ResizeAsync(size.Columns, size.Rows, cancellation).AsTask()).ConfigureAwait(false);
                return default;
            }

            case Ask.Binary:
            {
                Terminal terminal = Find(call.Target);
                bool binary = call.Read(RemoteJsonContext.Default.AnswerDto).Yes;
                await terminal.InTurn(() =>
                {
                    terminal.Transport.SetBinary(binary);
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                return default;
            }

            case Ask.Close:
                if (_terminals.TryRemove(call.Target, out Terminal? closing)) await closing.DisposeAsync().ConfigureAwait(false);
                return default;

            case Ask.System:
                return Text(new TextDto { System = await Ssh(call.Target).ReadSystemAsync(cancellation).ConfigureAwait(false) });

            case Ask.CommandNames:
                return Text(new TextDto { Text = await Ssh(call.Target).ReadCommandNamesAsync(cancellation).ConfigureAwait(false) });

            case Ask.History:
                return Text(new TextDto { Lines = await Ssh(call.Target).ReadShellHistoryAsync(call.Read(RemoteJsonContext.Default.RunDto).Most, cancellation).ConfigureAwait(false) });

            case Ask.Status:
                return Text(new TextDto { Status = await Ssh(call.Target).ReadStatusAsync(cancellation).ConfigureAwait(false) });

            case Ask.Command:
            {
                RunDto run = call.Read(RemoteJsonContext.Default.RunDto);
                CommandResult? result = await Ssh(call.Target).RunCommandAsync(run.Command, run.Most, cancellation).ConfigureAwait(false);
                return Text(new TextDto { Result = result is null ? null : Dto(result) });
            }

            case Ask.DataLoad:
                return RpcReply.Of(await Data.LoadAsync(cancellation).ConfigureAwait(false), RemoteJsonContext.Default.DataDto);

            case Ask.DataMerge:
                return new RpcReply(null, await Data.MergeAsync(call.Payload.ToArray(), cancellation).ConfigureAwait(false));

            case Ask.DataSave:
            {
                string name = call.Read(RemoteJsonContext.Default.TextDto).Text ?? string.Empty;
                if (!WebFiles.IsOwn(name) || call.Payload.Length > WebFiles.Largest) throw new UnauthorizedAccessException("That file is not one a browser may save.");
                await Data.SaveFileAsync(name, call.Payload.ToArray(), cancellation).ConfigureAwait(false);
                return default;
            }

            case Ask.SecretSet:
            {
                TextDto secret = call.Read(RemoteJsonContext.Default.TextDto);
                await Data.SetSecretAsync(Guid.Parse(secret.Text ?? string.Empty), secret.Lines is [var value] ? value : string.Empty, cancellation).ConfigureAwait(false);
                return default;
            }

            case Ask.SecretRemove:
                await Data.RemoveSecretAsync(Guid.Parse(call.Read(RemoteJsonContext.Default.TextDto).Text ?? string.Empty), cancellation).ConfigureAwait(false);
                return default;

            default:
                throw new NotSupportedException($"This version of Elio does not know {call.Method}. Load the page again.");
        }
    }

    /// <summary>Makes a connection with the browser answering what it asks, and says which server a failure was about.</summary>
    private async Task<T> LogInAsync<T>(SshOpenDto request, Func<IReadOnlyList<SshEndpoint>, HostKeyPolicy, Task<T>> connect, CancellationToken cancellation)
    {
        var path = new List<SshEndpoint>(request.Path.Count);
        for (int hop = 0; hop < request.Path.Count; hop++) path.Add(await EndpointAsync(request.Attempt, hop, request.Path[hop], cancellation).ConfigureAwait(false));

        // Asked on a thread of the connection, which waits: the handshake goes no further until the browser has judged the key.
        bool Trust(SshEndpoint endpoint, HostKeyInfo key)
        {
            var about = new HopFailureDto { Attempt = request.Attempt, Hop = path.IndexOf(endpoint), Algorithm = key.Algorithm, Fingerprint = key.Fingerprint, CertificateNote = key.CertificateNote };
            RpcReply reply = channel.CallAsync(Ask.TrustKey, 0, RpcReply.Of(about, RemoteJsonContext.Default.HopFailureDto).Value, default, cancellation).GetAwaiter().GetResult();
            return reply.Read(RemoteJsonContext.Default.AnswerDto).Yes;
        }

        try
        {
            return await connect(path, Trust).ConfigureAwait(false);
        }
        catch (HostKeyRejectedException rejected)
        {
            throw Failure(RpcErrors.HostKey, rejected, new HopFailureDto
            {
                Hop = path.IndexOf(rejected.Endpoint), Algorithm = rejected.Key.Algorithm, Fingerprint = rejected.Key.Fingerprint, CertificateNote = rejected.Key.CertificateNote,
            });
        }
        catch (LoginRefusedException refused)
        {
            throw Failure(RpcErrors.LoginRefused, refused, new HopFailureDto { Hop = path.IndexOf(refused.Endpoint), CodeSent = refused.CodeSent, KerberosProblem = refused.KerberosProblem });
        }
        catch (KeyPassphraseNeededException needed)
        {
            throw Failure(RpcErrors.Passphrase, needed, new HopFailureDto { Hop = path.IndexOf(needed.Endpoint) });
        }
    }

    private async Task<RpcReply> FtpAsync(FtpDto request, CancellationToken cancellation)
    {
        var server = new SshEndpoint(request.Host, request.Port, request.User);
        HostKeyInfo? certificate = null;
        var target = new FtpTarget
        {
            Host = request.Host,
            Port = request.Port,
            User = request.User,
            Password = await RevealAsync(request.Password, cancellation).ConfigureAwait(false),
            Encryption = request.Encryption,
            Charset = Charsets.Find(request.Charset),
            AllowUnencrypted = request.AllowUnencrypted,
            Trust = (_, key) =>
            {
                var about = new HopFailureDto { Attempt = request.Attempt, Algorithm = key.Algorithm, Fingerprint = key.Fingerprint, CertificateNote = key.CertificateNote };
                RpcReply reply = channel.CallAsync(Ask.TrustKey, 0, RpcReply.Of(about, RemoteJsonContext.Default.HopFailureDto).Value, default, cancellation).GetAwaiter().GetResult();
                return reply.Read(RemoteJsonContext.Default.AnswerDto).Yes;
            },
        };

        // The password is part of what makes the logins the same, and is not kept as it is.
        string key = string.Join('\n', request.Host, request.Port.ToString(CultureInfo.InvariantCulture), request.User, request.Encryption.ToString(), request.Charset,
            request.AllowUnencrypted.ToString(), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.Password ?? string.Empty))));
        try
        {
            (FtpSharing logins, _) = _ftp.GetOrAdd(key, _ => (new FtpSharing(async stop =>
            {
                var (files, shown) = await services.Connector.FtpAsync(target, stop).ConfigureAwait(false);
                certificate = shown;
                return files as FtpConnection ?? throw new InvalidOperationException("That is not an FTP connection.");
            }), null));
            FtpConnection connection = await logins.ConnectAsync(cancellation).ConfigureAwait(false);
            certificate ??= connection.Certificate;
            return _files.Keep(connection, certificate);
        }
        catch (HostKeyRejectedException rejected)
        {
            _ftp.TryRemove(key, out _);
            throw Failure(RpcErrors.HostKey, rejected, new HopFailureDto { Algorithm = rejected.Key.Algorithm, Fingerprint = rejected.Key.Fingerprint, CertificateNote = rejected.Key.CertificateNote });
        }
        catch (LoginRefusedException refused)
        {
            _ftp.TryRemove(key, out _);
            throw Failure(RpcErrors.LoginRefused, refused, new HopFailureDto { CodeSent = refused.CodeSent, KerberosProblem = refused.KerberosProblem });
        }
        catch (Exception)
        {
            _ftp.TryRemove(key, out _);
            throw;
        }
    }

    private static RemoteFailureException Failure(string type, Exception ex, HopFailureDto about) =>
        new(new RpcError { Type = type, Message = ex.Message, Data = JsonSerializer.SerializeToElement(about, RemoteJsonContext.Default.HopFailureDto) });

    private async Task<SshEndpoint> EndpointAsync(int attempt, int hop, HopDto dto, CancellationToken cancellation)
    {
        SshProxy? proxy = null;
        if (dto.Proxy is { } through)
        {
            // A proxy command is a program run on this computer, whatever the browser says it is for.
            if (through.Kind == ProxyKind.Command && !services.RunsProgramsHere())
                throw new UnauthorizedAccessException(L.T("This connection runs a proxy command on the computer that runs Elio. Allow that there first."));
            proxy = new SshProxy(through.Kind, through.Host, through.Port, through.User, await RevealAsync(through.Password, cancellation).ConfigureAwait(false), through.Command);
        }

        // Only a browser that has somebody to ask is asked.
        LoginAsker? asker = !dto.Asks ? null : new LoginAsker
        {
            Ask = async (question, giveUp) =>
            {
                var asked = new QuestionDto { Attempt = attempt, Text = question.Text, Echo = question.Echo, Instruction = question.Instruction };
                RpcReply reply = await channel.CallAsync(Ask.Question, hop, RpcReply.Of(asked, RemoteJsonContext.Default.QuestionDto).Value, default, giveUp).ConfigureAwait(false);
                return reply.Read(RemoteJsonContext.Default.AnswerDto).Text;
            },
            Waiting = time => _ = channel.NotifyAsync(Ask.Waiting, hop, RpcReply.Of(new QuestionDto { Attempt = attempt, WaitSeconds = time.TotalSeconds }, RemoteJsonContext.Default.QuestionDto).Value),
            CodeFailed = () => _ = channel.NotifyAsync(Ask.CodeFailed, hop, RpcReply.Of(new QuestionDto { Attempt = attempt }, RemoteJsonContext.Default.QuestionDto).Value),
        };

        // A path is a file of this computer, and on Windows one on another computer is signed in to.
        if (dto.PrivateKeyPath is { Length: > 0 } file && !services.RunsProgramsHere() && !await services.IsSavedKeyFile(file).ConfigureAwait(false))
            throw new UnauthorizedAccessException(L.T("No saved server uses that key file. Choose it on the computer that runs Elio."));

        return new SshEndpoint(dto.Host, dto.Port, dto.User, await RevealAsync(dto.Password, cancellation).ConfigureAwait(false), dto.PrivateKeyPath,
            await RevealAsync(dto.KeyPassphrase, cancellation, SecretUse.Local).ConfigureAwait(false), dto.UseAgent, await RevealAsync(dto.PrivateKeyText, cancellation, SecretUse.Local).ConfigureAwait(false), proxy,
            dto.KeepAliveSeconds is double seconds ? TimeSpan.FromSeconds(seconds) : null, await RevealAsync(dto.OneTimeKey, cancellation).ConfigureAwait(false), asker, dto.UseKerberos)
        {
            KeyIsPinned = dto.KeyIsPinned,
        };
    }

    // What is saved may be where a password manager keeps the secret. Only what was saved here is looked up there: a
    // browser that could name any item would have the whole of the password manager.
    private async Task<string?> RevealAsync(string? value, CancellationToken cancellation, SecretUse use = SecretUse.Password)
    {
        string? secret = SecretHandles.Reveal(value, services.Secret, use);
        return SecretHandles.IsHandle(value) ? await PasswordManagers.ResolveStoredAsync(secret, cancellation).ConfigureAwait(false) ?? secret : secret;
    }

    /// <summary>Opens a remote screen or a way to one, or returns null for any other call.</summary>
    private async Task<RpcReply?> DesktopAsync(RpcCall call, CancellationToken cancellation)
    {
        switch (call.Method)
        {
            case Ask.DesktopWay:
            {
                SshOpenDto request = call.Read(RemoteJsonContext.Default.SshOpenDto);
                IDesktopWay way = await LogInAsync(request, (path, policy) => services.Connector.DesktopWayAsync(path, policy, request.TargetPort, cancellation), cancellation).ConfigureAwait(false);
                int port = way.LocalPort;
                return RpcReply.Of(new DesktopDto { Handle = await _desktops.KeepAsync(way).ConfigureAwait(false), Port = port }, RemoteJsonContext.Default.DesktopDto);
            }

            case Ask.DesktopRdp:
            {
                DesktopDto request = call.Read(RemoteJsonContext.Default.DesktopDto);
                IRdpConnector connector = RdpSupport.Connector ?? throw new NotSupportedException(L.T("Remote Desktop is not available on this device yet."));
                IDesktopWay? way = _desktops.Way(request.Way);
                var target = new RdpTarget(way is null ? request.Host : "127.0.0.1", way?.LocalPort ?? request.Port, request.User,
                    await RevealAsync(request.Password, cancellation).ConfigureAwait(false) ?? string.Empty, request.Width, request.Height)
                {
                    Scaled = request.Scale > 0 ? (request.ScaledWidth, request.ScaledHeight, request.Scale) : null,
                    Connect = way is null ? null : way.ConnectAsync,
                    Quality = request.Quality,
                    KeyboardLayout = request.KeyboardLayout,

                    // A folder of this computer, so it is for those the user lets use this computer.
                    SharedFolder = services.RunsProgramsHere() ? request.SharedFolder : null,

                    // A folder made for this session alone, so anyone may fill it.
                    TakesDrops = request.Drops,

                    // Only through SSH, whose other end was already checked.
                    AllowWithoutNla = way is not null,
                };

                async Task<bool> Trust(string fingerprint)
                {
                    RpcReply reply = await channel.CallAsync(Ask.DesktopTrust, request.Attempt,
                        RpcReply.Of(new TextDto { Text = fingerprint }, RemoteJsonContext.Default.TextDto).Value, default, cancellation).ConfigureAwait(false);
                    return reply.Read(RemoteJsonContext.Default.AnswerDto).Yes;
                }

                return await _desktops.KeepAsync(await connector.ConnectAsync(target, Trust, cancellation).ConfigureAwait(false)).ConfigureAwait(false);
            }

            case Ask.DesktopDrop:
                return _files.Keep(new FolderConnection(_desktops.DropFolder(call.Target)));

            case Ask.DesktopVnc:
            {
                DesktopDto request = call.Read(RemoteJsonContext.Default.DesktopDto);
                IDesktopWay? way = _desktops.Way(request.Way);
                var target = new VncTarget(way is null ? request.Host : "127.0.0.1", way?.LocalPort ?? request.Port)
                {
                    Connect = way is null ? null : way.ConnectAsync,
                    User = request.User,
                    Password = await RevealAsync(request.Password, cancellation).ConfigureAwait(false),
                    AllowUnprotected = request.AllowUnprotected,
                };
                return await _desktops.KeepAsync(await services.Connector.VncAsync(target, cancellation).ConfigureAwait(false)).ConfigureAwait(false);
            }

            case Ask.DesktopMac:
            {
                SshOpenDto request = call.Read(RemoteJsonContext.Default.SshOpenDto);
                var wish = new MacScreenWish(request.MaxWidth, request.FramesPerSecond);
                IMacScreenSession opened = await LogInAsync(request, (path, policy) => services.Connector.MacScreenAsync(path, policy, wish, services.ScreenDecoders, cancellation), cancellation).ConfigureAwait(false);
                return await _desktops.KeepAsync(opened).ConfigureAwait(false);
            }

            case Ask.MacLoginWindow:
            {
                SshOpenDto request = call.Read(RemoteJsonContext.Default.SshOpenDto);
                string? password = await RevealAsync(request.Command, cancellation).ConfigureAwait(false);
                await LogInAsync(request, async (path, policy) =>
                {
                    await services.Connector.MacLoginWindowAsync(path, policy, password, cancellation).ConfigureAwait(false);
                    return true;
                }, cancellation).ConfigureAwait(false);
                return RpcReply.Of(new AnswerDto { Yes = true }, RemoteJsonContext.Default.AnswerDto);
            }

            default:
                return null;
        }
    }

    private async Task<RpcReply> KeepAsync(ITerminalTransport transport, string? leftOut = null)
    {
        int handle = Interlocked.Increment(ref _last);
        var terminal = new Terminal(transport);

        // The browser may have gone while the connection was being made, and then nothing would ever close it.
        if (_over || _terminals.Count >= MostTerminals || !_terminals.TryAdd(handle, terminal))
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("This connection cannot take another terminal.");
        }

        terminal.Start();
        if (_over) await DisposeAsync().ConfigureAwait(false);
        List<string> problems = [.. (transport as ISshTerminal)?.ForwardProblems ?? []];
        if (leftOut is not null) problems.Add(leftOut);
        var opened = new TerminalDto
        {
            Handle = handle,
            Description = transport.Description,
            KeepsScreen = transport.KeepsScreen,
            PlainKeyboard = transport.PlainKeyboard,
            ForwardProblems = problems.Count > 0 ? [.. problems] : null,
        };
        return RpcReply.Of(opened, RemoteJsonContext.Default.TerminalDto);
    }

    private IWebData Data => services.Data ?? throw new NotSupportedException("This server keeps no data for browsers.");

    private Terminal Find(int handle) => _terminals.TryGetValue(handle, out Terminal? terminal) ? terminal : throw new IOException("That terminal is closed.");

    private ISshTerminal Ssh(int handle) => Find(handle).Transport as ISshTerminal ?? throw new InvalidOperationException("That is not an SSH terminal.");

    private static RpcReply Text(TextDto text) => RpcReply.Of(text, RemoteJsonContext.Default.TextDto);

    internal static CommandResultDto Dto(CommandResult result) =>
        new() { ExitCode = result.ExitCode, Output = result.Output, Error = result.Error, Seconds = result.Duration.TotalSeconds, Failure = result.Failure };

    public async ValueTask DisposeAsync()
    {
        _over = true;
        await _files.DisposeAsync().ConfigureAwait(false);
        if (_shellFiles is not null) await _shellFiles.DisposeAsync().ConfigureAwait(false);
        await _tunnels.DisposeAsync().ConfigureAwait(false);
        await _desktops.DisposeAsync().ConfigureAwait(false);
        foreach (int handle in _terminals.Keys)
            if (_terminals.TryRemove(handle, out Terminal? terminal)) await terminal.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>A terminal the browser has open, read ahead a little and written to in the order it was asked for.</summary>
    private sealed class Terminal(ITerminalTransport transport) : IAsyncDisposable
    {
        private readonly record struct Chunk(byte[] Bytes, bool Repeats);

        private readonly Channel<Chunk> _output = Channel.CreateBounded<Chunk>(ReadAhead);
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _gate = new();
        private Task _turn = Task.CompletedTask;
        private Chunk? _held;

        public ITerminalTransport Transport => transport;

        public void Start() => _ = Task.Run(PumpAsync);

        /// <summary>Does something after all that was asked before it. Called in the order the calls came.</summary>
        public Task InTurn(Func<Task> what)
        {
            lock (_gate)
            {
                Task earlier = _turn;
                Task next = Next();
                _turn = next.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                return next;

                async Task Next()
                {
                    await earlier.ConfigureAwait(false);
                    await what().ConfigureAwait(false);
                }
            }
        }

        private async Task PumpAsync()
        {
            var buffer = new byte[ReadSize];
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    int count = await transport.ReadAsync(buffer, _stop.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    await _output.Writer.WriteAsync(new Chunk(buffer.AsSpan(0, count).ToArray(), transport.Repeats), _stop.Token).ConfigureAwait(false);
                }

                _output.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                _output.Writer.TryComplete(ex);
            }
        }

        public async Task<RpcReply> ReadAsync(CancellationToken cancellation)
        {
            Chunk first;
            if (_held is { } held) (first, _held) = (held, null);
            else
            {
                if (!await _output.Reader.WaitToReadAsync(cancellation).ConfigureAwait(false) || !_output.Reader.TryRead(out first))
                    return RpcReply.Of(new ReadDto { Ended = true, Lost = transport.ConnectionLost }, RemoteJsonContext.Default.ReadDto);
            }

            // What has already arrived goes in the same answer, so that a flood is not one round trip for each piece.
            var bytes = new MemoryStream();
            bytes.Write(first.Bytes);
            while (bytes.Length < LargestAnswer && _output.Reader.TryRead(out Chunk next))
            {
                // Output that is sent again is never mixed with new output.
                if (next.Repeats != first.Repeats)
                {
                    _held = next;
                    break;
                }

                bytes.Write(next.Bytes);
            }

            return new RpcReply(JsonSerializer.SerializeToElement(new ReadDto { Repeats = first.Repeats }, RemoteJsonContext.Default.ReadDto), bytes.ToArray());
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await transport.DisposeAsync().ConfigureAwait(false);
        }
    }
}
