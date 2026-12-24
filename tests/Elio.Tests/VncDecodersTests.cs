using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// The pictures a VNC server sends, in each form Elio asks for, and what happens to those that are wrong. A server is
/// not trusted: whatever it sends, nothing is written outside the picture and nothing runs or grows without end.
/// </summary>
public sealed class VncDecodersTests
{
    private const int Side = 200;

    private static readonly byte[] Red = [255, 0, 0, 255], Green = [0, 255, 0, 255], Blue = [0, 0, 255, 255], White = [255, 255, 255, 255], Black = [0, 0, 0, 255];

    private static VncPicture Picture(int width = Side, int height = Side)
    {
        var picture = new VncPicture();
        picture.Resize(width, height);
        return picture;
    }

    private static VncPicture Decode(byte[] data, int encoding, int x, int y, int width, int height, VncPicture? on = null)
    {
        VncPicture picture = on ?? Picture();
        var source = new MemoryStream(data);
        using var decoder = new VncDecoder(new VncReader(source), picture);
        decoder.Decode(encoding, x, y, width, height);
        Assert.Equal(source.Length, source.Position);
        return picture;
    }

    private static void Refused(byte[] data, int encoding, int x, int y, int width, int height)
    {
        VncPicture picture = Picture();
        using var decoder = new VncDecoder(new VncReader(new MemoryStream(data)), picture);
        var refused = Assert.Throws<VncException>(() => decoder.Decode(encoding, x, y, width, height));
        Assert.Contains(VncDecoder.Name(encoding), refused.Message, StringComparison.Ordinal);
    }

    private static byte[] At(VncPicture picture, int x, int y) => picture.Row(x, y, 1).ToArray();

    // Every pixel is what the function says, inside and outside of what was drawn.
    private static void All(VncPicture picture, Func<int, int, byte[]> expected)
    {
        for (int y = 0; y < picture.Height; y++)
        {
            ReadOnlySpan<byte> row = picture.Row(0, y, picture.Width);
            for (int x = 0; x < picture.Width; x++)
                if (!row.Slice(x * 4, 4).SequenceEqual(expected(x, y))) Assert.Fail($"At {x},{y}: {Convert.ToHexString(row.Slice(x * 4, 4))} and not {Convert.ToHexString(expected(x, y))}");
        }
    }

    private static bool In(int x, int y, int left, int top, int width, int height) => x >= left && x < left + width && y >= top && y < top + height;

    [Fact]
    public void RawPixelsAreTakenAsTheyAreAndMadeOpaque()
    {
        VncPicture picture = Decode(new Rfb().Pixels(6, 10, 20, 30).Bytes, VncDecoder.Raw, 197, 198, 3, 2);
        All(picture, (x, y) => In(x, y, 197, 198, 3, 2) ? [10, 20, 30, 255] : Black);
    }

    [Theory]
    [InlineData(3, 0)]
    [InlineData(-3, 0)]
    [InlineData(0, 2)]
    [InlineData(0, -2)]
    [InlineData(2, 1)]
    public void PartsOfThePictureAreMovedEvenOntoThemselves(int right, int down)
    {
        VncPicture picture = Picture();
        for (int y = 0; y < Side; y++)
            for (int x = 0; x < Side; x++) new byte[] { (byte)x, (byte)y, 7, 255 }.CopyTo(picture.Row(x, y, 1));

        Decode(new Rfb().U16(50, 60).Bytes, VncDecoder.CopyRect, 50 + right, 60 + down, 20, 10, picture);
        All(picture, (x, y) => In(x, y, 50 + right, 60 + down, 20, 10) ? [(byte)(x - right), (byte)(y - down), 7, 255] : [(byte)x, (byte)y, 7, 255]);
    }

