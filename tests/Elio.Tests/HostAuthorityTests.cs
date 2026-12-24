using System.Numerics;
using System.Security.Cryptography;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// Reading the line a user pastes to trust a certificate authority. What comes out is trusted to vouch for servers,
/// so a line is either an authority Elio can check certificates of, or it is refused and says why.
/// </summary>
public sealed class HostAuthorityTests
{
    private static readonly DateTimeOffset Added = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static HostAuthority Parse(string line) => HostAuthority.Parse(line, Added);

    private static string MessageOf(string line) => Assert.Throws<FormatException>(() => Parse(line)).Message;

    // A line for an authority whose key is given as its raw bytes, for keys no program would write.
    private static string LineFor(string type, byte[] blob, string patterns = "*.example.com") =>
        $"@cert-authority {patterns} {type} {Convert.ToBase64String(blob)}";

    private static readonly string Damaged = L.T("The authority's public key is damaged. Copy the whole line again.");
    private static readonly string WrongStart = L.T("The line has to start with @cert-authority, then the host patterns, then the authority's public key.");
    private static readonly string NoPatterns = L.T("The host patterns are missing. They come right after @cert-authority, for example *.example.com.");
    private static readonly string NoKey = L.T("The authority's public key is missing.");
    private static readonly string EmptyEntry = L.T("The host patterns have an empty entry. Take out the comma that is too many.");
    private static readonly string OnlyExclusions = L.T("These patterns only take servers out, so they leave none. Put a pattern such as * before the ones that start with !.");
    private static readonly string OddPatterns = L.T("The host patterns hold characters that do not belong in them.");
    private static readonly string WrongType = L.T("The public key is not of the type the line says it is.");
    private static readonly string IsCertificate = L.T("This is a certificate. An authority is named by its own public key, on a line that starts with the type of the key, such as ssh-ed25519.");

    [Theory]
    [InlineData("ssh-ed25519")]
    [InlineData("ssh-rsa")]
    [InlineData("ecdsa-sha2-nistp256")]
    [InlineData("ecdsa-sha2-nistp384")]
    [InlineData("ecdsa-sha2-nistp521")]
    public void Line_ForAKeyOfEachTypeElioCanVerify_IsRead(string type)
    {
        TestSshKey key = TestSshKey.OfType(type);

        HostAuthority authority = Parse($"@cert-authority *.example.com,10.0.* {key.Line} the ops team");

        Assert.Equal("*.example.com,10.0.*", authority.Patterns);
        Assert.Equal(type, authority.KeyType);
        Assert.Equal(key.Blob, authority.Key.ToArray());
        Assert.Equal(key.Fingerprint, authority.Fingerprint);
        Assert.Equal("the ops team", authority.Comment);
        Assert.Equal(Added, authority.AddedAt);
    }

    /// <summary>The fingerprint shown for an authority is the one ssh-keygen -lf prints for the same key.</summary>
    [Theory]
    [InlineData(OpenSshVectors.Ed25519Authority, OpenSshVectors.Ed25519AuthorityFingerprint)]
    [InlineData(OpenSshVectors.P256Authority, OpenSshVectors.P256AuthorityFingerprint)]
    [InlineData(OpenSshVectors.P384Authority, OpenSshVectors.P384AuthorityFingerprint)]
    [InlineData(OpenSshVectors.P521Authority, OpenSshVectors.P521AuthorityFingerprint)]
    [InlineData(OpenSshVectors.RsaAuthority, OpenSshVectors.RsaAuthorityFingerprint)]
    public void Fingerprint_IsWhatOpenSshPrintsForTheKey(string key, string fingerprint)
    {
        HostAuthority authority = Parse($"@cert-authority * {key} made by ssh-keygen");

        Assert.Equal(fingerprint, authority.Fingerprint);
        Assert.Equal(OpenSshVectors.Blob(key), authority.Key.ToArray());
    }

