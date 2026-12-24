using System.Buffers.Binary;
using System.Globalization;
using Elio.Connections;
using Elio.Core;
using Renci.SshNet.Security;

namespace Elio.Tests;

/// <summary>
/// The rules by which a certificate makes its server trusted. Each rule is held with a certificate that meets them
/// all and one that breaks that rule alone. The certificates are built here, also the ones no honest authority would
/// sign, and those OpenSSH's ssh-keygen made are held against the same rules.
/// </summary>
public sealed class HostCertificateCheckTests
{
    private const string Host = "server.example.com";
    private const HostCertificateOutcome Trusted = HostCertificateOutcome.Trusted;
    private const HostCertificateOutcome NotYetValid = HostCertificateOutcome.NotYetValid;
    private const HostCertificateOutcome Expired = HostCertificateOutcome.Expired;
    private const HostCertificateOutcome SignatureInvalid = HostCertificateOutcome.SignatureInvalid;

    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly ulong Second = (ulong)Now.ToUnixTimeSeconds();

    private static readonly TestSshKey Authority = TestSshKey.Ed25519();
    private static readonly TestSshKey Server = TestSshKey.Ed25519();

    // A second RSA key, for where the one every test shares already stands for the other side.
    private static readonly Lazy<TestSshKey> OtherRsa = new(() => TestSshKey.Rsa());

    // A certificate with nothing wrong with it: for this server, valid an hour to either side of now.
    private static TestCertificate Good(TestSshKey? authority = null, TestSshKey? server = null) =>
        new(authority ?? Authority, server ?? Server) { Principals = [Host], ValidAfter = Second - 3600, ValidBefore = Second + 3600 };

    private static HostAuthority Trust(TestSshKey key, string patterns = "*.example.com") => HostAuthority.Parse($"@cert-authority {patterns} {key.Line}");

    private static HostAuthority Trust(string key, string patterns = "*") => HostAuthority.Parse($"@cert-authority {patterns} {key}");

    private static HostCertificateVerdict Evaluate(TestCertificate certificate, IReadOnlyList<HostAuthority> authorities, string host = Host, int port = 22, DateTimeOffset? at = null) =>
        HostCertificateCheck.Evaluate(host, port, certificate.Read(), authorities, at ?? Now);

    // What a certificate comes to when the key that signed it is trusted for *.example.com.
    private static HostCertificateOutcome OutcomeOf(TestCertificate certificate, string host = Host, int port = 22, DateTimeOffset? at = null) =>
        Evaluate(certificate, [Trust(certificate.Authority)], host, port, at).Outcome;

    private static DateTimeOffset At(long second) => DateTimeOffset.FromUnixTimeSeconds(second);

    // Gives the signature another algorithm's name and leaves the signature itself as it is.
    private static Func<byte[], byte[]> Named(string algorithm) => field =>
    {
        ReadOnlySpan<byte> rest = field;
        Assert.True(SshWire.TryReadString(ref rest, out _));
        Assert.True(SshWire.TryReadString(ref rest, out ReadOnlySpan<byte> signature));
        return new WireWriter().Text(algorithm).Bytes(signature).ToArray();
    };

    // Changes the signature and leaves the name it goes by.
    private static Func<byte[], byte[]> Signature(Func<byte[], byte[]> change) => field =>
    {
        ReadOnlySpan<byte> rest = field;
        Assert.True(SshWire.TryReadString(ref rest, out ReadOnlySpan<byte> algorithm));
        Assert.True(SshWire.TryReadString(ref rest, out ReadOnlySpan<byte> signature));
        return new WireWriter().Bytes(algorithm).Bytes(change(signature.ToArray())).ToArray();
    };

    // The two numbers an ECDSA signature is made of, as they are written.
    private static (byte[] R, byte[] S) Numbers(byte[] signature)
    {
        ReadOnlySpan<byte> rest = signature;
        Assert.True(SshWire.TryReadString(ref rest, out ReadOnlySpan<byte> r));
        Assert.True(SshWire.TryReadString(ref rest, out ReadOnlySpan<byte> s));
        return (r.ToArray(), s.ToArray());
    }

    private static byte[] Both(ReadOnlySpan<byte> r, ReadOnlySpan<byte> s) => new WireWriter().Bytes(r).Bytes(s).ToArray();

    [Fact]
    public void Certificate_ThatMeetsEveryRule_MakesTheServerTrusted()
    {
        HostAuthority authority = Trust(Authority);

        HostCertificateVerdict verdict = Evaluate(Good(), [authority]);

        Assert.True(verdict.Trusted);
        Assert.Equal(Trusted, verdict.Outcome);
        Assert.Same(authority, verdict.Authority);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(TestCertificate.UserType)]
    [InlineData(3u)]
    [InlineData(258u)]
    [InlineData(0x80000002u)]
    [InlineData(uint.MaxValue)]
    public void Certificate_OfAnyKindButForAHost_SaysNothingAboutAServer(uint type)
    {
        HostCertificateVerdict verdict = Evaluate(Good() with { Type = type }, [Trust(Authority)]);

        Assert.Equal(HostCertificateOutcome.NotAHostCertificate, verdict.Outcome);
        Assert.False(verdict.Trusted);
    }

    [Fact]
    public void Certificate_WhoseTimeHasNotCome_IsNotYetValid() =>
        Assert.Equal(NotYetValid, OutcomeOf(Good() with { ValidAfter = Second + 1 }));

    [Fact]
    public void Certificate_WhoseTimeIsOver_IsExpired() =>
        Assert.Equal(Expired, OutcomeOf(Good() with { ValidBefore = Second - 1 }));

    /// <summary>
    /// The task this was written for took a certificate without names as one for every server, which OpenSSH did for
    /// years. OpenSSH 10.3 refuses it ("Certificate lacks principal list"), and so does Elio.
    /// </summary>
    [Fact]
    public void Certificate_ThatNamesNoServer_IsForNoServer() =>
        Assert.Equal(HostCertificateOutcome.NoPrincipals, OutcomeOf(Good() with { Principals = [] }));

