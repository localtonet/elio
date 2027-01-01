using Elio.Core;
using Elio.Terminal;
using Renci.SshNet;

namespace Elio.Connections;

/// <summary>A terminal over SSH, and what can be asked of the server over the same connection.</summary>
public interface ISshTerminal : ITerminalTransport
{
    /// <summary>Forwards that could not be set up, for example because the port is taken.</summary>
    IReadOnlyList<string> ForwardProblems { get; }

    /// <summary>Which system the server runs.</summary>
    Task<ServerSystem> ReadSystemAsync(CancellationToken cancellation);

    /// <summary>The commands the server has, for suggestions while typing.</summary>
    Task<string> ReadCommandNamesAsync(CancellationToken cancellation);

    /// <summary>The last commands the server's shell remembers.</summary>
    Task<string[]> ReadShellHistoryAsync(int lines, CancellationToken cancellation);

    /// <summary>How busy and how full the server is, or null where it does not say.</summary>
    Task<ServerStatus?> ReadStatusAsync(CancellationToken cancellation);

    /// <summary>Runs one command beside the shell and gives back what it printed, or null where that cannot be done.</summary>
    Task<CommandResult?> RunCommandAsync(string command, int most, CancellationToken cancellation);

    /// <summary>The server's files through commands beside this shell, as the user who is logged in here. It ends with this terminal.</summary>
    IShellFiles Files { get; }
}

/// <summary>
/// Makes the connections the window asks for. The window never opens one itself: here they are made on this computer,
/// and in the web version this is where they are asked of the program that serves the browser, which has the network
/// that a browser does not. A new kind of connection is added here, and then the web version cannot be built without it.
/// </summary>
public interface IConnector
{
    Task<ISshTerminal> SshTerminalAsync(IReadOnlyList<SshEndpoint> path, int columns, int rows, HostKeyPolicy policy, IReadOnlyList<PortForward>? forwards, SshShellOptions? options, CancellationToken cancellation);

    /// <summary>A connection for files over SFTP.</summary>
    Task<FileConnection> SftpAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation);

    /// <summary>A connection for files over FTP, and the certificate the server showed, if it showed one.</summary>
    Task<(FileConnection Files, HostKeyInfo? Certificate)> FtpAsync(FtpTarget target, CancellationToken cancellation);

    /// <summary>
    /// Whether <see cref="FtpAsync"/> itself lets several connections use the same logins. Where it does not, whoever
    /// asks does that (<see cref="FtpSharing"/>).
    /// </summary>
    bool SharesFtpLogins { get; }

    /// <summary>A connection that carries port forwards and nothing else.</summary>
    Task<ITunnelConnection> TunnelAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation);

    Task<CommandResult> RunSshAsync(IReadOnlyList<SshEndpoint> path, string command, HostKeyPolicy policy, CancellationToken cancellation);

    // Remote Desktop has its own connector, RdpSupport.Connector, as only some builds carry the library for it.

    /// <summary>A way through SSH to a desktop's port on the far computer.</summary>
    Task<IDesktopWay> DesktopWayAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, int port, CancellationToken cancellation);

    Task<IVncSession> VncAsync(VncTarget target, CancellationToken cancellation);

    /// <param name="decoders">What turns the Mac's video into pictures here. A browser is sent pictures and needs none.</param>
    Task<IMacScreenSession> MacScreenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, MacScreenWish wish, Func<int, int, IVideoDecoder>? decoders, CancellationToken cancellation);

    /// <summary>Puts the helper on a Mac where it can show the login window, with sudo.</summary>
    Task MacLoginWindowAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, string? password, CancellationToken cancellation);

    Task<ITerminalTransport> TelnetAsync(string host, int port, int columns, int rows, string? terminalType, CancellationToken cancellation);

    Task<ITerminalTransport> RawTcpAsync(string host, int port, CancellationToken cancellation);

    Task<ITerminalTransport> SerialAsync(string portName, SerialSettings settings, CancellationToken cancellation);

    Task<ITerminalTransport> MoshAsync(string host, int port, string key, int columns, int rows, CancellationToken cancellation);

    /// <summary>A connection for files through the server's own commands.</summary>
    /// <param name="sudo">Who to work as, or null for the user who logs in.</param>
    Task<IShellFiles> ShellFilesAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, ShellSudo? sudo, CancellationToken cancellation);

    /// <summary>How far a connection to an address gets, from the computer that makes the connections.</summary>
    Task<List<DiagnosticStep>> DiagnoseAsync(string address, int port, bool expectSsh, CancellationToken cancellation);

    /// <summary>Shells into the containers Docker runs on the computer that makes the connections, or into the pods kubectl points at there.</summary>
    Task<List<HostEntry>> ContainersAsync(bool kubernetes, CancellationToken cancellation);

    /// <summary>A new key pair. A browser cannot make one itself.</summary>
    Task<GeneratedKey> GenerateKeyAsync(SshKeyType type, string comment, string? passphrase, CancellationToken cancellation);

    /// <summary>The public half of a private key, which also tells whether it can be read at all.</summary>
    Task<string> PublicKeyAsync(string privateKey, string? passphrase, string comment, CancellationToken cancellation);

    /// <summary>A shell on the computer that makes the connections.</summary>
    Task<ITerminalTransport> ShellAsync(string commandLine, int columns, int rows, string? directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancellation);
}

