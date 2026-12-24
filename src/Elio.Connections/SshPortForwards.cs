using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Elio.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>
/// What makes two forwards of a server the same one. A forward has no name of its own, and the objects of the library
/// are replaced whenever it is edited or synced, so a forward is known by what it says.
/// </summary>
public readonly record struct ForwardKey(ForwardKind Kind, string? BindAddress, int BindPort, string? TargetHost, int TargetPort)
{
    public static ForwardKey Of(PortForward forward) => new(forward.Kind, forward.BindAddress, forward.BindPort, forward.TargetHost, forward.TargetPort);
}

/// <summary>A forward that runs on a connection: what stops it, and where it listens.</summary>
/// <param name="Address">The address it listens on, on this computer. Null for a remote forward, which listens on the server.</param>
/// <param name="BoundPort">The port it listens on: the one the system or the server chose when the forward asked for port 0.</param>
internal sealed record StartedForward(ForwardedPort Port, IPAddress? Address, int BoundPort);

/// <summary>
/// Starts and stops the port forwards of a server on a connection that is already logged in. A terminal's connection
/// and a tunnel's both come here, so that a forward behaves the same wherever it runs.
/// </summary>
public static class SshPortForwards
{
    /// <summary>
    /// The address a forward listens on, when it is written as an address. Nothing and "*" stand for every address
    /// of the computer, as they do for OpenSSH. Null for a name, which is looked up when the forward starts.
    /// </summary>
    public static IPAddress? ListenAddress(string? written)
    {
        if (written is null) return null;
        if (written.Length == 0 || written == "*") return IPAddress.Any;

        // Brackets come off the way LibraryFile takes them off when it judges whether a forward opens a port to
        // others, so that the address judged there and the address bound here are the same one.
        return IPAddress.TryParse(written.Trim('[', ']'), out IPAddress? address) ? address : null;
    }

    /// <summary>
    /// Starts one forward on a connection. What it throws is that forward's own failure and leaves the connection as
    /// it was: a SocketException when the port cannot be listened on or a name is not found, an SshException when the
    /// server refuses or the connection is gone, an InvalidOperationException when the forward cannot be read.
    /// </summary>
    internal static StartedForward Start(SshClient client, PortForward forward)
    {
        (ForwardedPort port, IPAddress? address) = Create(forward);
        try
        {
            client.AddForwardedPort(port);
            port.Start();
        }
        catch (Exception ex)
        {
            // A port that was bound halfway would otherwise stay taken until the connection closes.
            Stop(client, port);

            // This is how SSH.NET says that the server answered no, in words about its own parameters. A connection
            // that broke or an answer that never came are kinds of their own and are passed on as they are.
            if (port is ForwardedPortRemote && ex.GetType() == typeof(SshException)) throw new InvalidOperationException(L.T("The server refused this port forward."), ex);
            throw;
        }

        return new StartedForward(port, address, BoundPort(port));
    }

    /// <summary>
    /// Stops a forward and closes what it listened on. Does not throw: a forward that will not stop belongs to a
    /// connection that is gone, and its ports went with it.
    /// </summary>
    internal static void Stop(SshClient client, ForwardedPort port)
    {
        try
        {
            client.RemoveForwardedPort(port);
        }
        catch (Exception ex) when (ex is SshException or SocketException or InvalidOperationException)
        {
            // The connection was already gone.
        }

        try
        {
            port.Dispose();
        }
        catch (Exception ex) when (ex is SshException or SocketException or InvalidOperationException)
        {
            // As above.
        }
    }

    // The forwards that terminals run, by the connection they run on. A terminal's forwards stay until its
    // connection closes, and the table lets go of a connection when nothing else holds it any more.
    private static readonly ConditionalWeakTable<SshClient, List<StartedForward>> OfTerminals = [];
    private static readonly Lock TerminalsGate = new();

    /// <summary>Notes a forward that a terminal's connection runs, for <see cref="ATerminalListensOn"/> to find.</summary>
    internal static void KeepForTerminal(SshClient client, StartedForward started)
    {
        lock (TerminalsGate) OfTerminals.GetOrCreateValue(client).Add(started);
    }