    [Fact]
    public void RreIsOneColourWithPiecesOnIt()
    {
        byte[] data = new Rfb().U32(2).Raw(Red).Raw(Green).U16(0, 0, 4, 1).Raw(Blue).U16(9, 9, 1, 1).Bytes;
        VncPicture picture = Decode(data, VncDecoder.Rre, 20, 30, 10, 10);
        All(picture, (x, y) => In(x, y, 20, 30, 4, 1) ? Green : (x, y) == (29, 39) ? Blue : In(x, y, 20, 30, 10, 10) ? Red : Black);
    }

    [Fact]
    public void HextileKeepsItsColoursFromTileToTile()
    {
        // 34 by 18: three tiles in a row, the last of them two wide, and a second row two high.
        var data = new Rfb();
        data.U8(2 | 4 | 8).Raw(Red).Raw(Green).U8(1).U8(0x12, 0x31); // red, with green 4 by 2 at 1,2
        data.U8(0);                                                  // red again
        data.U8(8).U8(1).U8(0x1F, 0x00);                             // red, with green at 1,15
        data.U8(1).Pixels(16 * 2, 1, 2, 3);                          // as it is
        data.U8(8 | 16).U8(2).Raw(Blue).U8(0x00, 0x00).Raw(White).U8(0xF1, 0x00); // red, with a blue and a white pixel
        data.U8(2).Raw(Blue);                                        // blue

        VncPicture picture = Decode(data.Bytes, VncDecoder.Hextile, 100, 100, 34, 18);
        All(picture, (x, y) =>
        {
            (x, y) = (x - 100, y - 100);
            if (!In(x, y, 0, 0, 34, 18)) return Black;
            if (In(x, y, 1, 2, 4, 2) || (x, y) == (33, 15)) return Green;
            if (In(x, y, 0, 16, 16, 2)) return [1, 2, 3, 255];
            if ((x, y) == (16, 16)) return Blue;
            if ((x, y) == (31, 17)) return White;
            return In(x, y, 32, 16, 2, 2) ? Blue : Red;
        });
    }

    [Fact]
    public void ZrleKnowsEveryKindOfTileAndOneStreamForAllOfThem()
    {
        using var zlib = new ZrleStream();
        VncPicture picture = Picture();
        var kinds = new List<byte[]>
        {
            // One colour, and each pixel as it is.
            new Rfb().U8(1).U8(9, 8, 7).Bytes,
            new Rfb().U8(0).Raw([.. Enumerable.Range(0, 70 * 3).Select(i => (byte)i)]).Bytes,

            // Two, four and sixteen colours: one, two and four bits a pixel, with each row starting on a byte of its own.
            new Rfb().U8(2).U8(1, 1, 1, 2, 2, 2).Raw([.. Enumerable.Repeat(new byte[] { 0b01010101, 0b01000000 }, 7).SelectMany(b => b)]).Bytes,
            new Rfb().U8(4).U8(0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3).Raw([.. Enumerable.Repeat(new byte[] { 0b00011011, 0b00011011, 0b00010000 }, 7).SelectMany(b => b)]).Bytes,
            new Rfb().U8(16).Raw([.. Enumerable.Range(0, 16).SelectMany(i => new[] { (byte)i, (byte)i, (byte)i })]).Raw([.. Enumerable.Repeat(new byte[] { 0x01, 0x23, 0x45, 0x67, 0x89 }, 7).SelectMany(b => b)]).Bytes,

            // Runs that go on from one row to the next, of any colour and of a few.
            new Rfb().U8(128).U8(5, 5, 5, 24).U8(6, 6, 6, 44).Bytes,
            new Rfb().U8(130).U8(1, 1, 1, 2, 2, 2).U8(0, 1, 128, 9).U8(129, 57).Bytes,
        };

        var expected = new List<Func<int, int, byte>>
        {
            (_, _) => 9,
            (x, y) => (byte)((y * 10 + x) * 3),
            (x, _) => (byte)(1 + x % 2),
            (x, _) => (byte)(x % 4),
            (x, _) => (byte)x,
            (x, y) => (byte)(y * 10 + x < 25 ? 5 : 6),
            (x, y) => (y * 10 + x) switch { 0 => 1, 1 => 2, < 12 => 1, _ => 2 },
        };

        // Rectangle after rectangle on the one stream, which has to go on where the block before it ended.
        for (int i = 0; i < kinds.Count * 3; i++)
        {
            int kind = i % kinds.Count;
            var source = new MemoryStream(zlib.Block(kinds[kind]));
            Decoder(source).Decode(VncDecoder.Zrle, 3, 4 + kind * 8, 10, 7);
            Assert.Equal(source.Length, source.Position);
        }

        All(picture, (x, y) =>
        {
            int kind = (y - 4) / 8, row = (y - 4) % 8;
            if (x < 3 || x >= 13 || y < 4 || row == 7 || kind >= kinds.Count) return Black;
            byte red = expected[kind](x - 3, row);
            return kind switch { 0 => [9, 8, 7, 255], 1 => [red, (byte)(red + 1), (byte)(red + 2), 255], _ => [red, red, red, 255] };
        });
        _decoder?.Dispose();

        VncDecoder Decoder(Stream source)
        {
            _source ??= new Switch();
            _source.Now = source;
            return _decoder ??= new VncDecoder(new VncReader(_source), picture);
        }
    }