    [Fact]
    public void Certificate_ForOtherServers_IsNotForThisOne() =>
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, OutcomeOf(Good() with { Principals = ["other.example.com", "db.example.com"] }));

    [Theory]
    [InlineData("force-command", "/bin/true")]
    [InlineData("source-address", "10.0.0.0/8")]
    [InlineData("verify-required", "")]
    [InlineData("something@example.com", "")]
    [InlineData("", "")]
    public void Certificate_WithACriticalOption_IsRefused_WhateverTheOptionIs(string name, string data) =>
        Assert.Equal(HostCertificateOutcome.CriticalOptions, OutcomeOf(Good() with { CriticalOptions = [(name, data)] }));

    [Fact]
    public void Extensions_AreNotCritical_AndChangeNothing() =>
        Assert.Equal(Trusted, OutcomeOf(Good() with { Extensions = [("permit-pty", ""), ("something@example.com", "anything")] }));

    [Fact]
    public void Certificate_SignedByAKeyTheUserDoesNotTrust_CountsForNothing()
    {
        HostCertificateVerdict verdict = Evaluate(Good(), [Trust(TestSshKey.Ed25519(), "*"), Trust(TestSshKey.Ecdsa(256), "*"), Trust(TestSshKey.AnyRsa, "*")]);

        Assert.Equal(HostCertificateOutcome.UnknownAuthority, verdict.Outcome);
        Assert.Null(verdict.Authority);
    }

    [Fact]
    public void WithNoAuthorityTrustedAtAll_NoCertificateCounts() =>
        Assert.Equal(HostCertificateOutcome.NoAuthorities, Evaluate(Good(), []).Outcome);

    [Theory]
    [InlineData("*.example.org")]
    [InlineData("other.example.com")]
    [InlineData("example.com")]
    [InlineData("*.example.com,!server.example.com")]
    [InlineData("!server.example.com,*")]
    [InlineData("*,!SERVER.example.com")]
    [InlineData("[*.example.com]:2222")]
    [InlineData("[server.example.com]:22")]
    public void Authority_TrustedForOtherServers_DoesNotVouchForThisOne(string patterns)
    {
        HostAuthority authority = Trust(Authority, patterns);

        HostCertificateVerdict verdict = Evaluate(Good(), [authority]);

        Assert.Equal(HostCertificateOutcome.AuthorityNotForServer, verdict.Outcome);
        Assert.Same(authority, verdict.Authority);
    }

    [Theory]
    [InlineData("server.example.com")]
    [InlineData("*.EXAMPLE.com")]
    [InlineData("SERVER.example.COM")]
    [InlineData("*")]
    [InlineData("other.example.com,*.example.com,!bad.example.com")]
    [InlineData("s?rver.example.*")]
    public void Authority_WhosePatternsTakeTheServer_VouchesForIt(string patterns) =>
        Assert.Equal(Trusted, Evaluate(Good(), [Trust(Authority, patterns)]).Outcome);

    [Theory]
    [InlineData("*.example.com", 22, true)]
    [InlineData("*.example.com", 2222, false)]
    [InlineData("[*.example.com]:2222", 2222, true)]
    [InlineData("[*.example.com]:2222", 2223, false)]
    [InlineData("[*.example.com]:2222", 22, false)]
    [InlineData("[server.example.com]:*", 2222, true)]
    [InlineData("*", 2222, true)]
    [InlineData("*.example.com,[*.example.com]:2222", 2222, true)]
    [InlineData("*,![server.example.com]:2222", 2222, false)]
    [InlineData("*,![server.example.com]:2222", 22, true)]
    public void Authority_IsTrustedForAPort_OnlyWhereItsPatternsSaySo(string patterns, int port, bool trusted) =>
        Assert.Equal(
            trusted ? Trusted : HostCertificateOutcome.AuthorityNotForServer,
            Evaluate(Good(), [Trust(Authority, patterns)], port: port).Outcome);

    [Fact]
    public void SameKeyTrustedTwice_VouchesWhereEitherEntryTakesTheServer()
    {
        HostAuthority elsewhere = Trust(Authority, "*.example.org");
        HostAuthority here = Trust(Authority, "*.example.com");
        HostAuthority nowhere = Trust(Authority, "*.example.net");

        HostCertificateVerdict covered = Evaluate(Good(), [elsewhere, here]);
        HostCertificateVerdict uncovered = Evaluate(Good(), [elsewhere, nowhere]);

        Assert.True(covered.Trusted);
        Assert.Same(here, covered.Authority);
        Assert.Equal(HostCertificateOutcome.AuthorityNotForServer, uncovered.Outcome);
        Assert.Same(elsewhere, uncovered.Authority);
    }

    /// <summary>
    /// The certificate's own authority is trusted for other servers. That a different authority is trusted for this
    /// one says nothing about a certificate it did not sign.
    /// </summary>
    [Fact]
    public void AnotherAuthorityThatTakesTheServer_DoesNotMakeUpForTheSigners()
    {
        HostCertificateVerdict verdict = Evaluate(Good(), [Trust(TestSshKey.Ed25519(), "*"), Trust(Authority, "*.example.org")]);

        Assert.Equal(HostCertificateOutcome.AuthorityNotForServer, verdict.Outcome);
    }

    [Fact]
    public void Certificate_SignedWithRsaAndSha1_IsRefused_AndWithSha2Taken()
    {
        TestSshKey rsa = TestSshKey.AnyRsa;

        Assert.Equal(HostCertificateOutcome.SignedWithSha1, OutcomeOf(Good(rsa) with { SignatureAlgorithm = "ssh-rsa" }));
        Assert.Equal(Trusted, OutcomeOf(Good(rsa) with { SignatureAlgorithm = "rsa-sha2-256" }));
        Assert.Equal(Trusted, OutcomeOf(Good(rsa) with { SignatureAlgorithm = "rsa-sha2-512" }));
    }

    /// <summary>A signature made with SHA-1 does not get by under the name of a better one, nor one hash under another's.</summary>
    [Fact]
    public void RsaSignature_MadeWithOneHashAndNamedForAnother_IsNoSignature()
    {
        TestSshKey rsa = TestSshKey.AnyRsa;

        Assert.Equal(SignatureInvalid, OutcomeOf(Good(rsa) with { SignatureAlgorithm = "ssh-rsa", ChangeSignature = Named("rsa-sha2-256") }));
        Assert.Equal(SignatureInvalid, OutcomeOf(Good(rsa) with { SignatureAlgorithm = "ssh-rsa", ChangeSignature = Named("rsa-sha2-512") }));
        Assert.Equal(SignatureInvalid, OutcomeOf(Good(rsa) with { SignatureAlgorithm = "rsa-sha2-256", ChangeSignature = Named("rsa-sha2-512") }));
        Assert.Equal(SignatureInvalid, OutcomeOf(Good(rsa) with { SignatureAlgorithm = "rsa-sha2-512", ChangeSignature = Named("rsa-sha2-256") }));
    }

    public static TheoryData<string, string> EveryPairOfKeyTypes()
    {
        string[] types = ["ssh-ed25519", "ssh-rsa", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521"];
        var pairs = new TheoryData<string, string>();
        foreach (string authority in types)
        {
            foreach (string server in types) pairs.Add(authority, server);
        }

        return pairs;
    }

    [Theory]
    [MemberData(nameof(EveryPairOfKeyTypes))]
    public void AuthorityOfEachKeyType_VouchesForAServerOfEachKeyType_AndForNoneItDidNotSign(string authorityType, string serverType)
    {
        TestSshKey authority = TestSshKey.OfType(authorityType);
        TestSshKey stranger = authorityType == "ssh-rsa" ? OtherRsa.Value : TestSshKey.OfType(authorityType);
        TestSshKey server = serverType == "ssh-rsa" ? OtherRsa.Value : TestSshKey.OfType(serverType);

        HostCertificateVerdict signed = Evaluate(Good(authority, server), [Trust(authority)]);

        // Another key of the same type signs, and writes the authority's key where the signer is named.
        HostCertificateVerdict forged = Evaluate(Good(stranger, server) with { NamedSigner = authority.Blob }, [Trust(authority)]);

        Assert.Equal(Trusted, signed.Outcome);
        Assert.Equal(SignatureInvalid, forged.Outcome);
    }

    [Theory]
    [InlineData("ssh-ed25519", "ssh-rsa")]
    [InlineData("ssh-ed25519", "rsa-sha2-512")]
    [InlineData("ssh-ed25519", "ecdsa-sha2-nistp256")]
    [InlineData("ssh-ed25519", "ssh-ed25519-cert-v01@openssh.com")]
    [InlineData("ssh-ed25519", "sk-ssh-ed25519@openssh.com")]
    [InlineData("ssh-ed25519", "SSH-ED25519")]
    [InlineData("ssh-ed25519", "ssh-ed25519 ")]
    [InlineData("ssh-ed25519", "")]
    [InlineData("ssh-rsa", "ssh-ed25519")]
    [InlineData("ssh-rsa", "rsa-sha2-384")]
    [InlineData("ssh-rsa", "rsa-sha2-512-cert-v01@openssh.com")]
    [InlineData("ssh-rsa", "RSA-SHA2-512")]
    [InlineData("ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384")]
    [InlineData("ecdsa-sha2-nistp256", "ssh-ed25519")]
    [InlineData("ecdsa-sha2-nistp384", "ecdsa-sha2-nistp256")]
    [InlineData("ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521")]
    [InlineData("ecdsa-sha2-nistp521", "ecdsa-sha2-nistp256")]
    public void Signature_UnderTheNameOfAnAlgorithmThatIsNotTheKeysOwn_IsNoSignature(string authorityType, string name) =>
        Assert.Equal(SignatureInvalid, OutcomeOf(Good(TestSshKey.OfType(authorityType)) with { ChangeSignature = Named(name) }));

    [Fact]
    public void SignatureField_ThatIsNotANameAndASignatureAndNothingElse_IsNoSignature()
    {
        static HostCertificateOutcome With(Func<byte[], byte[]> change) => OutcomeOf(Good() with { ChangeSignature = change });

        Assert.Equal(Trusted, With(field => field));
        Assert.Equal(SignatureInvalid, With(field => [.. field, 0]));
        Assert.Equal(SignatureInvalid, With(field => [.. field, .. field]));
        Assert.Equal(SignatureInvalid, With(field => field[..^1]));
        Assert.Equal(SignatureInvalid, With(field => field[..4]));
        Assert.Equal(SignatureInvalid, With(_ => []));
        Assert.Equal(SignatureInvalid, With(_ => new WireWriter().Text("ssh-ed25519").ToArray()));
        Assert.Equal(SignatureInvalid, With(_ => new WireWriter().Text("ssh-ed25519").UInt32(uint.MaxValue).Raw(new byte[64]).ToArray()));
        Assert.Equal(SignatureInvalid, With(Signature(signature => signature[..^1])));
        Assert.Equal(SignatureInvalid, With(Signature(signature => [.. signature, 0])));
        Assert.Equal(SignatureInvalid, With(Signature(signature => [0, .. signature])));
        Assert.Equal(SignatureInvalid, With(Signature(_ => [])));
        Assert.Equal(SignatureInvalid, With(Signature(_ => new byte[64])));
        Assert.Equal(SignatureInvalid, With(Signature(signature => [(byte)(signature[0] ^ 1), .. signature[1..]])));
        Assert.Equal(SignatureInvalid, With(Signature(signature => [.. signature[..^1], (byte)(signature[^1] ^ 0x80)])));
    }

    /// <summary>
    /// Nothing in a certificate counts before its signature has been verified. Here the holder of a certificate that
    /// has run out writes a later end into it: it must not come out as valid, and not as expired either, because the
    /// date in it is no longer one the authority wrote.
    /// </summary>
    [Fact]
    public void Certificate_ChangedAfterItWasSigned_IsNoLongerTheAuthoritys()
    {
        ulong end = Second - 1800;
        byte[] expired = (Good() with { ValidBefore = end }).Build();
        Span<byte> written = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(written, end);
        int at = expired.AsSpan().IndexOf(written);
        byte[] forged = [.. expired];
        BinaryPrimitives.WriteUInt64BigEndian(forged.AsSpan(at), TestCertificate.Forever);

        Assert.True(at > 0);
        Assert.Equal(Expired, HostCertificateCheck.Evaluate(Host, 22, new Certificate(expired), [Trust(Authority)], Now).Outcome);
        Assert.Equal(SignatureInvalid, HostCertificateCheck.Evaluate(Host, 22, new Certificate(forged), [Trust(Authority)], Now).Outcome);
    }

    /// <summary>
    /// Every byte of a certificate is either signed or part of the signature. So whichever one is changed, what
    /// comes out is never a certificate that makes the server trusted.
    /// </summary>
    [Theory]
    [InlineData("ssh-ed25519")]
    [InlineData("ssh-rsa")]
    [InlineData("ecdsa-sha2-nistp256")]
    [InlineData("ecdsa-sha2-nistp384")]
    [InlineData("ecdsa-sha2-nistp521")]
    public void Certificate_WithAnyOneByteChanged_IsNotTrusted(string authorityType)
    {
        TestSshKey authority = TestSshKey.OfType(authorityType);
        HostAuthority[] trusted = [Trust(authority, "*")];
        byte[] good = Good(authority).Build();
        Assert.Equal(Trusted, HostCertificateCheck.Evaluate(Host, 22, new Certificate(good), trusted, Now).Outcome);

        int read = 0;
        for (int i = 0; i < good.Length; i++)
        {
            byte[] changed = [.. good];
            changed[i] ^= (byte)(1 << (i % 8));

            Certificate certificate;
            try
            {
                certificate = new Certificate(changed);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The library could not read it as a certificate at all, and a server that sends it gets no further.
                continue;
            }

            read++;
            Assert.False(HostCertificateCheck.Evaluate(Host, 22, certificate, trusted, Now).Trusted, $"Trusted with byte {i} changed.");
        }

        // Most changes leave something that still reads as a certificate, so the check itself was what refused them.
        Assert.True(read > good.Length / 2, $"Only {read} of {good.Length} could be read.");
    }

    /// <summary>
    /// OpenSSH takes an RSA signature that is shorter than the key as the same number with its leading zeros left
    /// off, and refuses a longer one. About one signature in 256 starts with a zero, so one is looked for.
    /// </summary>
    [Fact]
    public void RsaSignature_WithItsLeadingZeroLeftOff_IsTheSameNumber_AndALongerOneIsRefused()
    {
        TestSshKey rsa = TestSshKey.AnyRsa;
        HostAuthority[] trusted = [Trust(rsa)];
        bool shortened = false;
        TestCertificate certificate = Good(rsa) with
        {
            ChangeSignature = Signature(signature =>
            {
                shortened = signature[0] == 0;
                return shortened ? signature[1..] : signature;
            }),
        };

        for (int attempt = 0; attempt < 6000 && !shortened; attempt++)
        {
            Certificate read = certificate.Read();
            if (shortened) Assert.Equal(Trusted, HostCertificateCheck.Evaluate(Host, 22, read, trusted, Now).Outcome);
        }

        Assert.True(shortened, "No signature that starts with a zero came up.");
        Assert.Equal(SignatureInvalid, OutcomeOf(Good(rsa) with { ChangeSignature = Signature(signature => [0, .. signature]) }));
        Assert.Equal(SignatureInvalid, OutcomeOf(Good(rsa) with { ChangeSignature = Signature(signature => signature[..^1]) }));
        Assert.Equal(SignatureInvalid, OutcomeOf(Good(rsa) with { ChangeSignature = Signature(_ => []) }));
        Assert.Equal(SignatureInvalid, OutcomeOf(Good(rsa) with { ChangeSignature = Signature(signature => new byte[signature.Length]) }));
    }

    [Theory]
    [InlineData(256)]
    [InlineData(384)]
    [InlineData(521)]
    public void EcdsaSignature_ThatIsNotTwoNumbersAboveZeroAndNothingElse_IsNoSignature(int bits)
    {
        TestSshKey ecdsa = TestSshKey.Ecdsa(bits);
        HostCertificateOutcome With(Func<byte[], byte[]> change) => OutcomeOf(Good(ecdsa) with { ChangeSignature = Signature(change) });

        Assert.Equal(Trusted, With(signature => signature));
        Assert.Equal(SignatureInvalid, With(signature => [.. signature, 0]));
        Assert.Equal(SignatureInvalid, With(signature => signature[..^1]));
        Assert.Equal(SignatureInvalid, With(_ => []));
        Assert.Equal(SignatureInvalid, With(signature => new WireWriter().Bytes(Numbers(signature).R).ToArray()));
        Assert.Equal(SignatureInvalid, With(signature => Both(Numbers(signature).S, Numbers(signature).R)));
        Assert.Equal(SignatureInvalid, With(signature => Both([], Numbers(signature).S)));
        Assert.Equal(SignatureInvalid, With(signature => Both(Numbers(signature).R, [])));
        Assert.Equal(SignatureInvalid, With(signature => Both([0], [0])));
        Assert.Equal(SignatureInvalid, With(signature => Both([1, .. new byte[(bits + 7) / 8]], Numbers(signature).S)));
        Assert.Equal(SignatureInvalid, With(signature => Both(Numbers(signature).R, [1, .. new byte[(bits + 7) / 8]])));

        // Zeros in front of a number leave it the number it is, for OpenSSH as well.
        Assert.Equal(Trusted, With(signature => Both([0, 0, .. Numbers(signature).R], [0, 0, 0, .. Numbers(signature).S])));
    }

    /// <summary>
    /// A number of a signature whose first bit is set is written with a zero in front, or it reads as a number below
    /// zero. Without that zero it is refused as OpenSSH refuses it, and not quietly read as the number it would be
    /// without a sign.
    /// </summary>
    [Fact]
    public void EcdsaSignature_WithANumberBelowZero_IsNoSignature()
    {
        TestSshKey ecdsa = TestSshKey.Ecdsa(256);
        HostAuthority[] trusted = [Trust(ecdsa)];
        bool belowZero = false;
        TestCertificate certificate = Good(ecdsa) with
        {
            ChangeSignature = Signature(signature =>
            {
                (byte[] r, byte[] s) = Numbers(signature);
                belowZero = r.Length == 33 && r[0] == 0;
                return belowZero ? Both(r.AsSpan(1), s) : signature;
            }),
        };

        for (int attempt = 0; attempt < 200 && !belowZero; attempt++)
        {
            Certificate read = certificate.Read();
            if (belowZero) Assert.Equal(SignatureInvalid, HostCertificateCheck.Evaluate(Host, 22, read, trusted, Now).Outcome);
        }

        Assert.True(belowZero, "No signature whose first number has its first bit set came up.");
    }

    /// <summary>
    /// The key named as the signer is itself a certificate, one the authority signed. An authority is a plain key,
    /// and no chain of certificates is followed, as OpenSSH follows none.
    /// </summary>
    [Fact]
    public void Certificate_SignedWithACertificate_IsSignedByNoAuthority()
    {
        TestSshKey between = TestSshKey.Ed25519();
        byte[] certified = Good(Authority, between).Build();

        HostCertificateVerdict verdict = Evaluate(Good(between) with { NamedSigner = certified }, [Trust(Authority, "*"), Trust(between, "*.example.org")]);

        Assert.Equal(HostCertificateOutcome.UnknownAuthority, verdict.Outcome);
    }

    /// <summary>After, before and now, in seconds since 1970, and what the certificate comes to.</summary>
    public static TheoryData<ulong, ulong, long, HostCertificateOutcome> Times()
    {
        const ulong Forever = TestCertificate.Forever;
        const long LastSecondOf9999 = 253402300799;
        const long Today = 1798027200;
        return new()
        {
            { 1000, 2000, 1000, Trusted },
            { 1000, 2000, 999, NotYetValid },
            { 1000, 2000, 1999, Trusted },
            { 1000, 2000, 2000, Expired },
            { 1000, 2000, 2001, Expired },
            { 1000, 1001, 1000, Trusted },

            // No end at all.
            { 0, Forever, 0, Trusted },
            { 0, Forever, Today, Trusted },
            { 0, Forever, LastSecondOf9999, Trusted },
            { 1000, Forever, 999, NotYetValid },

            // One short of no end is an end like any other, and so is one that would be below zero read with a sign.
            { 0, Forever - 1, LastSecondOf9999, Trusted },
            { 0, 0x8000000000000000, Today, Trusted },
            { 0, 0x7FFFFFFFFFFFFFFF, Today, Trusted },
            { 0, 1UL << 32, Today, Trusted },

            // No time at all, and a start that lies after the end.
            { 0, 0, 0, Expired },
            { 1000, 1000, 1000, Expired },
            { 2000, 1000, 500, NotYetValid },
            { 2000, 1000, 1500, NotYetValid },
            { 2000, 1000, 2000, Expired },
            { 2000, 1000, 2500, Expired },

            // A start nobody lives to see, also one that would be below zero read with a sign.
            { Forever, Forever, LastSecondOf9999, NotYetValid },
            { Forever - 1, Forever, Today, NotYetValid },
            { 0x8000000000000000, Forever, Today, NotYetValid },
            { 1UL << 32, Forever, Today, NotYetValid },
            { Forever, 0, Today, NotYetValid },
        };
    }

    [Theory]
    [MemberData(nameof(Times))]
    public void Validity_IsFromTheStartUpToButNotIncludingTheEnd(ulong after, ulong before, long now, HostCertificateOutcome outcome) =>
        Assert.Equal(outcome, OutcomeOf(Good() with { ValidAfter = after, ValidBefore = before }, at: At(now)));

    [Fact]
    public void ClockSetBefore1970_IsBeforeEveryCertificate()
    {
        TestCertificate always = Good() with { ValidAfter = 0, ValidBefore = TestCertificate.Forever };

        Assert.Equal(NotYetValid, OutcomeOf(always, at: new DateTimeOffset(1969, 12, 31, 23, 59, 59, TimeSpan.Zero)));
        Assert.Equal(NotYetValid, OutcomeOf(always, at: DateTimeOffset.UnixEpoch.AddMilliseconds(-1)));
        Assert.Equal(NotYetValid, OutcomeOf(always, at: DateTimeOffset.MinValue));
        Assert.Equal(Trusted, OutcomeOf(always, at: DateTimeOffset.UnixEpoch));
        Assert.Equal(Trusted, OutcomeOf(always, at: DateTimeOffset.MaxValue));
    }

    [Fact]
    public void PartOfASecond_CountsAsTheSecondItIsIn()
    {
        TestCertificate certificate = Good() with { ValidAfter = Second, ValidBefore = Second + 10 };

        Assert.Equal(NotYetValid, OutcomeOf(certificate, at: Now.AddMilliseconds(-1)));
        Assert.Equal(Trusted, OutcomeOf(certificate, at: Now));
        Assert.Equal(Trusted, OutcomeOf(certificate, at: Now.AddMilliseconds(999)));
        Assert.Equal(Trusted, OutcomeOf(certificate, at: Now.AddSeconds(10).AddMilliseconds(-1)));
        Assert.Equal(Expired, OutcomeOf(certificate, at: Now.AddSeconds(10)));
    }

    [Fact]
    public void Time_IsTheSameMoment_WhateverZoneItIsToldIn()
    {
        TestCertificate certificate = Good() with { ValidAfter = Second, ValidBefore = Second + 1 };

        Assert.Equal(Trusted, OutcomeOf(certificate, at: Now.ToOffset(TimeSpan.FromHours(14))));
        Assert.Equal(Trusted, OutcomeOf(certificate, at: Now.ToOffset(TimeSpan.FromHours(-12))));
        Assert.Equal(NotYetValid, OutcomeOf(certificate, at: Now.AddSeconds(-1).ToOffset(TimeSpan.FromHours(14))));
        Assert.Equal(Expired, OutcomeOf(certificate, at: Now.AddSeconds(1).ToOffset(TimeSpan.FromHours(-12))));
    }

    [Theory]
    [InlineData("server.example.com", "server.example.com", true)]
    [InlineData("server.example.com", "SERVER.Example.COM", true)]
    [InlineData("*.example.com", "server.example.com", true)]
    [InlineData("*.example.com", "Server.EXAMPLE.com", true)]
    [InlineData("*.example.org", "server.example.com", false)]
    [InlineData("?erver.example.com", "server.example.com", true)]
    [InlineData("server?.example.com", "server.example.com", false)]
    [InlineData("*", "server.example.com", true)]
    [InlineData("server", "server.example.com", false)]
    [InlineData("example.com", "server.example.com", false)]
    [InlineData("", "server.example.com", false)]
    [InlineData("server.example.com ", "server.example.com", false)]
    [InlineData("server.example.com.", "server.example.com", false)]
    [InlineData("server.example.com", "server.example.com.", false)]
    [InlineData("10.0.0.5", "10.0.0.5", true)]
    [InlineData("10.0.0.*", "10.0.0.5", true)]
    [InlineData("10.0.0.5", "10.0.0.50", false)]
    [InlineData("münchen.example.com", "münchen.example.com", true)]
    public void Principal_FitsTheNameTheUserAskedFor_OrTheCertificateIsForOtherServers(string principal, string host, bool fits) =>
        Assert.Equal(
            fits ? Trusted : HostCertificateOutcome.OtherPrincipals,
            Evaluate(Good() with { Principals = [principal] }, [Trust(Authority, "*")], host).Outcome);

    /// <summary>
    /// The user's name is made lower case, a principal is taken as it stands. So a principal with a capital letter
    /// fits no name at all, which is how OpenSSH has it, and only A to Z are ever made small.
    /// </summary>
    [Theory]
    [InlineData("Server.example.com", "server.example.com")]
    [InlineData("Server.example.com", "Server.example.com")]
    [InlineData("SERVER.EXAMPLE.COM", "SERVER.EXAMPLE.COM")]
    [InlineData("*.Example.com", "server.example.com")]
    [InlineData("münchen.example.com", "MÜNCHEN.example.com")]
    [InlineData("k.example.com", "\u212A.example.com")]
    public void Principal_IsTakenAsItStands_AndOnlyTheUsersNameIsLowered(string principal, string host) =>
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, Evaluate(Good() with { Principals = [principal] }, [Trust(Authority, "*")], host).Outcome);

    /// <summary>One principal is one pattern. It is not a list, and nothing in it takes servers out.</summary>
    [Theory]
    [InlineData("server.example.com,other.example.com")]
    [InlineData("other.example.com,server.example.com")]
    [InlineData("!other.example.com")]
    [InlineData("!server.example.com")]
    [InlineData("[server.example.com]:22")]
    [InlineData("[server.example.com]")]
    [InlineData("server.example.com:22")]
    public void Principal_IsOnePattern_AndNotAList(string principal) =>
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, OutcomeOf(Good() with { Principals = [principal] }));

    [Fact]
    public void Principal_WithAZeroByteInIt_DoesNotEndThere()
    {
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, OutcomeOf(Good() with { Principals = ["server.example.com\0"] }));
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, OutcomeOf(Good() with { Principals = ["server.example.com\0.attacker.example"] }));
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, OutcomeOf(Good() with { Principals = ["\0"] }));
    }

    [Fact]
    public void AnyOneOfSeveralPrincipals_IsEnough()
    {
        Assert.Equal(Trusted, OutcomeOf(Good() with { Principals = ["a.example.com", "b.example.com", Host] }));
        Assert.Equal(Trusted, OutcomeOf(Good() with { Principals = [Host, "a.example.com"] }));
        Assert.Equal(Trusted, OutcomeOf(Good() with { Principals = ["Server.example.com", "*.example.org", "serv*"] }));
        Assert.Equal(Trusted, OutcomeOf(Good() with { Principals = [.. Enumerable.Range(0, 500).Select(i => $"host{i}.example.com"), Host] }));
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, OutcomeOf(Good() with { Principals = [.. Enumerable.Range(0, 500).Select(i => $"host{i}.example.com")] }));
    }

    /// <summary>
    /// The name a certificate has to be for is the host name alone. The port belongs to the patterns of the
    /// authority, and a principal that carries one fits no server.
    /// </summary>
    [Fact]
    public void Principal_IsComparedWithTheHostName_WithoutThePort()
    {
        HostAuthority[] trusted = [Trust(Authority, "[*.example.com]:2222")];

        Assert.Equal(Trusted, Evaluate(Good(), trusted, port: 2222).Outcome);
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, Evaluate(Good() with { Principals = ["[server.example.com]:2222"] }, trusted, port: 2222).Outcome);
    }

    /// <summary>What a certificate calls itself is for logs. It is not a name the certificate is for.</summary>
    [Fact]
    public void KeyId_IsNotAName()
    {
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, OutcomeOf(Good() with { KeyId = Host, Principals = ["other.example.com"] }));
        Assert.Equal(HostCertificateOutcome.NoPrincipals, OutcomeOf(Good() with { KeyId = Host, Principals = [] }));
    }

    /// <summary>
    /// The first thing wrong is the one that is told. A certificate nobody trusted signed is never told to be
    /// expired or for other servers: what it says about itself is not looked at.
    /// </summary>
    [Fact]
    public void WhatACertificateSaysOfItself_IsOnlyLookedAt_OnceItsAuthorityIsTrustedAndItsSignatureHolds()
    {
        TestCertificate wrongInEveryWay = Good() with
        {
            ValidBefore = Second - 1,
            Principals = ["other.example.com"],
            CriticalOptions = [("force-command", "x")],
        };

        Assert.Equal(HostCertificateOutcome.NotAHostCertificate, Evaluate(wrongInEveryWay with { Type = TestCertificate.UserType }, []).Outcome);
        Assert.Equal(HostCertificateOutcome.NoAuthorities, Evaluate(wrongInEveryWay, []).Outcome);
        Assert.Equal(HostCertificateOutcome.UnknownAuthority, Evaluate(wrongInEveryWay, [Trust(TestSshKey.Ed25519(), "*")]).Outcome);
        Assert.Equal(HostCertificateOutcome.AuthorityNotForServer, Evaluate(wrongInEveryWay, [Trust(Authority, "*.example.org")]).Outcome);
        Assert.Equal(SignatureInvalid, Evaluate(wrongInEveryWay with { ChangeSignature = Signature(signature => new byte[signature.Length]) }, [Trust(Authority)]).Outcome);
        Assert.Equal(Expired, Evaluate(wrongInEveryWay, [Trust(Authority)]).Outcome);
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, Evaluate(wrongInEveryWay with { ValidBefore = Second + 1 }, [Trust(Authority)]).Outcome);
        Assert.Equal(HostCertificateOutcome.CriticalOptions, Evaluate(wrongInEveryWay with { ValidBefore = Second + 1, Principals = [Host] }, [Trust(Authority)]).Outcome);
    }

    [Fact]
    public void Evaluate_AsksForEverythingItNeeds()
    {
        Certificate certificate = Good().Read();

        Assert.Throws<ArgumentNullException>(() => HostCertificateCheck.Evaluate(null!, 22, certificate, [], Now));
        Assert.Throws<ArgumentNullException>(() => HostCertificateCheck.Evaluate(Host, 22, null!, [], Now));
        Assert.Throws<ArgumentNullException>(() => HostCertificateCheck.Evaluate(Host, 22, certificate, null!, Now));
    }

    private static string Explained(TestCertificate certificate, IReadOnlyList<HostAuthority> authorities, string host = Host, int port = 22)
    {
        Certificate read = certificate.Read();
        HostCertificateVerdict verdict = HostCertificateCheck.Evaluate(host, port, read, authorities, Now);
        return HostCertificateCheck.Explain(verdict, read, host, port) ?? string.Empty;
    }

    private static string NotAccepted(string reason) => L.T("The server showed a certificate, which was not accepted.") + " " + reason;

    private static string Date(ulong second) => At((long)second).ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    [Fact]
    public void Explanation_SaysWhichRuleWasNotMet()
    {
        HostAuthority own = Trust(Authority);
        HostAuthority elsewhere = Trust(Authority, "*.example.org,[10.0.*]:2222");
        TestSshKey rsa = TestSshKey.AnyRsa;

        Assert.Equal(
            NotAccepted(L.T("It is a certificate for a user and not for a server.")),
            Explained(Good() with { Type = TestCertificate.UserType }, [own]));
        Assert.Equal(
            NotAccepted(L.T("It is signed by an authority that is not trusted on this device ({0}).", Authority.Fingerprint)),
            Explained(Good(), [Trust(TestSshKey.Ed25519(), "*")]));
        Assert.Equal(
            NotAccepted(L.T("The authority that signed it ({0}) is trusted for {1}, which does not cover {2}.", Authority.Fingerprint, "*.example.org,[10.0.*]:2222", "server.example.com")),
            Explained(Good(), [elsewhere]));
        Assert.Equal(
            NotAccepted(L.T("The authority that signed it ({0}) is trusted for {1}, which does not cover {2}.", Authority.Fingerprint, "*.example.com", "[server.example.com]:2222")),
            Explained(Good(), [own], "Server.Example.com", 2222));
        Assert.Equal(
            NotAccepted(L.T("It is signed with RSA and SHA-1 (ssh-rsa), which is no longer accepted from an authority.")),
            Explained(Good(rsa) with { SignatureAlgorithm = "ssh-rsa" }, [Trust(rsa)]));
        Assert.Equal(
            NotAccepted(L.T("Its signature is not one the authority made.")),
            Explained(Good() with { ChangeSignature = Signature(signature => new byte[signature.Length]) }, [own]));
        Assert.Equal(
            NotAccepted(L.T("It is not valid before {0}.", Date(Second + 86400))),
            Explained(Good() with { ValidAfter = Second + 86400 }, [own]));
        Assert.Equal(
            NotAccepted(L.T("It expired on {0}.", Date(Second - 86400))),
            Explained(Good() with { ValidBefore = Second - 86400 }, [own]));
        Assert.Equal(
            NotAccepted(L.T("It does not name the servers it is for.")),
            Explained(Good() with { Principals = [] }, [own]));
        Assert.Equal(
            NotAccepted(L.T("It is for other servers and not for {0}.", "server.example.com")),
            Explained(Good() with { Principals = ["other.example.com"] }, [own], "SERVER.example.com"));
        Assert.Equal(
            NotAccepted(L.T("It has critical options, which a certificate for a server must not have.")),
            Explained(Good() with { CriticalOptions = [("force-command", "x")] }, [own]));
    }

    [Fact]
    public void WhereThereIsNothingToSay_NothingIsSaid()
    {
        Certificate certificate = Good().Read();

        Assert.Null(HostCertificateCheck.Explain(HostCertificateCheck.Evaluate(Host, 22, certificate, [Trust(Authority)], Now), certificate, Host, 22));
        Assert.Null(HostCertificateCheck.Explain(HostCertificateCheck.Evaluate(Host, 22, certificate, [], Now), certificate, Host, 22));
    }

    /// <summary>
    /// The explanation is shown to the user, in the question about a server and in messages. Whatever the server
    /// wrote into its certificate is not in it: neither its names, nor what it calls itself, nor its options.
    /// </summary>
    [Fact]
    public void Explanation_HoldsNothingTheServerWrote()
    {
        const string Theirs = "<their-text>";
        TestSshKey rsa = TestSshKey.AnyRsa;
        TestCertificate From(TestSshKey authority) => Good(authority) with
        {
            KeyId = Theirs + "\u001b[31m\r\n",
            Principals = [Theirs, Theirs + "\u202E"],
            CriticalOptions = [(Theirs, Theirs)],
            Extensions = [(Theirs, Theirs)],
        };

        string[] explanations =
        [
            Explained(From(Authority) with { Type = TestCertificate.UserType }, [Trust(Authority)]),
            Explained(From(Authority), [Trust(TestSshKey.Ed25519(), "*")]),
            Explained(From(Authority), [Trust(Authority, "*.example.org")]),
            Explained(From(rsa) with { SignatureAlgorithm = "ssh-rsa" }, [Trust(rsa)]),
            Explained(From(Authority) with { ChangeSignature = Named(Theirs) }, [Trust(Authority)]),
            Explained(From(Authority) with { ValidAfter = Second + 1 }, [Trust(Authority)]),
            Explained(From(Authority) with { ValidBefore = Second - 1 }, [Trust(Authority)]),
            Explained(From(Authority) with { Principals = [] }, [Trust(Authority)]),
            Explained(From(Authority), [Trust(Authority)]),
            Explained(From(Authority) with { Principals = [Host] }, [Trust(Authority)]),
        ];

        Assert.All(explanations, explanation =>
        {
            Assert.StartsWith(L.T("The server showed a certificate, which was not accepted."), explanation, StringComparison.Ordinal);
            Assert.DoesNotContain(Theirs, explanation, StringComparison.Ordinal);
            Assert.DoesNotContain(explanation, char.IsControl);
        });
        Assert.Equal(explanations.Length, explanations.Distinct().Count());
    }

    [Fact]
    public void Explanation_OfADateNoCalendarHas_IsStillADate()
    {
        HostAuthority[] trusted = [Trust(Authority)];

        string never = Explained(Good() with { ValidAfter = TestCertificate.Forever }, trusted);
        string farOff = Explained(Good() with { ValidAfter = 0x8000000000000000 }, trusted);
        string atTheBeginning = Explained(Good() with { ValidAfter = 0, ValidBefore = 0 }, trusted);

        Assert.StartsWith(NotAccepted(string.Empty), never, StringComparison.Ordinal);
        Assert.Equal(never, farOff);
        Assert.Equal(NotAccepted(L.T("It expired on {0}.", Date(0))), atTheBeginning);
    }

    /// <summary>The user's own host name can be anything they typed or pasted. It is shown short and without what cannot be seen.</summary>
    [Fact]
    public void Explanation_ShowsTheUsersOwnName_ShortAndClean()
    {
        string longName = new string('a', 500) + ".example.com";
        string odd = "server\u0007\u202E.example.com";

        string cut = Explained(Good() with { Principals = ["other.example.com"] }, [Trust(Authority, "*")], longName);
        string cleaned = Explained(Good() with { Principals = ["other.example.com"] }, [Trust(Authority, "*")], odd);

        Assert.Equal(NotAccepted(L.T("It is for other servers and not for {0}.", new string('a', 120) + "…")), cut);
        Assert.Equal(NotAccepted(L.T("It is for other servers and not for {0}.", "server.example.com")), cleaned);
    }

    private static (string Certificate, string Authority) Vector(string name) => name switch
    {
        "ed25519" => (OpenSshVectors.CertificateByEd25519, OpenSshVectors.Ed25519Authority),
        "nistp256" => (OpenSshVectors.CertificateByP256, OpenSshVectors.P256Authority),
        "nistp384" => (OpenSshVectors.CertificateByP384, OpenSshVectors.P384Authority),
        "nistp521" => (OpenSshVectors.CertificateByP521, OpenSshVectors.P521Authority),
        "rsa-sha2-512" => (OpenSshVectors.CertificateByRsaSha512, OpenSshVectors.RsaAuthority),
        "rsa-sha2-256" => (OpenSshVectors.CertificateByRsaSha256, OpenSshVectors.RsaAuthority),
        "extension" => (OpenSshVectors.CertificateWithAnExtension, OpenSshVectors.Ed25519Authority),
        "forever" => (OpenSshVectors.CertificateForever, OpenSshVectors.Ed25519Authority),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Not a certificate of the vectors."),
    };

    /// <summary>Certificates ssh-keygen made are trusted when the authority that signed them is, and not when another is.</summary>
    [Theory]
    [InlineData("ed25519")]
    [InlineData("nistp256")]
    [InlineData("nistp384")]
    [InlineData("nistp521")]
    [InlineData("rsa-sha2-512")]
    [InlineData("rsa-sha2-256")]
    [InlineData("extension")]
    [InlineData("forever")]
    public void CertificateOfOpenSsh_IsTrusted_WhenItsAuthorityIs(string name)
    {
        (string certificate, string authority) = Vector(name);
        string another = authority == OpenSshVectors.P256Authority ? OpenSshVectors.Ed25519Authority : OpenSshVectors.P256Authority;
        Certificate read = OpenSshVectors.Read(certificate);

        Assert.Equal(OpenSshVectors.Blob(authority), read.CertificateAuthorityKey);
        Assert.Equal(Trusted, HostCertificateCheck.Evaluate(OpenSshVectors.Host, 22, read, [Trust(authority)], Now).Outcome);
        Assert.Equal(Trusted, HostCertificateCheck.Evaluate("SERVER.example.com", 22, read, [Trust(another), Trust(authority, "*.example.com")], Now).Outcome);
        Assert.Equal(HostCertificateOutcome.UnknownAuthority, HostCertificateCheck.Evaluate(OpenSshVectors.Host, 22, read, [Trust(another)], Now).Outcome);
        Assert.Equal(HostCertificateOutcome.AuthorityNotForServer, HostCertificateCheck.Evaluate(OpenSshVectors.Host, 2222, read, [Trust(authority, "*.example.com")], Now).Outcome);
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, HostCertificateCheck.Evaluate("other.example.com", 22, read, [Trust(authority)], Now).Outcome);
    }

    [Fact]
    public void CertificateOfOpenSsh_HoldsFromItsStartUpToButNotIncludingItsEnd()
    {
        Certificate certificate = OpenSshVectors.Read(OpenSshVectors.CertificateByEd25519);
        HostAuthority[] trusted = [Trust(OpenSshVectors.Ed25519Authority)];
        HostCertificateOutcome AtSecond(long second) => HostCertificateCheck.Evaluate(OpenSshVectors.Host, 22, certificate, trusted, At(second)).Outcome;

        Assert.Equal((ulong)OpenSshVectors.ValidAfter, certificate.ValidAfterUnixSeconds);
        Assert.Equal((ulong)OpenSshVectors.ValidBefore, certificate.ValidBeforeUnixSeconds);
        Assert.Equal(NotYetValid, AtSecond(OpenSshVectors.ValidAfter - 1));
        Assert.Equal(Trusted, AtSecond(OpenSshVectors.ValidAfter));
        Assert.Equal(Trusted, AtSecond(OpenSshVectors.ValidBefore - 1));
        Assert.Equal(Expired, AtSecond(OpenSshVectors.ValidBefore));
    }

    [Fact]
    public void CertificateOfOpenSsh_ForAPattern_IsForTheNamesThePatternTakes()
    {
        Certificate certificate = OpenSshVectors.Read(OpenSshVectors.CertificateByEd25519);
        HostAuthority[] trusted = [Trust(OpenSshVectors.Ed25519Authority)];

        Assert.Equal(Trusted, HostCertificateCheck.Evaluate("db.internal.example", 22, certificate, trusted, Now).Outcome);
        Assert.Equal(Trusted, HostCertificateCheck.Evaluate("DB.Internal.Example", 22, certificate, trusted, Now).Outcome);
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, HostCertificateCheck.Evaluate("internal.example", 22, certificate, trusted, Now).Outcome);
        Assert.Equal(HostCertificateOutcome.OtherPrincipals, HostCertificateCheck.Evaluate("db.internal.example.org", 22, certificate, trusted, Now).Outcome);
    }

    [Fact]
    public void CertificatesOfOpenSsh_ThatBreakARule_AreRefusedForIt()
    {
        HostAuthority[] ed25519 = [Trust(OpenSshVectors.Ed25519Authority)];
        HostAuthority[] rsa = [Trust(OpenSshVectors.RsaAuthority)];
        HostCertificateOutcome Of(string certificate, HostAuthority[] trusted) =>
            HostCertificateCheck.Evaluate(OpenSshVectors.Host, 22, OpenSshVectors.Read(certificate), trusted, Now).Outcome;

        Assert.Equal(HostCertificateOutcome.SignedWithSha1, Of(OpenSshVectors.CertificateByRsaSha1, rsa));
        Assert.Equal(HostCertificateOutcome.NotAHostCertificate, Of(OpenSshVectors.CertificateForAUser, ed25519));
        Assert.Equal(HostCertificateOutcome.NoPrincipals, Of(OpenSshVectors.CertificateWithoutPrincipals, ed25519));
        Assert.Equal(HostCertificateOutcome.CriticalOptions, Of(OpenSshVectors.CertificateWithACriticalOption, ed25519));
    }

    [Fact]
    public void CertificateOfOpenSsh_WithoutAValidityPeriod_HoldsForAsLongAsThereAreDates()
    {
        Certificate certificate = OpenSshVectors.Read(OpenSshVectors.CertificateForever);
        HostAuthority[] trusted = [Trust(OpenSshVectors.Ed25519Authority)];

        Assert.Equal(0UL, certificate.ValidAfterUnixSeconds);
        Assert.Equal(ulong.MaxValue, certificate.ValidBeforeUnixSeconds);
        Assert.Equal(Trusted, HostCertificateCheck.Evaluate(OpenSshVectors.Host, 22, certificate, trusted, DateTimeOffset.UnixEpoch).Outcome);
        Assert.Equal(Trusted, HostCertificateCheck.Evaluate(OpenSshVectors.Host, 22, certificate, trusted, DateTimeOffset.MaxValue).Outcome);
        Assert.Equal(NotYetValid, HostCertificateCheck.Evaluate(OpenSshVectors.Host, 22, certificate, trusted, DateTimeOffset.UnixEpoch.AddSeconds(-1)).Outcome);
    }
}