    [Fact]
    public void KeyParts_AreTheNumbersASignatureIsVerifiedWith()
    {
        using var rsa = RSA.Create(2048);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        RSAParameters rsaKey = rsa.ExportParameters(false);
        ECParameters point = ecdsa.ExportParameters(false);
        byte[] rsaBlob = new WireWriter().Text("ssh-rsa").Number(rsaKey.Exponent).Number(rsaKey.Modulus).ToArray();
        byte[] ecdsaBlob = new WireWriter().Text("ecdsa-sha2-nistp521").Text("nistp521").Bytes([4, .. point.Q.X!, .. point.Q.Y!]).ToArray();
        TestSshKey ed25519 = TestSshKey.Ed25519();

        IReadOnlyList<ReadOnlyMemory<byte>> rsaParts = Parse(LineFor("ssh-rsa", rsaBlob)).KeyParts;
        IReadOnlyList<ReadOnlyMemory<byte>> ecdsaParts = Parse(LineFor("ecdsa-sha2-nistp521", ecdsaBlob)).KeyParts;
        IReadOnlyList<ReadOnlyMemory<byte>> ed25519Parts = Parse($"@cert-authority * {ed25519.Line}").KeyParts;

        // The modulus of a key of 2048 bits has its top bit set, so on the wire it has a zero in front that is not part of it.
        Assert.Equal(2, rsaParts.Count);
        Assert.Equal(rsaKey.Exponent, rsaParts[0].ToArray());
        Assert.Equal(rsaKey.Modulus, rsaParts[1].ToArray());
        Assert.Equal(256, rsaParts[1].Length);
        Assert.Equal(2, ecdsaParts.Count);
        Assert.Equal(point.Q.X, ecdsaParts[0].ToArray());
        Assert.Equal(point.Q.Y, ecdsaParts[1].ToArray());
        Assert.Equal(66, ecdsaParts[0].Length);
        Assert.Equal(ed25519.Blob[^32..], Assert.Single(ed25519Parts).ToArray());
    }

    [Theory]
    [InlineData("@cert-authority *.example.com {0}")]
    [InlineData("@cert-authority\t*.example.com\t{0}")]
    [InlineData("  @cert-authority    *.example.com \t {0}   ")]
    [InlineData("@cert-authority *.example.com {0}\n")]
    [InlineData("@cert-authority *.example.com {0}\r\n")]
    [InlineData("\uFEFF@cert-authority *.example.com {0}")]
    public void Line_IsReadWhateverTheBlanksAroundItsParts(string form)
    {
        TestSshKey key = TestSshKey.Ed25519();

        HostAuthority authority = Parse(string.Format(System.Globalization.CultureInfo.InvariantCulture, form, key.Line));

        Assert.Equal("*.example.com", authority.Patterns);
        Assert.Equal(key.Fingerprint, authority.Fingerprint);
        Assert.Equal(string.Empty, authority.Comment);
    }

    [Theory]
    [InlineData("ca@example.com", "ca@example.com")]
    [InlineData("the  ops   team", "the  ops   team")]
    [InlineData("  spaced out  ", "spaced out")]
    [InlineData("tab\tbetween", "tab between")]
    [InlineData("zero\u200Bwidth and \u202Eturned", "zerowidth and turned")]
    public void Comment_IsKeptAsWords_WithoutWhatCannotBeSeen(string written, string kept) =>
        Assert.Equal(kept, Parse($"@cert-authority * {TestSshKey.Ed25519().Line} {written}").Comment);

    [Fact]
    public void Comment_ThatGoesOnAndOn_IsCutShort()
    {
        HostAuthority authority = Parse($"@cert-authority * {TestSshKey.Ed25519().Line} {new string('x', 5000)}");

        Assert.Equal(200, authority.Comment.Length);
    }

    [Theory]
    [InlineData("*.example.com,!bad.example.com,[10.0.*]:2222")]
    [InlineData("*")]
    [InlineData("!bad.example.com,*")]
    [InlineData("[127.0.0.1]:2223")]
    [InlineData("münchen.example.com")]
    public void Patterns_AreKeptAsTheyWereWritten(string patterns) =>
        Assert.Equal(patterns, Parse($"@cert-authority {patterns} {TestSshKey.Ed25519().Line}").Patterns);