    private VncDecoder? _decoder;
    private Switch? _source;

    // Hands out one stream after the other, as a connection hands out one message after the other.
    private sealed class Switch : MemoryStream
    {
        public Stream Now { get; set; } = Null;

        public override int Read(Span<byte> buffer) => Now.Read(buffer);
    }

    [Fact]
    public void ZrleCutsLargeRectanglesIntoTilesOf64()
    {
        using var zlib = new ZrleStream();
        var tiles = new Rfb();
        for (int tile = 0; tile < 3 * 2; tile++) tiles.U8(1).U8(tile, 0, 0);

        VncPicture picture = Decode(zlib.Block(tiles.Bytes), VncDecoder.Zrle, 1, 1, 130, 65);
        All(picture, (x, y) => In(x, y, 1, 1, 130, 65) ? [(byte)((x - 1) / 64 + (y - 1) / 64 * 3), 0, 0, 255] : Black);
    }

    [Fact]
    public void RectanglesOutsideThePictureAreRefusedBeforeAnythingIsRead()
    {
        foreach (int encoding in new[] { VncDecoder.Raw, VncDecoder.CopyRect, VncDecoder.Rre, VncDecoder.Hextile, VncDecoder.Zrle })
        {
            Refused([], encoding, Side - 1, 0, 2, 1);
            Refused([], encoding, 0, Side - 1, 1, 2);
            Refused([], encoding, 65535, 65535, 65535, 65535);
        }

        // Nor may a part that is moved come from outside.
        Refused(new Rfb().U16(Side - 1, 0).Bytes, VncDecoder.CopyRect, 0, 0, 2, 1);
        Refused(new Rfb().U16(0, 65535).Bytes, VncDecoder.CopyRect, 0, 0, 1, 1);
    }

