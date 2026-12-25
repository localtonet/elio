using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using Elio.Core;
using Elio.Rdp;

namespace Elio.Tests;

/// <summary>
/// Closing a Remote Desktop connection must leave no failed read behind: an error nobody has looked at is written down
/// as one of Elio's own. These run the native library for real, against a stand-in for the server.
/// </summary>
public sealed class RdpClosingTests
{
    private const int ChooseTls = 1, ChooseNla = 2;

    [Fact]
    public async Task ClosingAnOpenDesktop_LeavesNoErrorBehind()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IReadOnlyList<Exception> left = await LeftBehindAsync(async () =>
        {
            using var server = new Server(limit.Token);
            Task serving = server.OpenDesktopAsync();
            IRdpSession session = await new IronRdpConnector().ConnectAsync(server.Target, _ => Task.FromResult(true), limit.Token);
            session.Start();

            // Long enough to be waiting for the next picture, as an open desktop is nearly all the time.
            await Task.Delay(300, limit.Token);
            Assert.False(session.Completion.IsCompleted);

            await session.DisposeAsync();
            await session.Completion;
            await serving;
        });

        Assert.Empty(left);
    }

    [Fact]
    public async Task GivingUpDuringTheLogin_LeavesNoErrorBehind()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IReadOnlyList<Exception> left = await LeftBehindAsync(async () =>
        {
            using var server = new Server(limit.Token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            Task serving = server.NeverAnswerTheLoginAsync(cancel);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new IronRdpConnector().ConnectAsync(server.Target, _ => Task.FromResult(true), cancel.Token));
            await serving;
        });

        Assert.Empty(left);
    }

    [Fact]
    public async Task GivingUpBeforeTheServerHasAnswered_LeavesNoErrorBehind()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IReadOnlyList<Exception> left = await LeftBehindAsync(async () =>
        {
            using var server = new Server(limit.Token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            Task serving = server.NeverAnswerAsync(cancel);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new IronRdpConnector().ConnectAsync(server.Target, _ => Task.FromResult(true), cancel.Token));
            await serving;
        });

        Assert.Empty(left);
    }

    // The errors of tasks that failed during the work and that nobody looked at. They show when the tasks are collected.
    private static async Task<IReadOnlyList<Exception>> LeftBehindAsync(Func<Task> work)
    {
        // What earlier tests left is not what is asked about here.
        Collect();

        var left = new ConcurrentQueue<Exception>();
        void Note(object? sender, UnobservedTaskExceptionEventArgs e) => left.Enqueue(e.Exception);
        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            await RunAsync(work);
            for (int round = 0; round < 10 && left.IsEmpty; round++)
            {
                await Task.Delay(50);
                Collect();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }

        return [.. left];
    }

    // In a method of its own, so that nothing of the work is still held on to when it is time to collect.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunAsync(Func<Task> work) => await work();

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    /// <summary>As much of a Remote Desktop server as it takes to be connected to. It shows nothing and never hangs up first.</summary>
    private sealed class Server : IDisposable
    {
        private const ushort UserChannel = 1007, IoChannel = 1003;

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationToken _limit;

        public Server(CancellationToken limit)
        {
            _limit = limit;
            _listener.Start();
        }

        public RdpTarget Target =>
            new(IPAddress.Loopback.ToString(), ((IPEndPoint)_listener.LocalEndpoint).Port, "someone", "not-a-real-password", 800, 600) { AllowWithoutNla = true };

        public void Dispose() => _listener.Dispose();

        /// <summary>Takes the request for a connection, has the client give up, and waits for it to hang up.</summary>
        public async Task NeverAnswerAsync(CancellationTokenSource client)
        {
            using TcpClient connection = await _listener.AcceptTcpClientAsync(_limit);
            await ReadFrameAsync(connection.GetStream());
            await client.CancelAsync();
            await UntilHungUpAsync(connection.GetStream());
        }

        /// <summary>Goes as far as the first message of the login, has the client give up, and waits for it to hang up.</summary>
        public async Task NeverAnswerTheLoginAsync(CancellationTokenSource client)
        {
            using TcpClient connection = await _listener.AcceptTcpClientAsync(_limit);
            await using SslStream secure = await SecureAsync(connection, ChooseNla);
            Assert.True(await secure.ReadAsync(new byte[4096], _limit) > 0);

            // The client reads on once it has written, and is to be found reading.
            await Task.Delay(200, _limit);
            await client.CancelAsync();
            await UntilHungUpAsync(secure);
        }

        /// <summary>Takes a client all the way to an open desktop, and waits for it to hang up.</summary>
        public async Task OpenDesktopAsync()
        {
            using TcpClient connection = await _listener.AcceptTcpClientAsync(_limit);
            await using SslStream secure = await SecureAsync(connection, ChooseTls);
            await SendAsync(secure, ConnectResponse(ChannelCount(await ReadFrameAsync(secure))));

            for (int sent = 0; sent < 2;)
            {
                byte[] frame = await ReadFrameAsync(secure);
                switch (frame[7])
                {
                    // Attach User Request.
                    case 0x28:
                        await SendAsync(secure, [0x2E, 0x00, .. Big(UserChannel - 1001)]);
                        break;

                    // Channel Join Request: the channel is its last two bytes.
                    case 0x38:
                        await SendAsync(secure, [0x3E, 0x00, .. Big(UserChannel - 1001), .. frame[^2..], .. frame[^2..]]);
                        break;

                    // Send Data Request: who is logging in, and then what the client can do.
                    case 0x64 when sent++ == 0:
                        await SendAsync(secure, Data(NoLicenseNeeded));
                        await SendAsync(secure, Data(DemandActive(800, 600)));
                        break;
                    case 0x64:
                        await SendAsync(secure, Data(ShareData(0x1F, [0x01, 0x00, .. Little(UserChannel)])));
                        await SendAsync(secure, Data(ShareData(0x14, [0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00])));
                        await SendAsync(secure, Data(ShareData(0x14, [0x02, 0x00, .. Little(UserChannel), 0xEA, 0x03, 0x00, 0x00])));
                        await SendAsync(secure, Data(ShareData(0x28, [0x00, 0x00, 0x00, 0x00, 0x03, 0x00, 0x04, 0x00])));
                        break;
                }
            }

            await UntilHungUpAsync(secure);
        }

        private async Task<SslStream> SecureAsync(TcpClient connection, byte protocol)
        {
            NetworkStream plain = connection.GetStream();
            await ReadFrameAsync(plain);
            await plain.WriteAsync(new byte[] { 0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00, 0x02, 0x00, 0x08, 0x00, protocol, 0x00, 0x00, 0x00 }, _limit);

            using X509Certificate2 certificate = RdpConnectorTests.MakeCertificate();
            var secure = new SslStream(plain);
            await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, _limit);
            return secure;
        }

        private async Task<byte[]> ReadFrameAsync(Stream stream)
        {
            var header = new byte[4];
            await stream.ReadExactlyAsync(header, _limit);
            var frame = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2))];
            header.CopyTo(frame, 0);
            await stream.ReadExactlyAsync(frame.AsMemory(4), _limit);
            return frame;
        }

        private async Task UntilHungUpAsync(Stream stream)
        {
            var buffer = new byte[4096];
            try
            {
                while (await stream.ReadAsync(buffer, _limit) > 0)
                {
                }
            }
            catch (IOException)
            {
            }
        }

        private async Task SendAsync(Stream stream, byte[] message)
        {
            byte[] frame = [0x03, 0x00, .. Big(message.Length + 7), 0x02, 0xF0, 0x80, .. message];
            await stream.WriteAsync(frame, _limit);
        }

        // How many channels the client asks for: a block of its settings (CS_NET), which follow the letters "Duca" and a length.
        private static int ChannelCount(byte[] connectInitial)
        {
            int at = connectInitial.AsSpan().IndexOf("Duca"u8) + 6;
            while (BinaryPrimitives.ReadUInt16LittleEndian(connectInitial.AsSpan(at)) != 0xC003)
                at += BinaryPrimitives.ReadUInt16LittleEndian(connectInitial.AsSpan(at + 2));
            return BinaryPrimitives.ReadInt32LittleEndian(connectInitial.AsSpan(at + 4));
        }

        private static byte[] ConnectResponse(int channels)
        {
            byte[] ids = [.. Enumerable.Range(IoChannel + 1, channels).SelectMany(id => Little(id)), .. new byte[channels % 2 * 2]];
            byte[] settings =
            [
                0x01, 0x0C, 0x08, 0x00, 0x04, 0x00, 0x08, 0x00,
                0x03, 0x0C, .. Little(8 + ids.Length), .. Little(IoChannel), .. Little(channels), .. ids,
                0x02, 0x0C, 0x0C, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            ];
            byte[] conference =
            [
                0x00, 0x05, 0x00, 0x14, 0x7C, 0x00, 0x01, 0x2A,
                0x14, 0x76, 0x0A, 0x01, 0x01, 0x00, 0x01, 0xC0, 0x00, 0x4D, 0x63, 0x44, 0x6E, .. Long(settings.Length), .. settings,
            ];
            byte[] parameters =
            [
                0x02, 0x01, 0x22, 0x02, 0x01, 0x03, 0x02, 0x01, 0x00, 0x02, 0x01, 0x01,
                0x02, 0x01, 0x00, 0x02, 0x01, 0x01, 0x02, 0x03, 0x00, 0xFF, 0xF8, 0x02, 0x01, 0x02,
            ];
            byte[] body = [0x0A, 0x01, 0x00, 0x02, 0x01, 0x00, 0x30, (byte)parameters.Length, .. parameters, 0x04, 0x82, .. Big(conference.Length), .. conference];
            return [0x7F, 0x66, 0x82, .. Big(body.Length), .. body];
        }

        private static readonly byte[] NoLicenseNeeded =
        [
            0x80, 0x00, 0x00, 0x00, 0xFF, 0x03, 0x10, 0x00, 0x07, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00,
        ];

        private static byte[] DemandActive(int width, int height)
        {
            byte[] capabilities =
            [
                0x02, 0x00, 0x00, 0x00,
                0x01, 0x00, 0x18, 0x00, 0x01, 0x00, 0x03, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x1D, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x01,
                0x02, 0x00, 0x1C, 0x00, 0x20, 0x00, 0x01, 0x00, 0x01, 0x00, 0x01, 0x00, .. Little(width), .. Little(height), 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00,
            ];
            return ShareControl(0x11, [0xEA, 0x03, 0x01, 0x00, 0x04, 0x00, .. Little(capabilities.Length), .. "RDP\0"u8, .. capabilities, 0x00, 0x00, 0x00, 0x00]);
        }

        private static byte[] ShareData(byte type, byte[] body) =>
            ShareControl(0x17, [0xEA, 0x03, 0x01, 0x00, 0x00, 0x01, .. Little(body.Length + 4), type, 0x00, 0x00, 0x00, .. body]);

        private static byte[] ShareControl(byte type, byte[] body) => [.. Little(body.Length + 6), type, 0x00, 0xEA, 0x03, .. body];

        // Send Data Indication, on the channel everything but the extras goes over.
        private static byte[] Data(byte[] body) => [0x68, 0x00, 0x01, .. Big(IoChannel), 0x70, .. Long(body.Length), .. body];

        private static byte[] Long(int length) => Big(length | 0x8000);

        private static byte[] Big(int value) => [(byte)(value >> 8), (byte)value];

        private static byte[] Little(int value) => [(byte)value, (byte)(value >> 8)];
    }
}
