using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;

namespace Elio.Remote;

/// <summary>
/// The connections the browser asks the program to make. What the window does around them, its questions about keys
/// and passwords above all, stays where it is: the program's questions are handed to the same callbacks a connection
/// made on this computer would call.
/// </summary>
public sealed class RemoteConnector : IConnector, IRdpConnector
{
    private readonly Func<RpcChannel> _channel;
    private readonly ConcurrentDictionary<int, Login> _logins = new();
    private int _last;

    private sealed record Login(IReadOnlyList<SshEndpoint> Path, HostKeyPolicy Policy);

    /// <param name="channel">The connection to the program as it is now. It is asked for each time, as a browser reconnects.</param>
    public RemoteConnector(Func<RpcChannel> channel) => _channel = channel;

    /// <summary>Answers what the program asks of the browser. Given to the <see cref="RpcChannel"/> as its handler.</summary>
    public async Task<RpcReply> HandleAsync(RpcCall call, CancellationToken cancellation)
    {
        if (await _files.HandleAsync(call, cancellation).ConfigureAwait(false) is { } answered) return answered;

        switch (call.Method)
        {
            case Ask.DesktopTrust:
            {
                string fingerprint = call.Read(RemoteJsonContext.Default.TextDto).Text ?? string.Empty;
                return Reply(new AnswerDto { Yes = _trusting.TryGetValue(call.Target, out Func<string, Task<bool>>? trust) && await trust(fingerprint).ConfigureAwait(false) });
            }

            case Ask.DesktopCursor:
            {
                if (!_desktops.TryGetValue(call.Target, out RemoteDesktop? shown)) return default;
                DesktopDto about = call.Read(RemoteJsonContext.Default.DesktopDto);
                RdpCursor? cursor = about.Cursor == RdpCursorKind.Custom && about.Width > 0 && about.Height > 0 && call.Payload.Length == about.Width * about.Height * 4
                    ? new RdpCursor(call.Payload.ToArray(), about.Width, about.Height, about.X, about.Y)
                    : null;
                shown.ShowCursor(about.Cursor, cursor);
                return default;
            }

            case Ask.DesktopAccess:
            {
                DesktopDto about = call.Read(RemoteJsonContext.Default.DesktopDto);
                if (_desktops.TryGetValue(call.Target, out RemoteDesktop? shown)) shown.SetAccess(new MacScreenAccess(about.Screen, about.Input));
                return default;
            }

            case Ask.DesktopClipboard:
                if (_desktops.TryGetValue(call.Target, out RemoteDesktop? copying) && copying is RemoteMacDesktop mac)
                    mac.TakeClipboard(System.Text.Encoding.UTF8.GetString(call.Payload.Span));
                return default;

            case Ask.TunnelLost:
                if (_tunnels.TryGetValue(call.Target, out RemoteTunnelConnection? tunnel)) tunnel.Lose(call.Read(RemoteJsonContext.Default.TunnelDto).Reason);
                return default;

            case Ask.TrustKey:
            {
                HopFailureDto key = call.Read(RemoteJsonContext.Default.HopFailureDto);
                if (Find(key.Attempt, key.Hop) is not var (login, endpoint)) return Reply(new AnswerDto());
                var info = new HostKeyInfo(key.Algorithm ?? string.Empty, key.Fingerprint ?? string.Empty) { CertificateNote = key.CertificateNote };
                return Reply(new AnswerDto { Yes = login.Policy(endpoint, info) });
            }

            case Ask.Question:
            {
                QuestionDto question = call.Read(RemoteJsonContext.Default.QuestionDto);
                if (Find(question.Attempt, call.Target) is not var (_, endpoint) || endpoint.Asker is not { } asker) return Reply(new AnswerDto());
                return Reply(new AnswerDto { Text = await asker.Ask(new LoginQuestion(question.Text, question.Echo, question.Instruction), cancellation).ConfigureAwait(false) });
            }

            case Ask.Waiting:
            {
                QuestionDto wait = call.Read(RemoteJsonContext.Default.QuestionDto);
                if (Find(wait.Attempt, call.Target) is var (_, endpoint)) endpoint.Asker?.Waiting?.Invoke(TimeSpan.FromSeconds(wait.WaitSeconds));
                return default;
            }

            case Ask.CodeFailed:
            {
                QuestionDto failed = call.Read(RemoteJsonContext.Default.QuestionDto);
                if (Find(failed.Attempt, call.Target) is var (_, endpoint)) endpoint.Asker?.CodeFailed?.Invoke();
                return default;
            }

            default:
                throw new NotSupportedException($"This page does not know how to answer {call.Method}.");
        }
    }

