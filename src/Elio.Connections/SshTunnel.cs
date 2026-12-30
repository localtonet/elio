using System.Net;
using System.Net.Sockets;
using Elio.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>
/// A port of a server's own loopback interface, reached from this computer through the SSH connection to it. Only
/// Elio can connect to the end here, with <see cref="ConnectAsync"/>, unless it was opened for another program of this
/// computer. Disposing closes both ends.
/// </summary>
/// <remarks>
/// Every program and every user of a computer can connect to a port on its loopback interface. What listens on the
/// server may ask for no password, since only the server itself is meant to reach it, so whoever got in here would have
/// the desktop at the other end.
/// </remarks>
public sealed class SshTunnel : IDesktopWay
{
    private readonly SshChain _chain;
    private readonly ForwardedPortLocal _forward;

    // The ports that connections of Elio's own come from, each until it has been let in.
    private readonly HashSet<uint> _own = [];

    private SshTunnel(SshChain chain, ForwardedPortLocal forward)
    {
        _chain = chain;
        _forward = forward;
    }

    public int LocalPort => (int)_forward.BoundPort;

    /// <summary>
    /// An address of this computer's own for one server, never 127.0.0.1. Windows' Remote Desktop refuses that one,
    /// and keeps logins and certificates by the address, so each server has its own.
    /// </summary>
    public static string LoopbackFor(Guid server)
    {
        byte[] bytes = server.ToByteArray();
        return $"127.{bytes[0]}.{bytes[1]}.{2 + bytes[2] % 253}";
    }

    /// <param name="port">The port on the server.</param>
    /// <param name="listen">The address of this computer the end here is on, for a program that connects to it by itself. Null when only Elio does.</param>
    public static async Task<SshTunnel> OpenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, int port, CancellationToken cancellation, string? listen = null)
    {
        SshChain chain = await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false);
        try
        {
            var forward = new ForwardedPortLocal(listen ?? "127.0.0.1", "127.0.0.1", (uint)port);
            var tunnel = new SshTunnel(chain, forward);
            if (listen is null) forward.RequestReceived += tunnel.LetIn;
            chain.Last.AddForwardedPort(forward);
            forward.Start();
            return tunnel;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    /// <summary>Connects to the port on the server. This can be done any number of times.</summary>
    /// <param name="client">Not connected yet, and still the caller's to dispose of, whatever comes of this.</param>
    public async Task ConnectAsync(TcpClient client, CancellationToken cancellation)
    {
        // What a connection is told by is the port it comes from, so that has to be settled, and known, before there is one.
        client.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        uint from = (uint)((IPEndPoint)client.Client.LocalEndPoint!).Port;
        lock (_own) _own.Add(from);
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, LocalPort, cancellation).ConfigureAwait(false);
        }
        catch
        {
            lock (_own) _own.Remove(from);
            throw;
        }
    }

    /// <summary>Whether the server says that it is a Mac. False as well when it says nothing within a few seconds.</summary>
    public async Task<bool> IsMacAsync(CancellationToken cancellation)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using SshCommand command = _chain.Last.CreateCommand(ServerSystems.Command);
            await command.ExecuteAsync(patience.Token).ConfigureAwait(false);
            return ServerSystems.Read(command.Result) == ServerSystem.Mac;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// The clipboard of the desktop that the VNC server at the other end shows, for more than the text VNC itself can
    /// carry. Null where that is not to be had: only a desktop with X11 has one that can be reached, and only for the user
    /// whose desktop it is.
    /// </summary>
    /// <param name="shown">The desktop that the tunnel leads to.</param>
    public async Task<XClipboard?> OpenClipboardAsync(ShownDesktop shown, CancellationToken cancellation)
    {
        try
        {
            return await XDisplays.OpenClipboardAsync(_chain.Last, (int)_forward.Port, shown, cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            // The server runs no commands, or the connection is gone, and then the desktop is too.
            return null;
        }
    }

    /// <summary>
    /// Makes an empty folder on the server for files that are pasted there, which nobody but the user can look into.
    /// Whoever pastes a file makes a copy of it, so the folders of earlier days are taken away.
    /// </summary>
    /// <returns>Its path, or null when none can be made.</returns>
    public async Task<string?> MakePasteFolderAsync(CancellationToken cancellation)
    {
        // Not /tmp, which is in the memory on many computers. It holds no single quote, so it can be wrapped in them for
        // any login shell. What is taken away has exactly the names that mktemp gives, so a folder of the user's own stays,
        // and the slashes at the end have find look into a place that is only a link.
        const string Make =
            "umask 077; find /var/tmp/ \"$HOME/.cache/\" \"$HOME/\" -maxdepth 1 -type d -name \"elio-paste-????????\" -user \"$(id -u)\" -mtime +0 -exec rm -rf {} + 2>/dev/null; " +
            "for d in /var/tmp \"$HOME/.cache\" \"$HOME\"; do f=$(mktemp -d \"$d/elio-paste-XXXXXXXX\" 2>/dev/null) && echo \"folder $f\" && break; done";
        using SshCommand command = _chain.Last.CreateCommand("sh -c '" + Make + "'");
        await command.ExecuteAsync(cancellation).ConfigureAwait(false);
        return command.Result.Split('\n').LastOrDefault(line => line.StartsWith("folder /", StringComparison.Ordinal))?["folder ".Length..].TrimEnd();
    }

    // An error in here is what has the library close a connection again before the server hears of it.
    private void LetIn(object? sender, PortForwardEventArgs from)
    {
        lock (_own)
        {
            if (from.OriginatorHost == "127.0.0.1" && _own.Remove(from.OriginatorPort)) return;
        }

        throw new SshException("Only Elio itself may connect to this port.");
    }

    public void Dispose() => _chain.Dispose();
}
