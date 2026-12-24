using System.Text;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>
/// Xmodem and Ymodem. Elio's sender runs against Elio's receiver over an in-memory connection on which the test
/// loses, damages and repeats what passes, and each of the two runs against an other side written by hand that says
/// exactly what the test wants said. Every wait is shortened, so that no test sits out the seconds a serial line is
/// given.
/// </summary>
public sealed class XmodemTests
{
    private const byte Soh = 0x01, Stx = 0x02, Eot = 0x04, Ack = 0x06, Backspace = 0x08, Nak = 0x15, Can = 0x18, Sub = 0x1A;
    private const byte WantCrc = (byte)'C', WantStream = (byte)'G';

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // For tests in which no wait is meant to run out: long enough that a busy machine cannot make one run out by
    // accident. The quiet after an EOT is the one wait such a test sits through, once a file.
    private static readonly ModemLimits Patient = new()
    {
        Answer = TimeSpan.FromSeconds(30),
        Invitation = TimeSpan.FromSeconds(30),
        Block = TimeSpan.FromSeconds(30),
        Gap = TimeSpan.FromSeconds(5),
        Quiet = TimeSpan.FromMilliseconds(25),
        Unheard = TimeSpan.FromMilliseconds(25),
    };

    // For tests in which the receiver has to miss something and ask again.
    private static readonly ModemLimits Hasty = new()
    {
        Answer = TimeSpan.FromSeconds(10),
        Invitation = TimeSpan.FromMilliseconds(80),
        Block = TimeSpan.FromMilliseconds(150),
        Gap = TimeSpan.FromMilliseconds(80),
        Quiet = TimeSpan.FromMilliseconds(25),
        Unheard = TimeSpan.FromMilliseconds(25),
    };

    // For tests in which one side waits for an other side that is not there.
    private static readonly ModemLimits Alone = new()
    {
        Answer = TimeSpan.FromMilliseconds(60),
        Invitation = TimeSpan.FromMilliseconds(20),
        Block = TimeSpan.FromMilliseconds(20),
        Gap = TimeSpan.FromMilliseconds(20),
        Quiet = TimeSpan.FromMilliseconds(10),
        Unheard = TimeSpan.FromMilliseconds(10),
    };

    // What Elio says when it gives up, and what lrzsz says. The last byte of Elio's is Ctrl+U, which empties a shell's line.
    private static readonly byte[] Goodbye = [.. Enumerable.Repeat(Can, 8), .. Enumerable.Repeat(Backspace, 8), 0x15];
    private static readonly byte[] LrzszGoodbye = [.. Enumerable.Repeat(Can, 10), .. Enumerable.Repeat(Backspace, 10)];

    private static string NotStarted => L.T("The other side did not start the transfer. Start its command first, such as rx, sx, rb or sb.");

    private static string OtherSideCancelled => L.T("The other side cancelled the transfer.");

    /// <summary>A file being received, which also notes whether room was ever set aside for it ahead of what arrived.</summary>
    private sealed class Kept : MemoryStream
    {
        public int Resized { get; private set; }

        public override void SetLength(long value)
        {
            Resized++;
            base.SetLength(value);
        }
    }

    private sealed class Host : IModemHost
    {
        public List<(string Name, long Size, DateTimeOffset? Modified)> Offered { get; } = [];

        public List<(Kept File, bool Complete)> Closed { get; } = [];

        public Func<string, long, Stream?> Accept { get; set; } = (_, _) => new Kept();

        /// <summary>Called with the bytes done so far, from inside the transfer.</summary>
        public Action<long>? OnProgress { get; set; }

        public TaskCompletionSource<string?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int FinishedCalls;

        public Task<Stream?> AcceptFileAsync(string name, long size, DateTimeOffset? modified, CancellationToken cancellation)
        {
            lock (Offered) Offered.Add((name, size, modified));
            return Task.FromResult(Accept(name, size));
        }

        public void FinishFile(Stream file, bool complete)
        {
            lock (Closed) Closed.Add(((Kept)file, complete));
        }

        public void ShowProgress(string name, long done, long total) => OnProgress?.Invoke(done);

        public void Finished(string? problem)
        {
            Interlocked.Increment(ref FinishedCalls);
            Done.TrySetResult(problem);
        }
    }

    /// <summary>What a transfer sent, for a test that plays the other side by hand.</summary>
    private sealed class Outbox
    {
        private readonly List<byte> _sent = [];
        private TaskCompletionSource _more = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
        {
            TaskCompletionSource told;
            lock (_sent)
            {
                _sent.AddRange(data.Span);
                told = _more;
                _more = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            told.TrySetResult();
            return ValueTask.CompletedTask;
        }

        public byte[] Sent
        {
            get
            {
                lock (_sent) return [.. _sent];
            }
        }

        public async Task<byte[]> WaitForAsync(Func<byte[], bool> condition)
        {
            using var limit = new CancellationTokenSource(Patience);
            while (true)
            {
                byte[] sent;
                Task more;
                lock (_sent) (sent, more) = ([.. _sent], _more.Task);

                if (condition(sent)) return sent;
                try
                {
                    await more.WaitAsync(limit.Token);
                }
                catch (OperationCanceledException)
                {
                    Assert.Fail($"The transfer never sent what was waited for. The last it sent: {Convert.ToHexString(sent.AsSpan(Math.Max(0, sent.Length - 48)))}");
                }
            }
        }

        /// <summary>Waits a moment for the transfer to say more than it had, without minding if it does not.</summary>
        public async Task GiveTimeAsync(int had, TimeSpan time)
        {
            Task more;
            lock (_sent)
            {
                if (_sent.Count > had) return;
                more = _more.Task;
            }

            await Task.WhenAny(more, Task.Delay(time));
        }
    }

    /// <summary>
    /// A sender and a receiver joined by an in-memory connection. What each says can be lost, damaged or said twice on
    /// its way, and all of it is kept for the test to look at.
    /// </summary>
    private sealed class Line
    {
        public Host Giving { get; } = new();

        public Host Taking { get; } = new();

        public Func<byte[], IEnumerable<byte[]>> ToReceiver { get; set; } = Whole;

        public Func<byte[], IEnumerable<byte[]>> ToSender { get; set; } = Whole;

        public List<byte[]> SaidBySender { get; } = [];

        public List<byte[]> SaidByReceiver { get; } = [];

        public ModemTransfer Sender { get; private set; } = null!;

        public ModemTransfer Receiver { get; private set; } = null!;

        public string? SenderProblem { get; private set; }

        public string? ReceiverProblem { get; private set; }

        /// <summary>The connection goes away under both of them.</summary>
        public void Break()
        {
            Sender.ConnectionEnded();
            Receiver.ConnectionEnded();
        }

        public async Task RunAsync(ModemProtocol protocol, IReadOnlyList<ModemFile> files, ModemLimits limits, ModemProtocol? takenAs = null)
        {
            var (near, far) = DuplexPipe.Create();
            using var stop = new CancellationTokenSource();
            Sender = ModemTransfer.Sending(protocol, files, (data, cancellation) => SayAsync(near, SaidBySender, ToReceiver, data, cancellation), Giving, limits);
            Receiver = ModemTransfer.Receiving(takenAs ?? protocol, (data, cancellation) => SayAsync(far, SaidByReceiver, ToSender, data, cancellation), Taking, limits);
            Task pumps = Task.WhenAll(PumpAsync(near, Sender, stop.Token), PumpAsync(far, Receiver, stop.Token));
            try
            {
                await Task.WhenAll(EndAsync(Sender), EndAsync(Receiver)).WaitAsync(Patience);
            }
            finally
            {
                await stop.CancelAsync();
                await pumps.WaitAsync(Patience);
                near.Dispose();
                far.Dispose();
            }

            SenderProblem = await Giving.Done.Task.WaitAsync(Patience);
            ReceiverProblem = await Taking.Done.Task.WaitAsync(Patience);
        }

        private static async ValueTask SayAsync(Stream end, List<byte[]> said, Func<byte[], IEnumerable<byte[]>> onTheWay, ReadOnlyMemory<byte> data, CancellationToken cancellation)
        {
            byte[] message = data.ToArray();
            lock (said) said.Add(message);
            foreach (byte[] piece in onTheWay(message)) await end.WriteAsync(piece, cancellation);
        }

        // What the terminal's read loop does: whatever the connection gives goes to the transfer that has it.
        private static async Task PumpAsync(Stream end, ModemTransfer into, CancellationToken stop)
        {
            byte[] buffer = new byte[4096];
            try
            {
                while (true)
                {
                    int count = await end.ReadAsync(buffer, stop);
                    if (count == 0) return;
                    await into.ReceiveAsync(buffer[..count], stop);
                }
            }
            catch (OperationCanceledException)
            {
                // The test is over.
            }
        }

        // Taking the leftovers is what lets go of a transfer that has ended, as the terminal does.
        private static async Task EndAsync(ModemTransfer transfer)
        {
            await transfer.RunAsync();
            transfer.TakeLeftovers();
        }
    }

    private static IEnumerable<byte[]> Whole(byte[] message) => [message];

    private static IEnumerable<byte[]> Lost(byte[] message) => [];

    private static IEnumerable<byte[]> Twice(byte[] message) => [message, message];

    private static IEnumerable<byte[]> Damaged(byte[] message)
    {
        byte[] copy = [.. message];
        copy[copy.Length / 2] ^= 0x10;
        return [copy];
    }

    /// <summary>Does something to the n-th message of a kind, and lets every other pass.</summary>
    private static Func<byte[], IEnumerable<byte[]>> Nth(int n, Func<byte[], bool> which, Func<byte[], IEnumerable<byte[]>> what)
    {
        int seen = 0;
        return message => which(message) && Interlocked.Increment(ref seen) == n ? what(message) : [message];
    }

    private static bool IsBlockNumbered(byte[] message, int number) => IsBlock(message) && message[1] == (byte)number;

    private static bool IsBlock(byte[] message) => message.Length > 3 && message[0] is Soh or Stx;

    // Every byte value, the ones the protocols give a meaning to included, many times over.
    private static byte[] Content(int length)
    {
        byte[] content = new byte[length];
        for (int i = 0; i < content.Length; i++) content[i] = (byte)((i * 7) + (i >> 8));
        return content;
    }

    private static ModemFile InMemory(string name, byte[] content, long? size = null, DateTimeOffset? modified = null) =>
        new(name, size ?? content.Length, modified, _ => Task.FromResult<Stream>(new MemoryStream(content)));

    private static byte[] Bytes(params byte[] values) => values;

    private static byte[] Padded(byte[] data, int size, byte with = Sub) => [.. data, .. Enumerable.Repeat(with, size - data.Length)];

    /// <summary>
    /// A block as it travels, put together here and not by the code under test: the byte that says its size, its
    /// number, the number with every bit turned over, the data, and the check.
    /// </summary>
    private static byte[] Block(int number, byte[] data, bool crc = true)
    {
        Assert.True(data.Length is 128 or 1024);
        var block = new List<byte>(data.Length + 5) { data.Length == 1024 ? Stx : Soh, (byte)number, (byte)~number };
        block.AddRange(data);
        if (crc)
        {
            ushort check = 0;
            foreach (byte b in data) check = ZmodemWire.Crc16(check, b);
            block.Add((byte)(check >> 8));
            block.Add((byte)check);
        }
        else
        {
            byte sum = 0;
            foreach (byte b in data) sum += b;
            block.Add(sum);
        }

        return [.. block];
    }

    /// <summary>The data of a Ymodem block 0, the way lrzsz fills it in.</summary>
    private static byte[] Announcement(string name, string details, int size = 128) =>
        Padded([.. Encoding.UTF8.GetBytes(name), 0, .. Encoding.ASCII.GetBytes(details)], size, with: 0);

    /// <summary>
    /// What a file is once Xmodem has carried it: itself, and the padding of its last block, which nothing tells apart
    /// from the file. The rest of a file goes in small blocks once no more than 896 bytes are left, as with lrzsz.
    /// </summary>
    private static byte[] AsXmodemLeavesIt(byte[] content, bool large)
    {
        int carried = 0;
        while (carried < content.Length) carried += large && content.Length - carried > 896 ? 1024 : 128;
        return Padded(content, carried);
    }

    private static byte[] Arrived(ModemProtocol protocol, byte[] content) => protocol switch
    {
        ModemProtocol.Xmodem => AsXmodemLeavesIt(content, large: false),
        ModemProtocol.Xmodem1K => AsXmodemLeavesIt(content, large: true),
        _ => content,
    };

