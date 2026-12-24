using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Elio.Core;

namespace Elio.Connections;

/// <summary>
/// The desktop's picture as it is being put together: RGBA, row after row, every pixel opaque. Only the thread that
/// reads the server touches it, so a rectangle can be written as it arrives without anyone seeing it half done.
/// </summary>
internal sealed class VncPicture
{
    public byte[] Pixels { get; private set; } = [];

    public int Width { get; private set; }

    public int Height { get; private set; }

    /// <summary>Takes the size the server names, keeping what the old and the new size have in common.</summary>
    /// <exception cref="VncException">The size is more than <see cref="VncLimits.LargestSide"/> allows.</exception>
    public void Resize(int width, int height)
    {
        if (width == Width && height == Height) return;
        if (width < 0 || height < 0 || width > VncLimits.LargestSide || height > VncLimits.LargestSide) throw TooLarge(width, height);

        byte[] pixels;
        try
        {
            pixels = new byte[width * height * 4];
        }
        catch (OutOfMemoryException)
        {
            // Within the limit and still more than this device has to give: the session ends and the app goes on.
            throw TooLarge(width, height);
        }

        for (int alpha = 3; alpha < pixels.Length; alpha += 4) pixels[alpha] = 255;

        int rows = Math.Min(height, Height), bytes = Math.Min(width, Width) * 4;
        for (int row = 0; row < rows; row++) Pixels.AsSpan(row * Width * 4, bytes).CopyTo(pixels.AsSpan(row * width * 4));

        (Pixels, Width, Height) = (pixels, width, height);
    }

    private static VncException TooLarge(int width, int height) =>
        new(L.T("The server's screen is {0} by {1} pixels, which is more than Elio can show.", width, height));

    /// <summary>Whether a rectangle lies within the picture. Nothing is read or written outside one that does.</summary>
    public bool Holds(int x, int y, int width, int height) =>
        x >= 0 && y >= 0 && width >= 0 && height >= 0 && x + width <= Width && y + height <= Height;

    /// <summary>The pixels of part of one row.</summary>
    public Span<byte> Row(int x, int y, int width) => Pixels.AsSpan((y * Width + x) * 4, width * 4);
}

/// <summary>
/// One zlib stream that lasts as long as the connection, fed a block at a time as the rectangles bring them. What
/// comes out is taken only as far as the rectangle at hand needs it, so data that would inflate without end inflates
/// no further than the picture is large.
/// </summary>
internal sealed class VncInflater : IDisposable
{
    private readonly Block _block = new();
    private readonly byte[] _inflated = new byte[16 << 10];
    private ZLibStream? _zlib;
    private string _part = string.Empty;
    private int _start;
    private int _end;

    /// <summary>Begins on compressed bytes that are about to come from the server.</summary>
    /// <param name="part">The protocol's name for what they belong to, for the message if they turn out wrong.</param>
    public void Begin(VncReader reader, long length, string part)
    {
        _part = part;
        _block.Reader = reader;
        _block.Remaining = length;
        _zlib ??= new ZLibStream(_block, CompressionMode.Decompress, leaveOpen: true);
    }

    public byte ReadByte()
    {
        if (_start == _end) Fill();
        return _inflated[_start++];
    }

    public void ReadExactly(Span<byte> target)
    {
        while (target.Length > 0)
        {
            if (_start == _end) Fill();
            int count = Math.Min(target.Length, _end - _start);
            _inflated.AsSpan(_start, count).CopyTo(target);
            _start += count;
            target = target[count..];
        }
    }

    private void Fill()
    {
        int read = Inflate();

        // The block is used up and the rectangle is not complete, or the stream has been ended for good.
        if (read <= 0) throw VncException.Unreadable(_part);
        (_start, _end) = (0, read);
    }

    private int Inflate()
    {
        try
        {
            return _zlib!.Read(_inflated, 0, _inflated.Length);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException { InnerException: null } and not EndOfStreamException)
        {
            // Mostly the first of the two. The other is what .NET throws for a stream that asks for a dictionary, which
            // RFB has none of. What goes wrong with the network carries its cause along and is not meant here.
            throw VncException.Unreadable(_part, ex);
        }
    }

    /// <summary>
    /// Ends the block: the rest of its bytes are taken from the network, so that the next message starts where it
    /// should, and they have to be the few that close a block. Pixels beyond what the rectangle holds are refused
    /// rather than inflated and thrown away, which is what a block made to keep this computer busy would be full of.
    /// </summary>
    public void End()
    {
        // Asked at least once, since the last bytes may have been taken from the network without having been used.
        do
        {
            long before = _block.Remaining;
            if (_start != _end || Inflate() > 0 || (before > 0 && _block.Remaining == before)) throw VncException.Unreadable(_part);
        }
        while (_block.Remaining > 0);

        _block.Reader = null;
    }