    [Fact]
    public void APictureInAFormThatWasNotAskedForEndsTheSession()
    {
        var refused = Assert.Throws<VncException>(() => Decode([], 7, 0, 0, 1, 1));
        Assert.Contains("7", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RrePiecesStayInTheRectangleAndPaintNoMoreThanItHolds()
    {
        Refused(new Rfb().U32(101).Raw(Red).Bytes, VncDecoder.Rre, 0, 0, 10, 10);
        Refused(new Rfb().U32(1).Raw(Red).Raw(Green).U16(9, 0, 2, 1).Bytes, VncDecoder.Rre, 0, 0, 10, 10);
        Refused(new Rfb().U32(1).Raw(Red).Raw(Green).U16(0, 9, 1, 2).Bytes, VncDecoder.Rre, 0, 0, 10, 10);

        // Two pieces as large as the rectangle: each is allowed, together they are a waste of this computer's time.
        Refused(new Rfb().U32(2).Raw(Red).Raw(Green).U16(0, 0, 10, 10).Raw(Blue).U16(0, 0, 10, 10).Bytes, VncDecoder.Rre, 0, 0, 10, 10);
    }

    [Fact]
    public void HextilePiecesStayInTheirTile()
    {
        Refused(new Rfb().U8(32).Bytes, VncDecoder.Hextile, 0, 0, 16, 16);
        Refused(new Rfb().U8(8).U8(1).U8(0xF0, 0x10).Bytes, VncDecoder.Hextile, 0, 0, 16, 16);

        // The last tile is as small as what is left of the rectangle.
        Refused(new Rfb().U8(8).U8(1).U8(0x03, 0x00).Bytes, VncDecoder.Hextile, 0, 0, 3, 3);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(127)]
    [InlineData(129)]
    public void ZrleTilesOfNoKnownKindAreRefused(int kind)
    {
        using var zlib = new ZrleStream();
        Refused(zlib.Block([(byte)kind, 0, 0, 0]), VncDecoder.Zrle, 0, 0, 1, 1);
    }

    [Fact]
    public void ZrleColoursAndRunsStayWhereTheyBelong()
    {
        // The third of three colours that two bits can name a fourth of, as pixels and as a run.
        Zrle(new Rfb().U8(3).U8(new int[9]).U8(0b11000000), 1, 1);
        Zrle(new Rfb().U8(130).U8(new int[6]).U8(2), 1, 1);

        // Runs that are longer than what is left of the tile, the second by counting on without an end.
        Zrle(new Rfb().U8(128).U8(1, 2, 3, 100), 10, 10);
        Zrle(new Rfb().U8(128).U8(1, 2, 3).Raw([.. Enumerable.Repeat((byte)255, 100_000)]), 64, 64);
        Zrle(new Rfb().U8(130).U8(new int[6]).U8(1, 128, 99), 10, 10);

        // A block whose length no rectangle of this size could need, and one that ends too early.
        Refused(new Rfb().U32(uint.MaxValue).Bytes, VncDecoder.Zrle, 0, 0, 10, 10);
        Zrle(new Rfb().U8(0).U8(1, 2, 3), 10, 10);

        // What was never compressed.
        Refused(new Rfb().U32(8).U8(1, 2, 3, 4, 5, 6, 7, 8).Bytes, VncDecoder.Zrle, 0, 0, 10, 10);

        static void Zrle(Rfb tile, int width, int height)
        {
            using var zlib = new ZrleStream();
            Refused(zlib.Block(tile.Bytes), VncDecoder.Zrle, 0, 0, width, height);
        }
    }

    [Fact]
    public void CompressedDataThatNeverEndsIsNotInflated()
    {
        // Half a gigabyte of zeros, in half a megabyte, behind the one pixel of the rectangle.
        using var zlib = new ZrleStream();
        var tiles = new byte[1 << 29];
        (tiles[0], tiles[1]) = (1, 200);
        byte[] block = zlib.Block(tiles);
        Array.Clear(tiles);
        Assert.InRange(block.Length, 1, 1 << 20);

        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Refused(block, VncDecoder.Zrle, 0, 0, 64, 64);

        // And the few bytes that fit the length a small rectangle may have are refused too, instead of being kept for
        // the next one.
        using var small = new ZrleStream();
        Refused(small.Block(new Rfb().U8(1, 200, 0, 0).Raw(new byte[5000]).Bytes), VncDecoder.Zrle, 0, 0, 64, 64);
        using var one = new ZrleStream();
        Refused(one.Block([1, 200, 0, 0, 1]), VncDecoder.Zrle, 0, 0, 64, 64);

        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - allocated, 0, 4 << 20);
    }

    [Fact]
    public void AnotherSizeKeepsWhatBothHaveInCommon()
    {
        VncPicture picture = Decode(new Rfb().Pixels(4, 1, 2, 3).Bytes, VncDecoder.Raw, 0, 0, 2, 2);
        picture.Resize(1, 300);
        All(picture, (_, y) => y < 2 ? [1, 2, 3, 255] : Black);
        picture.Resize(0, 0);
        Assert.Empty(picture.Pixels);
        Assert.Throws<VncException>(() => picture.Resize(VncLimits.LargestSide + 1, 1));
        Assert.Throws<VncException>(() => picture.Resize(65535, 65535));
    }

    [Fact]
    public void ThePointerIsSeeThroughWhereItsMaskSaysSo()
    {
        // Nine wide, so that the mask takes two bytes a row.
        byte[] data = new Rfb().Pixels(18, 200, 100, 50).U8(0b10000000, 0b10000000).U8(0b01000000, 0).Bytes;
        (RdpCursorKind kind, RdpCursor? pointer) = Cursor(data, 40, 1, 9, 2);
        Assert.Equal(RdpCursorKind.Custom, kind);
        Assert.Equal((9, 2, 8, 1), (pointer!.Width, pointer.Height, pointer.HotspotX, pointer.HotspotY));
        for (int i = 0; i < 18; i++)
            Assert.Equal(i is 0 or 8 or 10 ? [200, 100, 50, 255] : [0, 0, 0, 0], pointer.Rgba.AsSpan(i * 4, 4).ToArray());

        Assert.Equal((RdpCursorKind.Hidden, null), Cursor([], 0, 0, 0, 0));

        // One too large to be a pointer is read past, and what follows it is still read right.
        Assert.Equal((RdpCursorKind.Default, null), Cursor(new byte[600 * 4 + 75], 0, 0, 600, 1));
        Assert.Throws<VncException>(() => Cursor([], 0, 0, 65535, 65535));

        static (RdpCursorKind, RdpCursor?) Cursor(byte[] data, int hotX, int hotY, int width, int height)
        {
            var source = new MemoryStream(data);
            using var decoder = new VncDecoder(new VncReader(source), Picture());
            (RdpCursorKind, RdpCursor?) made = decoder.Cursor(hotX, hotY, width, height);
            Assert.Equal(source.Length, source.Position);
            return made;
        }
    }

    [Fact]
    public void WhateverAServerSendsEndsInAPictureOrARefusal()
    {
        var random = new Random(20261);
        using var zlib = new ZrleStream();
        byte[] tile = new Rfb().U8(128).U8(5, 5, 5, 24).U8(6, 6, 6, 74).Bytes;
        (int Encoding, byte[] Valid)[] seeds =
        [
            (VncDecoder.Raw, new Rfb().Pixels(100, 1, 2, 3).Bytes),
            (VncDecoder.CopyRect, new Rfb().U16(5, 5).Bytes),
            (VncDecoder.Rre, new Rfb().U32(2).Raw(Red).Raw(Green).U16(0, 0, 4, 1).Raw(Blue).U16(9, 9, 1, 1).Bytes),
            (VncDecoder.Hextile, new Rfb().U8(2 | 4 | 8).Raw(Red).Raw(Green).U8(2).U8(0x12, 0x31, 0x44, 0x11).Bytes),
            (VncDecoder.Zrle, zlib.Block(tile)),
        ];

        foreach ((int encoding, byte[] valid) in seeds)
        {
            Decode(valid, encoding, 0, 0, 10, 10);
            for (int i = 0; i < 2000; i++) Try(encoding, i % 3 == 0 ? Fuzz.Garbage(random, 400) : Fuzz.Mutate(random, valid));

            // Broken only after it was unpacked, which gets further into the tiles than broken zlib does.
            if (encoding != VncDecoder.Zrle) continue;
            for (int i = 0; i < 2000; i++)
            {
                using var fresh = new ZrleStream();
                Try(encoding, fresh.Block(i % 3 == 0 ? Fuzz.Garbage(random, 400, [0, 1, 2, 16, 128, 130, 255]) : Fuzz.Mutate(random, tile)));
            }
        }

        static void Try(int encoding, byte[] data)
        {
            using var decoder = new VncDecoder(new VncReader(new MemoryStream(data)), Picture(20, 20));
            try
            {
                decoder.Decode(encoding, 5, 5, 10, 10);
            }
            catch (Exception ex) when (ex is VncException or EndOfStreamException)
            {
            }
        }
    }
}