    private static (ModemTransfer Transfer, Outbox Outbox, Host Host, Task Run) Receiving(ModemProtocol protocol, ModemLimits limits, Host? host = null)
    {
        host ??= new Host();
        var outbox = new Outbox();
        var transfer = ModemTransfer.Receiving(protocol, outbox.SendAsync, host, limits);
        return (transfer, outbox, host, transfer.RunAsync());
    }

    private static (ModemTransfer Transfer, Outbox Outbox, Host Host, Task Run) Sending(ModemProtocol protocol, IReadOnlyList<ModemFile> files, ModemLimits limits)
    {
        var host = new Host();
        var outbox = new Outbox();
        var transfer = ModemTransfer.Sending(protocol, files, outbox.SendAsync, host, limits);
        return (transfer, outbox, host, transfer.RunAsync());
    }

    /// <summary>Says something to a transfer and gives back what it said in return, once that is as long as expected.</summary>
    private static async Task<byte[]> TellAsync(ModemTransfer transfer, Outbox outbox, byte[] said, int answer)
    {
        int before = outbox.Sent.Length;
        Assert.True(await transfer.ReceiveAsync(said, CancellationToken.None));
        return (await outbox.WaitForAsync(sent => sent.Length >= before + answer))[before..];
    }

    private static async Task<string?> EndedAsync(Task run, Host host)
    {
        await run.WaitAsync(Patience);
        return await host.Done.Task.WaitAsync(Patience);
    }

    // ---- The checks ------------------------------------------------------------------------------

    [Fact]
    public void Crc16_GivesTheKnownValuesOfCrc16Xmodem()
    {
        // The check value every description of CRC-16/XMODEM gives, and others worked out with Python's binascii.crc_hqx.
        Assert.Equal(0x31C3, ModemTransfer.Crc16("123456789"u8));
        Assert.Equal(0x0000, ModemTransfer.Crc16([]));
        Assert.Equal(0x58E5, ModemTransfer.Crc16("A"u8));
        Assert.Equal(0xF8B0, ModemTransfer.Crc16(Enumerable.Repeat(Sub, 128).ToArray()));
        Assert.Equal(0x0000, ModemTransfer.Crc16(new byte[1024]));
        Assert.Equal(0x7E55, ModemTransfer.Crc16(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray()));
    }

    // ---- Elio's sender against Elio's receiver ---------------------------------------------------

    public static TheoryData<ModemProtocol, int> Lengths()
    {
        var data = new TheoryData<ModemProtocol, int>();
        foreach (ModemProtocol protocol in Enum.GetValues<ModemProtocol>())
        {
            // Nothing at all, around the edges of both block sizes, around the 896 bytes below which a large block
            // is not worth it, and enough blocks that their numbers, which are one byte, start over.
            foreach (int length in (int[])[0, 1, 127, 128, 129, 896, 897, 1023, 1024, 1025, 5000, 40_000]) data.Add(protocol, length);
        }

        data.Add(ModemProtocol.Xmodem1K, 300_000);
        data.Add(ModemProtocol.Ymodem, 300_000);
        return data;
    }

    [Theory]
    [MemberData(nameof(Lengths))]
    public async Task OneFile_ArrivesAsEachProtocolCarriesIt(ModemProtocol protocol, int length)
    {
        byte[] content = Content(length);
        var line = new Line();

        await line.RunAsync(protocol, [InMemory("a.bin", content)], Patient);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        var (file, complete) = Assert.Single(line.Taking.Closed);
        Assert.True(complete);
        Assert.Equal(Arrived(protocol, content), file.ToArray());
        Assert.Equal(0, file.Resized);
        Assert.Equal((1, 1), (line.Giving.FinishedCalls, line.Taking.FinishedCalls));

        // Nobody had to ask twice.
        Assert.DoesNotContain(line.SaidByReceiver, message => message is [Nak]);
    }

    [Fact]
    public async Task Xmodem_SendsBlocksOf128_WithACrcWhenAskedWithC()
    {
        var line = new Line();

        await line.RunAsync(ModemProtocol.Xmodem, [InMemory("a.bin", Content(1000))], Patient);

        Assert.Equal([WantCrc], line.SaidByReceiver[0]);
        Assert.All(line.SaidBySender.Where(IsBlock), block => Assert.Equal((Soh, 3 + 128 + 2), (block[0], block.Length)));
        Assert.Equal(8, line.SaidBySender.Count(IsBlock));
        Assert.Equal([Eot], line.SaidBySender[^1]);
    }

    [Fact]
    public async Task Xmodem1K_SendsLargeBlocks_AndSmallOnesForAShortRest()
    {
        var line = new Line();

        // Two large blocks, and 500 bytes that fit four small ones better than one large one.
        await line.RunAsync(ModemProtocol.Xmodem1K, [InMemory("a.bin", Content(2548))], Patient);

        Assert.Equal([Stx, Stx, Soh, Soh, Soh, Soh], line.SaidBySender.Where(IsBlock).Select(block => block[0]));
        Assert.Equal([1, 2, 3, 4, 5, 6], line.SaidBySender.Where(IsBlock).Select(block => (int)block[1]));
    }

    [Fact]
    public async Task Xmodem_SenderThatDoesNotKnowCrc_IsAskedWithNakAndUsesTheChecksum()
    {
        byte[] content = Content(700);

        // A sender from before CRC takes no notice of the letter that asks for it.
        var line = new Line { ToSender = message => message is [WantCrc] ? [] : [message] };

        await line.RunAsync(ModemProtocol.Xmodem, [InMemory("a.bin", content)], Hasty);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        Assert.Equal(AsXmodemLeavesIt(content, large: false), Assert.Single(line.Taking.Closed).File.ToArray());
        Assert.Equal(4, line.SaidByReceiver.Count(message => message is [WantCrc]));
        Assert.All(line.SaidBySender.Where(IsBlock), block => Assert.Equal(3 + 128 + 1, block.Length));
    }

    [Fact]
    public async Task Ymodem_SeveralFiles_ArriveWithTheirNamesSizesAndTimes()
    {
        var changed = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        byte[] first = Content(5000), second = [], third = Content(2048);
        var line = new Line();

        await line.RunAsync(
            ModemProtocol.Ymodem,
            [InMemory("first.bin", first, modified: changed), InMemory("empty.txt", second), InMemory("third file.dat", third, modified: changed.AddDays(1))],
            Patient);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        Assert.Equal(
            [("first.bin", 5000L, (DateTimeOffset?)changed), ("empty.txt", 0L, null), ("third file.dat", 2048L, changed.AddDays(1))],
            line.Taking.Offered);
        Assert.Equal([first, second, third], line.Taking.Closed.Select(closed => closed.File.ToArray()));
        Assert.All(line.Taking.Closed, closed => Assert.True(closed.Complete));

        // The batch ends with a block 0 that names nothing.
        Assert.Equal(Block(0, new byte[128]), line.SaidBySender[^1]);
    }

    [Fact]
    public async Task Ymodem_FileOfUnknownSize_KeepsItsPadding()
    {
        byte[] content = Content(5000);
        var line = new Line();

        await line.RunAsync(ModemProtocol.Ymodem, [InMemory("a.bin", content, size: -1)], Patient);

        Assert.Null(line.ReceiverProblem);
        Assert.Equal(("a.bin", -1L, (DateTimeOffset?)null), Assert.Single(line.Taking.Offered));
        Assert.Equal(AsXmodemLeavesIt(content, large: true), Assert.Single(line.Taking.Closed).File.ToArray());
    }

    [Fact]
    public async Task Ymodem_FileThatGrewSinceItWasAnnounced_IsSentOnlyAsFarAsAnnounced()
    {
        byte[] content = Content(3000);
        var line = new Line();

        await line.RunAsync(ModemProtocol.Ymodem, [InMemory("a.log", content, size: 2500)], Patient);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        Assert.Equal(content[..2500], Assert.Single(line.Taking.Closed).File.ToArray());
    }

    [Fact]
    public async Task FileOfNothingButCan_IsNotTakenForACancel()
    {
        byte[] content = [.. Enumerable.Repeat(Can, 3000)];
        var line = new Line();

        await line.RunAsync(ModemProtocol.Ymodem, [InMemory("a.bin", content)], Patient);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        Assert.Equal(content, Assert.Single(line.Taking.Closed).File.ToArray());
    }

    // ---- Things going wrong on the line ----------------------------------------------------------

