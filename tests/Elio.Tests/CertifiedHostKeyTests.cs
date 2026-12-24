using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace Elio.Tests;

/// <summary>
/// What the SSH library hands Elio when a server shows a certificate. The fingerprint Elio remembers for a server, and
/// what it lets through to its own check of the certificate, both rest on this, so it is pinned here: an update of
/// the library that changes any of it has to fail a test and not pass unnoticed.
/// </summary>
public sealed class CertifiedHostKeyTests
{
    // Stands for the hash of a key exchange, which a server signs to prove it holds its host key.
    private static readonly byte[] Exchange = SHA256.HashData("a key exchange"u8);

    /// <summary>Each key type, under the name of the host key algorithm a server shows it by, with and without a certificate.</summary>
    public static TheoryData<string, string, string> KeyTypes() => new()
    {
        { "ssh-ed25519", "ssh-ed25519", "ssh-ed25519-cert-v01@openssh.com" },
        { "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp256-cert-v01@openssh.com" },
        { "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp384-cert-v01@openssh.com" },
        { "ecdsa-sha2-nistp521", "ecdsa-sha2-nistp521", "ecdsa-sha2-nistp521-cert-v01@openssh.com" },
        { "ssh-rsa", "rsa-sha2-512", "rsa-sha2-512-cert-v01@openssh.com" },
        { "ssh-rsa", "rsa-sha2-256", "rsa-sha2-256-cert-v01@openssh.com" },
    };

    // What the library makes of a host key a server sent, by the same table it uses during a key exchange.
    private static KeyHostAlgorithm Received(string algorithm, byte[] blob) =>
        new ConnectionInfo("server.example.com", "someone", new NoneAuthenticationMethod("someone")).HostKeyAlgorithms[algorithm](blob);

    private static string SessionAlgorithm(string hostKeyAlgorithm) =>
        hostKeyAlgorithm.Replace("-cert-v01@openssh.com", string.Empty, StringComparison.Ordinal);

    [Theory]
    [MemberData(nameof(KeyTypes))]
    public void HostKey_OfAServerWithACertificate_IsThePlainKeyTheCertificateIsAbout(string type, string plainAlgorithm, string certificateAlgorithm)
    {
        TestSshKey server = TestSshKey.OfType(type);
        byte[] certificate = new TestCertificate(TestSshKey.Ed25519(), server).Build();

        var plain = new HostKeyEventArgs(Received(plainAlgorithm, server.Blob));
        var certified = new HostKeyEventArgs(Received(certificateAlgorithm, certificate));

        // The whole of what Elio remembers of a server is the hash of these bytes. They are the server's public key
        // as a known_hosts line holds it, whether or not a certificate came with it, and never the certificate.
        Assert.Equal(server.Blob, plain.HostKey);
        Assert.Equal(server.Blob, certified.HostKey);
        Assert.NotEqual(certificate, certified.HostKey);
        Assert.Null(plain.Certificate);
        Assert.NotNull(certified.Certificate);
        Assert.Equal(certificateAlgorithm, certified.HostKeyName);
    }

    [Theory]
    [MemberData(nameof(KeyTypes))]
    public void HostKey_AfterTheCertificateIsRenewed_IsTheSame(string type, string plainAlgorithm, string certificateAlgorithm)
    {
        TestSshKey server = TestSshKey.OfType(type);
        TestSshKey authority = TestSshKey.Ed25519();
        _ = plainAlgorithm;

        var first = new HostKeyEventArgs(Received(certificateAlgorithm, new TestCertificate(authority, server) { Serial = 1, ValidBefore = 2_000_000_000 }.Build()));
        var renewed = new HostKeyEventArgs(Received(certificateAlgorithm, new TestCertificate(authority, server) { Serial = 2, ValidBefore = 2_100_000_000 }.Build()));
        var byAnotherAuthority = new HostKeyEventArgs(Received(certificateAlgorithm, new TestCertificate(TestSshKey.Ecdsa(256), server).Build()));

        Assert.Equal(first.HostKey, renewed.HostKey);
        Assert.Equal(first.FingerPrintSHA256, renewed.FingerPrintSHA256);
        Assert.Equal(first.HostKey, byAnotherAuthority.HostKey);
    }

    [Theory]
    [MemberData(nameof(KeyTypes))]
    public void Signature_OfTheKeyTheCertificateIsAbout_IsVerified_AndNoOtherKeys(string type, string plainAlgorithm, string certificateAlgorithm)
    {
        TestSshKey server = TestSshKey.OfType(type);
        TestSshKey stranger = type == "ssh-rsa" ? TestSshKey.Rsa() : TestSshKey.OfType(type);
        KeyHostAlgorithm received = Received(certificateAlgorithm, new TestCertificate(TestSshKey.Ed25519(), server).Build());
        _ = plainAlgorithm;

        Assert.True(received.VerifySignature(Exchange, server.Sign(Exchange, SessionAlgorithm(certificateAlgorithm))));
        Assert.False(received.VerifySignature(Exchange, stranger.Sign(Exchange, SessionAlgorithm(certificateAlgorithm))));
    }