    [Theory]
    [InlineData("a.example.com", 22, true)]
    [InlineData("A.EXAMPLE.COM", 22, true)]
    [InlineData("a.example.com", 2222, false)]
    [InlineData("example.com", 22, false)]
    [InlineData("bad.example.com", 22, false)]
    [InlineData("BAD.example.com", 22, false)]
    [InlineData("10.0.0.5", 2222, true)]
    [InlineData("10.0.0.5", 22, false)]
    [InlineData("10.1.0.5", 2222, false)]
    public void Authority_CoversTheServersItsPatternsTake(string host, int port, bool covered)
    {
        HostAuthority authority = Parse($"@cert-authority *.example.com,!bad.example.com,[10.0.*]:2222 {TestSshKey.Ed25519().Line}");

        Assert.Equal(covered, authority.Covers(host, port));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n")]
    [InlineData("{0}")]
    [InlineData("*.example.com {0}")]
    [InlineData("@revoked * {0}")]
    [InlineData("@CERT-AUTHORITY * {0}")]
    [InlineData("@cert-authority* {0}")]
    [InlineData("@cert-authorities * {0}")]
    [InlineData("cert-authority * {0}")]
    [InlineData("# @cert-authority * {0}")]
    [InlineData("@cert-authority\u00A0* {0}")]
    public void Line_ThatDoesNotStartWithTheMarker_IsRefused(string form) =>
        Assert.Equal(WrongStart, MessageOf(string.Format(System.Globalization.CultureInfo.InvariantCulture, form, TestSshKey.Ed25519().Line)));

    [Theory]
    [InlineData("@cert-authority")]
    [InlineData("@cert-authority   ")]
    [InlineData("@cert-authority {0}")]
    [InlineData("@cert-authority {0} comment")]
    public void Line_WithoutPatterns_IsRefused(string form) =>
        Assert.Equal(NoPatterns, MessageOf(string.Format(System.Globalization.CultureInfo.InvariantCulture, form, TestSshKey.Ed25519().Line)));

    [Theory]
    [InlineData("ssh-rsa")]
    [InlineData("ssh-dss")]
    [InlineData("ecdsa-sha2-nistp256")]
    [InlineData("sk-ssh-ed25519@openssh.com")]
    [InlineData("ssh-ed25519-cert-v01@openssh.com")]
    public void KeyType_WhereThePatternsBelong_MeansThePatternsAreMissing(string type) =>
        Assert.Equal(NoPatterns, MessageOf($"@cert-authority {type} AAAA"));

    [Theory]
    [InlineData("@cert-authority *.example.com")]
    [InlineData("@cert-authority *.example.com ssh-ed25519")]
    [InlineData("@cert-authority *.example.com ssh-ed25519   ")]
    public void Line_WithoutAKey_IsRefused(string line) => Assert.Equal(NoKey, MessageOf(line));

    [Theory]
    [InlineData("!bad.example.com")]
    [InlineData("!a.example.com,!b.example.com")]
    [InlineData("!*")]
    public void Patterns_ThatOnlyExclude_AreRefused(string patterns) =>
        Assert.Equal(OnlyExclusions, MessageOf($"@cert-authority {patterns} {TestSshKey.Ed25519().Line}"));

    [Theory]
    [InlineData("*.example.com,,10.0.*")]
    [InlineData(",*.example.com")]
    [InlineData("*.example.com,")]
    [InlineData(",")]
    [InlineData("*.example.com,!")]
    [InlineData("!")]
    public void Patterns_WithAnEmptyEntry_AreRefused(string patterns) =>
        Assert.Equal(EmptyEntry, MessageOf($"@cert-authority {patterns} {TestSshKey.Ed25519().Line}"));

    [Fact]
    public void HashedHostName_IsRefused() =>
        Assert.Equal(
            L.T("Hashed host names cannot be used for an authority. Write the host patterns in plain text."),
            MessageOf($"@cert-authority |1|F1E1KeoE/eEWhi10WpGv4OdiO6Y=|3988QV0VE8wmZL7suNrYQLITLCg= {TestSshKey.Ed25519().Line}"));

    /// <summary>
    /// The patterns are shown to the user as what the authority will be trusted for. A character that is not seen, or
    /// that turns the text around, would let a line show one thing and mean another.
    /// </summary>
    [Theory]
    [InlineData("*.example.com\u200B")]
    [InlineData("\u202Emoc.elpmaxe.*")]
    [InlineData("*.exam\u00ADple.com")]
    [InlineData("*.example.com\u00A0,*")]
    [InlineData("*.example\u2028.com")]
    [InlineData("\uD83D\uDE00.example.com")]
    [InlineData("\uE000.example.com")]
    public void Patterns_WithCharactersThatAreNotSeen_AreRefused(string patterns) =>
        Assert.Equal(OddPatterns, MessageOf($"@cert-authority {patterns} {TestSshKey.Ed25519().Line}"));

    [Theory]
    [InlineData("@cert-authority * {0}\u0001")]
    [InlineData("@cert-authority *\u0000 {0}")]
    [InlineData("@cert-authority \u001B[31m* {0}")]
    [InlineData("@cert-authority * {0} com\u0007ment")]
    public void Line_WithControlCharacters_IsRefused(string form) =>
        Assert.Equal(
            L.T("The line holds characters that do not belong in it."),
            MessageOf(string.Format(System.Globalization.CultureInfo.InvariantCulture, form, TestSshKey.Ed25519().Line)));

    [Fact]
    public void MoreThanOneLine_IsRefused()
    {
        string line = $"@cert-authority * {TestSshKey.Ed25519().Line}";

        Assert.Equal(L.T("Paste one line. Each authority is added on its own."), MessageOf(line + "\n" + line));
        Assert.Equal(L.T("Paste one line. Each authority is added on its own."), MessageOf(line + "\r\n" + line + "\r\n"));
    }

    [Fact]
    public void LineThatIsFarTooLong_IsRefused() =>
        Assert.Equal(
            L.T("This line is too long to be a certificate authority."),
            MessageOf($"@cert-authority {string.Join(',', Enumerable.Repeat("host.example.com", 2000))} {TestSshKey.Ed25519().Line}"));

    /// <summary>A certificate is not an authority. It is refused under its own type's name and under a plain key's.</summary>
    [Fact]
    public void Certificate_WhereAPlainKeyBelongs_IsRefused()
    {
        var certificate = new TestCertificate(TestSshKey.Ed25519(), TestSshKey.Ed25519());
        string base64 = Convert.ToBase64String(certificate.Build());

        Assert.Equal(IsCertificate, MessageOf($"@cert-authority * {certificate.Name} {base64}"));
        Assert.Equal(WrongType, MessageOf($"@cert-authority * ssh-ed25519 {base64}"));
        Assert.Equal(IsCertificate, MessageOf($"@cert-authority * ssh-ed25519-cert-v01@openssh.com {OpenSshVectors.CertificateByEd25519}"));
        Assert.Equal(WrongType, MessageOf($"@cert-authority * ssh-ed25519 {OpenSshVectors.CertificateByEd25519}"));
        Assert.Equal(IsCertificate, MessageOf($"@cert-authority * rsa-sha2-512-cert-v01@openssh.com {base64}"));
    }

    [Theory]
    [InlineData("ssh-dss")]
    [InlineData("sk-ssh-ed25519@openssh.com")]
    [InlineData("sk-ecdsa-sha2-nistp256@openssh.com")]
    [InlineData("ssh-ed448")]
    [InlineData("rsa-sha2-512")]
    [InlineData("ecdsa-sha2-nistp224")]
    [InlineData("SSH-ED25519")]
    [InlineData("made-up")]
    public void KeyType_ElioCannotVerify_IsRefusedByName(string type) =>
        Assert.Equal(
            L.T("Elio cannot verify certificates signed with a key of type {0}.", type),
            MessageOf($"@cert-authority * {type} {Convert.ToBase64String(new WireWriter().Text(type).Bytes(new byte[32]).ToArray())}"));

    [Fact]
    public void KeyType_ThatIsNotAName_IsShownShortAndClean()
    {
        string message = MessageOf($"@cert-authority * {new string('x', 300)}\u200B\u202E AAAA");

        Assert.Equal(L.T("Elio cannot verify certificates signed with a key of type {0}.", new string('x', 40)), message);
    }

    [Theory]
    [InlineData("AAAA!!!")]
    [InlineData("not base64 at all")]
    [InlineData("AAAAC3NzaC1lZDI1NTE5AAAAI")]
    [InlineData("=")]
    [InlineData("AAAA====")]
    public void Key_ThatIsNotBase64_IsRefused(string base64) =>
        Assert.Equal(Damaged, MessageOf($"@cert-authority * ssh-ed25519 {base64}"));

    [Fact]
    public void Key_OfAnotherTypeThanTheLineSays_IsRefused()
    {
        TestSshKey ed25519 = TestSshKey.Ed25519();
        TestSshKey rsa = TestSshKey.AnyRsa;
        TestSshKey p256 = TestSshKey.Ecdsa(256);

        Assert.Equal(WrongType, MessageOf(LineFor("ssh-rsa", ed25519.Blob)));
        Assert.Equal(WrongType, MessageOf(LineFor("ssh-ed25519", rsa.Blob)));
        Assert.Equal(WrongType, MessageOf(LineFor("ecdsa-sha2-nistp384", p256.Blob)));
        Assert.Equal(WrongType, MessageOf(LineFor("ssh-ed25519", new WireWriter().Text("ssh-ed25519 ").Bytes(new byte[32]).ToArray())));
    }

    [Fact]
    public void Ed25519Key_ThatIsNotExactlyAKey_IsRefused()
    {
        byte[] good = TestSshKey.Ed25519().Blob;

        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", new WireWriter().Text("ssh-ed25519").Bytes(new byte[31]).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", new WireWriter().Text("ssh-ed25519").Bytes(new byte[33]).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", new WireWriter().Text("ssh-ed25519").Bytes([]).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", new WireWriter().Text("ssh-ed25519").ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", [.. good, 0])));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", [.. good, .. good])));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", good[..^1])));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", good[..3])));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", [0])));
    }

    /// <summary>
    /// A length that reaches past the end of what was pasted must be seen for what it is, also when it is as large as
    /// a length can be, or would be below zero read with a sign.
    /// </summary>
    [Theory]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(0x80000000u)]
    [InlineData(0x7FFFFFFFu)]
    [InlineData(33u)]
    public void LengthOfTheKey_ThatReachesPastTheEnd_IsRefused(uint length) =>
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", new WireWriter().Text("ssh-ed25519").UInt32(length).Raw(new byte[32]).ToArray())));

    // After the length of the type's name there are 47 bytes: the eleven of the name, and the key with its length.
    [Theory]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(0x80000000u)]
    [InlineData(0x7FFFFFFFu)]
    [InlineData(48u)]
    public void LengthOfTheTypesName_ThatReachesPastTheEnd_IsRefused(uint length) =>
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-ed25519", new WireWriter().UInt32(length).Raw("ssh-ed25519"u8).Bytes(new byte[32]).ToArray())));

    // A number of this many bits with its lowest bit set, which is all the reading asks of a modulus.
    private static byte[] OddNumber(int bits)
    {
        byte[] number = RandomNumberGenerator.GetBytes((bits + 7) / 8);
        int top = (bits - 1) % 8;
        number[0] = (byte)((number[0] & ((1 << (top + 1)) - 1)) | (1 << top));
        number[^1] |= 1;
        return number;
    }

    private static byte[] RsaBlob(ReadOnlySpan<byte> exponent, ReadOnlySpan<byte> modulus) =>
        new WireWriter().Text("ssh-rsa").Number(exponent).Number(modulus).ToArray();

    [Theory]
    [InlineData(1024)]
    [InlineData(1025)]
    [InlineData(2048)]
    [InlineData(3072)]
    [InlineData(4096)]
    [InlineData(16384)]
    public void RsaKey_FromTheSmallestToTheLargestOpenSshTakes_IsRead(int bits)
    {
        byte[] modulus = OddNumber(bits);

        HostAuthority authority = Parse(LineFor("ssh-rsa", RsaBlob([1, 0, 1], modulus)));

        Assert.Equal(modulus, authority.KeyParts[1].ToArray());
    }

    [Theory]
    [InlineData(512)]
    [InlineData(768)]
    [InlineData(1023)]
    public void RsaKey_ShorterThanOpenSshTakes_IsRefused(int bits) =>
        Assert.Equal(
            L.T("This RSA key is too short for an authority. It needs 1024 bits at least."),
            MessageOf(LineFor("ssh-rsa", RsaBlob([1, 0, 1], OddNumber(bits)))));

    [Fact]
    public void RsaKey_ThatIsNotAKey_IsRefused()
    {
        byte[] modulus = OddNumber(2048);
        byte[] even = [.. modulus[..^1], (byte)(modulus[^1] & 0xFE)];
        byte[] good = RsaBlob([1, 0, 1], modulus);

        // An exponent of 1 makes every signature a valid one, and an even one, or an even modulus, is no RSA key.
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", RsaBlob([1], modulus))));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", RsaBlob([1, 0, 0], modulus))));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", RsaBlob([2], modulus))));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", RsaBlob([1, 0, 1], even))));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", RsaBlob([1, 0, 1], OddNumber(16385)))));

        // Numbers that are missing, zero, below zero, or written with more in front of them than they need.
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", new WireWriter().Text("ssh-rsa").Bytes([]).Number(modulus).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", new WireWriter().Text("ssh-rsa").Bytes([0]).Number(modulus).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", new WireWriter().Text("ssh-rsa").Bytes([1, 0, 1]).Bytes([]).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", new WireWriter().Text("ssh-rsa").Bytes([1, 0, 1]).Bytes(modulus).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", new WireWriter().Text("ssh-rsa").Bytes([0x81]).Number(modulus).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", new WireWriter().Text("ssh-rsa").Bytes([0, 1, 0, 1]).Number(modulus).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", new WireWriter().Text("ssh-rsa").Bytes([1, 0, 1]).Bytes([0, 0, .. modulus]).ToArray())));

        // Not everything there, or more than a key.
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", new WireWriter().Text("ssh-rsa").Number([1, 0, 1]).ToArray())));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", [.. good, 0])));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", good[..^1])));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", new WireWriter().Raw(good).Number([1, 0, 1]).ToArray())));

        Assert.NotNull(Parse(LineFor("ssh-rsa", good)));
    }

    [Fact]
    public void RsaExponent_ThatDoesNotFit64Bits_IsRefused()
    {
        byte[] modulus = OddNumber(2048);

        Assert.NotNull(Parse(LineFor("ssh-rsa", RsaBlob([3], modulus))));
        Assert.NotNull(Parse(LineFor("ssh-rsa", RsaBlob([0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], modulus))));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", RsaBlob([1, 0, 0, 0, 0, 0, 0, 0, 1], modulus))));
        Assert.Equal(Damaged, MessageOf(LineFor("ssh-rsa", RsaBlob(modulus, modulus))));
    }

    private static byte[] EcdsaBlob(string type, string curve, ReadOnlySpan<byte> point) =>
        new WireWriter().Text(type).Text(curve).Bytes(point).ToArray();

    [Fact]
    public void EcdsaKey_ThatIsNotAKeyOnItsCurve_IsRefused()
    {
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        ECPoint q = p256.ExportParameters(false).Q;
        ECPoint other = p384.ExportParameters(false).Q;
        byte[] point = [4, .. q.X!, .. q.Y!];
        byte[] onP384 = [4, .. other.X!, .. other.Y!];
        byte[] good = EcdsaBlob("ecdsa-sha2-nistp256", "nistp256", point);

        // The curve is named in the type, named again inside the key, and shown by the length of the point. All three must agree.
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "nistp384", point))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "nistp256", onP384))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "nistp384", onP384))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp384", EcdsaBlob("ecdsa-sha2-nistp384", "nistp384", point))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "NISTP256", point))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "", point))));

        // A point in its short form, with only x, is one OpenSSH neither writes nor reads.
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "nistp256", [2, .. q.X!]))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "nistp256", [3, .. q.X!, .. q.Y!]))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "nistp256", [0]))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "nistp256", []))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "nistp256", point[..^1]))));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", EcdsaBlob("ecdsa-sha2-nistp256", "nistp256", [.. point, 0]))));

        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", [.. good, 0])));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", good[..^1])));
        Assert.Equal(Damaged, MessageOf(LineFor("ecdsa-sha2-nistp256", new WireWriter().Text("ecdsa-sha2-nistp256").Text("nistp256").ToArray())));

        Assert.NotNull(Parse(LineFor("ecdsa-sha2-nistp256", good)));
    }

    /// <summary>
    /// Keys the platform makes are points of their curves. That they are read shows as well that the numbers of the
    /// three curves are written down right: with one digit of them wrong, no key made here would be taken.
    /// </summary>
    [Theory]
    [InlineData(256, 32)]
    [InlineData(384, 48)]
    [InlineData(521, 66)]
    public void EcdsaKey_IsAPointOfItsCurve_OrItIsRefused(int bits, int size)
    {
        string type = $"ecdsa-sha2-nistp{bits}";
        for (int i = 0; i < 20; i++)
        {
            byte[] blob = TestSshKey.Ecdsa(bits).Blob;
            byte[] x = blob[^(2 * size)..^size];
            byte[] y = blob[^size..];
            byte[] besideTheCurve = [.. y[..^1], (byte)(y[^1] ^ 1)];

            Assert.Equal(x, Parse(LineFor(type, blob)).KeyParts[0].ToArray());
            Assert.Equal(Damaged, MessageOf(LineFor(type, EcdsaBlob(type, $"nistp{bits}", [4, .. x, .. besideTheCurve]))));
            Assert.Equal(Damaged, MessageOf(LineFor(type, EcdsaBlob(type, $"nistp{bits}", [4, .. y, .. x]))));
        }

        Assert.Equal(Damaged, MessageOf(LineFor(type, EcdsaBlob(type, $"nistp{bits}", [4, .. new byte[2 * size]]))));
        Assert.Equal(Damaged, MessageOf(LineFor(type, EcdsaBlob(type, $"nistp{bits}", [4, .. Enumerable.Repeat((byte)0xFF, 2 * size)]))));
    }

    /// <summary>
    /// On the largest curve a number has seven bits to spare in its 66 bytes, so a number with the prime added to it
    /// still fits and stands for the same point. A key must have one way of being written, so that is refused.
    /// </summary>
    [Fact]
    public void EcdsaPoint_WrittenWithANumberAboveThePrime_IsRefused()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        ECPoint q = key.ExportParameters(false).Q;
        BigInteger prime = BigInteger.Pow(2, 521) - 1;
        byte[] Above(byte[] number) => (new BigInteger(number, isUnsigned: true, isBigEndian: true) + prime).ToByteArray(isUnsigned: true, isBigEndian: true);
        static string Line(byte[] x, byte[] y) => LineFor("ecdsa-sha2-nistp521", EcdsaBlob("ecdsa-sha2-nistp521", "nistp521", [4, .. x, .. y]));

        Assert.Equal(66, Above(q.X!).Length);
        Assert.NotNull(Parse(Line(q.X!, q.Y!)));
        Assert.Equal(Damaged, MessageOf(Line(Above(q.X!), q.Y!)));
        Assert.Equal(Damaged, MessageOf(Line(q.X!, Above(q.Y!))));
    }

    [Fact]
    public void SameKeyForTheSamePatterns_IsTheSameAuthority_AndNothingElseIs()
    {
        TestSshKey key = TestSshKey.Ed25519();
        HostAuthority authority = Parse($"@cert-authority *.example.com {key.Line} first");

        Assert.True(authority.IsSameAs(Parse($"@cert-authority *.example.com {key.Line} second, added later")));
        Assert.False(authority.IsSameAs(Parse($"@cert-authority *.example.org {key.Line}")));
        Assert.False(authority.IsSameAs(Parse($"@cert-authority *.EXAMPLE.com {key.Line}")));
        Assert.False(authority.IsSameAs(Parse($"@cert-authority *.example.com {TestSshKey.Ed25519().Line}")));
    }
}
