using System.Buffers.Binary;
using Elio.Connections;
using Elio.Core;
using Elio.UI.MacScreen;

namespace Elio.Tests;

public sealed class MacScreenTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // Speaks as the helper does, over two pipes joined the other way round.
    private sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => write.Flush();
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            read.Dispose();
            write.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class Painter : IVideoDecoder
    {
        public bool Decode(ReadOnlySpan<byte> accessUnit, byte[] rgba)
        {
            rgba.AsSpan().Fill(accessUnit[0]);
            return true;
        }

        public void Dispose()
        {
        }
    }

    private static (MacScreenSession Session, Stream FromElio, Stream ToElio) Connect()
    {
        var toElio = new System.IO.Pipelines.Pipe();
        var fromElio = new System.IO.Pipelines.Pipe();
        var session = new MacScreenSession(
            new MacScreenLink(new Duplex(toElio.Reader.AsStream(), fromElio.Writer.AsStream()), "secret-token", new Nothing()),
            (_, _) => new Painter());
        return (session, fromElio.Reader.AsStream(), toElio.Writer.AsStream());
    }

    private static (byte Type, byte[] Body) Read(Stream stream)
    {
        var header = new byte[5];
        stream.ReadExactly(header);
        var body = new byte[BinaryPrimitives.ReadInt32BigEndian(header) - 1];
        stream.ReadExactly(body);
        return (header[4], body);
    }

    private static void Write(Stream stream, byte type, params byte[] body)
    {
        var message = new byte[body.Length + 5];
        BinaryPrimitives.WriteInt32BigEndian(message, body.Length + 1);
        message[4] = type;
        body.CopyTo(message, 5);
        stream.Write(message);
        stream.Flush();
    }

    [Fact]
    public async Task ShowsWhatTheMacSendsAndSendsWhatIsDoneHere()
    {
        (MacScreenSession session, Stream fromElio, Stream toElio) = Connect();
        var framed = new TaskCompletionSource();
        var allowed = new TaskCompletionSource<MacScreenAccess>();
        session.FrameChanged += () => framed.TrySetResult();
        session.AccessChanged += access => allowed.TrySetResult(access);
        session.Start();

        (byte type, byte[] body) = Read(fromElio);
        Assert.Equal(1, type);
        Assert.Equal("secret-token"u8.ToArray(), body);

        Write(toElio, 3, 1, 0);
        Assert.Equal(new MacScreenAccess(true, false), await allowed.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        Write(toElio, 1, 0, 4, 0, 2);
        Write(toElio, 2, 0, 0, 0, 0, 0, 0, 0, 1, 1, 7);
        await framed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        int reads = 0;
        session.ReadFrame((pixels, width, height, _) =>
        {
            reads++;
            Assert.Equal((4, 2), (width, height));
            Assert.All(pixels.ToArray(), value => Assert.Equal(7, value));
        });
        session.ReadFrame((_, _, _, _) => reads++);
        Assert.Equal(1, reads);
        Assert.Equal((9, ""), Said(fromElio));

        session.MouseMove(3, 1);
        session.MouseButton(RdpPointerButton.Right, pressed: true);
        session.Key(0x38, pressed: true);
        session.Key(0x2E, pressed: true);
        session.ReleaseAll();
        Assert.Equal((2, "0003 0001"), Said(fromElio));
        Assert.Equal((3, "0101 0003 0001"), Said(fromElio));
        Assert.Equal((5, "0037 01"), Said(fromElio)); // Alt is Command.
        Assert.Equal((5, "0008 01"), Said(fromElio));
        var released = new[] { Said(fromElio), Said(fromElio), Said(fromElio) };
        Assert.Contains((5, "0037 00"), released);
        Assert.Contains((5, "0008 00"), released);
        Assert.Contains((3, "0100 0003 0001"), released);

        // Half a point waits for the other half.
        session.Wheel(vertical: true, 1);
        session.Wheel(vertical: true, 1);
        session.Wheel(vertical: false, 120);
        Assert.Equal((4, "0000 0001"), Said(fromElio));
        Assert.Equal((4, "FFC4 0000"), Said(fromElio));

        var copied = new TaskCompletionSource<string>();
        session.ClipboardReceived += text => copied.TrySetResult(text);
        Write(toElio, 10, "ığü"u8.ToArray());
        Assert.Equal("ığü", await copied.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        session.SetClipboard("şç");
        Assert.Equal((10, "C59F C3A7"), Said(fromElio));

        // A paste that has something to bring over first is kept from the Mac, and pressed once it is there.
        int asked = 0;
        session.Pasting = () => ++asked > 0;
        session.Key(0x38, pressed: true);
        session.Key(0x2F, pressed: true);
        session.Key(0x2F, pressed: false);
        session.Key(0x38, pressed: false);
        session.Paste();
        Assert.Equal(1, asked);
        Assert.Equal(
            new[] { (5, "0037 01"), (5, "0037 00"), (5, "0037 01"), (5, "0009 01"), (5, "0009 00"), (5, "0037 00") },
            Enumerable.Range(0, 6).Select(_ => Said(fromElio)).ToArray());

        await session.DisposeAsync();
        await session.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static (int, string) Said(Stream stream)
    {
        (byte type, byte[] body) = Read(stream);
        string hex = Convert.ToHexString(body);
        return (type, string.Join(' ', hex.Chunk(4).Select(part => new string(part))));
    }

    [Fact]
    public void FilesArePutOnTheMacsClipboardByNameWhateverTheyHold()
    {
        string command = MacPasteboard.PutFiles(["/Users/a/bir dosya.txt", "/Users/a/it's $HOME.txt"]);
        Assert.Contains("'/Users/a/bir dosya.txt' '/Users/a/it'\\''s $HOME.txt'", command);
        Assert.DoesNotContain("'", command[command.IndexOf("function", StringComparison.Ordinal)..command.IndexOf("}'", StringComparison.Ordinal)]);
    }

    [Fact]
    public async Task AHelperThatGoesAwayIsReported()
    {
        (MacScreenSession session, _, Stream toElio) = Connect();
        session.Start();
        toElio.Dispose();
        await Assert.ThrowsAsync<IOException>(() => session.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await session.DisposeAsync();
    }

    // With a recording from a Mac named by ELIO_H264, checks that Windows decodes it, and how long that takes.
    [Fact]
    public void DecodesARecordingFromAMac()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("ELIO_H264") is not { Length: > 0 } path) return;

        byte[] video = File.ReadAllBytes(path);
        List<Range> units = AccessUnits(video);
        var rgba = new byte[1920 * 1080 * 4];
        using var decoder = new WindowsH264Decoder(1920, 1080);
        int pictures = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (Range unit in units)
            if (decoder.Decode(video.AsSpan(unit), rgba)) pictures++;
        clock.Stop();

        string? shot = Environment.GetEnvironmentVariable("ELIO_H264_PICTURE");
        if (shot is not null) File.WriteAllBytes(shot, rgba);
        output.WriteLine($"{pictures} pictures from {units.Count} units, {clock.Elapsed.TotalMilliseconds / Math.Max(1, pictures):F1} ms each");
        Assert.InRange(pictures, units.Count - 1, units.Count);
    }

    // The helper puts one picture in one slice, after the parameter sets when it is a key frame.
    private static List<Range> AccessUnits(byte[] video)
    {
        var units = new List<Range>();
        int begin = 0;
        bool sliced = false;
        for (int at = 0; at + 4 < video.Length; at++)
        {
            if (video[at] != 0 || video[at + 1] != 0 || video[at + 2] != 0 || video[at + 3] != 1) continue;
            int kind = video[at + 4] & 0x1F;
            if (sliced)
            {
                units.Add(begin..at);
                begin = at;
                sliced = false;
            }

            if (kind is 1 or 5) sliced = true;
            at += 3;
        }

        units.Add(begin..video.Length);
        return units;
    }
}
