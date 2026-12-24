using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Signer = Org.BouncyCastle.Math.EC.Rfc8032.Ed25519;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace Elio.Tests;

/// <summary>Writes the pieces SSH keys, signatures and certificates are made of (RFC 4251, section 5).</summary>
internal sealed class WireWriter
{
    private readonly MemoryStream _buffer = new();

    public WireWriter Raw(ReadOnlySpan<byte> bytes)
    {
        _buffer.Write(bytes);
        return this;
    }

    public WireWriter UInt32(uint value)
    {
        Span<byte> encoded = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(encoded, value);
        return Raw(encoded);
    }

    public WireWriter UInt64(ulong value)
    {
        Span<byte> encoded = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(encoded, value);
        return Raw(encoded);
    }

    /// <summary>A "string": its length, then its bytes.</summary>
    public WireWriter Bytes(ReadOnlySpan<byte> bytes) => UInt32((uint)bytes.Length).Raw(bytes);

    public WireWriter Text(string text) => Bytes(Encoding.UTF8.GetBytes(text));

    /// <summary>An "mpint", from a positive number written big end first: no leading zeros, but one where the top bit would otherwise read as a minus sign.</summary>
    public WireWriter Number(ReadOnlySpan<byte> bigEndian)
    {
        bigEndian = bigEndian.TrimStart((byte)0);
        if (bigEndian.Length > 0 && (bigEndian[0] & 0x80) != 0) return UInt32((uint)bigEndian.Length + 1).Raw([0]).Raw(bigEndian);
        return Bytes(bigEndian);
    }

    public byte[] ToArray() => _buffer.ToArray();
}

/// <summary>
/// A key pair made for a test. It signs the way an SSH key of its type does, so it can stand for a certificate
/// authority, and for a server that proves it holds the key a certificate is about.
/// </summary>
internal abstract class TestSshKey
{
    // Making an RSA key takes a moment, and what the tests ask of one never depends on which key it is.
    private static readonly Lazy<TestSshKey> SharedRsa = new(() => Rsa());

    /// <summary>The key's type as SSH names it, such as "ssh-ed25519".</summary>
    public abstract string Type { get; }

    /// <summary>The key's own fields without the type in front, which is how a certificate holds the key it is about.</summary>
    public abstract byte[] Fields { get; }

    /// <summary>The public key as it goes over the wire and into a known_hosts line.</summary>
    public byte[] Blob => new WireWriter().Text(Type).Raw(Fields).ToArray();

    /// <summary>The key as a line of a .pub file, without a comment.</summary>
    public string Line => $"{Type} {Convert.ToBase64String(Blob)}";

    /// <summary>The fingerprint as OpenSSH prints it.</summary>
    public string Fingerprint => "SHA256:" + Convert.ToBase64String(SHA256.HashData(Blob)).TrimEnd('=');

    /// <summary>
    /// Signs as SSH writes a signature: the algorithm's name, then the signature in that algorithm's own form.
    /// </summary>
    /// <param name="algorithm">Which of its ways of signing an RSA key uses. Null for the usual one of the key's type.</param>
    public abstract byte[] Sign(byte[] data, string? algorithm = null);

    public static TestSshKey Ed25519() => new Ed25519Pair(RandomNumberGenerator.GetBytes(Signer.SecretKeySize));

    /// <summary>The Ed25519 key that comes from this seed, for a test that needs a key with a certain look.</summary>
    public static TestSshKey Ed25519(byte[] seed) => new Ed25519Pair(seed);

    /// <param name="bits">256, 384 or 521.</param>
    public static TestSshKey Ecdsa(int bits) => new EcdsaPair(bits);

    public static TestSshKey Rsa(int bits = 2048) => new RsaPair(bits);

    /// <summary>
    /// A key as one on a FIDO security key signs. OpenSSH takes such a key as an authority, and the SSH library has no
    /// way to verify what it signs.
    /// </summary>
    public static TestSshKey OnASecurityKey() => new SecurityKeyPair(RandomNumberGenerator.GetBytes(Signer.SecretKeySize));

    /// <summary>A key of which only the public half is known, from a line of a .pub file. It can be certified and signs nothing.</summary>
    public static TestSshKey PublicOnly(string line) => new PublicHalf(line);

    /// <summary>One RSA key for every test that only needs some RSA key.</summary>
    public static TestSshKey AnyRsa => SharedRsa.Value;

    /// <summary>A key of the type with this name, as the tests that run once for each type ask for it.</summary>
    public static TestSshKey OfType(string type) => type switch
    {
        "ssh-ed25519" => Ed25519(),
        "ssh-rsa" => AnyRsa,
        "ecdsa-sha2-nistp256" => Ecdsa(256),
        "ecdsa-sha2-nistp384" => Ecdsa(384),
        "ecdsa-sha2-nistp521" => Ecdsa(521),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Not a key type the tests make."),
    };

    private static byte[] Encoded(string algorithm, ReadOnlySpan<byte> signature) => new WireWriter().Text(algorithm).Bytes(signature).ToArray();

