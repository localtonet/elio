using Renci.SshNet;

namespace Elio.Connections;

/// <summary>
/// A port of a server's own loopback interface, reached from this computer through the SSH connection to it. Only
/// this computer can connect to the end here, and disposing closes both.
/// </summary>
public sealed class SshTunnel : IDisposable
{
    private readonly SshChain _chain;
    private readonly ForwardedPortLocal _forward;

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
    /// <param name="listen">The address of this computer the end here is on.</param>
    public static async Task<SshTunnel> OpenAsync(IReadOnlyList<SshEndpoint> path, HostKeyPolicy policy, int port, CancellationToken cancellation, string listen = "127.0.0.1")
    {
        SshChain chain = await SshChain.OpenAsync(path, policy, cancellation).ConfigureAwait(false);
        try
        {
            var forward = new ForwardedPortLocal(listen, "127.0.0.1", (uint)port);
            chain.Last.AddForwardedPort(forward);
            forward.Start();
            return new SshTunnel(chain, forward);
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    public void Dispose() => _chain.Dispose();
}