    private (Login, SshEndpoint)? Find(int attempt, int hop) =>
        _logins.TryGetValue(attempt, out Login? login) && hop >= 0 && hop < login.Path.Count ? (login, login.Path[hop]) : null;

    public async Task<ISshTerminal> SshTerminalAsync(IReadOnlyList<SshEndpoint> path, int columns, int rows, HostKeyPolicy policy, IReadOnlyList<PortForward>? forwards, SshShellOptions? options, CancellationToken cancellation)
    {
        TerminalDto opened = await LogInAsync(Ask.Ssh, path, policy, request =>
        {
            (request.Columns, request.Rows) = (columns, rows);
            request.Forwards = forwards?.ToList();
            if (options is null) return;
            (request.ForwardAgent, request.ForwardX11, request.ShareConnection, request.TerminalType) = (options.ForwardAgent, options.ForwardX11, options.ShareConnection, options.TerminalType);
            request.Environment = options.Environment?.ToDictionary();
        }, RemoteJsonContext.Default.TerminalDto, cancellation).ConfigureAwait(false);
        return new RemoteSshTerminal(_channel(), opened, _files);
    }

    /// <summary>The files the browser has open, and what it is sending.</summary>
    private readonly RemoteFiles _files = new();

    private readonly ConcurrentDictionary<int, RemoteTunnelConnection> _tunnels = new();
    private readonly ConcurrentDictionary<int, RemoteDesktop> _desktops = new();
    private readonly ConcurrentDictionary<int, Func<string, Task<bool>>> _trusting = new();

    public bool SharesFtpLogins => true;

