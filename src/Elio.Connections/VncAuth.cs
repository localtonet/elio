using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace Elio.Connections;

/// <summary>
/// The two ways to log in to a VNC server that Elio knows. Neither sends the password as it is, and neither protects
/// anything that comes after it: the picture and the keys go over the network as they are.
/// </summary>
internal static class VncAuth
{
    public const int ChallengeLength = 16;

    private const int AppleField = 64;

    /// <summary>Answers the sixteen random bytes of VNC's own login: encrypted with the password, which itself stays here.</summary>
    /// <remarks>
    /// The key is the first eight bytes of the password, so whatever comes after them never made a difference to any
    /// VNC server. DES comes from BouncyCastle, because .NET's refuses the weak key that an empty password makes.
    /// </remarks>
    public static byte[] Answer(ReadOnlySpan<byte> challenge, string password)
    {
        byte[] typed = Encoding.UTF8.GetBytes(password);
        var key = new byte[8];

        // VNC hands the bits of each byte to DES the wrong way round, and everyone has done so since.
        for (int i = 0; i < Math.Min(typed.Length, key.Length); i++) key[i] = Mirrored(typed[i]);

        var des = new DesEngine();
        des.Init(forEncryption: true, new KeyParameter(key));
        byte[] question = challenge[..ChallengeLength].ToArray(), answer = new byte[ChallengeLength];
        for (int block = 0; block < ChallengeLength; block += des.GetBlockSize()) des.ProcessBlock(question, block, answer, block);

        CryptographicOperations.ZeroMemory(typed);
        CryptographicOperations.ZeroMemory(key);
        return answer;
    }

    private static byte Mirrored(byte value)
    {
        int mirrored = 0;
        for (int bit = 0; bit < 8; bit++) mirrored |= ((value >> bit) & 1) << (7 - bit);
        return (byte)mirrored;
    }

    /// <summary>
    /// Logs in to a Mac's Screen Sharing with an account of that Mac: both sides agree on a key, and the name and the
    /// password go encrypted with it.
    /// </summary>
    /// <remarks>
    /// Nothing in it proves that it is the Mac which answers. Whoever only listens learns nothing, but whoever can put
    /// himself between the two could read the password.
    /// </remarks>
    /// <returns>What is to be sent.</returns>
    /// <exception cref="VncException">The numbers of the exchange are none that could protect a password.</exception>
    public static byte[] AppleAnswer(int generator, ReadOnlySpan<byte> prime, ReadOnlySpan<byte> theirs, string user, string password)
    {
        BigInteger p = Number(prime), peer = Number(theirs), g = generator;

        // With a small prime, or a public key of 0, 1 or p - 1, whoever listens knows the key that comes out.
        if (p.IsEven || p.GetBitLength() < (VncLimits.SmallestKeyExchange - 1) * 8 || g < 2 || peer < 2 || peer > p - 2) throw VncException.Unreadable("Diffie-Hellman");

        BigInteger secret = Number(RandomNumberGenerator.GetBytes(prime.Length));
        byte[] mine = Bytes(BigInteger.ModPow(g, secret, p), prime.Length);
        byte[] shared = Bytes(BigInteger.ModPow(peer, secret, p), prime.Length);

        // Both fields end with a zero, and what follows it is noise.
        byte[] login = RandomNumberGenerator.GetBytes(AppleField * 2);
        Put(user, login.AsSpan(0, AppleField));
        Put(password, login.AsSpan(AppleField));

        using var aes = Aes.Create();
        aes.Key = MD5.HashData(shared);
        byte[] sealedLogin = aes.EncryptEcb(login, PaddingMode.None);

        CryptographicOperations.ZeroMemory(shared);
        CryptographicOperations.ZeroMemory(login);
        return [.. sealedLogin, .. mine];
    }

    private static void Put(string text, Span<byte> field)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        int length = Math.Min(bytes.Length, field.Length - 1);
        bytes.AsSpan(0, length).CopyTo(field);
        field[length] = 0;
        CryptographicOperations.ZeroMemory(bytes);
    }

    private static BigInteger Number(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    // As long as the prime, with the zeros in front that the number itself does not have.
    private static byte[] Bytes(BigInteger number, int length)
    {
        byte[] bytes = number.ToByteArray(isUnsigned: true, isBigEndian: true);
        var padded = new byte[length];
        bytes.CopyTo(padded, length - bytes.Length);
        return padded;
    }
}

/// <summary>The kinds of login a VNC server can offer, by their number in the protocol.</summary>
internal static class VncSecurity
{
    public const byte None = 1, Password = 2, Apple = 30;

    /// <summary>
    /// What a kind is called, for the message that Elio cannot do it. The names are the protocol's, which are also
    /// what the settings of the servers call them.
    /// </summary>
    public static string Name(uint kind) => kind switch
    {
        None => "None",
        Password => "VNC Authentication",
        5 => "RA2",
        6 => "RA2ne",
        16 => "Tight",
        17 => "Ultra",
        18 => "TLS",
        19 => "VeNCrypt",
        20 => "SASL",
        21 => "MD5",
        22 => "xvp",
        23 => "Secure Tunnel",
        24 => "Integrated SSH",
        Apple or 33 or 35 or 36 => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Apple {kind}"),
        113 => "MS-Logon II",
        _ => kind.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
