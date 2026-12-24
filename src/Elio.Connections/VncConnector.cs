using System.Globalization;
using System.Net.Sockets;
using Elio.Core;

namespace Elio.Connections;

/// <summary>Connects to a VNC server and logs in, in the words of RFB 3.3, 3.7 or 3.8, whichever the server speaks.</summary>
/// <remarks>
/// Nothing secret is sent before it is clear what the server asks for. A question that only the user can answer ends the
/// connection with an exception that says so, and the answer is given to a new one: that way no server runs out of
/// patience behind a question that is still on screen.
/// </remarks>
public static class VncConnector
{
    /// <exception cref="VncLoginNeededException">The server asks for a login and the target has none.</exception>
    /// <exception cref="VncUnprotectedException">The server asks for nothing, and that was not agreed to.</exception>
    /// <exception cref="RdpLoginException">The server did not accept the login.</exception>
    /// <exception cref="VncNoAnswerException">Whatever is there ended the connection without a word.</exception>
    /// <exception cref="VncException">The server refused, or what it speaks is not VNC or not a kind of it Elio knows.</exception>
    /// <exception cref="TimeoutException">The server took too long.</exception>
    public static async Task<VncSession> ConnectAsync(VncTarget target, CancellationToken cancellation)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                limit.CancelAfter(VncLimits.Connect);
                try
                {
                    if (target.Connect is { } connect) await connect(client, limit.Token).ConfigureAwait(false);
                    else await client.ConnectAsync(target.Host, target.Port, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                {
                    throw NoAnswer(target, VncLimits.Connect);
                }
            }

            // An idle session sends nothing, so without this a server that went away would go unnoticed.
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

            // The handshake waits for the server at every step, which is not for the UI thread to do.
            return await Task.Run(() => Shake(target, client, cancellation), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static VncSession Shake(VncTarget target, TcpClient client, CancellationToken cancellation)
    {
        // Closing the connection is what ends a read that waits, whether the user gave up or the time did.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(target.Handshake);
        var close = limit.Token.UnsafeRegister(static open => ((TcpClient)open!).Dispose(), client);

        var reader = new VncReader(client.GetStream()) { Patience = target.HandshakeStep };
        try
        {
            VncSession session = Shake(target, client, reader);

            // Waits for a closing that is under way, so that it is known whether there was one.
            close.Dispose();
            cancellation.ThrowIfCancellationRequested();
            return limit.IsCancellationRequested ? throw NoAnswer(target, target.Handshake) : session;
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellation);
        }
        catch (Exception ex) when (limit.IsCancellationRequested && ex is IOException or ObjectDisposedException)
        {
            throw NoAnswer(target, target.Handshake);
        }
        catch (TimeoutException) when (!limit.IsCancellationRequested)
        {
            throw NoAnswer(target, target.HandshakeStep);
        }
        catch (EndOfStreamException ex)
        {
            throw new VncException(L.T("The other side closed the connection."), ex);
        }
        finally
        {
            close.Dispose();
        }
    }

    private static TimeoutException NoAnswer(VncTarget target, TimeSpan waited) =>
        new(L.T("{0}:{1} did not answer in {2:0} seconds.", target.Host, target.Port, waited.TotalSeconds));

    private static VncSession Shake(VncTarget target, TcpClient client, VncReader reader)
    {
        NetworkStream stream = client.GetStream();
        int version = ReadVersion(reader);
        stream.Write([.. "RFB 003.00"u8, (byte)('0' + version), (byte)'\n']);

        byte kind = version == 3 ? OnlyKind(reader) : OfferedKind(reader, target);
        if (kind == VncSecurity.None && !target.AllowUnprotected) throw new VncUnprotectedException();
        if (kind == VncSecurity.Password && target.Password is null) throw new VncLoginNeededException(needsUser: false);
        if (kind == VncSecurity.Apple && (target.Password is null || target.User.Length == 0)) throw new VncLoginNeededException(needsUser: true);

        if (version > 3) stream.WriteByte(kind);
        if (kind == VncSecurity.Password)
        {
            Span<byte> challenge = stackalloc byte[VncAuth.ChallengeLength];
            reader.ReadExactly(challenge);
            stream.Write(VncAuth.Answer(challenge, target.Password!));
        }
        else if (kind == VncSecurity.Apple)
        {
            stream.Write(ReadAppleExchange(reader, target));
        }

        // Some servers now ask whoever sits at them, and that takes as long as a person does.
        reader.Patience = null;

        // Before 3.8 a server that asked for nothing had nothing to say about it either.
        if (version == 8 || kind != VncSecurity.None) ReadVerdict(reader, version, kind != VncSecurity.None);

        // One of several who look at this desktop: the others stay connected.
        stream.WriteByte(1);

        int width = reader.ReadUInt16(), height = reader.ReadUInt16();

        // How the server keeps its pixels. The session asks for them in the way that suits it.
        reader.Skip(16);

        uint length = reader.ReadUInt32();
        if (length > VncLimits.LargestName) throw VncException.Unreadable("ServerInit");
        var name = new byte[length];
        reader.ReadExactly(name);
        return new VncSession(target, client, reader, width, height, VncText.Clean(name)) { Unprotected = kind == VncSecurity.None };
    }

    // Twelve letters, "RFB 003.008" and a line feed. The answer is the newest of the three versions that the server
    // knows as well; those that call themselves 4 or 5, or 3.889 as a Mac does, all know 3.8.
    private static int ReadVersion(VncReader reader)
    {
        Span<byte> greeting = stackalloc byte[12];
        try
        {
            reader.ReadExactly(greeting[..1]);
        }
        catch (EndOfStreamException ex)
        {
            throw new VncNoAnswerException(ex);
        }

        reader.ReadExactly(greeting[1..]);
        if (!greeting[..4].SequenceEqual("RFB "u8) || greeting[7] != '.' || greeting[11] != '\n'
            || !int.TryParse(greeting[4..7], NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            || !int.TryParse(greeting[8..11], NumberStyles.None, CultureInfo.InvariantCulture, out int minor)
            || major < 3)
        {
            throw new VncException(L.T("The server at this address does not speak VNC."));
        }

        return major > 3 || minor >= 8 ? 8 : minor == 7 ? 7 : 3;
    }

    // Before 3.7 the server says how to log in and leaves no choice.
    private static byte OnlyKind(VncReader reader)
    {
        uint kind = reader.ReadUInt32();
        return kind switch
        {
            0 => throw Refused(ReadReason(reader)),
            VncSecurity.None or VncSecurity.Password => (byte)kind,
            _ => throw CannotLogIn([kind]),
        };
    }

    private static byte OfferedKind(VncReader reader, VncTarget target)
    {
        int count = reader.ReadByte();
        if (count == 0) throw Refused(ReadReason(reader));

        var offered = new byte[count];
        reader.ReadExactly(offered);

        // An account is asked for by Macs alone, and only a name that was given says that it is wanted here. No password
        // at all comes last, so that a server which offers both is not entered as if it had none.
        if (target.User.Length > 0 && offered.Contains(VncSecurity.Apple)) return VncSecurity.Apple;
        byte[] known = [VncSecurity.Password, VncSecurity.Apple, VncSecurity.None];
        return known.FirstOrDefault(offered.Contains) is > 0 and byte kind ? kind : throw CannotLogIn([.. offered.Select(o => (uint)o)]);
    }

    private static byte[] ReadAppleExchange(VncReader reader, VncTarget target)
    {
        int generator = reader.ReadUInt16(), length = reader.ReadUInt16();
        if (length is < VncLimits.SmallestKeyExchange or > VncLimits.LargestKeyExchange) throw VncException.Unreadable("Diffie-Hellman");

        byte[] prime = new byte[length], theirs = new byte[length];
        reader.ReadExactly(prime);
        reader.ReadExactly(theirs);
        return VncAuth.AppleAnswer(generator, prime, theirs, target.User, target.Password!);
    }

    private static void ReadVerdict(VncReader reader, int version, bool loggedIn)
    {
        if (reader.ReadUInt32() == 0) return;

        // Older servers give no reason, they only close the connection.
        string reason = version == 8 ? ReadReason(reader) : string.Empty;
        if (!loggedIn) throw Refused(reason);
        throw new RdpLoginException(reason.Length > 0
            ? L.T("The server did not accept the login. It says: {0}", reason)
            : L.T("The server did not accept the login."));
    }

    // Some servers close the connection where a reason should be, which is no reason to say less than is known.
    private static string ReadReason(VncReader reader)
    {
        try
        {
            uint length = reader.ReadUInt32();
            var reason = new byte[Math.Min(length, VncLimits.LargestReason)];
            reader.ReadExactly(reason);
            return VncText.Clean(reason);
        }
        catch (EndOfStreamException)
        {
            return string.Empty;
        }
    }

    private static VncException Refused(string reason) => new(reason.Length > 0
        ? L.T("The server refused the connection. It says: {0}", reason)
        : L.T("The server refused the connection."));

    private static VncException CannotLogIn(IReadOnlyList<uint> offered) => new(L.T(
        "Elio cannot log in to this server, which offers only: {0}. Turn on the login with a VNC password in its settings.",
        string.Join(", ", offered.Select(VncSecurity.Name).Distinct().Take(10))));
}