    /// <summary>Forgets the stream, for a server that says it starts a new one.</summary>
    public void Reset()
    {
        _zlib?.Dispose();
        _zlib = null;
        _start = _end = 0;
    }

    public void Dispose() => _zlib?.Dispose();

    // What zlib reads from: the block at hand and not a byte of what follows it.
    private sealed class Block : Stream
    {
        public VncReader? Reader { get; set; }

        public long Remaining { get; set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (Remaining == 0 || Reader is null || buffer.Length == 0) return 0;
            int read = Reader.Read(buffer[..(int)Math.Min(buffer.Length, Remaining)]);
            Remaining -= read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// Turns the rectangles a server sends into pixels of the picture. The pixel format is the one the session asks for:
/// four bytes a pixel as red, green, blue and one unused, which is the picture's own order.
/// </summary>
/// <remarks>
/// Every number in a rectangle comes from the server and is held against the picture or the tile it belongs to before
/// it is used: nothing here reads or writes outside the rectangle it was given, and a rectangle outside the picture
/// never gets this far. What does not add up ends the session with a <see cref="VncException"/>.
/// </remarks>
internal sealed class VncDecoder(VncReader reader, VncPicture picture) : IDisposable
{
    public const int Raw = 0, CopyRect = 1, Rre = 2, Hextile = 5, Zrle = 16;

    private const int HextileTile = 16, ZrleTile = 64;
    private const int HextileRaw = 1, HextileBackground = 2, HextileForeground = 4, HextilePieces = 8, HextileColoured = 16;

    private readonly VncInflater _zrle = new();
    private readonly byte[] _tile = new byte[ZrleTile * ZrleTile * 3];

    /// <summary>The protocol's name for an encoding, or its number where it has none here.</summary>
    public static string Name(int encoding) => encoding switch
    {
        Raw => "Raw",
        CopyRect => "CopyRect",
        Rre => "RRE",
        Hextile => "Hextile",
        Zrle => "ZRLE",
        _ => encoding.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>Reads one rectangle of pixels from the server into the picture.</summary>
    public void Decode(int encoding, int x, int y, int width, int height)
    {
        if (!picture.Holds(x, y, width, height)) throw VncException.Unreadable(Name(encoding));

        switch (encoding)
        {
            case Raw:
                DecodeRaw(x, y, width, height);
                break;
            case CopyRect:
                DecodeCopy(x, y, width, height);
                break;
            case Rre:
                DecodeRre(x, y, width, height);
                break;
            case Hextile:
                DecodeHextile(x, y, width, height);
                break;
            case Zrle:
                DecodeZrle(x, y, width, height);
                break;
            default:
                throw new VncException(L.T("The server sent a picture in a form Elio did not ask for ({0}).", encoding));
        }
    }

    private void DecodeRaw(int x, int y, int width, int height)
    {
        for (int row = y; row < y + height; row++)
        {
            Span<byte> pixels = picture.Row(x, row, width);
            reader.ReadExactly(pixels);
            for (int alpha = 3; alpha < pixels.Length; alpha += 4) pixels[alpha] = 255;
        }
    }

    private void DecodeCopy(int x, int y, int width, int height)
    {
        int fromX = reader.ReadUInt16(), fromY = reader.ReadUInt16();
        if (!picture.Holds(fromX, fromY, width, height)) throw VncException.Unreadable("CopyRect");

        // Where the two overlap, the rows are taken in the order that reads each one before it is written over.
        // Within a row the copy looks after that itself.
        if (fromY < y)
        {
            for (int row = height - 1; row >= 0; row--) picture.Row(fromX, fromY + row, width).CopyTo(picture.Row(x, y + row, width));
        }
        else
        {
            for (int row = 0; row < height; row++) picture.Row(fromX, fromY + row, width).CopyTo(picture.Row(x, y + row, width));
        }
    }

    private void DecodeRre(int x, int y, int width, int height)
    {
        // The pieces of an encoder never lie on top of each other, so together they paint no more than the rectangle
        // has pixels. Without that sum, twelve bytes would be enough to have a whole screen painted, over and over.
        uint pieces = reader.ReadUInt32();
        long room = (long)width * height;
        if (pieces > room) throw VncException.Unreadable("RRE");

        Span<byte> piece = stackalloc byte[12];
        reader.ReadExactly(piece[..4]);
        Fill(x, y, width, height, piece);

        for (uint i = 0; i < pieces; i++)
        {
            reader.ReadExactly(piece);
            int left = BinaryPrimitives.ReadUInt16BigEndian(piece[4..]), top = BinaryPrimitives.ReadUInt16BigEndian(piece[6..]);
            int wide = BinaryPrimitives.ReadUInt16BigEndian(piece[8..]), high = BinaryPrimitives.ReadUInt16BigEndian(piece[10..]);
            room -= (long)wide * high;
            if (left + wide > width || top + high > height || room < 0) throw VncException.Unreadable("RRE");
            Fill(x + left, y + top, wide, high, piece);
        }
    }

    private void DecodeHextile(int x, int y, int width, int height)
    {
        // Both last from one tile to the next until a tile names new ones.
        Span<byte> background = stackalloc byte[4], foreground = stackalloc byte[4];

        for (int top = 0; top < height; top += HextileTile)
        {
            for (int left = 0; left < width; left += HextileTile)
            {
                int wide = Math.Min(HextileTile, width - left), high = Math.Min(HextileTile, height - top);
                int kind = reader.ReadByte();
                if ((kind & ~(HextileRaw | HextileBackground | HextileForeground | HextilePieces | HextileColoured)) != 0) throw VncException.Unreadable("Hextile");

                if ((kind & HextileRaw) != 0)
                {
                    DecodeRaw(x + left, y + top, wide, high);
                    continue;
                }

                if ((kind & HextileBackground) != 0) reader.ReadExactly(background);
                if ((kind & HextileForeground) != 0) reader.ReadExactly(foreground);
                Fill(x + left, y + top, wide, high, background);
                if ((kind & HextilePieces) == 0) continue;

                for (int pieces = reader.ReadByte(); pieces > 0; pieces--)
                {
                    if ((kind & HextileColoured) != 0) reader.ReadExactly(foreground);
                    int at = reader.ReadByte(), size = reader.ReadByte();
                    int pieceLeft = at >> 4, pieceTop = at & 15, pieceWide = (size >> 4) + 1, pieceHigh = (size & 15) + 1;
                    if (pieceLeft + pieceWide > wide || pieceTop + pieceHigh > high) throw VncException.Unreadable("Hextile");
                    Fill(x + left + pieceLeft, y + top + pieceTop, pieceWide, pieceHigh, foreground);
                }
            }
        }
    }

    private void DecodeZrle(int x, int y, int width, int height)
    {
        uint length = reader.ReadUInt32();
        if (length > VncLimits.LargestZrleBlock(width, height)) throw VncException.Unreadable("ZRLE");
        _zrle.Begin(reader, length, "ZRLE");

        Span<byte> palette = stackalloc byte[127 * 3];
        for (int top = 0; top < height; top += ZrleTile)
        {
            for (int left = 0; left < width; left += ZrleTile)
            {
                int wide = Math.Min(ZrleTile, width - left), high = Math.Min(ZrleTile, height - top);
                DecodeZrleTile(x + left, y + top, wide, high, palette);
            }
        }

        _zrle.End();
    }

    private void DecodeZrleTile(int x, int y, int width, int height, Span<byte> palette)
    {
        int kind = _zrle.ReadByte();
        switch (kind)
        {
            // Every pixel as it is.
            case 0:
                Span<byte> pixels = _tile.AsSpan(0, width * height * 3);
                _zrle.ReadExactly(pixels);
                for (int row = 0; row < height; row++) Expand(pixels.Slice(row * width * 3, width * 3), picture.Row(x, y + row, width));
                break;

            // One colour.
            case 1:
                _zrle.ReadExactly(palette[..3]);
                Fill(x, y, width, height, palette);
                break;

            // A few colours, and each pixel as the number of one of them in one, two or four bits.
            case <= 16:
                _zrle.ReadExactly(palette[..(kind * 3)]);
                int bits = kind == 2 ? 1 : kind <= 4 ? 2 : 4;
                Span<byte> packed = _tile.AsSpan(0, (width * bits + 7) / 8);
                for (int row = 0; row < height; row++)
                {
                    _zrle.ReadExactly(packed);
                    Span<byte> target = picture.Row(x, y + row, width);
                    for (int column = 0; column < width; column++)
                    {
                        int bit = column * bits;
                        int index = (packed[bit >> 3] >> (8 - bits - (bit & 7))) & ((1 << bits) - 1);
                        if (index >= kind) throw VncException.Unreadable("ZRLE");
                        Put(target, column, palette.Slice(index * 3, 3));
                    }
                }

                break;

            // Runs of one colour each.
            case 128:
                for (int done = 0, all = width * height; done < all;)
                {
                    _zrle.ReadExactly(palette[..3]);
                    done = Run(x, y, width, done, RunLength(all - done), palette);
                }

                break;

            // Runs again, of colours named by their number among a few.
            case >= 130:
                int colours = kind - 128;
                _zrle.ReadExactly(palette[..(colours * 3)]);
                for (int done = 0, all = width * height; done < all;)
                {
                    int entry = _zrle.ReadByte(), index = entry & 127;
                    if (index >= colours) throw VncException.Unreadable("ZRLE");
                    int run = (entry & 128) != 0 ? RunLength(all - done) : 1;
                    done = Run(x, y, width, done, run, palette.Slice(index * 3, 3));
                }

                break;

            // 17 to 127 and 129 stand for nothing.
            default:
                throw VncException.Unreadable("ZRLE");
        }
    }

    // One more than the sum of the bytes, of which every 255 says that another follows. A run that would leave the tile
    // is refused as soon as it is that long, so a row of 255s without end is not counted to its end.
    private int RunLength(int room)
    {
        int length = 1;
        byte more;
        do
        {
            more = _zrle.ReadByte();
            length += more;
            if (length > room) throw VncException.Unreadable("ZRLE");
        }
        while (more == 255);

        return length;
    }

    // Paints a run that goes on from one row of a tile into the next. Returns where the next run starts.
    private int Run(int x, int y, int width, int done, int run, ReadOnlySpan<byte> colour)
    {
        while (run > 0)
        {
            int column = done % width, count = Math.Min(run, width - column);
            Fill(x + column, y + done / width, count, 1, colour);
            done += count;
            run -= count;
        }

        return done;
    }

    private void Fill(int x, int y, int width, int height, ReadOnlySpan<byte> colour)
    {
        if (width == 0) return;

        Span<byte> pixel = [colour[0], colour[1], colour[2], 255];
        uint value = MemoryMarshal.Read<uint>(pixel);
        for (int row = y; row < y + height; row++) MemoryMarshal.Cast<byte, uint>(picture.Row(x, row, width)).Fill(value);
    }

    private static void Put(Span<byte> row, int column, ReadOnlySpan<byte> colour)
    {
        int at = column * 4;
        row[at] = colour[0];
        row[at + 1] = colour[1];
        row[at + 2] = colour[2];
        row[at + 3] = 255;
    }

    // Three bytes a pixel into four.
    private static void Expand(ReadOnlySpan<byte> packed, Span<byte> row)
    {
        for (int from = 0, to = 0; from < packed.Length; from += 3, to += 4)
        {
            row[to] = packed[from];
            row[to + 1] = packed[from + 1];
            row[to + 2] = packed[from + 2];
            row[to + 3] = 255;
        }
    }

    /// <summary>
    /// Reads the pointer the server wants shown: its pixels, and a bit for each that says whether it is there at all.
    /// </summary>
    /// <returns>The pointer with nothing where it is see-through, or no picture for one that is hidden or too large.</returns>
    public (RdpCursorKind Kind, RdpCursor? Picture) Cursor(int hotspotX, int hotspotY, int width, int height)
    {
        if (width == 0 || height == 0) return (RdpCursorKind.Hidden, null);
        if (width > VncLimits.LargestSide || height > VncLimits.LargestSide) throw VncException.Unreadable("Cursor");

        int maskRow = (width + 7) / 8;
        if (width > VncLimits.LargestCursorSide || height > VncLimits.LargestCursorSide)
        {
            reader.Skip((long)width * height * 4 + (long)maskRow * height);
            return (RdpCursorKind.Default, null);
        }

        var rgba = new byte[width * height * 4];
        reader.ReadExactly(rgba);

        Span<byte> mask = stackalloc byte[maskRow];
        for (int row = 0; row < height; row++)
        {
            reader.ReadExactly(mask);
            Span<byte> pixels = rgba.AsSpan(row * width * 4, width * 4);
            for (int column = 0; column < width; column++)
            {
                // Nothing at all where the pointer is not, which is what a picture whose colours are already
                // multiplied by their opacity has there.
                if ((mask[column >> 3] & (0x80 >> (column & 7))) != 0) pixels[column * 4 + 3] = 255;
                else pixels.Slice(column * 4, 4).Clear();
            }
        }

        return (RdpCursorKind.Custom, new RdpCursor(rgba, width, height, Math.Min(hotspotX, width - 1), Math.Min(hotspotY, height - 1)));
    }

    public void Dispose() => _zrle.Dispose();
}