    /// <summary>
    /// Whether a terminal that is connected listens on this computer where this forward would. The port is then
    /// taken by Elio itself, and a tunnel that finds it taken can say so instead of blaming another program.
    /// </summary>
    public static bool ATerminalListensOn(PortForward forward)
    {
        // A remote forward listens on its server, where this computer cannot tell who has a port. And a forward
        // that leaves the port to the system never finds it taken.
        if (forward.Kind == ForwardKind.Remote || forward.BindPort <= 0) return false;

        IPAddress? wanted = ListenAddress(forward.BindAddress);
        lock (TerminalsGate)
        {
            foreach (KeyValuePair<SshClient, List<StartedForward>> terminal in OfTerminals)
            {
                // A forward of a connection that closed is no longer started, and holds no port.
                if (terminal.Value.Any(started => started.Address is { } has && started.BoundPort == forward.BindPort && Meet(has, wanted) && started.Port.IsStarted)) return true;
            }
        }

        return false;
    }

    // Two listeners are in each other's way when they are on the same address, or when one of them is on every
    // address. A name could be any address, so it is taken to be in the way.
    private static bool Meet(IPAddress has, IPAddress? wanted) =>
        wanted is null || has.Equals(wanted) || Every(has) || Every(wanted);

    private static bool Every(IPAddress address) => address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

    /// <summary>A forward as its line in the server's form, also when a file from elsewhere left parts of it out.</summary>
    internal static string Written(PortForward forward) =>
        forward.BindAddress is null || forward.TargetHost is null ? $"{forward.Kind} {forward.BindPort}" : forward.ToString();

    private static (ForwardedPort Port, IPAddress? Address) Create(PortForward forward)
    {
        // A forward out of a file from elsewhere need not hold what the server's form insists on. A missing address
        // is not read as "every address": only an address that was written opens a port to the network.
        bool readable = forward.BindAddress is not null && forward.BindPort is >= 0 and <= 65535;
        if (forward.Kind is ForwardKind.Local or ForwardKind.Remote) readable &= !string.IsNullOrEmpty(forward.TargetHost) && forward.TargetPort is >= 1 and <= 65535;
        else readable &= forward.Kind == ForwardKind.Dynamic;
        if (!readable) throw Unreadable(forward);

        try
        {
            // The address is settled here and handed on as an address, so that what is listened on is known
            // afterwards and can be shown as it is.
            IPAddress listen = ListenAddress(forward.BindAddress) ?? Lookup(forward.BindAddress!);
            return forward.Kind switch
            {
                ForwardKind.Local => (new ForwardedPortLocal(listen.ToString(), (uint)forward.BindPort, forward.TargetHost, (uint)forward.TargetPort), listen),

                // The server listens and this computer makes the connection, so this computer looks the target up.
                ForwardKind.Remote => (new ForwardedPortRemote(listen, (uint)forward.BindPort, Lookup(forward.TargetHost), (uint)forward.TargetPort), null),
                _ => (new ForwardedPortDynamic(listen.ToString(), (uint)forward.BindPort), listen),
            };
        }
        catch (ArgumentException)
        {
            // A name too long to look up, or an address nothing can be sent to. What .NET says about it is in terms
            // of its own parameters.
            throw Unreadable(forward);
        }
    }

    private static InvalidOperationException Unreadable(PortForward forward) => new(L.T("Could not read the port forward: {0}", Written(forward)));

    private static IPAddress Lookup(string name)
    {
        IPAddress[] found = Dns.GetHostAddresses(name);
        return found.Length > 0 ? found[0] : throw new SocketException((int)SocketError.HostNotFound);
    }

    private static int BoundPort(ForwardedPort port) => port switch
    {
        ForwardedPortLocal local => (int)local.BoundPort,
        ForwardedPortRemote remote => (int)remote.BoundPort,
        ForwardedPortDynamic socks => (int)socks.BoundPort,
        _ => 0,
    };
}
