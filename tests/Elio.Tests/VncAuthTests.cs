using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>The two ways to log in to a VNC server.</summary>
public sealed class VncAuthTests
{
    // Oakley group 2 of RFC 2409, which is what a Mac offers.
    private const string Prime =
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE65381FFFFFFFFFFFFFFFF";

    [Fact]
    public void APublishedChallengeGetsThePublishedAnswer()
    {
        // From the test vectors of John the Ripper's VNC format, computed again with OpenSSL.
        byte[] challenge = Convert.FromHexString("84076F040550EEA9341967633B5F3855");
        Assert.Equal("DD96D21781A70DA49443279975404DD0", Convert.ToHexString(VncAuth.Answer(challenge, "pass1234")));

        // Eight bytes are all that ever counted.
        Assert.Equal("DD96D21781A70DA49443279975404DD0", Convert.ToHexString(VncAuth.Answer(challenge, "pass1234 and more")));
        Assert.NotEqual("DD96D21781A70DA49443279975404DD0", Convert.ToHexString(VncAuth.Answer(challenge, "pass123")));
    }

    [Fact]
    public void AnEmptyPasswordIsAKeyToo()
    {
        // All zeros is a weak key of DES, and its answer to all zeros is a value every table of DES has.
        Assert.Equal("8CA64DE9C1B123A78CA64DE9C1B123A7", Convert.ToHexString(VncAuth.Answer(new byte[16], string.Empty)));
    }

    [Fact]
    public void AMacCanReadTheLoginAndNobodyWhoListened()
    {
        byte[] prime = Convert.FromHexString(Prime);
        BigInteger p = Number(prime), secret = Number(RandomNumberGenerator.GetBytes(128));
        byte[] sent = VncAuth.AppleAnswer(2, prime, Bytes(BigInteger.ModPow(2, secret, p), 128), "jörg", "pass word");
        Assert.Equal(256, sent.Length);

        using var aes = Aes.Create();
        aes.Key = MD5.HashData(Bytes(BigInteger.ModPow(Number(sent.AsSpan(128)), secret, p), 128));
        byte[] login = aes.DecryptEcb(sent.AsSpan(0, 128), PaddingMode.None);
        Assert.Equal("jörg", Text(login.AsSpan(0, 64)));
        Assert.Equal("pass word", Text(login.AsSpan(64)));

        // The room behind the two holds noise, so that the same login never looks the same.
        Assert.NotEqual(new byte[32], login.AsSpan(96).ToArray());

        static string Text(ReadOnlySpan<byte> field) => Encoding.UTF8.GetString(field[..field.IndexOf((byte)0)]);
    }

    [Fact]
    public void ALoginLongerThanItsFieldStaysWithinIt()
    {
        byte[] prime = Convert.FromHexString(Prime);
        BigInteger p = Number(prime);
        byte[] sent = VncAuth.AppleAnswer(2, prime, Bytes(BigInteger.ModPow(2, 12345, p), 128), new string('u', 300), new string('p', 300));
        using var aes = Aes.Create();
        aes.Key = MD5.HashData(Bytes(BigInteger.ModPow(Number(sent.AsSpan(128)), 12345, p), 128));
        byte[] login = aes.DecryptEcb(sent.AsSpan(0, 128), PaddingMode.None);
        Assert.Equal([.. Encoding.ASCII.GetBytes(new string('u', 63)), 0, .. Encoding.ASCII.GetBytes(new string('p', 63)), 0], login);
    }

    [Fact]
    public void AnExchangeThatProtectsNothingIsRefused()
    {
        byte[] prime = Convert.FromHexString(Prime);
        byte[] fine = Bytes(4, 128);
        byte[] last = [.. prime];
        last[^1]--;

        Refused(2, prime, new byte[128]);
        Refused(2, prime, Bytes(1, 128));
        Refused(2, prime, last);
        Refused(2, prime, prime);
        Refused(0, prime, fine);
        Refused(1, prime, fine);

        // No prime at all, one that is even, and a small one with zeros in front of it.
        Refused(2, new byte[128], fine);
        Refused(2, last, fine);
        Refused(2, Bytes(65537, 128), fine);

        static void Refused(int generator, byte[] prime, byte[] theirs) =>
            Assert.Throws<VncException>(() => VncAuth.AppleAnswer(generator, prime, theirs, "user", "password"));
    }

    [Fact]
    public void ThePasswordIsNeverPrinted()
    {
        var target = new VncTarget("host", 5900) { User = "someone", Password = "very-secret" };
        Assert.Contains("someone", target.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("very-secret", target.ToString(), StringComparison.Ordinal);
    }

    private static BigInteger Number(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    private static byte[] Bytes(BigInteger number, int length)
    {
        byte[] bytes = number.ToByteArray(isUnsigned: true, isBigEndian: true);
        return [.. new byte[length - bytes.Length], .. bytes];
    }
}
