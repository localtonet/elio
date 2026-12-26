using System.Runtime.CompilerServices;

namespace Elio.Connections;

/// <summary>From the colors video is kept in to those of a screen: BT.709 in video range, which is what a Mac encodes.</summary>
public static unsafe class VideoColors
{
    /// <summary>
    /// Writes a picture as RGBA. Its brightness has a value for each pixel, and its color one for each block of four. The
    /// memory it is read from has to stay as it is until this returns.
    /// </summary>
    /// <param name="luma">The brightness, in rows that begin <paramref name="lumaStride"/> bytes apart.</param>
    /// <param name="blue">The first of the two values of the color.</param>
    /// <param name="red">The second of them. The two can lie side by side in one plane or each in one of its own.</param>
    /// <param name="chromaStride">How far apart the rows of the color begin.</param>
    /// <param name="chromaStep">How far apart two values of the same color are within a row.</param>
    /// <param name="width">How much of each row is picture. An odd last pixel, and an odd last row, are left out.</param>
    /// <param name="across">How many pixels a row of the target has.</param>
    public static void ToRgba(nint luma, int lumaStride, nint blue, nint red, int chromaStride, int chromaStep, int width, int height, byte[] rgba, int across)
    {
        width = Math.Min(width, across) & ~1;
        height &= ~1;
        if (width <= 0 || height <= 0) return;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(((long)height - 1) * across + width, rgba.Length / 4, nameof(height));

        fixed (byte* first = rgba)
        {
            nint target = (nint)first;
            Parallel.For(0, height / 2, row =>
            {
                // An old phone's processor has a million of these to do for each picture, so nothing is looked up twice.
                int wide = width, step = chromaStep;
                byte* y0 = (byte*)luma + (2L * row * lumaStride), y1 = y0 + lumaStride;
                byte* u = (byte*)blue + ((long)row * chromaStride), v = (byte*)red + ((long)row * chromaStride);
                uint* out0 = (uint*)target + (2L * row * across), out1 = out0 + across;
                for (int x = 0; x < wide; x += 2, u += step, v += step)
                {
                    int cb = *u - 128, cr = *v - 128;
                    int toRed = (459 * cr) + 128, toGreen = (-55 * cb) - (136 * cr) + 128, toBlue = (541 * cb) + 128;
                    out0[x] = Pixel(y0[x], toRed, toGreen, toBlue);
                    out0[x + 1] = Pixel(y0[x + 1], toRed, toGreen, toBlue);
                    out1[x] = Pixel(y1[x], toRed, toGreen, toBlue);
                    out1[x + 1] = Pixel(y1[x + 1], toRed, toGreen, toBlue);
                }
            });
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Pixel(byte luma, int toRed, int toGreen, int toBlue)
        {
            int light = 298 * (luma - 16);
            return Fit(light + toRed) | (Fit(light + toGreen) << 8) | (Fit(light + toBlue) << 16) | 0xFF000000;
        }

        // Nearly every value fits, and is told by one comparison.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Fit(int value)
        {
            value >>= 8;
            return (value & ~0xFF) == 0 ? (uint)value : value < 0 ? 0u : 255u;
        }
    }
}