/// <summary>The connections made by this program itself.</summary>
public sealed class LocalConnector : IConnector
{
    public bool SharesFtpLogins => false;

    public async Task<ITunnelConnection> TunnelAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation) =>
        await SshTunnelConnection.OpenAsync(path, policy, cancellation).ConfigureAwait(false);

    public async Task<FileConnection> SftpAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, CancellationToken cancellation) =>
        await SftpConnection.ConnectAsync(path, policy, cancellation).ConfigureAwait(false);

    public async Task<(FileConnection Files, HostKeyInfo? Certificate)> FtpAsync(FtpTarget target, CancellationToken cancellation)
    {
        FtpConnection connection = await FtpConnection.ConnectAsync(target, cancellation).ConfigureAwait(false);
        return (connection, connection.Certificate);
    }

    public async Task<ISshTerminal> SshTerminalAsync(IReadOnlyList<SshEndpoint> path, int columns, int rows, HostKeyPolicy policy, IReadOnlyList<PortForward>? forwards, SshShellOptions? options, CancellationToken cancellation) =>
        await SshTransport.ConnectAsync(path, columns, rows, policy, forwards, options, cancellation).ConfigureAwait(false);

    public Task<CommandResult> RunSshAsync(IReadOnlyList<SshEndpoint> path, string command, HostKeyPolicy policy, CancellationToken cancellation) =>
        SshCommandRunner.RunAsync(path, command, policy, cancellation);

    public async Task<IDesktopWay> DesktopWayAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, int port, CancellationToken cancellation) =>
        await SshTunnel.OpenAsync(path, policy, port, cancellation).ConfigureAwait(false);

    public async Task<IVncSession> VncAsync(VncTarget target, CancellationToken cancellation) =>
        await VncConnector.ConnectAsync(target, cancellation).ConfigureAwait(false);

    public async Task<IMacScreenSession> MacScreenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, MacScreenWish wish, Func<int, int, IVideoDecoder>? decoders, CancellationToken cancellation)
    {
        if (decoders is null) throw new NotSupportedException(L.T("Remote Desktop is not available on this device yet."));
        MacScreenLink link = await MacScreenLauncher.StartAsync(path, policy, wish, cancellation).ConfigureAwait(false);
        return new MacScreenSession(link, decoders);
    }

    public Task MacLoginWindowAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, string? password, CancellationToken cancellation) =>
        MacLoginWindow.InstallAsync(path, policy, password, cancellation);

    public async Task<ITerminalTransport> TelnetAsync(string host, int port, int columns, int rows, string? terminalType, CancellationToken cancellation) =>
        await TelnetTransport.ConnectAsync(host, port, columns, rows, terminalType, cancellation).ConfigureAwait(false);

    public async Task<ITerminalTransport> RawTcpAsync(string host, int port, CancellationToken cancellation) =>
        await RawTcpTransport.ConnectAsync(host, port, cancellation).ConfigureAwait(false);

    public async Task<ITerminalTransport> SerialAsync(string portName, SerialSettings settings, CancellationToken cancellation) =>
        await SerialTransport.OpenAsync(portName, settings, cancellation).ConfigureAwait(false);

    public async Task<ITerminalTransport> MoshAsync(string host, int port, string key, int columns, int rows, CancellationToken cancellation) =>
        await Task.Run(() => MoshTransport.Connect(host, port, key, columns, rows), cancellation).ConfigureAwait(false);

    public async Task<IShellFiles> ShellFilesAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, ShellSudo? sudo, CancellationToken cancellation) =>
        await ShellConnection.ConnectAsync(path, policy, sudo, cancellation).ConfigureAwait(false);

    public Task<List<DiagnosticStep>> DiagnoseAsync(string address, int port, bool expectSsh, CancellationToken cancellation) =>
        ConnectionDiagnostics.RunAsync(address, port, cancellation, expectSsh: expectSsh);

    public Task<List<HostEntry>> ContainersAsync(bool kubernetes, CancellationToken cancellation) =>
        kubernetes ? KubernetesPods.ListAsync(cancellation) : DockerContainers.ListAsync(cancellation);

    // Off the window's thread: an RSA key of this size takes a few seconds to find.
    public Task<GeneratedKey> GenerateKeyAsync(SshKeyType type, string comment, string? passphrase, CancellationToken cancellation) =>
        Task.Run(() => SshKeys.Generate(type, comment, passphrase), cancellation);

    // At once, so that a form can be checked while it is being closed.
    public Task<string> PublicKeyAsync(string privateKey, string? passphrase, string comment, CancellationToken cancellation)
    {
        try
        {
            return Task.FromResult(SshKeys.PublicLine(privateKey, passphrase, comment));
        }
        catch (SecurityKeyFileException)
        {
            return Task.FromException<string>(new KeyOnSecurityKeyException());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Task.FromException<string>(ex);
        }
    }

    public async Task<ITerminalTransport> ShellAsync(string commandLine, int columns, int rows, string? directory, IReadOnlyDictionary<string, string> environment, CancellationToken cancellation) =>
        await Task.Run(() => LocalShellTransport.Start(commandLine, columns, rows, directory, new Dictionary<string, string>(environment)), cancellation).ConfigureAwait(false);
}
