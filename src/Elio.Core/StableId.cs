using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Elio.Core;

/// <summary>
/// An id that is the same wherever and whenever it is made from the same words, for things that are found and not
/// saved: a shell that is installed, a container that is running. It is MD5, which a browser does not bring, so
/// there it is worked out here. Nothing secret or trusted rests on it.
/// </summary>
public static class StableId
{
    private static readonly int[] Shifts = [7, 12, 17, 22, 5, 9, 14, 20, 4, 11, 16, 23, 6, 10, 15, 21];

    public static Guid From(string words)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(words);
        return new Guid(OperatingSystem.IsBrowser() ? Digest(bytes) : MD5.HashData(bytes));
    }

    /// <summary>MD5 as RFC 1321 has it.</summary>
    internal static byte[] Digest(ReadOnlySpan<byte> data)
    {
        var padded = new byte[(data.Length + 8) / 64 * 64 + 64];
        data.CopyTo(padded);
        padded[data.Length] = 0x80;
        BinaryPrimitives.WriteUInt64LittleEndian(padded.AsSpan(padded.Length - 8), (ulong)data.Length * 8);

        uint a0 = 0x67452301, b0 = 0xefcdab89, c0 = 0x98badcfe, d0 = 0x10325476;
        for (int block = 0; block < padded.Length; block += 64)
        {
            uint a = a0, b = b0, c = c0, d = d0;
            for (int i = 0; i < 64; i++)
            {
                (uint mixed, int word) = (i / 16) switch
                {
                    0 => (b & c | ~b & d, i),
                    1 => (d & b | ~d & c, (5 * i + 1) % 16),
                    2 => (b ^ c ^ d, (3 * i + 5) % 16),
                    _ => (c ^ (b | ~d), 7 * i % 16),
                };
                uint constant = (uint)(long)Math.Floor(Math.Abs(Math.Sin(i + 1)) * 4294967296d);
                uint sum = a + mixed + constant + BinaryPrimitives.ReadUInt32LittleEndian(padded.AsSpan(block + word * 4));
                (a, d, c, b) = (d, c, b, b + BitOperations.RotateLeft(sum, Shifts[i / 16 * 4 + i % 4]));
            }

            (a0, b0, c0, d0) = (a0 + a, b0 + b, c0 + c, d0 + d);
        }

        var digest = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(digest, a0);
        BinaryPrimitives.WriteUInt32LittleEndian(digest.AsSpan(4), b0);
        BinaryPrimitives.WriteUInt32LittleEndian(digest.AsSpan(8), c0);
        BinaryPrimitives.WriteUInt32LittleEndian(digest.AsSpan(12), d0);
        return digest;
    }
}