    public async Task<IShellFiles> ShellFilesAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, ShellSudo? sudo, CancellationToken cancellation)
    {
        RpcChannel channel = _channel();
        ShellDto opened = await LogInAsync(Ask.ShellOpen, path, policy, request => request.Command = sudo?.User, RemoteJsonContext.Default.ShellDto, cancellation).ConfigureAwait(false);
        return new RemoteShellFiles(_files, channel, sudo, opened.Handle);
    }

    public async Task<ITunnelConnection> TunnelAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation)
    {
        RpcChannel channel = _channel();
        TunnelDto opened = await LogInAsync(Ask.TunnelOpen, path, policy, static _ => { }, RemoteJsonContext.Default.TunnelDto, cancellation).ConfigureAwait(false);
        return new RemoteTunnelConnection(_tunnels, channel, opened.Handle);
    }

    public async Task<FileConnection> SftpAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation)
    {
        RpcChannel channel = _channel();
        return _files.Opened(channel, await LogInAsync(Ask.FilesSftp, path, policy, static _ => { }, RemoteJsonContext.Default.FilesOpenedDto, cancellation).ConfigureAwait(false));
    }

    public async Task<(FileConnection Files, HostKeyInfo? Certificate)> FtpAsync(FtpTarget target, CancellationToken cancellation)
    {
        RpcChannel channel = _channel();
        int attempt = Interlocked.Increment(ref _last);
        var server = new SshEndpoint(target.Host, target.Port, target.User);
        var request = new FtpDto
        {
            Attempt = attempt, Host = target.Host, Port = target.Port, User = target.User, Password = target.Password,
            Encryption = target.Encryption, Charset = target.Charset?.WebName, AllowUnencrypted = target.AllowUnencrypted,
        };
        _logins[attempt] = new Login([server], target.Trust ?? ((_, _) => false));
        try
        {
            RpcReply reply = await channel.CallAsync(Ask.FilesFtp, 0, RpcReply.Of(request, RemoteJsonContext.Default.FtpDto).Value, default, cancellation).ConfigureAwait(false);
            FilesOpenedDto opened = reply.Read(RemoteJsonContext.Default.FilesOpenedDto);
            HostKeyInfo? certificate = opened.CertificateFingerprint is { } fingerprint ? new HostKeyInfo(opened.CertificateAlgorithm ?? string.Empty, fingerprint) : null;
            return (_files.Opened(channel, opened), certificate);
        }
        catch (RemoteFailureException failed) when (failed.Error.Data is { } data && failed.Error.Type is RpcErrors.HostKey or RpcErrors.LoginRefused)
        {
            HopFailureDto about = new RpcReply(data).Read(RemoteJsonContext.Default.HopFailureDto);
            throw failed.Error.Type == RpcErrors.HostKey
                ? new HostKeyRejectedException(server, new HostKeyInfo(about.Algorithm ?? string.Empty, about.Fingerprint ?? string.Empty) { CertificateNote = about.CertificateNote })
                : new LoginRefusedException(server, failed.Message, about.CodeSent, about.KerberosProblem);
        }
        finally
        {
            _logins.TryRemove(attempt, out _);
        }
    }

    public async Task<CommandResult> RunSshAsync(IReadOnlyList<SshEndpoint> path, string command, HostKeyPolicy policy, CancellationToken cancellation)
    {
        try
        {
            TextDto ran = await LogInAsync(Ask.SshRun, path, policy, request => request.Command = command, RemoteJsonContext.Default.TextDto, cancellation).ConfigureAwait(false);
            return Result(ran.Result ?? throw new InvalidDataException("The command came back without a result."));
        }
        catch (LoginRefusedException refused)
        {
            // A command that did not get in says so in what it gives back, as it does where it runs here.
            return new CommandResult(null, string.Empty, string.Empty, TimeSpan.Zero, refused.Message) { Refused = refused };
        }
    }

    private async Task<T> LogInAsync<T>(string method, IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, Action<SshOpenDto> fill, JsonTypeInfo<T> answer, CancellationToken cancellation)
    {
        int attempt = Interlocked.Increment(ref _last);
        var request = new SshOpenDto { Attempt = attempt, Path = [.. path.Select(Hop)] };
        fill(request);
        _logins[attempt] = new Login(path, policy);
        try
        {
            RpcReply reply = await _channel().CallAsync(method, 0, RpcReply.Of(request, RemoteJsonContext.Default.SshOpenDto).Value, default, cancellation).ConfigureAwait(false);
            return reply.Read(answer);
        }
        catch (RemoteFailureException failed) when (failed.Error.Data is { } data && failed.Error.Type is RpcErrors.HostKey or RpcErrors.LoginRefused or RpcErrors.Passphrase)
        {
            HopFailureDto about = new RpcReply(data).Read(RemoteJsonContext.Default.HopFailureDto);
            SshEndpoint endpoint = path[Math.Clamp(about.Hop, 0, path.Count - 1)];
            throw failed.Error.Type switch
            {
                RpcErrors.HostKey => new HostKeyRejectedException(endpoint, new HostKeyInfo(about.Algorithm ?? string.Empty, about.Fingerprint ?? string.Empty) { CertificateNote = about.CertificateNote }),
                RpcErrors.LoginRefused => new LoginRefusedException(endpoint, failed.Message, about.CodeSent, about.KerberosProblem),
                _ => new KeyPassphraseNeededException(endpoint, failed.Message),
            };
        }
        finally
        {
            _logins.TryRemove(attempt, out _);
        }
    }

    public async Task<IDesktopWay> DesktopWayAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, int port, CancellationToken cancellation)
    {
        RpcChannel channel = _channel();
        DesktopDto opened = await LogInAsync(Ask.DesktopWay, path, policy, request => request.TargetPort = port, RemoteJsonContext.Default.DesktopDto, cancellation).ConfigureAwait(false);
        return new RemoteDesktopWay(channel, opened.Handle, opened.Port);
    }

    async Task<IRdpSession> IRdpConnector.ConnectAsync(RdpTarget target, Func<string, Task<bool>> trust, CancellationToken cancellation)
    {
        RpcChannel channel = _channel();
        int attempt = Interlocked.Increment(ref _last);
        var request = new DesktopDto
        {
            Attempt = attempt,
            Way = (target.Way as RemoteDesktopWay)?.Handle ?? 0,
            Host = target.Host,
            Port = target.Port,
            User = target.User,
            Password = target.Password,
            Width = target.Width,
            Height = target.Height,
            ScaledWidth = target.Scaled?.Width ?? 0,
            ScaledHeight = target.Scaled?.Height ?? 0,
            Scale = target.Scaled?.Scale ?? 0,
            Quality = target.Quality,
            KeyboardLayout = target.KeyboardLayout,
            SharedFolder = target.SharedFolder,
            Drops = target.TakesDrops,
        };
        _trusting[attempt] = trust;
        try
        {
            RpcReply reply = await channel.CallAsync(Ask.DesktopRdp, 0, RpcReply.Of(request, RemoteJsonContext.Default.DesktopDto).Value, default, cancellation).ConfigureAwait(false);
            return new RemoteRdpDesktop(_desktops, channel, _files, reply.Read(RemoteJsonContext.Default.DesktopDto));
        }
        finally
        {
            _trusting.TryRemove(attempt, out _);
        }
    }

    public async Task<IVncSession> VncAsync(VncTarget target, CancellationToken cancellation)
    {
        RpcChannel channel = _channel();
        var request = new DesktopDto
        {
            Way = (target.Way as RemoteDesktopWay)?.Handle ?? 0,
            Host = target.Host,
            Port = target.Port,
            User = target.User,
            Password = target.Password,
            AllowUnprotected = target.AllowUnprotected,
        };
        RpcReply reply = await channel.CallAsync(Ask.DesktopVnc, 0, RpcReply.Of(request, RemoteJsonContext.Default.DesktopDto).Value, default, cancellation).ConfigureAwait(false);
        return new RemoteVncDesktop(_desktops, channel, reply.Read(RemoteJsonContext.Default.DesktopDto));
    }

    public async Task<IMacScreenSession> MacScreenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, MacScreenWish wish, Func<int, int, IVideoDecoder>? decoders, CancellationToken cancellation)
    {
        RpcChannel channel = _channel();
        DesktopDto opened = await LogInAsync(Ask.DesktopMac, path, policy, request => (request.MaxWidth, request.FramesPerSecond) = (wish.MaxWidth, wish.FramesPerSecond),
            RemoteJsonContext.Default.DesktopDto, cancellation).ConfigureAwait(false);
        return new RemoteMacDesktop(_desktops, channel, opened);
    }

    public async Task MacLoginWindowAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, string? password, CancellationToken cancellation) =>
        await LogInAsync(Ask.MacLoginWindow, path, policy, request => request.Command = password, RemoteJsonContext.Default.AnswerDto, cancellation).ConfigureAwait(false);

    public async Task<ITerminalTransport> TelnetAsync(string host, int port, int columns, int rows, string? terminalType, CancellationToken cancellation) =>
        await OpenAsync(Ask.Telnet, new OpenDto { Host = host, Port = port, Columns = columns, Rows = rows, TerminalType = terminalType }, cancellation).ConfigureAwait(false);

    public async Task<ITerminalTransport> RawTcpAsync(string host, int port, CancellationToken cancellation) =>
        await OpenAsync(Ask.RawTcp, new OpenDto { Host = host, Port = port }, cancellation).ConfigureAwait(false);

    public async Task<ITerminalTransport> SerialAsync(string portName, SerialSettings settings, CancellationToken cancellation) =>
        await OpenAsync(Ask.Serial, new OpenDto { Host = portName, Serial = settings }, cancellation).ConfigureAwait(false);

    public async Task<ITerminalTransport> MoshAsync(string host, int port, string key, int columns, int rows, CancellationToken cancellation) =>
        await OpenAsync(Ask.Mosh, new OpenDto { Host = host, Port = port, Key = key, Columns = columns, Rows = rows }, cancellation).ConfigureAwait(false);

    public async Task<List<DiagnosticStep>> DiagnoseAsync(string address, int port, bool expectSsh, CancellationToken cancellation)
    {
        var about = new OpenDto { Host = address, Port = port, Key = expectSsh ? "ssh" : null };
        RpcReply reply = await _channel().CallAsync(Ask.Diagnose, 0, RpcReply.Of(about, RemoteJsonContext.Default.OpenDto).Value, default, cancellation).ConfigureAwait(false);
        return reply.Read(RemoteJsonContext.Default.ListDiagnosticStep);
    }

    public async Task<List<HostEntry>> ContainersAsync(bool kubernetes, CancellationToken cancellation)
    {
        RpcReply reply = await _channel().CallAsync(Ask.Containers, kubernetes ? 1 : 0, null, default, cancellation).ConfigureAwait(false);
        return reply.Read(RemoteJsonContext.Default.ListHostEntry);
    }

    public async Task<GeneratedKey> GenerateKeyAsync(SshKeyType type, string comment, string? passphrase, CancellationToken cancellation)
    {
        TextDto made = await KeyAsync(Ask.KeyNew, new TextDto { Text = comment, Lines = [type.ToString(), passphrase ?? string.Empty] }, cancellation).ConfigureAwait(false);
        return made.Lines is [var secret, var shown] ? new GeneratedKey(secret, shown) : throw new InvalidDataException("No key came back.");
    }

    public async Task<string> PublicKeyAsync(string privateKey, string? passphrase, string comment, CancellationToken cancellation) =>
        (await KeyAsync(Ask.KeyPublic, new TextDto { Text = comment, Lines = [privateKey, passphrase ?? string.Empty] }, cancellation).ConfigureAwait(false)).Text
        ?? throw new InvalidDataException("No key came back.");

    private async Task<TextDto> KeyAsync(string method, TextDto about, CancellationToken cancellation)
    {
        RpcReply reply = await _channel().CallAsync(method, 0, RpcReply.Of(about, RemoteJsonContext.Default.TextDto).Value, default, cancellation).ConfigureAwait(false);
        return reply.Read(RemoteJsonContext.Default.TextDto);
    }

    public async Task<ITerminalTransport> ShellAsync(string commandLine, int columns, int rows, string? directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancellation) =>
        await OpenAsync(Ask.Shell, new OpenDto { Host = commandLine, Columns = columns, Rows = rows, Directory = directory, Environment = environment.ToDictionary() }, cancellation).ConfigureAwait(false);

    private async Task<RemoteTerminal> OpenAsync(string method, OpenDto request, CancellationToken cancellation)
    {
        RpcChannel channel = _channel();
        RpcReply reply = await channel.CallAsync(method, 0, RpcReply.Of(request, RemoteJsonContext.Default.OpenDto).Value, default, cancellation).ConfigureAwait(false);
        return new RemoteTerminal(channel, reply.Read(RemoteJsonContext.Default.TerminalDto));
    }

    private static HopDto Hop(SshEndpoint endpoint) => new()
    {
        Host = endpoint.Host,
        Port = endpoint.Port,
        User = endpoint.User,
        Password = endpoint.Password,
        PrivateKeyPath = endpoint.PrivateKeyPath,
        KeyPassphrase = endpoint.KeyPassphrase,
        UseAgent = endpoint.UseAgent,
        PrivateKeyText = endpoint.PrivateKeyText,
        Proxy = endpoint.Proxy is { } proxy ? new ProxyDto { Kind = proxy.Kind, Host = proxy.Host, Port = proxy.Port, User = proxy.User, Password = proxy.Password, Command = proxy.Command } : null,
        KeepAliveSeconds = endpoint.KeepAlive?.TotalSeconds,
        OneTimeKey = endpoint.OneTimeKey,
        UseKerberos = endpoint.UseKerberos,
        KeyIsPinned = endpoint.KeyIsPinned,
        Asks = endpoint.Asker is not null,
    };

    internal static CommandResult Result(CommandResultDto result) =>
        new(result.ExitCode, result.Output, result.Error, TimeSpan.FromSeconds(result.Seconds), result.Failure);

    private static RpcReply Reply(AnswerDto answer) => RpcReply.Of(answer, RemoteJsonContext.Default.AnswerDto);
}