    [Theory]
    [InlineData("ssh-ed25519")]
    [InlineData("ecdsa-sha2-nistp256")]
    [InlineData("ecdsa-sha2-nistp384")]
    [InlineData("ecdsa-sha2-nistp521")]
    [InlineData("ssh-rsa")]
    public void Certificate_NobodySigned_EndsTheKeyExchange_WhateverTheTypeOfItsAuthority(string authorityType)
    {
        TestSshKey server = TestSshKey.Ed25519();
        TestSshKey authority = TestSshKey.OfType(authorityType);
        var honest = new TestCertificate(authority, server);

        // The last byte of the signature is turned over, and in a second certificate another key is named as the signer.
        KeyHostAlgorithm changed = Received(honest.Name, (honest with { ChangeSignature = signature => [.. signature[..^1], (byte)(signature[^1] ^ 1)] }).Build());
        KeyHostAlgorithm misnamed = Received(honest.Name, (honest with { NamedSigner = TestSshKey.OfType(authorityType == "ssh-rsa" ? "ssh-ed25519" : authorityType).Blob }).Build());

        Assert.True(Received(honest.Name, honest.Build()).VerifySignature(Exchange, server.Sign(Exchange)));
        Assert.False(changed.VerifySignature(Exchange, server.Sign(Exchange)));
        Assert.False(Verifies(misnamed, server.Sign(Exchange)));
    }

    // A signature that cannot even be read for its key's type is as little verified as one that does not fit.
    private static bool Verifies(KeyHostAlgorithm received, byte[] signature)
    {
        try
        {
            return received.VerifySignature(Exchange, signature);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or SshException)
        {
            return false;
        }
    }

    /// <summary>
    /// An authority can keep its key on a FIDO security key, and the library has no way to verify what that signs.
    /// OpenSSH goes on with the plain key of a server certified by one it does not trust, so the key exchange must not
    /// end over it. What the server shows is then handed to Elio with a signature nobody has looked at, also one made
    /// up in the name of an authority the user trusts. That is why Elio verifies every certificate itself before it
    /// counts (see HostKeyGateTests), and never takes a certificate that arrives for one that was verified.
    /// </summary>
    [Fact]
    public void Certificate_SignedInAWayTheLibraryCannotVerify_DoesNotEndTheKeyExchange_ButAServerWithoutItsKeyDoes()
    {
        TestSshKey server = TestSshKey.Ed25519();
        var signed = new TestCertificate(TestSshKey.OnASecurityKey(), server);
        TestCertificate inAnothersName = signed with { NamedSigner = TestSshKey.Ed25519().Blob };

        foreach (TestCertificate certificate in new[] { signed, inAnothersName })
        {
            KeyHostAlgorithm received = Received(certificate.Name, certificate.Build());

            Assert.True(received.VerifySignature(Exchange, server.Sign(Exchange)));
            Assert.False(received.VerifySignature(Exchange, TestSshKey.Ed25519().Sign(Exchange)));
            Assert.Equal(server.Blob, new HostKeyEventArgs(received).HostKey);
        }
    }

    /// <summary>
    /// An Ed25519 public key is 32 bytes that are not a number with a sign. Read as one, a key that starts with 0xFF
    /// and goes on with a byte of 0x80 or more lost its first byte: about one key in 512. The server that had such a
    /// key and a certificate could not be connected to at all.
    /// </summary>
    [Fact]
    public void Ed25519Key_ThatWouldReadAsANegativeNumber_IsStillTheKeyInTheCertificate()
    {
        TestSshKey server = KeyWhoseBlobStartsWith(0xFF, 0x80);
        KeyHostAlgorithm received = Received("ssh-ed25519-cert-v01@openssh.com", new TestCertificate(TestSshKey.Ed25519(), server).Build());

        Assert.Equal(server.Blob, new HostKeyEventArgs(received).HostKey);
        Assert.True(received.VerifySignature(Exchange, server.Sign(Exchange)));
    }

    // The same seeds every time, so the test is about the same key every time.
    private static TestSshKey KeyWhoseBlobStartsWith(byte first, byte secondAtLeast)
    {
        for (int i = 0; i < 100_000; i++)
        {
            TestSshKey key = TestSshKey.Ed25519(SHA256.HashData(BitConverter.GetBytes(i)));
            ReadOnlySpan<byte> publicKey = key.Blob.AsSpan(^32..);
            if (publicKey[0] == first && publicKey[1] >= secondAtLeast) return key;
        }

        throw new InvalidOperationException("No such key among the first hundred thousand.");
    }

    /// <summary>
    /// A certificate outside its validity period must not end the key exchange: OpenSSH goes on with the plain key
    /// then, and so does Elio, whose own check is where the period is looked at (see HostCertificateCheckTests).
    /// </summary>
    [Theory]
    [InlineData(0UL, 1UL)]
    [InlineData(32_000_000_000UL, TestCertificate.Forever)]
    public void Certificate_OutsideItsValidity_DoesNotEndTheKeyExchange(ulong validAfter, ulong validBefore)
    {
        TestSshKey server = TestSshKey.Ed25519();
        var certificate = new TestCertificate(TestSshKey.Ed25519(), server) { ValidAfter = validAfter, ValidBefore = validBefore };

        Assert.True(Received(certificate.Name, certificate.Build()).VerifySignature(Exchange, server.Sign(Exchange)));
    }
}