    private sealed class Ed25519Pair : TestSshKey
    {
        private readonly byte[] _secret;
        private readonly byte[] _public = new byte[Signer.PublicKeySize];

        public Ed25519Pair(byte[] seed)
        {
            _secret = seed;
            Signer.GeneratePublicKey(_secret, 0, _public, 0);
        }

        public override string Type => "ssh-ed25519";

        public override byte[] Fields => new WireWriter().Bytes(_public).ToArray();

        public override byte[] Sign(byte[] data, string? algorithm = null)
        {
            byte[] signature = new byte[Signer.SignatureSize];
            Signer.Sign(_secret, 0, data, 0, data.Length, signature, 0);
            return Encoded(algorithm ?? Type, signature);
        }
    }

    private sealed class SecurityKeyPair : TestSshKey
    {
        private const string Application = "ssh:";
        private const byte Touched = 1;
        private const uint Counter = 7;

        private readonly byte[] _secret;
        private readonly byte[] _public = new byte[Signer.PublicKeySize];

        public SecurityKeyPair(byte[] seed)
        {
            _secret = seed;
            Signer.GeneratePublicKey(_secret, 0, _public, 0);
        }

        public override string Type => "sk-ssh-ed25519@openssh.com";

        public override byte[] Fields => new WireWriter().Bytes(_public).Text(Application).ToArray();

        // The device never sees the data. It signs the hash of what it is for, whether it was touched, a counter, and
        // the hash of the data, and the two in the middle travel behind the signature (OpenSSH's PROTOCOL.u2f).
        public override byte[] Sign(byte[] data, string? algorithm = null)
        {
            byte[] shown = new WireWriter().Raw(SHA256.HashData(Encoding.UTF8.GetBytes(Application))).Raw([Touched]).UInt32(Counter).Raw(SHA256.HashData(data)).ToArray();
            byte[] signature = new byte[Signer.SignatureSize];
            Signer.Sign(_secret, 0, shown, 0, shown.Length, signature, 0);
            return new WireWriter().Raw(Encoded(algorithm ?? Type, signature)).Raw([Touched]).UInt32(Counter).ToArray();
        }
    }

    private sealed class PublicHalf : TestSshKey
    {
        public PublicHalf(string line)
        {
            string[] parts = line.Split(' ');
            Type = parts[0];
            Fields = Convert.FromBase64String(parts[1])[(sizeof(uint) + Type.Length)..];
        }

        public override string Type { get; }

        public override byte[] Fields { get; }

        public override byte[] Sign(byte[] data, string? algorithm = null) => throw new InvalidOperationException("Only the public half of this key is here.");
    }

    private sealed class EcdsaPair : TestSshKey
    {
        private readonly ECDsa _key;
        private readonly int _bits;

        public EcdsaPair(int bits)
        {
            _bits = bits;
            _key = ECDsa.Create(bits switch
            {
                256 => ECCurve.NamedCurves.nistP256,
                384 => ECCurve.NamedCurves.nistP384,
                521 => ECCurve.NamedCurves.nistP521,
                _ => throw new ArgumentOutOfRangeException(nameof(bits), bits, "SSH has ECDSA keys on three curves."),
            });
        }

        private HashAlgorithmName Hash => _bits switch
        {
            256 => HashAlgorithmName.SHA256,
            384 => HashAlgorithmName.SHA384,
            _ => HashAlgorithmName.SHA512,
        };

        public override string Type => $"ecdsa-sha2-nistp{_bits}";

        public override byte[] Fields
        {
            get
            {
                ECParameters parameters = _key.ExportParameters(includePrivateParameters: false);
                byte[] point = [4, .. parameters.Q.X!, .. parameters.Q.Y!];
                return new WireWriter().Text($"nistp{_bits}").Bytes(point).ToArray();
            }
        }

        public override byte[] Sign(byte[] data, string? algorithm = null)
        {
            // The platform gives r and s side by side, each as long as the curve's numbers. SSH wants them as two numbers.
            byte[] both = _key.SignData(data, Hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            int half = both.Length / 2;
            byte[] numbers = new WireWriter().Number(both.AsSpan(0, half)).Number(both.AsSpan(half)).ToArray();
            return Encoded(algorithm ?? Type, numbers);
        }
    }

    private sealed class RsaPair(int bits) : TestSshKey
    {
        private readonly RSA _key = RSA.Create(bits);

        public override string Type => "ssh-rsa";

        public override byte[] Fields
        {
            get
            {
                RSAParameters parameters = _key.ExportParameters(includePrivateParameters: false);
                return new WireWriter().Number(parameters.Exponent).Number(parameters.Modulus).ToArray();
            }
        }