    [Theory]
    [InlineData(ModemProtocol.Xmodem, 1)]
    [InlineData(ModemProtocol.Xmodem, 7)]
    [InlineData(ModemProtocol.Xmodem1K, 1)]
    [InlineData(ModemProtocol.Xmodem1K, 3)]
    [InlineData(ModemProtocol.Ymodem, 0)]
    [InlineData(ModemProtocol.Ymodem, 1)]
    [InlineData(ModemProtocol.Ymodem, 4)]
    public async Task DamagedBlock_IsAskedForAgain(ModemProtocol protocol, int block)
    {
        byte[] content = Content(5000);
        var line = new Line { ToReceiver = Nth(1, message => IsBlockNumbered(message, block), Damaged) };

        await line.RunAsync(protocol, [InMemory("a.bin", content)], Patient);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        Assert.Equal(Arrived(protocol, content), Assert.Single(line.Taking.Closed).File.ToArray());

        // Sent twice, and Ymodem's block 0 a third time, to close the batch.
        Assert.Equal(block == 0 ? 3 : 2, line.SaidBySender.Count(message => IsBlockNumbered(message, block)));
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem)]
    [InlineData(ModemProtocol.Xmodem1K)]
    [InlineData(ModemProtocol.Ymodem)]
    public async Task LostAck_HasTheBlockSentAgainButNotWrittenAgain(ModemProtocol protocol)
    {
        byte[] content = Content(5000);
        var line = new Line { ToSender = Nth(3, message => message is [Ack], Lost) };

        await line.RunAsync(protocol, [InMemory("a.bin", content)], Hasty);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        Assert.Equal(Arrived(protocol, content), Assert.Single(line.Taking.Closed).File.ToArray());
        Assert.Contains(line.SaidByReceiver, message => message is [Nak]);
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem, 1)]
    [InlineData(ModemProtocol.Xmodem, 9)]
    [InlineData(ModemProtocol.Xmodem1K, 2)]
    [InlineData(ModemProtocol.Ymodem, 0)]
    [InlineData(ModemProtocol.Ymodem, 1)]
    [InlineData(ModemProtocol.Ymodem, 3)]
    public async Task RepeatedBlock_IsWrittenOnce(ModemProtocol protocol, int block)
    {
        byte[] content = Content(5000);
        var line = new Line { ToReceiver = Nth(1, message => IsBlockNumbered(message, block), Twice) };

        await line.RunAsync(protocol, [InMemory("a.bin", content)], Patient);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        Assert.Equal(Arrived(protocol, content), Assert.Single(line.Taking.Closed).File.ToArray());
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem, 1)]
    [InlineData(ModemProtocol.Xmodem, 5)]
    [InlineData(ModemProtocol.Xmodem1K, 2)]
    [InlineData(ModemProtocol.Ymodem, 0)]
    [InlineData(ModemProtocol.Ymodem, 1)]
    [InlineData(ModemProtocol.Ymodem, 2)]
    public async Task BlockThatNeverArrives_IsAskedForAfterTheWait(ModemProtocol protocol, int block)
    {
        byte[] content = Content(5000);
        var line = new Line { ToReceiver = Nth(1, message => IsBlockNumbered(message, block), Lost) };

        await line.RunAsync(protocol, [InMemory("a.bin", content)], Hasty);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        Assert.Equal(Arrived(protocol, content), Assert.Single(line.Taking.Closed).File.ToArray());
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem)]
    [InlineData(ModemProtocol.Ymodem)]
    public async Task LostEot_IsSaidAgain(ModemProtocol protocol)
    {
        byte[] content = Content(1500);
        var line = new Line { ToReceiver = Nth(1, message => message is [Eot], Lost) };

        await line.RunAsync(protocol, [InMemory("a.bin", content)], Hasty);

        Assert.Null(line.SenderProblem);
        Assert.Null(line.ReceiverProblem);
        Assert.Equal(Arrived(protocol, content), Assert.Single(line.Taking.Closed).File.ToArray());
        Assert.True(line.SaidBySender.Count(message => message is [Eot]) >= 2);
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem, 11)]
    [InlineData(ModemProtocol.Xmodem, 12)]
    [InlineData(ModemProtocol.Xmodem1K, 13)]
    [InlineData(ModemProtocol.Ymodem, 14)]
    [InlineData(ModemProtocol.Ymodem, 15)]
    [InlineData(ModemProtocol.Ymodem, 16)]
    public async Task LineThatLosesDamagesAndRepeatsAtRandom_NeverLeavesAWrongFileBehindAsWhole(ModemProtocol protocol, int seed)
    {
        // Short waits, since every loss costs one. If a wait runs out early on a busy machine, that is one more thing
        // gone wrong on the line, and what is claimed below holds all the same.
        var limits = new ModemLimits
        {
            Answer = TimeSpan.FromMilliseconds(600),
            Invitation = TimeSpan.FromMilliseconds(40),
            Block = TimeSpan.FromMilliseconds(60),
            Gap = TimeSpan.FromMilliseconds(40),
            Quiet = TimeSpan.FromMilliseconds(10),
        };
        byte[] content = Content(6000);
        var random = new Random(seed);

        // One bit turned over is damage that both checks are certain to see, so that nothing here hangs on luck.
        IEnumerable<byte[]> Trouble(byte[] message)
        {
            lock (random)
            {
                switch (random.Next(14))
                {
                    case 0:
                        return [];
                    case 1:
                        return [message, message];
                    case 2:
                        byte[] copy = [.. message];
                        copy[random.Next(copy.Length)] ^= (byte)(1 << random.Next(8));
                        return [copy];
                    default:
                        return [message];
                }
            }
        }

        var line = new Line { ToReceiver = Trouble, ToSender = Trouble };
        await line.RunAsync(protocol, [InMemory("a.bin", content)], limits);

        Assert.Equal((1, 1), (line.Giving.FinishedCalls, line.Taking.FinishedCalls));
        Assert.True(line.Taking.Closed.Count <= 1);
        foreach (var (file, complete) in line.Taking.Closed)
        {
            byte[] whole = Arrived(protocol, content);
            byte[] arrived = file.ToArray();
            Assert.True(arrived.Length <= whole.Length, $"{arrived.Length} bytes arrived of {whole.Length}");
            Assert.Equal(whole[..arrived.Length], arrived);

            // Ymodem says how long the file is, so a file it calls whole is whole. Xmodem cannot know: an answer that
            // arrives late can cost it the last block, which is the protocol's own weakness and why Ymodem came.
            if (complete && protocol == ModemProtocol.Ymodem) Assert.Equal(whole.Length, arrived.Length);
        }
    }

    // ---- Giving up ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(ModemProtocol.Xmodem)]
    [InlineData(ModemProtocol.Xmodem1K)]
    [InlineData(ModemProtocol.Ymodem)]
    public async Task CancelledByTheUserWhileReceiving_TellsTheSenderAndLeavesTheFileIncomplete(ModemProtocol protocol)
    {
        var line = new Line();
        line.Taking.OnProgress = done =>
        {
            if (done >= 2048) line.Receiver.Cancel();
        };

        await line.RunAsync(protocol, [InMemory("a.bin", Content(50_000))], Patient);

        Assert.Null(line.ReceiverProblem);
        Assert.Equal(OtherSideCancelled, line.SenderProblem);
        var (file, complete) = Assert.Single(line.Taking.Closed);
        Assert.False(complete);
        Assert.True(file.Length < 50_000);
        Assert.Equal(Goodbye, line.SaidByReceiver[^1]);

        // The one who was told does not tell back.
        Assert.DoesNotContain(line.SaidBySender, message => message.AsSpan().SequenceEqual(Goodbye));
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem)]
    [InlineData(ModemProtocol.Xmodem1K)]
    [InlineData(ModemProtocol.Ymodem)]
    public async Task CancelledByTheUserWhileSending_TellsTheReceiverWhichDropsTheFile(ModemProtocol protocol)
    {
        var line = new Line();
        line.Giving.OnProgress = done =>
        {
            if (done >= 2048) line.Sender.Cancel();
        };

        await line.RunAsync(protocol, [InMemory("a.bin", Content(50_000))], Patient);

        Assert.Null(line.SenderProblem);
        Assert.Equal(OtherSideCancelled, line.ReceiverProblem);
        Assert.False(Assert.Single(line.Taking.Closed).Complete);
        Assert.Equal(Goodbye, line.SaidBySender[^1]);
        Assert.DoesNotContain(line.SaidByReceiver, message => message.AsSpan().SequenceEqual(Goodbye));
    }

    [Fact]
    public async Task Ymodem_FileTheUserTurnsDown_EndsTheBatchWithoutAProblem()
    {
        var line = new Line();
        line.Taking.Accept = (name, _) => name == "unwanted.bin" ? null : new Kept();

        await line.RunAsync(ModemProtocol.Ymodem, [InMemory("wanted.bin", Content(2000)), InMemory("unwanted.bin", Content(2000)), InMemory("never.bin", Content(10))], Patient);

        Assert.Null(line.ReceiverProblem);
        Assert.Equal(OtherSideCancelled, line.SenderProblem);
        Assert.Equal(["wanted.bin", "unwanted.bin"], line.Taking.Offered.Select(offered => offered.Name));
        Assert.True(Assert.Single(line.Taking.Closed).Complete);
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem)]
    [InlineData(ModemProtocol.Ymodem)]
    public async Task ConnectionLostHalfway_EndsBothWithAProblemAndAnIncompleteFile(ModemProtocol protocol)
    {
        var line = new Line();
        line.Taking.OnProgress = done =>
        {
            if (done >= 2048) line.Break();
        };

        await line.RunAsync(protocol, [InMemory("a.bin", Content(50_000))], Patient);

        Assert.Equal(L.T("The other side closed the connection."), line.ReceiverProblem);
        Assert.Equal(L.T("The other side closed the connection."), line.SenderProblem);
        Assert.False(Assert.Single(line.Taking.Closed).Complete);
        Assert.Equal((1, 1), (line.Giving.FinishedCalls, line.Taking.FinishedCalls));
    }

    [Fact]
    public async Task Xmodem_ReceiverWithNobodyThere_AsksForCrcThenForTheChecksumAndGivesUp()
    {
        var (_, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Alone);

        Assert.Equal(NotStarted, await EndedAsync(run, host));

        Assert.Equal([.. Enumerable.Repeat(WantCrc, 4), .. Enumerable.Repeat(Nak, 6), .. Goodbye], outbox.Sent);

        // Xmodem names no file, so the place the user chose is not touched before something has arrived for it.
        Assert.Empty(host.Offered);
        Assert.Empty(host.Closed);
        Assert.Equal(1, host.FinishedCalls);
    }

    [Fact]
    public async Task Ymodem_ReceiverWithNobodyThere_GivesUp()
    {
        var (_, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Alone);

        Assert.Equal(NotStarted, await EndedAsync(run, host));

        Assert.Equal([.. Enumerable.Repeat(WantCrc, 10), .. Goodbye], outbox.Sent);
        Assert.Empty(host.Offered);
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem)]
    [InlineData(ModemProtocol.Ymodem)]
    public async Task SenderThatIsNeverAsked_GivesUpWithoutHavingSentAnyOfTheFile(ModemProtocol protocol)
    {
        var (_, outbox, host, run) = Sending(protocol, [InMemory("a.bin", Content(500))], Alone);

        Assert.Equal(NotStarted, await EndedAsync(run, host));

        Assert.Equal(Goodbye, outbox.Sent);
    }

    [Fact]
    public async Task Sender_WhoseReceiverFallsSilent_GivesUp()
    {
        var host = new Host();
        var outbox = new Outbox();
        var transfer = ModemTransfer.Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(500))], outbox.SendAsync, host, Alone);

        // Asked before it starts, so that the short wait for being asked cannot run out first.
        await transfer.ReceiveAsync([WantCrc], CancellationToken.None);
        Task run = transfer.RunAsync();

        Assert.Equal(L.T("The server stopped answering."), await EndedAsync(run, host));
        Assert.Equal(133 + Goodbye.Length, outbox.Sent.Length);
        Assert.EndsWith(Convert.ToHexString(Goodbye), Convert.ToHexString(outbox.Sent), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sender_WhoseReceiverRefusesABlockTenTimes_GivesUp()
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(500))], Patient);
        byte[] block = await TellAsync(transfer, outbox, [WantCrc], 133);

        for (int again = 1; again < 10; again++) Assert.Equal(block, await TellAsync(transfer, outbox, [Nak], 133));
        await transfer.ReceiveAsync([Nak], CancellationToken.None);

        Assert.Equal(L.T("Too many retries."), await EndedAsync(run, host));
        Assert.EndsWith(Convert.ToHexString(Goodbye), Convert.ToHexString(outbox.Sent), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Receiver_WhoseSenderFallsSilentHalfway_AsksAFewTimesAndGivesUp()
    {
        var host = new Host();
        var outbox = new Outbox();
        var transfer = ModemTransfer.Receiving(ModemProtocol.Xmodem, outbox.SendAsync, host, Alone);

        // On its way before the receiver starts, so that the short wait for a first block cannot run out first.
        await transfer.ReceiveAsync(Block(1, Content(128)), CancellationToken.None);
        Task run = transfer.RunAsync();

        Assert.Equal(L.T("Too many retries."), await EndedAsync(run, host));

        var (file, complete) = Assert.Single(host.Closed);
        Assert.False(complete);
        Assert.Equal(128, file.Length);
        Assert.EndsWith(Convert.ToHexString([.. Enumerable.Repeat(Nak, 9), .. Goodbye]), Convert.ToHexString(outbox.Sent), StringComparison.Ordinal);
    }

    // ---- The receiver, against a sender written by hand ------------------------------------------

    [Fact]
    public async Task Xmodem_Receiver_AnswersEachBlockAndTheEnd()
    {
        byte[] content = Content(300);
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);

        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, content[..128]), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(2, content[128..256]), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(3, Padded(content[256..], 128)), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, [Eot], 1));

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal([WantCrc, Ack, Ack, Ack, Ack], outbox.Sent);
        Assert.Equal((string.Empty, -1L, (DateTimeOffset?)null), Assert.Single(host.Offered));
        var (file, complete) = Assert.Single(host.Closed);
        Assert.True(complete);
        Assert.Equal(Padded(content, 384), file.ToArray());
    }

    [Fact]
    public async Task Xmodem_Receiver_TakesLargeBlocksWhicheverXmodemWasAskedFor()
    {
        byte[] content = Content(1024 + 128);
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);

        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, content[..1024]), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(2, content[1024..]), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, [Eot], 1));

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(content, Assert.Single(host.Closed).File.ToArray());
    }

    [Fact]
    public async Task Xmodem_Receiver_AfterFourRequestsForCrcWentUnanswered_TakesBlocksWithAChecksum()
    {
        byte[] content = Content(128);
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient with { Invitation = TimeSpan.FromMilliseconds(30) });

        Assert.Equal(Bytes(WantCrc, WantCrc, WantCrc, WantCrc, Nak), await outbox.WaitForAsync(sent => sent.Length >= 5));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, content, crc: false), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, [Eot], 1));

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(content, Assert.Single(host.Closed).File.ToArray());
    }

    [Fact]
    public async Task Xmodem_Receiver_WhoseSenderAnsweredCWithABlock_GoesOnAskingForCrc()
    {
        byte[] content = Content(128);
        byte[] damaged = Block(1, content);
        damaged[40] ^= 0x01;
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);

        // Five times damaged: one more than the unanswered requests it takes to fall back to the checksum. A sender
        // that answered C with a block knows CRC and keeps to it, so asking it with NAK would end the transfer.
        for (int i = 0; i < 5; i++) Assert.Equal(Bytes(WantCrc), await TellAsync(transfer, outbox, damaged, 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, content), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, [Eot], 1));

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(content, Assert.Single(host.Closed).File.ToArray());
    }

    [Fact]
    public async Task Receiver_AnEotWithSomethingRightBehindIt_IsNotTheEnd()
    {
        byte[] content = Content(128);
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, content), 1));

        // A stray byte that happens to be an EOT, in the middle of something else.
        Assert.Equal(Bytes(Nak), await TellAsync(transfer, outbox, [Eot, 0x55, 0x66], 1));
        Assert.Empty(host.Closed);

        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, [Eot], 1));
        Assert.Null(await EndedAsync(run, host));
        Assert.True(Assert.Single(host.Closed).Complete);
    }

    [Fact]
    public async Task Receiver_ASingleCan_IsNoise_AndTwoAreTheSenderGivingUp()
    {
        byte[] content = Content(256);
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);

        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, [Can, .. Block(1, content[..128])], 1));
        await transfer.ReceiveAsync(LrzszGoodbye, CancellationToken.None);

        Assert.Equal(OtherSideCancelled, await EndedAsync(run, host));
        Assert.False(Assert.Single(host.Closed).Complete);

        // Nobody is told who already knows.
        Assert.Equal([WantCrc, Ack], outbox.Sent);
    }

    [Fact]
    public async Task Receiver_BlockOutOfTurn_EndsTheTransfer()
    {
        byte[] content = Content(128);
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, content), 1));

        await transfer.ReceiveAsync(Block(3, content), CancellationToken.None);

        Assert.Equal(L.T("The blocks arrived out of order, so the transfer was stopped."), await EndedAsync(run, host));
        Assert.Equal(128, Assert.Single(host.Closed).File.Length);
    }

    [Fact]
    public async Task Xmodem_Receiver_ToldAboutAFileFirst_SaysThatTheSenderUsesYmodem()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);

        await transfer.ReceiveAsync(Block(0, Announcement("a.bin", "100 0 0")), CancellationToken.None);

        Assert.Equal(L.T("The other side is sending with Ymodem. Receive with Ymodem instead."), await EndedAsync(run, host));
        Assert.Empty(host.Offered);
    }

    [Fact]
    public async Task Ymodem_Receiver_GivenAFileWithoutBeingToldAboutIt_SaysThatTheSenderUsesXmodem()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);

        await transfer.ReceiveAsync(Block(1, Content(128)), CancellationToken.None);

        Assert.Equal(L.T("The other side is not sending with Ymodem. Receive with Xmodem instead."), await EndedAsync(run, host));
        Assert.Empty(host.Offered);
    }

    [Fact]
    public async Task Ymodem_Receiver_FollowsTheWholeExchange_AndCutsTheFileToItsAnnouncedSize()
    {
        byte[] content = Content(1100);
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);

        // The two bytes at the far end are what lrzsz leaves there, a count for programs older than Ymodem's sizes.
        byte[] announcement = Announcement("notes.txt", "1100 14524770400 100644 0 1 1100");
        (announcement[126], announcement[127]) = (0x12, 0x34);

        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, Block(0, announcement), 2));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, content[..1024]), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(2, Padded(content[1024..], 128)), 1));
        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, [Eot], 2));

        // lrzsz leaves the same two bytes in the block that closes the batch, so only its first byte says that it does.
        byte[] closing = new byte[128];
        (closing[126], closing[127]) = (0x56, 0x78);
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(0, closing), 1));

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(("notes.txt", 1100L, (DateTimeOffset?)DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)), Assert.Single(host.Offered));
        var (file, complete) = Assert.Single(host.Closed);
        Assert.True(complete);
        Assert.Equal(content, file.ToArray());
    }

    [Fact]
    public async Task Ymodem_Receiver_ToldAboutAFileTwice_AnswersAgainAndAsksAgain()
    {
        byte[] content = Content(128);
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);
        byte[] announcement = Block(0, Announcement("a.bin", "128"));

        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, announcement, 2));

        // The sender never heard the first answer.
        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, announcement, 2));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, content), 1));
        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, [Eot], 2));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(0, new byte[128]), 1));

        Assert.Null(await EndedAsync(run, host));
        Assert.Single(host.Offered);
        Assert.Equal(content, Assert.Single(host.Closed).File.ToArray());
    }

    [Fact]
    public async Task Ymodem_Receiver_WhatFollowsTheLastBlock_IsGivenBackToTheTerminal()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);

        // The sending program has nothing to send, says so, and its shell is back at once.
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, [.. Block(0, new byte[128]), .. "\r\n$ "u8], 1));
        Assert.Null(await EndedAsync(run, host));
        Assert.True(await transfer.ReceiveAsync("ls\r\n"u8.ToArray(), CancellationToken.None));

        Assert.Equal("\r\n$ ls\r\n", Encoding.ASCII.GetString([.. transfer.TakeLeftovers().SelectMany(piece => piece)]));
        Assert.False(await transfer.ReceiveAsync("later"u8.ToArray(), CancellationToken.None));
    }

    [Fact]
    public async Task Receiver_CancelledWhileABlockIsArriving_KeepsTheRestOfItAndTheSendersGoodbyeOffTheScreen()
    {
        // Waits long enough that this test, which talks after the cancel, cannot be too late for them.
        ModemLimits limits = Patient with { Quiet = TimeSpan.FromSeconds(3), Unheard = TimeSpan.FromSeconds(3) };
        byte[] block = Block(2, Content(1024));
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, limits);
        await outbox.WaitForAsync(sent => sent.Length == 1);
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, Content(1024)), 1));

        await transfer.ReceiveAsync(block[..300], CancellationToken.None);
        transfer.Cancel();
        await outbox.WaitForAsync(sent => sent.Length == 2 + Goodbye.Length);

        // What sx does when it is cancelled: the block it was in the middle of, its own goodbye, and the prompt.
        await transfer.ReceiveAsync([.. block[300..], .. LrzszGoodbye, .. "\r\n$ "u8], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.False(Assert.Single(host.Closed).Complete);
        Assert.Equal("\r\n$ ", Encoding.ASCII.GetString([.. transfer.TakeLeftovers().SelectMany(piece => piece)]));
    }

    [Fact]
    public async Task Receiver_CancelledBetweenBlocks_LetsTheBlockThatWasOnItsWayGoByAndShowsWhatFollows()
    {
        ModemLimits limits = Patient with { Quiet = TimeSpan.FromSeconds(3), Unheard = TimeSpan.FromSeconds(3) };
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, limits);
        await outbox.WaitForAsync(sent => sent.Length == 1);
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, Content(128)), 1));

        transfer.Cancel();
        await outbox.WaitForAsync(sent => sent.Length == 2 + Goodbye.Length);
        await transfer.ReceiveAsync([.. Block(2, Content(128)), .. "Transfer aborted\r\n> "u8], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal("Transfer aborted\r\n> ", Encoding.ASCII.GetString([.. transfer.TakeLeftovers().SelectMany(piece => piece)]));
    }

    [Fact]
    public async Task Receiver_CancelledAtTheEndOfAFile_ConfirmsTheEndAndTellsTheSenderAgain()
    {
        // sb takes whatever it hears at that point for a no and says the end again, ten times and up to a minute apart.
        // With many small files a cancel falls there more often than not.
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient with { Quiet = TimeSpan.FromSeconds(3), Unheard = TimeSpan.FromSeconds(20) });
        await outbox.WaitForAsync(sent => sent.Length == 1);
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, Content(128)), 1));
        await transfer.ReceiveAsync([Eot], CancellationToken.None);
        await Task.Delay(50);

        transfer.Cancel();
        await outbox.WaitForAsync(sent => sent.Length >= 2 + Goodbye.Length);
        await transfer.ReceiveAsync([Eot], CancellationToken.None);
        await outbox.WaitForAsync(sent => sent.AsSpan().EndsWith([Ack, .. Goodbye]));
        await transfer.ReceiveAsync([.. LrzszGoodbye, .. "\r\n$ "u8], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.False(Assert.Single(host.Closed).Complete);
        Assert.Equal("\r\n$ ", Encoding.ASCII.GetString([.. transfer.TakeLeftovers().SelectMany(piece => piece)]));
    }

    [Fact]
    public async Task Receiver_TheSendersGoodbye_IsNotShown_EvenInTwoPieces()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient with { Quiet = TimeSpan.FromSeconds(3) });
        await outbox.WaitForAsync(sent => sent.Length == 1);

        await transfer.ReceiveAsync(LrzszGoodbye[..7], CancellationToken.None);
        await transfer.ReceiveAsync([.. LrzszGoodbye[7..], .. "sx: cancelled\r\n$ "u8], CancellationToken.None);

        Assert.Equal(OtherSideCancelled, await EndedAsync(run, host));
        Assert.Equal("sx: cancelled\r\n$ ", Encoding.ASCII.GetString([.. transfer.TakeLeftovers().SelectMany(piece => piece)]));
    }

    // ---- The sender, against a receiver written by hand ------------------------------------------

    [Fact]
    public async Task Xmodem_Sender_AskedWithNak_SendsBlocksWithAChecksumAndPadsTheLast()
    {
        byte[] content = Content(200);
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", content)], Patient);

        Assert.Equal(Block(1, content[..128], crc: false), await TellAsync(transfer, outbox, [Nak], 132));
        Assert.Equal(Block(2, Padded(content[128..], 128), crc: false), await TellAsync(transfer, outbox, [Ack], 132));
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));
        await transfer.ReceiveAsync([Ack], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(132 + 132 + 1, outbox.Sent.Length);
    }

    [Fact]
    public async Task Xmodem_Sender_WhoseFirstBlockIsAnsweredWithC_SendsItAgainWithACrc()
    {
        byte[] content = Content(128);
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", content)], Patient);

        // The receiver had asked for the checksum, and now says that it would rather have the CRC.
        Assert.Equal(Block(1, content, crc: false), await TellAsync(transfer, outbox, [Nak], 132));
        Assert.Equal(Block(1, content), await TellAsync(transfer, outbox, [WantCrc], 133));
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));
        await transfer.ReceiveAsync([Ack], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
    }

    [Fact]
    public async Task Sender_SaysEotAgain_UntilItIsAnswered()
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(100))], Patient);
        await TellAsync(transfer, outbox, [WantCrc], 133);
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));

        // Some receivers refuse the first one on purpose.
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Nak], 1));
        await transfer.ReceiveAsync([Ack], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
    }

    [Fact]
    public async Task Sender_SkipsWhatTheOtherSidePrintsBeforeItAsks()
    {
        byte[] content = Content(128);
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", content)], Patient);

        Assert.Equal(Block(1, content, crc: false), await TellAsync(transfer, outbox, [.. "rx: ready to receive a.bin\r\n"u8, Nak], 132));
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));
        await transfer.ReceiveAsync([Ack], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sender_ASingleCan_IsNoise_AndTwoAreTheReceiverGivingUp(bool whileWaitingToBeAsked)
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(500))], Patient);
        if (!whileWaitingToBeAsked) await TellAsync(transfer, outbox, [Can, WantCrc], 133);
        int sent = outbox.Sent.Length;

        await transfer.ReceiveAsync([Can, 0x20, Can, Can], CancellationToken.None);

        Assert.Equal(OtherSideCancelled, await EndedAsync(run, host));
        Assert.Equal(sent, outbox.Sent.Length);
    }

    [Fact]
    public async Task Ymodem_Sender_AnnouncesTheFileSendsItAndClosesTheBatch()
    {
        byte[] content = "hello"u8.ToArray();
        var changed = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Ymodem, [InMemory("a.txt", content, modified: changed)], Patient);

        // The whole block, byte for byte: SOH, block 0 and its complement, the name, a zero, then size, time in octal,
        // mode, serial number, files left and bytes left, zeros to fill 128 bytes, and the CRC of those 128.
        byte[] announcement = await TellAsync(transfer, outbox, [WantCrc], 133);
        Assert.Equal(
            "0100FF" + "612E74787400" + "3520313435323437373034303020313030363434203020312035" + new string('0', 2 * 96) + "9562",
            Convert.ToHexString(announcement));
        Assert.Equal("a.txt\0" + "5 14524770400 100644 0 1 5", Encoding.ASCII.GetString(announcement, 3, 32));

        Assert.Empty(await TellAsync(transfer, outbox, [Ack], 0));
        Assert.Equal(Block(1, Padded(content, 128)), await TellAsync(transfer, outbox, [WantCrc], 133));
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));
        Assert.Empty(await TellAsync(transfer, outbox, [Ack], 0));

        byte[] closing = await TellAsync(transfer, outbox, [WantCrc], 133);
        Assert.Equal("0100FF" + new string('0', 2 * 128) + "0000", Convert.ToHexString(closing));
        await transfer.ReceiveAsync([Ack], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(133 + 133 + 1 + 133, outbox.Sent.Length);
    }

    [Fact]
    public async Task Ymodem_Sender_WhoseReceiverLeavesAfterTheLastFile_HasNothingToReport()
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Ymodem, [InMemory("a.txt", Content(100))], Patient with { Block = TimeSpan.FromMilliseconds(60) });
        await TellAsync(transfer, outbox, [WantCrc], 133);
        await TellAsync(transfer, outbox, [Ack, WantCrc], 133);
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));

        // The file has been taken. Some simple receivers stop here, without asking for the block that closes the batch.
        await transfer.ReceiveAsync([Ack], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(133 + 133 + 1, outbox.Sent.Length);
    }

    // ---- The sender, when it is a shell that is listening ---------------------------------------

    /// <summary>What a transfer gives back to the terminal, as text.</summary>
    private static string GivenBack(ModemTransfer transfer) => Encoding.ASCII.GetString([.. transfer.TakeLeftovers().SelectMany(piece => piece)]);

    // The letters that ask for blocks are in all of them, and in the first two right at the start.
    public static TheoryData<string> Prompts => ["C:\\>", "Good morning.\r\n$ ", "\u001b[32m[me@CentOS ~]\u001b[0m$ ", "xyzModem - CRC mode, 2(SOH)/4(STX)\r\n=> "];

    [Theory]
    [MemberData(nameof(Prompts))]
    public async Task Xmodem_Sender_WhoseLastAnswerIsLost_TakesThePromptForTheEnd_AndSaysNothingToTheShell(string prompt)
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(100))], Patient with { Gap = TimeSpan.FromMilliseconds(60) });
        await TellAsync(transfer, outbox, [WantCrc], 133);
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));

        // lrzsz empties its terminal as it leaves, and its answer to the EOT goes with that. A second EOT would be a
        // Ctrl+D, and would log the user out.
        await transfer.ReceiveAsync(Encoding.ASCII.GetBytes(prompt), CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(133 + 1, outbox.Sent.Length);
        Assert.Equal(prompt, GivenBack(transfer));
    }

    [Theory]
    [MemberData(nameof(Prompts))]
    public async Task Ymodem_Sender_WhoseLastAnswerIsLost_TakesThePromptForTheEnd_AndSaysNothingToTheShell(string prompt)
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Ymodem, [InMemory("a.bin", Content(100))], Patient with { Gap = TimeSpan.FromMilliseconds(60) });
        await TellAsync(transfer, outbox, [WantCrc], 133);
        await TellAsync(transfer, outbox, [Ack, WantCrc], 133);
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));
        await TellAsync(transfer, outbox, [Ack, WantCrc], 133);

        await transfer.ReceiveAsync(Encoding.ASCII.GetBytes(prompt), CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(133 + 133 + 1 + 133, outbox.Sent.Length);
        Assert.Equal(prompt, GivenBack(transfer));
    }

    [Theory]
    [MemberData(nameof(Prompts))]
    public async Task Ymodem_Sender_WhoseReceiverIsGoneAfterTheLastFile_DoesNotCloseTheBatchInTheShell(string prompt)
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Ymodem, [InMemory("a.bin", Content(100))], Patient with { Invitation = TimeSpan.FromMilliseconds(60) });
        await TellAsync(transfer, outbox, [WantCrc], 133);
        await TellAsync(transfer, outbox, [Ack, WantCrc], 133);
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));

        await transfer.ReceiveAsync([Ack, .. Encoding.ASCII.GetBytes(prompt)], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(133 + 133 + 1, outbox.Sent.Length);
        Assert.Equal(prompt, GivenBack(transfer));
    }

    [Theory]
    [MemberData(nameof(Prompts))]
    public async Task Sender_WithOnlyAShellOnTheLine_SendsItNothingOfTheFile_AndGivesBackWhatItWrote(string prompt)
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(500))], Patient with { Answer = TimeSpan.FromMilliseconds(100) });
        await transfer.ReceiveAsync(Encoding.ASCII.GetBytes(prompt), CancellationToken.None);

        Assert.Equal(NotStarted, await EndedAsync(run, host));
        Assert.Equal(Goodbye, outbox.Sent);
        Assert.Equal(prompt, GivenBack(transfer));
    }

    [Fact]
    public async Task Xmodem_Sender_WhoseReceiverStartsOverAfterTheEnd_DoesNotSendItAnEmptyFile()
    {
        // The way a boot loader does it that waits for the next file as soon as it has one.
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(100))], Patient with { Gap = TimeSpan.FromMilliseconds(60) });
        await TellAsync(transfer, outbox, [WantCrc], 133);
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));

        await transfer.ReceiveAsync([WantCrc], CancellationToken.None);
        await transfer.ReceiveAsync([WantCrc], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(133 + 1, outbox.Sent.Length);
        Assert.Equal("CC", GivenBack(transfer));
    }

    [Fact]
    public async Task Ymodem_Sender_WhoseReceiverAsksForTheNextFileInsteadOfAnsweringTheEnd_SaysItAgain()
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Ymodem, [InMemory("a.bin", Content(100))], Patient);
        await TellAsync(transfer, outbox, [WantCrc], 133);
        await TellAsync(transfer, outbox, [Ack, WantCrc], 133);
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));

        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [WantCrc], 1));
        await TellAsync(transfer, outbox, [Ack, WantCrc], 133);
        await transfer.ReceiveAsync([Ack], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
    }

    [Fact]
    public async Task Sender_WhoseReceiverIsReplacedByAShellHalfway_DoesNotSendTheShellTheBlockAgain()
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(500))], Patient with { Answer = TimeSpan.FromMilliseconds(100) });
        await TellAsync(transfer, outbox, [WantCrc], 133);

        // Its first block, for which the letter counts as an answer.
        await transfer.ReceiveAsync("Segmentation fault (Core dumped)\r\n[me@CentOS ~]$ "u8.ToArray(), CancellationToken.None);

        Assert.Equal(L.T("The server stopped answering."), await EndedAsync(run, host));
        Assert.Equal(133 + Goodbye.Length, outbox.Sent.Length);
        Assert.Equal("Segmentation fault (Core dumped)\r\n[me@CentOS ~]$ ", GivenBack(transfer));
    }

    [Fact]
    public async Task Sender_WhoseReceiverPrintsBeforeItsAnswers_GoesOn()
    {
        // The way rx and rb do it when they are told to say more.
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Ymodem, [InMemory("a.bin", Content(100))], Patient);
        await TellAsync(transfer, outbox, [.. "Counting...\r\n"u8, WantCrc], 133);
        await TellAsync(transfer, outbox, [.. "Receiving: a.bin\r\n"u8, Ack, WantCrc], 133);
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [.. "Blocks received: 1\r"u8, Ack], 1));
        await TellAsync(transfer, outbox, [.. "Blocks received: -10\r"u8, Ack, .. "\r\nBytes received:     100/    100   BPS:9600\r\n"u8, WantCrc], 133);
        await transfer.ReceiveAsync([.. "Closed.\r\n"u8, Ack, .. "$ "u8], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(133 + 133 + 1 + 133, outbox.Sent.Length);
        Assert.Equal("$ ", GivenBack(transfer));
    }

    [Fact]
    public async Task Sender_AskedAgainAndAgainWithoutAPause_BeginsAllTheSame()
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(100))], Patient with { Quiet = TimeSpan.FromSeconds(20) });

        await TellAsync(transfer, outbox, [WantCrc, WantCrc, WantCrc], 133);
        Assert.Equal(Bytes(Eot), await TellAsync(transfer, outbox, [Ack], 1));
        await transfer.ReceiveAsync([Ack], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
    }

    [Fact]
    public async Task Receiver_WithOnlyAShellOnTheLine_GivesBackWhatItWrote()
    {
        // The shell shows the letters it is asked with, as it shows whatever is typed.
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Alone);
        string shown = string.Empty;
        while (!run.IsCompleted)
        {
            int asked = outbox.Sent.Count(value => value == WantCrc);
            if (asked > shown.Length && await transfer.ReceiveAsync([WantCrc], CancellationToken.None)) shown += "C";
            else await Task.Yield();
        }

        Assert.Equal(NotStarted, await EndedAsync(run, host));
        Assert.Equal("CCCCCCCCCC", shown);
        Assert.Equal(shown, GivenBack(transfer));
    }

    [Fact]
    public async Task Ymodem_Receiver_WhoseSenderLeavesWithoutClosingTheBatch_GivesBackThePrompt()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Patient with { Block = TimeSpan.FromMilliseconds(100) });
        await outbox.WaitForAsync(sent => sent.Length == 1);
        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, Block(0, Announcement("a.bin", "128")), 2));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, Content(128)), 1));
        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, [Eot], 2));

        await transfer.ReceiveAsync("[me@CentOS ~]$ "u8.ToArray(), CancellationToken.None);

        // Whether there would have been more files nobody knows, so it is said. The one that came is whole.
        Assert.NotNull(await EndedAsync(run, host));
        Assert.True(Assert.Single(host.Closed).Complete);
        Assert.Equal("[me@CentOS ~]$ ", GivenBack(transfer));
    }

    [Fact]
    public async Task Receiver_OnceTheSenderIsThere_GivesBackNothingOfWhatCameBefore()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);
        await TellAsync(transfer, outbox, "Sending a.bin, 1 block\r\n"u8.ToArray(), 1);

        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, Content(128)), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, [Eot], 1));

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(string.Empty, GivenBack(transfer));
    }

    // ---- Ymodem-G ---------------------------------------------------------------------------------

    [Fact]
    public async Task YmodemG_Sender_AskedWithG_StreamsTheBlocksWithoutWaitingForAnswers()
    {
        byte[] content = Content(2548);
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Ymodem, [InMemory("a.bin", content)], Patient);

        byte[] announcement = await TellAsync(transfer, outbox, [WantStream], 133);
        Assert.Equal((Soh, 0), (announcement[0], announcement[1]));

        // Everything at once: two large blocks, the 500 bytes that are left in four small ones, and the end, with no
        // answer in between.
        byte[] stream = await TellAsync(transfer, outbox, [WantStream], (2 * 1029) + (4 * 133) + 1);
        Assert.Equal(Block(1, content[..1024]), stream[..1029]);
        Assert.Equal(Block(2, content[1024..2048]), stream[1029..2058]);
        Assert.Equal(Eot, stream[^1]);

        Assert.Empty(await TellAsync(transfer, outbox, [Ack], 0));
        Assert.Equal(Block(0, new byte[128]), await TellAsync(transfer, outbox, [WantStream], 133));

        Assert.Null(await EndedAsync(run, host));
    }

    [Fact]
    public async Task YmodemG_Sender_StopsWhenTheReceiverGivesUp()
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Ymodem, [InMemory("a.bin", Content(200_000))], Patient);
        await TellAsync(transfer, outbox, [WantStream], 133);

        // No block is answered in this mode, so a block the receiver did not like can only end the transfer.
        await transfer.ReceiveAsync([WantStream, Can, Can], CancellationToken.None);

        Assert.Equal(OtherSideCancelled, await EndedAsync(run, host));
        Assert.True(outbox.Sent.Length < 200_000);
    }

    [Fact]
    public async Task Xmodem_Sender_SendsOnlyTheFirstOfSeveralFiles()
    {
        var line = new Line();

        await line.RunAsync(ModemProtocol.Xmodem, [InMemory("one.bin", Content(128)), InMemory("two.bin", Content(256))], Patient);

        Assert.Null(line.SenderProblem);
        Assert.Equal(Content(128), Assert.Single(line.Taking.Closed).File.ToArray());
    }

    [Fact]
    public async Task Sender_FileThatCannotBeOpened_EndsWithThatProblemAndTellsTheReceiver()
    {
        var missing = new ModemFile("gone.bin", 10, null, _ => throw new FileNotFoundException("gone.bin is not there."));
        var (_, outbox, host, run) = Sending(ModemProtocol.Ymodem, [missing], Patient);

        Assert.NotNull(await EndedAsync(run, host));
        Assert.Equal(Goodbye, outbox.Sent);
    }

    [Fact]
    public void ModemFile_FromPath_TakesNameSizeAndTimeFromTheFile()
    {
        string path = Path.Combine(TestData.Root, "modem-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(path, Content(321));
        try
        {
            ModemFile file = ModemFile.FromPath(path);

            Assert.Equal((Path.GetFileName(path), 321L), (file.Name, file.Size));
            Assert.Equal(File.GetLastWriteTimeUtc(path), file.Modified!.Value.UtcDateTime);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- What Ymodem says about a file -----------------------------------------------------------

    [Theory]
    [InlineData("a.txt", 5L, 1_700_000_000L, 1, 5L, "5 14524770400 100644 0 1 5")]
    [InlineData("big.iso", 5_000_000_000L, 0L, 3, 6_000_000_000L, "5000000000 0 100644 0 3 6000000000")]
    [InlineData("empty", 0L, 1L, 1, 0L, "0 1 100644 0 1 0")]
    [InlineData("ünï©ødé.bin", 7L, 8L, 2, 9L, "7 10 100644 0 2 9")]
    public void Ymodem_Block0_HoldsTheNameAZeroAndTheDetails(string name, long size, long seconds, int filesLeft, long bytesLeft, string details)
    {
        DateTimeOffset? modified = seconds == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(seconds);

        byte[] block = YmodemFile.MakeBlock(name, size, modified, filesLeft, bytesLeft);

        Assert.Equal(Announcement(name, details), block);
    }

    [Fact]
    public void Ymodem_Block0_WithoutASize_HoldsOnlyTheName() =>
        Assert.Equal(Padded([.. "a.bin"u8], 128, with: 0), YmodemFile.MakeBlock("a.bin", -1, DateTimeOffset.UtcNow, 1, 0));

    [Fact]
    public void Ymodem_Block0_GrowsToALargeBlock_OnlyWhenTheSmallOneIsTooSmall()
    {
        // The name, a zero, "1 0 100644 0 1 1" and a zero fill a small block exactly, and with one more character do not.
        string fits = new('n', 128 - 1 - 16 - 1);

        Assert.Equal(128, YmodemFile.MakeBlock(fits, 1, null, 1, 1).Length);
        Assert.Equal(1024, YmodemFile.MakeBlock(fits + "n", 1, null, 1, 1).Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\0b")]
    public void Ymodem_Block0_CannotAnnounceANameThatWouldNotArrive(string name) =>
        Assert.Throws<IOException>(() => YmodemFile.MakeBlock(name, 1, null, 1, 1));

    [Fact]
    public void Ymodem_Block0_CannotAnnounceANameLongerThanABlock() =>
        Assert.Throws<IOException>(() => YmodemFile.MakeBlock(new string('n', 1024), 1, null, 1, 1));

    [Fact]
    public void Ymodem_Announcement_IsReadTheWayLrzszWritesIt()
    {
        YmodemFile file = YmodemFile.Parse(Announcement("report.pdf", "123456 14524770400 100644 0 2 999999"));

        Assert.Equal(new YmodemFile("report.pdf", 123456, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)), file);
    }

    [Theory]
    [InlineData("", -1L)]
    [InlineData("0", 0L)]
    [InlineData("42", 42L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("9223372036854775808", -1L)]
    [InlineData("99999999999999999999999999999999999999", -1L)]
    [InlineData("-5", -1L)]
    [InlineData("+5", -1L)]
    [InlineData("0x10", -1L)]
    [InlineData("12abc", -1L)]
    [InlineData("1e9", -1L)]
    [InlineData(" 7", -1L)]
    public void Ymodem_Announcement_ASizeThatIsNotAPlainNumber_IsNoSize(string size, long expected) =>
        Assert.Equal(expected, YmodemFile.Parse(Announcement("a.bin", size)).Size);

    [Theory]
    [InlineData("10 0")]
    [InlineData("10 8")]
    [InlineData("10 -1")]
    [InlineData("10 777777777777777777777")]
    [InlineData("10 7777777777777777")]
    [InlineData("10")]
    public void Ymodem_Announcement_ATimeThatCannotBeOne_IsNoTime(string details) =>
        Assert.Null(YmodemFile.Parse(Announcement("a.bin", details)).Modified);

    [Fact]
    public void Ymodem_Announcement_WithoutAnyZero_IsAllName()
    {
        byte[] block = [.. Enumerable.Repeat((byte)'n', 128)];

        YmodemFile file = YmodemFile.Parse(block);

        Assert.Equal((new string('n', YmodemFile.MaxNameLength), -1L, (DateTimeOffset?)null), (file.Name, file.Size, file.Modified));
    }

    // ---- Names the other side chooses ------------------------------------------------------------

    [Theory]
    [InlineData("plain.txt", "plain.txt")]
    [InlineData("with space and ünïcödé.txt", "with space and ünïcödé.txt")]
    [InlineData("line\r\nbreak.txt", "line__break.txt")]
    [InlineData("bell\a.txt", "bell_.txt")]
    [InlineData("escape\u001b[31m.txt", "escape_[31m.txt")]
    [InlineData("c1\u0085\u009b.txt", "c1__.txt")]
    [InlineData("gnp.\u202Eexe.png", "gnp._exe.png")]
    [InlineData("\u2066a\u2069\u200Eb\u200F\u061C.txt", "_a__b__.txt")]
    [InlineData("separator\u2028\u2029.txt", "separator__.txt")]
    public void CleanName_TakesOutWhatSteersATerminalOrTurnsTheReadingAround(string announced, string expected) =>
        Assert.Equal(expected, YmodemFile.CleanName(announced));

    [Fact]
    public void CleanName_CutsALongName_AndKeepsWhatKindOfFileItIs()
    {
        string cut = YmodemFile.CleanName(new string('a', 5000) + ".tar");

        Assert.Equal(YmodemFile.MaxNameLength, cut.Length);
        Assert.EndsWith("aaa.tar", cut, StringComparison.Ordinal);
    }

    [Fact]
    public void CleanName_CutsByBytesToo_AndNeverThroughTheMiddleOfACharacter()
    {
        // Each of these takes four bytes as UTF-8 and two places in a string.
        string emoji = string.Concat(Enumerable.Repeat("\U0001F600", 100));

        string cut = YmodemFile.CleanName(emoji + ".png");

        Assert.True(Encoding.UTF8.GetByteCount(cut) <= YmodemFile.MaxNameBytes);
        Assert.EndsWith(".png", cut, StringComparison.Ordinal);
        Assert.Equal(cut, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(cut)));
        Assert.DoesNotContain('\uFFFD', cut);
    }

    [Fact]
    public void CleanName_ANameThatIsAllEnding_IsStillCut()
    {
        string cut = YmodemFile.CleanName("." + new string('x', 3000));

        Assert.Equal(YmodemFile.MaxNameLength, cut.Length);
    }

    public static TheoryData<string> HostileNames() => new()
    {
        "../../../etc/passwd",
        "..\\..\\Windows\\System32\\drivers\\etc\\hosts",
        "/etc/shadow",
        "\\\\server\\share\\file.txt",
        "C:\\Windows\\win.ini",
        "C:relative.txt",
        "..",
        ".",
        "...",
        " ",
        "dir/",
        "dir\\",
        "CON",
        "con.txt",
        "NUL",
        "COM1.log",
        "LPT9",
        "aux.h",
        "file.txt:hidden",
        "name.",
        "name ",
        "a<b>c|d?e*f\"g",
        "tab\there",
        "new\nline",
        "\u202Etxt.exe",
        "~/.ssh/authorized_keys",
        "$HOME/.bashrc",
        "%APPDATA%\\x",
        "-rf",
        new string('A', 1000),
        new string('/', 300),
        string.Concat(Enumerable.Repeat("../", 300)),
        string.Concat(Enumerable.Repeat("\u00e9", 500)) + ".txt",
    };

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void HostileName_OnceCleanedAndMadeSafe_NamesAFileInTheFolderAndNowhereElse(string hostile)
    {
        // What the app does with it: the transfer reads the name out of the block, and whoever saves the file runs
        // it through LocalNames.Safe before it comes near a path.
        byte[] raw = Encoding.UTF8.GetBytes(hostile);
        byte[] block = new byte[raw.Length + 8 <= 128 ? 128 : 1024];
        raw.AsSpan(0, Math.Min(raw.Length, block.Length)).CopyTo(block);
        if (raw.Length + 3 <= block.Length) "10"u8.CopyTo(block.AsSpan(raw.Length + 1));

        string name = LocalNames.Safe(YmodemFile.Parse(block).Name);

        string folder = Path.Combine(TestData.Root, "modem-names");
        string target = Path.GetFullPath(Path.Combine(folder, name));
        Assert.Equal(Path.GetFullPath(folder), Path.GetDirectoryName(target));
        Assert.Equal(name, Path.GetFileName(target));
        Assert.True(name.Length is > 0 and <= YmodemFile.MaxNameLength, name);
        Assert.True(Encoding.UTF8.GetByteCount(name) <= YmodemFile.MaxNameBytes, name);
        Assert.DoesNotContain(name, c => char.IsControl(c) || c is '/' or '\\');
        Assert.False(name is "." or "..", name);
        if (OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain(name, c => c is ':' or '<' or '>' or '|' or '?' or '*' or '"');
            Assert.DoesNotContain(name.Split('.')[0].ToUpperInvariant(), (string[])["CON", "PRN", "AUX", "NUL", "COM1", "LPT9"]);
            Assert.False(name.EndsWith('.') || name.EndsWith(' '), name);
        }
    }

    [Fact]
    public async Task HostileName_ReachesTheAppCleaned_HoweverItWasSent()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);
        string hostile = "../..\\\u202Eevil\u001b]0;title\a\r\n" + new string('x', 600) + ".sh";

        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, Block(0, Announcement(hostile, "0", size: 1024)), 2));
        transfer.Cancel();
        await EndedAsync(run, host);

        string offered = Assert.Single(host.Offered).Name;
        Assert.StartsWith("../..\\_evil_]0;title___xxx", offered, StringComparison.Ordinal);
        Assert.EndsWith(".sh", offered, StringComparison.Ordinal);
        Assert.Equal(YmodemFile.MaxNameLength, offered.Length);
    }

    // ---- Sizes the other side claims -------------------------------------------------------------

    [Fact]
    public async Task Ymodem_MoreDataThanAnnounced_IsCutAtTheSizeAndThenRefused()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);
        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, Block(0, Announcement("small.txt", "100")), 2));

        // The first block holds the hundred bytes and its padding, as any last block does. A second has no business.
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, Content(1024)), 1));
        await transfer.ReceiveAsync(Block(2, Content(1024)), CancellationToken.None);

        Assert.Equal(L.T("The server sent more data than expected, so the transfer was stopped."), await EndedAsync(run, host));
        var (file, complete) = Assert.Single(host.Closed);
        Assert.False(complete);
        Assert.Equal(Content(1024)[..100], file.ToArray());
        Assert.EndsWith(Convert.ToHexString(Goodbye), Convert.ToHexString(outbox.Sent), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ymodem_AHugeAnnouncedSize_SetsNothingAside_AndAFileThatEndsShortOfItIsNotKeptAsWhole()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Patient);
        await outbox.WaitForAsync(sent => sent.Length == 1);
        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, Block(0, Announcement("huge.img", "9223372036854775807")), 2));
        Assert.Equal(long.MaxValue, Assert.Single(host.Offered).Size);

        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(1, Content(1024)), 1));
        Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(2, Content(1024)), 1));

        // An end this far short of what was announced is asked about, and believed only as an end that came too soon.
        Assert.Equal(Bytes(Nak), await TellAsync(transfer, outbox, [Eot], 1));
        Assert.Equal(Bytes(Nak), await TellAsync(transfer, outbox, [Eot], 1));
        await transfer.ReceiveAsync([Eot], CancellationToken.None);

        Assert.Equal(L.T("The file ended before all of it had arrived."), await EndedAsync(run, host));
        var (file, complete) = Assert.Single(host.Closed);
        Assert.False(complete);
        Assert.Equal((2048L, 0), (file.Length, file.Resized));
    }

    [Fact]
    public async Task Ymodem_ASizeTooLargeToBeANumber_CountsAsUnknown_AndTheFileStillHasALimit()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Ymodem, Patient with { MaxUnannouncedSize = 3000 });
        await outbox.WaitForAsync(sent => sent.Length == 1);
        Assert.Equal(Bytes(Ack, WantCrc), await TellAsync(transfer, outbox, Block(0, Announcement("a.bin", "184467440737095516160")), 2));
        Assert.Equal(-1, Assert.Single(host.Offered).Size);

        for (int number = 1; number <= 3; number++) Assert.Equal(Bytes(Ack), await TellAsync(transfer, outbox, Block(number, Content(1024)), 1));
        await transfer.ReceiveAsync(Block(4, Content(1024)), CancellationToken.None);

        Assert.Equal(L.T("The server sent more data than expected, so the transfer was stopped."), await EndedAsync(run, host));
        Assert.Equal(3000, Assert.Single(host.Closed).File.Length);
    }

    [Fact]
    public async Task Xmodem_ASenderThatNeverStops_IsStoppedAtTheLimit()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient with { MaxUnannouncedSize = 10_000 });
        await outbox.WaitForAsync(sent => sent.Length == 1);

        Task sending = Task.Run(async () =>
        {
            for (int number = 1; await transfer.ReceiveAsync(Block((byte)number, Content(1024)), CancellationToken.None); number++)
            {
            }
        });

        Assert.Equal(L.T("The server sent more data than expected, so the transfer was stopped."), await EndedAsync(run, host));
        transfer.TakeLeftovers();
        await sending.WaitAsync(Patience);
        var (file, complete) = Assert.Single(host.Closed);
        Assert.False(complete);
        Assert.Equal(10_000, file.Length);
    }

    [Fact]
    public async Task Xmodem_ASenderThatNeverStops_IsCutOffByTheUsersCancel()
    {
        var host = new Host();
        var (transfer, outbox, _, run) = Receiving(ModemProtocol.Xmodem, Patient, host);
        host.OnProgress = done =>
        {
            if (done >= 300_000) transfer.Cancel();
        };
        await outbox.WaitForAsync(sent => sent.Length == 1);

        Task sending = Task.Run(async () =>
        {
            for (int number = 1; await transfer.ReceiveAsync(Block((byte)number, Content(1024)), CancellationToken.None); number++)
            {
            }
        });

        Assert.Null(await EndedAsync(run, host));
        transfer.TakeLeftovers();
        await sending.WaitAsync(Patience);
        var (file, complete) = Assert.Single(host.Closed);
        Assert.False(complete);
        Assert.InRange(file.Length, 300_000, 300_000 + 1024);
        Assert.EndsWith(Convert.ToHexString(Goodbye), Convert.ToHexString(outbox.Sent), StringComparison.Ordinal);
    }

    /// <summary>
    /// A line whose device has stopped it with flow control: what is written stays where it is, whatever is asked of
    /// it. Some connections say so by a task that never ends, others by not coming back from the call at all.
    /// </summary>
    private static Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> HeldBack(bool inTheCall, ManualResetEventSlim release) => (_, _) =>
    {
        if (!inTheCall) return new ValueTask(new TaskCompletionSource().Task);
        release.Wait(Patience, CancellationToken.None);
        return ValueTask.CompletedTask;
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LineThatHoldsBackWhatIsWritten_EndsTheTransferAfterAWhile(bool inTheCall)
    {
        using var release = new ManualResetEventSlim();
        var host = new Host();
        var transfer = ModemTransfer.Receiving(ModemProtocol.Xmodem, HeldBack(inTheCall, release), host, Alone);

        Assert.Equal(L.T("The server stopped answering."), await EndedAsync(transfer.RunAsync(), host));
        release.Set();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LineThatHoldsBackWhatIsWritten_IsLetGoWhenTheUserCancels(bool inTheCall)
    {
        // No wait runs out by itself here before the test does, so that it can only be the cancel that ends it.
        using var release = new ManualResetEventSlim();
        var host = new Host();
        var transfer = ModemTransfer.Receiving(ModemProtocol.Xmodem, HeldBack(inTheCall, release), host, Patient with { Answer = TimeSpan.FromHours(1), Gap = TimeSpan.FromMilliseconds(50) });
        Task run = Task.Run(transfer.RunAsync);

        transfer.Cancel();

        Assert.Null(await EndedAsync(run, host));
        release.Set();
    }

    /// <summary>Says the same thing over and over, as fast as it is taken, until the transfer wants no more.</summary>
    private static Task Flood(ModemTransfer transfer, string text) => Task.Run(async () =>
    {
        byte[] piece = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(text, 2000)));
        while (await transfer.ReceiveAsync(piece, CancellationToken.None))
        {
        }
    });

    [Fact]
    public async Task Sender_WhoseTerminalPrintsWithoutEnd_GivesUpWhenItsTimeIsOver()
    {
        // Output that never pauses leaves nothing to wait for, so no wait could run out.
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(100))], Alone);
        Task flood = Flood(transfer, "y\r\n");

        Assert.Equal(NotStarted, await EndedAsync(run, host));
        transfer.TakeLeftovers();
        await flood.WaitAsync(Patience);
        Assert.Equal(Goodbye, outbox.Sent);
    }

    [Fact]
    public async Task Sender_WhoseReceiverAnswersABlockWithoutEnd_GivesUpWhenItsTimeIsOver()
    {
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(100))], Alone with { Answer = TimeSpan.FromMilliseconds(500) });
        await TellAsync(transfer, outbox, [WantCrc], 133);
        Task flood = Flood(transfer, "y\r\n");

        Assert.Equal(L.T("The server stopped answering."), await EndedAsync(run, host));
        transfer.TakeLeftovers();
        await flood.WaitAsync(Patience);
    }

    [Fact]
    public async Task Sender_WhoseTerminalPrintsWithoutEnd_IsLetGoWhenTheUserCancels()
    {
        var (transfer, _, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(100))], Patient with { Answer = TimeSpan.FromHours(1) });
        Task flood = Flood(transfer, "y\r\n");
        await Task.Delay(20);

        transfer.Cancel();

        Assert.Null(await EndedAsync(run, host));
        transfer.TakeLeftovers();
        await flood.WaitAsync(Patience);
    }

    /// <summary>A sender that has sent its first block and was cancelled before it got an answer to it.</summary>
    private static async Task<(ModemTransfer Transfer, Outbox Outbox, Host Host, Task Run, int Before)> CancelledAfterABlockAsync()
    {
        // The test always says something next, so the wait for that must not run out first.
        var (transfer, outbox, host, run) = Sending(ModemProtocol.Xmodem, [InMemory("a.bin", Content(100))], Patient with { Unheard = TimeSpan.FromSeconds(20) });
        int block = (await TellAsync(transfer, outbox, [WantCrc], 133)).Length;

        transfer.Cancel();
        byte[] sent = await outbox.WaitForAsync(sent => sent.Length >= block + Goodbye.Length);
        Assert.Equal(Goodbye, sent[block..]);
        return (transfer, outbox, host, run, block);
    }

    [Theory]
    [InlineData(Ack)]
    [InlineData(Nak)]
    [InlineData(WantCrc)]
    [InlineData(WantStream)]
    public async Task Sender_CancelledWhileTheReceiverHearsNothing_TellsItAgainWhenItGoesOn(byte said)
    {
        // rx throws away what came along with the block that it answers, and rb all that comes in the second around the
        // end of a file. Then it goes on as if nothing had been said.
        var (transfer, outbox, host, run, before) = await CancelledAfterABlockAsync();

        await transfer.ReceiveAsync([said], CancellationToken.None);
        byte[] sent = await outbox.WaitForAsync(sent => sent.Length >= before + 2 * Goodbye.Length);
        Assert.Equal([.. Goodbye, .. Goodbye], sent[before..]);
        await transfer.ReceiveAsync([.. LrzszGoodbye, .. "\r\n$ "u8], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal("\r\n$ ", Encoding.ASCII.GetString([.. transfer.TakeLeftovers().SelectMany(piece => piece)]));
        Assert.Equal(before + 2 * Goodbye.Length, outbox.Sent.Length);
    }

    [Theory]
    [InlineData(Ack)]
    [InlineData(WantCrc)]
    public async Task Sender_CancelledAndHeard_SaysItOnce(byte said)
    {
        // What the receiver said last was on its way already, and the goodbye comes right behind it. Neither is shown.
        var (transfer, outbox, host, run, before) = await CancelledAfterABlockAsync();

        await transfer.ReceiveAsync([said, .. LrzszGoodbye, .. "\r\n$ "u8], CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal("\r\n$ ", Encoding.ASCII.GetString([.. transfer.TakeLeftovers().SelectMany(piece => piece)]));
        Assert.Equal(before + Goodbye.Length, outbox.Sent.Length);
    }

    [Theory]
    [InlineData("C:\\Users\\me>")]
    [InlineData("Goodbye.\r\n$ ")]
    [InlineData("^X^X^H^H\r\n$ ")]
    public async Task Sender_CancelledWithAShellOnTheLine_SaysItOnceAndShowsAllThatItWrote(string shown)
    {
        // The first two begin with the letters that ask a sender for blocks.
        var (transfer, outbox, host, run, before) = await CancelledAfterABlockAsync();

        await transfer.ReceiveAsync(Encoding.ASCII.GetBytes(shown), CancellationToken.None);

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(shown, Encoding.ASCII.GetString([.. transfer.TakeLeftovers().SelectMany(piece => piece)]));
        Assert.Equal(before + Goodbye.Length, outbox.Sent.Length);
    }

    [Fact]
    public async Task Sender_WhoseReceiverKnowsNoWayToBeTold_StopsTellingIt()
    {
        var (transfer, outbox, host, run, before) = await CancelledAfterABlockAsync();

        for (int told = 1; told <= 3; told++)
        {
            await outbox.WaitForAsync(sent => sent.Length >= before + told * Goodbye.Length);
            await transfer.ReceiveAsync([Nak], CancellationToken.None);
        }

        Assert.Null(await EndedAsync(run, host));
        Assert.Equal(before + 3 * Goodbye.Length, outbox.Sent.Length);
    }

    [Fact]
    public async Task Sender_CancelledWhileTheReceiverAsksWithoutAPause_EndsAllTheSame()
    {
        var (transfer, outbox, host, run, before) = await CancelledAfterABlockAsync();

        Task flood = Flood(transfer, "C");

        Assert.Null(await EndedAsync(run, host));
        transfer.TakeLeftovers();
        await flood.WaitAsync(Patience);
        Assert.Equal(before + 3 * Goodbye.Length, outbox.Sent.Length);
    }

    [Fact]
    public async Task Receiver_CancelledWhileABlockTricklesIn_DoesNotWaitForAllOfIt()
    {
        var (transfer, outbox, host, run) = Receiving(ModemProtocol.Xmodem, Patient with { Goodbye = TimeSpan.FromMilliseconds(150) });
        await outbox.WaitForAsync(sent => sent.Length == 1);
        byte[] block = Block(1, Content(1024));
        await transfer.ReceiveAsync(block[..100], CancellationToken.None);
        await Task.Delay(20);

        transfer.Cancel();

        // A byte every few milliseconds: none of the pauses is long, and all of them together would be many seconds.
        int said = 100;
        while (!run.IsCompleted && said < block.Length)
        {
            await transfer.ReceiveAsync([block[said++]], CancellationToken.None);
            await Task.Delay(10);
        }

        Assert.Null(await EndedAsync(run, host));
        Assert.InRange(said, 100, 600);
    }

    // ---- Anything at all -------------------------------------------------------------------------

    /// <summary>Takes the leftovers once a transfer is over, as the terminal does. From then on it refuses what it is given.</summary>
    private static async Task LetGoAsync(ModemTransfer transfer, Task run)
    {
        await run.WaitAsync(Patience);
        transfer.TakeLeftovers();
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem)]
    [InlineData(ModemProtocol.Ymodem)]
    public async Task Receiver_FedGarbage_EndsCleanlyOnceTheConnectionDoes(ModemProtocol protocol)
    {
        var random = new Random(21);
        byte[] alphabet = [Soh, Stx, Eot, Ack, Nak, Can, Backspace, Sub, WantCrc, WantStream, 0x00, 0xFF, 0xFE, (byte)'1', (byte)' '];
        for (int round = 0; round < 150; round++)
        {
            var (transfer, _, host, run) = Receiving(protocol, Alone);
            Task over = LetGoAsync(transfer, run);
            foreach (byte[] piece in Fuzz.Pieces(random, Fuzz.Garbage(random, 4000, alphabet), 1 + random.Next(1500)))
            {
                if (!await transfer.ReceiveAsync(piece, CancellationToken.None)) break;
            }

            transfer.ConnectionEnded();
            await over;

            Assert.True(host.FinishedCalls == 1, $"round {round}");
            Assert.True(host.Closed.Count <= host.Offered.Count, $"round {round}");
        }
    }

    [Fact]
    public async Task Receiver_FedADamagedExchange_EndsCleanlyAndNeverWritesMoreThanAnnounced()
    {
        // Waits of a few milliseconds: a damaged exchange leaves the receiver waiting for what will not come.
        var limits = new ModemLimits
        {
            Answer = TimeSpan.FromMilliseconds(40),
            Invitation = TimeSpan.FromMilliseconds(5),
            Block = TimeSpan.FromMilliseconds(5),
            Gap = TimeSpan.FromMilliseconds(5),
            Quiet = TimeSpan.FromMilliseconds(2),
            Unheard = TimeSpan.FromMilliseconds(2),
            MaxUnannouncedSize = 5000,
        };
        byte[] content = Content(2500);
        byte[][] exchange =
        [
            Block(0, Announcement("a.bin", "2500 14524770400 100644 0 1 2500")),
            Block(1, content[..1024]),
            Block(2, content[1024..2048]),
            Block(3, Padded(content[2048..2176], 128)),
            Block(4, Padded(content[2176..2304], 128)),
            Block(5, Padded(content[2304..2432], 128)),
            Block(6, Padded(content[2432..], 128)),
            [Eot],
            Block(0, new byte[128]),
        ];

        for (int round = 0; round < 60; round++)
        {
            // A seed of its own for each round, so that one round cut short does not change what the next ones are fed.
            var random = new Random(2200 + round);
            bool xmodem = round % 3 == 0;
            var (transfer, outbox, host, run) = Receiving(xmodem ? ModemProtocol.Xmodem : ModemProtocol.Ymodem, limits);
            foreach (byte[] message in xmodem ? exchange[1..^1] : exchange)
            {
                // Each message is said when the receiver has had a moment to answer the one before, the way a sender
                // waits its turn, and every few are damaged on their way: changed, cut, repeated or with noise in them.
                int had = outbox.Sent.Length;
                byte[] said = random.Next(3) == 0 ? Fuzz.Mutate(random, message) : message;
                if (!await transfer.ReceiveAsync(said, CancellationToken.None)) break;
                await outbox.GiveTimeAsync(had, TimeSpan.FromMilliseconds(4));
            }

            transfer.ConnectionEnded();
            await run.WaitAsync(Patience);
            transfer.TakeLeftovers();

            Assert.True(host.FinishedCalls == 1, $"round {round}");
            Assert.True(host.Closed.Count <= host.Offered.Count, $"round {round}");
            foreach (var (file, complete) in host.Closed)
            {
                long announced = host.Offered.Max(offered => offered.Size);
                Assert.True(file.Length <= (announced > 0 ? announced : limits.MaxUnannouncedSize), $"round {round}: {file.Length} bytes written of {announced} announced");
                Assert.True(file.Resized == 0, $"round {round}");
                if (complete && announced == 2500) Assert.True(content.AsSpan().SequenceEqual(file.ToArray()), $"round {round}: a file kept as whole is not the file that was sent");
            }
        }
    }

    [Theory]
    [InlineData(ModemProtocol.Xmodem1K)]
    [InlineData(ModemProtocol.Ymodem)]
    public async Task Sender_WhoseReceiverAnswersGarbage_EndsCleanly(ModemProtocol protocol)
    {
        var random = new Random(23);
        byte[] alphabet = [Ack, Ack, Ack, Nak, WantCrc, WantStream, Can, Eot, Soh, 0x00, 0xFF, (byte)'x'];
        for (int round = 0; round < 60; round++)
        {
            var (transfer, _, host, run) = Sending(protocol, [InMemory("a.bin", Content(20_000)), InMemory("b.bin", Content(3000))], Alone);
            Task over = LetGoAsync(transfer, run);
            foreach (byte[] piece in Fuzz.Pieces(random, Fuzz.Garbage(random, 400, alphabet), 1 + random.Next(40)))
            {
                if (!await transfer.ReceiveAsync(piece, CancellationToken.None)) break;
            }

            transfer.ConnectionEnded();
            await over;

            Assert.True(host.FinishedCalls == 1, $"round {round}");
        }
    }

    // ---- A terminal that hands its connection over -----------------------------------------------

    /// <summary>A scripted connection that also notes when it was told that a file's bytes are passing.</summary>
    private sealed class NotingTransport : ITerminalTransport
    {
        public ScriptedTransport Inner { get; } = new();

        public List<bool> Binary { get; } = [];

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken) => Inner.ReadAsync(buffer, cancellationToken);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => Inner.WriteAsync(data, cancellationToken);

        public ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken) => Inner.ResizeAsync(columns, rows, cancellationToken);

        public void SetBinary(bool binary)
        {
            lock (Binary) Binary.Add(binary);
        }

        public ValueTask DisposeAsync() => Inner.DisposeAsync();
    }

    private sealed class NoZmodem : IZmodemHost
    {
        public int Calls;

        public Task<Stream?> AcceptFileAsync(string name, long size, CancellationToken cancellation)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<Stream?>(null);
        }

        public void FinishFile(Stream file, bool complete) => Interlocked.Increment(ref Calls);

        public Task<IReadOnlyList<string>> ChooseFilesAsync(CancellationToken cancellation)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        public void ShowProgress(string name, long done, long total) => Interlocked.Increment(ref Calls);

        public void Finished(string? problem) => Interlocked.Increment(ref Calls);
    }

    private static (NotingTransport Transport, TerminalSession Terminal) StartTerminal(ModemLimits limits)
    {
        var transport = new NotingTransport();
        var terminal = new TerminalSession(transport, 80, 24) { ModemLimits = limits };
        terminal.Start();
        return (transport, terminal);
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > Patience) Assert.Fail($"Waited in vain for this: {what}");
            await Task.Delay(5);
        }
    }

    private static string FirstRow(TerminalSession terminal) => string.Concat(terminal.RowCells(0) ?? []).TrimEnd();

    [EngineFact]
    public async Task Terminal_WhileReceiving_KeepsTheFileOffTheScreenAndTypingOffTheLine()
    {
        var (transport, terminal) = StartTerminal(Patient);
        await using var _ = terminal;
        var zmodem = new NoZmodem();
        terminal.ZmodemHost = zmodem;
        var host = new Host();

        // A block that holds what would start a Zmodem transfer, were it output.
        byte[] content = Padded([.. "**\u0018B00000000000000\r\n"u8, .. "the file"u8], 128);

        Assert.True(terminal.ReceiveWithModem(ModemProtocol.Xmodem, host));
        Assert.True(terminal.ModemActive);
        Assert.Equal(Bytes(WantCrc), await transport.Inner.HeardAsync());

        terminal.SendText("typed in the middle");
        terminal.SendBytes([0x03]);
        transport.Inner.Say(Block(1, content));
        Assert.Equal(Bytes(Ack), await transport.Inner.HeardAsync());
        transport.Inner.Say([Eot]);
        Assert.Equal(Bytes(Ack), await transport.Inner.HeardAsync());

        Assert.Null(await host.Done.Task.WaitAsync(Patience));
        await UntilAsync(() => !terminal.ModemActive, "the terminal has its connection back");
        Assert.Equal(content, Assert.Single(host.Closed).File.ToArray());
        Assert.Equal(string.Empty, FirstRow(terminal));
        Assert.False(terminal.ZmodemActive);
        Assert.Equal(0, zmodem.Calls);
        Assert.Equal([true, false], transport.Binary);

        // The terminal is a terminal again: output shows, and typing goes out.
        transport.Inner.Say("$ ");
        await UntilAsync(() => FirstRow(terminal) == "$", "output is shown again");
        terminal.SendText("after");
        Assert.Equal("after", Encoding.ASCII.GetString(await transport.Inner.HeardAsync()));
    }

    [EngineFact]
    public async Task Terminal_Sending_PutsTheFileOnTheLine()
    {
        var (transport, terminal) = StartTerminal(Patient);
        await using var _ = terminal;
        var host = new Host();
        byte[] content = Content(128);

        Assert.True(terminal.SendWithModem(ModemProtocol.Xmodem, [InMemory("a.bin", content)], host));

        transport.Inner.Say([WantCrc]);
        Assert.Equal(Block(1, content), await transport.Inner.HeardAsync());
        transport.Inner.Say([Ack]);
        Assert.Equal(Bytes(Eot), await transport.Inner.HeardAsync());
        transport.Inner.Say([Ack]);

        Assert.Null(await host.Done.Task.WaitAsync(Patience));
        await UntilAsync(() => !terminal.ModemActive, "the terminal has its connection back");
        Assert.Equal(string.Empty, FirstRow(terminal));
    }

    [EngineFact]
    public async Task Terminal_WhatFollowsATransfer_IsShown()
    {
        var (transport, terminal) = StartTerminal(Patient);
        await using var _ = terminal;
        var host = new Host();
        Assert.True(terminal.ReceiveWithModem(ModemProtocol.Ymodem, host));
        Assert.Equal(Bytes(WantCrc), await transport.Inner.HeardAsync());

        // The sender has no files, and its prompt arrives in the same piece as its last block.
        transport.Inner.Say([.. Block(0, new byte[128]), .. "done $"u8]);

        Assert.Null(await host.Done.Task.WaitAsync(Patience));
        await UntilAsync(() => FirstRow(terminal) == "done $", "what followed the transfer is shown");
    }

    [EngineFact]
    public async Task Terminal_AQuestionInWhatFollowsATransfer_IsAnswered()
    {
        // Some shells ask with every prompt where the cursor is, and wait for the answer.
        var (transport, terminal) = StartTerminal(Patient);
        await using var _ = terminal;
        var host = new Host();
        Assert.True(terminal.ReceiveWithModem(ModemProtocol.Ymodem, host));
        Assert.Equal(Bytes(WantCrc), await transport.Inner.HeardAsync());

        transport.Inner.Say([.. Block(0, new byte[128]), .. "$ \u001B[6n"u8]);

        Assert.Equal(Bytes(Ack), await transport.Inner.HeardAsync());
        Assert.Equal("\u001B[1;3R", Encoding.ASCII.GetString(await transport.Inner.HeardAsync()));
    }

    [EngineFact]
    public async Task Terminal_ClosedInTheMiddleOfATransfer_EndsItWithoutAProblem()
    {
        var (transport, terminal) = StartTerminal(Patient);
        var host = new Host();
        Assert.True(terminal.ReceiveWithModem(ModemProtocol.Xmodem, host));
        Assert.Equal(Bytes(WantCrc), await transport.Inner.HeardAsync());

        await terminal.DisposeAsync();

        Assert.Null(await host.Done.Task.WaitAsync(Patience));
        await UntilAsync(() => !terminal.ModemActive, "the transfer has let go of the connection");
    }

    [EngineFact]
    public async Task Terminal_OneTransferAtATime_AndTheUserCanStopIt()
    {
        var (transport, terminal) = StartTerminal(Patient);
        await using var _ = terminal;
        var host = new Host();
        Assert.True(terminal.ReceiveWithModem(ModemProtocol.Xmodem, host));
        Assert.Equal(Bytes(WantCrc), await transport.Inner.HeardAsync());

        Assert.False(terminal.ReceiveWithModem(ModemProtocol.Ymodem, new Host()));
        Assert.False(terminal.SendWithModem(ModemProtocol.Xmodem, [InMemory("a.bin", Content(10))], new Host()));

        terminal.CancelModem();

        Assert.Null(await host.Done.Task.WaitAsync(Patience));
        Assert.Equal(Goodbye, await transport.Inner.HeardAsync());
        await UntilAsync(() => !terminal.ModemActive, "the terminal has its connection back");
        Assert.True(terminal.ReceiveWithModem(ModemProtocol.Xmodem, new Host()));
        terminal.CancelModem();
    }

    [EngineFact]
    public async Task Terminal_WhoseConnectionEnds_EndsTheTransferWithIt()
    {
        var (transport, terminal) = StartTerminal(Patient);
        await using var _ = terminal;
        var host = new Host();
        Assert.True(terminal.ReceiveWithModem(ModemProtocol.Xmodem, host));
        Assert.Equal(Bytes(WantCrc), await transport.Inner.HeardAsync());

        transport.Inner.End();

        Assert.Equal(L.T("The other side closed the connection."), await host.Done.Task.WaitAsync(Patience));
        await UntilAsync(() => terminal.HasEnded && !terminal.ModemActive, "the terminal has ended");
        Assert.False(terminal.ReceiveWithModem(ModemProtocol.Xmodem, new Host()));
    }
}
