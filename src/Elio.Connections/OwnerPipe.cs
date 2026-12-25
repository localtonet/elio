using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Elio.Connections;

/// <summary>
/// How two copies of Elio on this computer reach each other: over a named pipe on Windows and a socket file elsewhere.
/// Only the user they run as can connect.
/// </summary>
public static partial class OwnerPipe
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// The address to listen at under a name of one's own: the name itself on Windows, and elsewhere the path of a socket in
    /// a folder that is this user's alone.
    /// </summary>
    /// <exception cref="IOException">There is no safe place for a socket.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    public static string AddressFor(string name) => OperatingSystem.IsWindows() ? name : Path.Combine(PrivateDirectory(), name + ".sock");

    /// <summary>Connects to whoever listens at an address.</summary>
    /// <returns>Null if nothing answers there.</returns>
    public static async Task<Stream?> ConnectAsync(string address, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", address, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.ConnectAsync((int)timeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
                return pipe;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            catch
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(address), limit.Token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // Nobody there, or not an address a socket can have.
            socket.Dispose();
            return null;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // The name of a socket can be worked out or seen by anyone, and /tmp is open to every user of the computer. One of
    // them could put a socket of their own there first and be sent everything that is meant for Elio. So the socket
    // goes into a folder nobody else can enter or change.
    [UnsupportedOSPlatform("windows")]
    private static string PrivateDirectory()
    {
        // The system makes this one for each user, and for that user alone.
        if (Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime && Directory.Exists(runtime)) return runtime;

        string directory = "/tmp/elio-" + geteuid().ToString(CultureInfo.InvariantCulture);
        Directory.CreateDirectory(directory, OwnerOnly);

        // Something of that name may have been there already, made by someone else. A link could lead anywhere.
        // Setting the permissions only works on a folder that is this user's own, which settles whose it is,
        // and it is looked at again afterwards in case it was swapped in between.
        var found = new DirectoryInfo(directory);
        if (found.LinkTarget is not null) throw new IOException($"'{directory}' is a link.");
        File.SetUnixFileMode(directory, OwnerOnly);
        found.Refresh();
        if (found.LinkTarget is not null || !found.Exists || found.UnixFileMode != OwnerOnly) throw new IOException($"'{directory}' is not private.");

        return directory;
    }

    [LibraryImport("libc")]
    private static partial uint geteuid();
}

/// <summary>The listening side of an <see cref="OwnerPipe"/>.</summary>
public sealed partial class OwnerPipeListener : IDisposable
{
    private const int PipeBuffer = 64 * 1024;

    private readonly Socket? _socket;
    private NamedPipeServerStream? _waiting;

    /// <summary>What to connect to, as <see cref="OwnerPipe.ConnectAsync"/> takes it.</summary>
    public string Address { get; }

    /// <param name="address">See <see cref="OwnerPipe.AddressFor"/>. It has to be this copy's own: a socket file that is found there is taken for one left by a copy that is gone.</param>
    /// <exception cref="IOException">It is not possible to listen there.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    /// <exception cref="SocketException">The same.</exception>
    public OwnerPipeListener(string address)
    {
        Address = address;
        if (OperatingSystem.IsWindows())
        {
            _waiting = CreatePipe();
            return;
        }

        File.Delete(address);
        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        // The file must never exist with wider permissions, not even for a moment, so they are narrowed
        // before it is made rather than after.
        uint before = umask(0x7F);
        try
        {
            _socket.Bind(new UnixDomainSocketEndPoint(address));
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
        finally
        {
            umask(before);
        }

        File.SetUnixFileMode(address, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _socket.Listen(16);
    }

    private NamedPipeServerStream CreatePipe() =>
        new(Address, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, PipeBuffer, PipeBuffer);

    /// <summary>Waits for the next one to connect.</summary>
    public async Task<Stream> AcceptAsync(CancellationToken cancellationToken)
    {
        if (_socket is not null) return new NetworkStream(await _socket.AcceptAsync(cancellationToken).ConfigureAwait(false), ownsSocket: true);

        NamedPipeServerStream pipe = _waiting ?? CreatePipe();
        _waiting = null;
        try
        {
            await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        // The next one is made before this one is served, so whoever connects right now finds a pipe.
        try
        {
            _waiting = CreatePipe();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again on the next round.
        }

        return pipe;
    }

    public void Dispose()
    {
        _waiting?.Dispose();
        if (_socket is null) return;

        _socket.Dispose();
        try
        {
            File.Delete(Address);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Whoever listens here next removes it.
        }
    }

    [LibraryImport("libc")]
    private static partial uint umask(uint mask);
}
