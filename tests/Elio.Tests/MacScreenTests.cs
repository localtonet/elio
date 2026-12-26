using System.Buffers.Binary;
using System.Runtime.InteropServices;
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

    private static (MacScreenSession Session, Stream FromElio, Stream ToElio) Connect(Action? decoderMade = null)
    {
        var toElio = new System.IO.Pipelines.Pipe();
        var fromElio = new System.IO.Pipelines.Pipe();
        var session = new MacScreenSession(
            new MacScreenLink(new Duplex(toElio.Reader.AsStream(), fromElio.Writer.AsStream()), "secret-token", new Nothing()),
            (_, _) =>
            {
                decoderMade?.Invoke();
                return new Painter();
            });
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

    [Fact]
    public async Task WhileNobodyLooks_TheMacIsToldOfNoPicture_AndGoesOnFromAWholeOneAfterwards()
    {
        int decoders = 0;
        (MacScreenSession session, Stream fromElio, Stream toElio) = Connect(() => Interlocked.Increment(ref decoders));
        void Picture(byte color, bool whole) => Write(toElio, 2, 0, 0, 0, 0, 0, 0, 0, 1, (byte)(whole ? 1 : 0), color);
        int Shown()
        {
            int shown = -1;
            session.ReadFrame((pixels, _, _, _) => shown = pixels[0]);
            return shown;
        }

        session.Start();
        Assert.Equal(1, Said(fromElio).Item1);
        Write(toElio, 1, 0, 4, 0, 2);
        Picture(1, whole: true);
        Assert.Equal((9, ""), Said(fromElio));

        // What comes after the pictures shows that they have been read.
        var read = new TaskCompletionSource();
        session.ClipboardReceived += _ => read.TrySetResult();
        session.Paused = true;
        Picture(2, whole: false);
        Picture(3, whole: false);
        Write(toElio, 10, "read"u8.ToArray());
        await read.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, Shown());

        // A whole picture is asked for ahead of the word that there is room for more.
        session.Paused = false;
        Assert.Equal(new[] { (8, ""), (9, ""), (9, "") }, new[] { Said(fromElio), Said(fromElio), Said(fromElio) });
        Picture(4, whole: false);
        Assert.Equal((9, ""), Said(fromElio));
        Assert.Equal(-1, Shown());

        var drawn = new TaskCompletionSource();
        session.FrameChanged += () => drawn.TrySetResult();
        Picture(5, whole: true);
        await drawn.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(5, Shown());
        Assert.Equal(2, decoders);
        await session.DisposeAsync();
    }

    [Fact]
    public void TheHelperIsToldOnlyWhatADeviceAsksFor()
    {
        Assert.Equal(string.Empty, MacScreenLauncher.Options(default));
        Assert.Equal(" --max-width 1600 --fps 30", MacScreenLauncher.Options(new MacScreenWish(1600, 30)));
    }

    [Fact]
    public void WhatADecoderHasToKnowFirst_IsFoundAheadOfAWholePicture()
    {
        byte[] sequence = [0, 0, 0, 1, 0x67, 1, 0, 0, 3], pictures = [0, 0, 0, 1, 0x68, 2], picture = [0, 0, 0, 1, 0x65, 3, 4, 5];
        Assert.Equal((9, 15), AnnexB.Split([.. sequence, .. pictures, .. picture]));
        Assert.Equal(default, AnnexB.Split([0, 0, 0, 1, 0x41, 3, 4, 5]));
        Assert.Equal(default, AnnexB.Split(picture));
        Assert.Equal(default, AnnexB.Split([.. sequence, .. pictures]));
        Assert.Equal(default, AnnexB.Split([.. sequence, .. picture]));
        Assert.Equal(default, AnnexB.Split([0, 0, 0, 1]));
        Assert.Equal(default, AnnexB.Split([]));
    }

    // Devices keep the two halves of the color in one plane, value by value, or in two, and let rows be longer than the picture.
    [Theory]
    [InlineData(1, 4, 3)]
    [InlineData(2, 6, 8)]
    public void TheColorsOfAVideo_ComeOutAsTheyWentIn(int step, int lumaStride, int chromaStride)
    {
        // Four pixels by four, in blocks of four: black, white, red and a blue.
        (byte Light, byte Blue, byte Red)[] blocks = [(16, 128, 128), (235, 128, 128), (63, 102, 240), (32, 240, 118)];
        uint[] colors = [0xFF000000, 0xFFFFFFFF, 0xFF0001FF, 0xFFFF0001];

        var luma = new byte[lumaStride * 4];
        var chroma = new byte[(chromaStride * 2) + (step == 1 ? chromaStride * 2 : 1)];
        int second = step == 1 ? chromaStride * 2 : 1;
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                (luma[(y * lumaStride) + x], byte blue, byte red) = blocks[(y / 2 * 2) + (x / 2)];
                chroma[(y / 2 * chromaStride) + (x / 2 * step)] = blue;
                chroma[second + (y / 2 * chromaStride) + (x / 2 * step)] = red;
            }

        var rgba = new byte[5 * 4 * 4];
        GCHandle light = GCHandle.Alloc(luma, GCHandleType.Pinned), color = GCHandle.Alloc(chroma, GCHandleType.Pinned);
        VideoColors.ToRgba(light.AddrOfPinnedObject(), lumaStride, color.AddrOfPinnedObject(), color.AddrOfPinnedObject() + second, chromaStride, step, 4, 4, rgba, across: 5);
        light.Free();
        color.Free();

        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 5; x++)
            {
                uint pixel = BinaryPrimitives.ReadUInt32LittleEndian(rgba.AsSpan(((y * 5) + x) * 4));
                Assert.Equal(x == 4 ? 0 : colors[(y / 2 * 2) + (x / 2)], pixel);
            }

        Assert.Throws<ArgumentOutOfRangeException>(() => VideoColors.ToRgba(0, 4, 0, 0, 2, 2, 4, 6, rgba, across: 5));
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