        public override byte[] Sign(byte[] data, string? algorithm = null)
        {
            algorithm ??= "rsa-sha2-512";
            HashAlgorithmName hash = algorithm switch
            {
                "rsa-sha2-256" => HashAlgorithmName.SHA256,
                "rsa-sha2-512" => HashAlgorithmName.SHA512,
                "ssh-rsa" => HashAlgorithmName.SHA1,
                _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Not a way an RSA key signs in SSH."),
            };
            return Encoded(algorithm, _key.SignData(data, hash, RSASignaturePadding.Pkcs1));
        }
    }
}

/// <summary>
/// A certificate as PROTOCOL.certkeys of OpenSSH describes it, made in the test so that every field can be set to
/// what a case needs, also to what no honest authority would sign.
/// </summary>
/// <param name="Authority">The key that signs the certificate.</param>
/// <param name="Subject">The key the certificate is about: a server's host key.</param>
internal sealed record TestCertificate(TestSshKey Authority, TestSshKey Subject)
{
    public const uint UserType = 1;
    public const uint HostType = 2;

    /// <summary>The value of "valid before" that stands for no end at all.</summary>
    public const ulong Forever = ulong.MaxValue;

    public uint Type { get; init; } = HostType;

    public IReadOnlyList<string> Principals { get; init; } = ["server.example.com"];

    /// <summary>Seconds since 1970 from which the certificate holds.</summary>
    public ulong ValidAfter { get; init; }

    /// <summary>Seconds since 1970 at which it stops holding.</summary>
    public ulong ValidBefore { get; init; } = Forever;

    public IReadOnlyList<(string Name, string Data)> CriticalOptions { get; init; } = [];

    public IReadOnlyList<(string Name, string Data)> Extensions { get; init; } = [];

    public ulong Serial { get; init; }

    public string KeyId { get; init; } = "made by a test";

    /// <summary>The algorithm the authority signs with, where its key can sign in more than one way. Null for the usual one.</summary>
    public string? SignatureAlgorithm { get; init; }

    /// <summary>What the certificate names as the key that signed it, where that is not to be the authority's own key.</summary>
    public byte[]? NamedSigner { get; init; }

    /// <summary>Changes the finished signature field, for a certificate that nobody really signed.</summary>
    public Func<byte[], byte[]>? ChangeSignature { get; init; }

    /// <summary>The name of the certificate's type, which is also the name of the host key algorithm it is shown under.</summary>
    public string Name => Subject.Type + "-cert-v01@openssh.com";

    /// <summary>The certificate as a server sends it.</summary>
    public byte[] Build()
    {
        var principals = new WireWriter();
        foreach (string principal in Principals) principals.Text(principal);

        var signed = new WireWriter()
            .Text(Name)
            .Bytes(RandomNumberGenerator.GetBytes(32))
            .Raw(Subject.Fields)
            .UInt64(Serial)
            .UInt32(Type)
            .Text(KeyId)
            .Bytes(principals.ToArray())
            .UInt64(ValidAfter)
            .UInt64(ValidBefore)
            .Bytes(Options(CriticalOptions))
            .Bytes(Options(Extensions))
            .Bytes([])
            .Bytes(NamedSigner ?? Authority.Blob)
            .ToArray();

        byte[] signature = Authority.Sign(signed, SignatureAlgorithm);
        if (ChangeSignature is not null) signature = ChangeSignature(signature);
        return new WireWriter().Raw(signed).Bytes(signature).ToArray();
    }

    /// <summary>The certificate as the SSH library reads it.</summary>
    public Certificate Read() => new(Build());

    // An option's data is itself a string inside the string, and empty for an option that is only a flag.
    private static byte[] Options(IReadOnlyList<(string Name, string Data)> options)
    {
        var writer = new WireWriter();
        foreach ((string name, string data) in options)
        {
            writer.Text(name);
            writer.Bytes(data.Length == 0 ? [] : new WireWriter().Text(data).ToArray());
        }

        return writer.ToArray();
    }
}

/// <summary>
/// What the SSH library hands Elio when a server shows a host key: the same object, made by the same table of host
/// key algorithms the library goes by during a key exchange, so a test sees the bytes and names a connection sees.
/// </summary>
internal static class ShownHostKey
{
    private const string CertificateSuffix = "-cert-v01@openssh.com";

    /// <param name="algorithm">The host key algorithm the key is shown under, such as "ssh-ed25519-cert-v01@openssh.com".</param>
    /// <param name="blob">The key or the certificate as the server sends it.</param>
    public static HostKeyEventArgs Of(string algorithm, byte[] blob) =>
        new(new ConnectionInfo("server.example.com", "someone", new NoneAuthenticationMethod("someone")).HostKeyAlgorithms[algorithm](blob));

    /// <summary>A key shown without a certificate.</summary>
    public static HostKeyEventArgs Of(TestSshKey key) => Of(AlgorithmFor(key.Type), key.Blob);

    /// <summary>A key shown inside a certificate.</summary>
    public static HostKeyEventArgs Of(TestCertificate certificate) => Of(AlgorithmFor(certificate.Subject.Type) + CertificateSuffix, certificate.Build());

    // An RSA key is one type of key that signs under several names, and the one servers and clients agree on today is this.
    private static string AlgorithmFor(string keyType) => keyType == "ssh-rsa" ? "rsa-sha2-512" : keyType;
}
