using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Elio.Core;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Renci.SshNet.Security;

namespace Elio.Connections;

/// <summary>What a host certificate came to when it was checked.</summary>
public enum HostCertificateOutcome
{
    /// <summary>Every rule holds: the certificate makes the server trusted.</summary>
    Trusted,

    /// <summary>It is a certificate for a user, which says nothing about a server.</summary>
    NotAHostCertificate,

    /// <summary>The user trusts no authority at all, so there is nothing to hold a certificate against.</summary>
    NoAuthorities,

    /// <summary>The key it names as its signer is not, byte for byte, the key of an authority the user trusts.</summary>
    UnknownAuthority,

    /// <summary>Its signer is an authority the user trusts, but for other servers and not for this host and port.</summary>
    AuthorityNotForServer,

    /// <summary>It is signed with RSA and SHA-1 (ssh-rsa), which OpenSSH no longer takes from an authority.</summary>
    SignedWithSha1,

    /// <summary>Its signature is not one the authority's key made over this certificate, or cannot be read as one.</summary>
    SignatureInvalid,

    /// <summary>Its validity period has not begun.</summary>
    NotYetValid,

    /// <summary>Its validity period is over.</summary>
    Expired,

    /// <summary>It names no server at all.</summary>
    NoPrincipals,

    /// <summary>It names servers, and this one is not among them.</summary>
    OtherPrincipals,

    /// <summary>It has critical options, and there is none a host certificate may have.</summary>
    CriticalOptions,
}

/// <summary>The outcome of checking a host certificate.</summary>
/// <param name="Authority">
/// The authority the certificate was held against: the one that makes the server trusted, or the one whose key signed
/// it where that did not lead to trust. Null where the signer is no authority of the user's.
/// </param>
public sealed record HostCertificateVerdict(HostCertificateOutcome Outcome, HostAuthority? Authority = null)
{
    public bool Trusted => Outcome == HostCertificateOutcome.Trusted;
}

/// <summary>
/// Says whether the certificate a server shows makes that server trusted, given the authorities the user trusts. It
/// follows what OpenSSH does in check_host_cert and sshkey_cert_check_host.
/// </summary>
/// <remarks>
/// <para>
/// A certificate is sent by the server, and anyone who can reach the user's connection can send one. Nothing in it
/// counts for anything until its signature has been verified with a key the user put on the list of authorities:
/// from then on it is the authority speaking, and only then are its dates and names looked at. What an attacker
/// without an authority's private key can reach is therefore limited to this: showing a certificate that is refused.
/// And a certificate that is refused never makes anything worse, because the server is then asked about by its plain
/// key exactly as if it had shown none.
/// </para>
/// <para>
/// One thing is not checked here and cannot be: that the server holds the private key the certificate is about. The
/// SSH library verifies that in the key exchange, before it shows the key to anyone, as it does for a server without
/// a certificate.
/// </para>
/// </remarks>
public static class HostCertificateCheck
{
    /// <summary>The "valid before" of a certificate that never expires: all 64 bits set.</summary>
    private const ulong Forever = ulong.MaxValue;

    // The last moment a date can be shown for, a day short of the end so that turning it into local time cannot overflow.
    private static readonly ulong LastShownSecond = (ulong)DateTimeOffset.MaxValue.AddDays(-1).ToUnixTimeSeconds();

    private const int MaxShownLength = 120;

    /// <summary>Checks a certificate. All of the rules have to hold for the server to be trusted.</summary>
    /// <param name="host">
    /// The name the user asked to be connected to. It is never a name the server gave: the server could give any.
    /// </param>
    /// <param name="port">The port the user asked for.</param>
    /// <param name="certificate">What the server showed.</param>
    /// <param name="authorities">The authorities the user trusts.</param>
    /// <param name="now">The time the validity period is held against.</param>
    public static HostCertificateVerdict Evaluate(string host, int port, Certificate certificate, IReadOnlyList<HostAuthority> authorities, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(authorities);

        // A certificate for a user is signed by an authority too, often by the same one. It was made to say who may
        // log in, and whoever holds one must not be able to stand in for a server with it.
        if (certificate.Type != Certificate.CertificateType.Host) return new HostCertificateVerdict(HostCertificateOutcome.NotAHostCertificate);
        if (authorities.Count == 0) return new HostCertificateVerdict(HostCertificateOutcome.NoAuthorities);

        // The signer has to be the whole key of an authority, byte for byte. A HostAuthority is always a plain key
        // in the one form it can be written in, so this also turns away a certificate signed with another
        // certificate, and a key that only looks like an authority's.
        ReadOnlySpan<byte> signer = certificate.CertificateAuthorityKey;
        HostAuthority? known = null;
        HostAuthority? authority = null;
        foreach (HostAuthority candidate in authorities)
        {
            if (!candidate.Key.SequenceEqual(signer)) continue;

            known ??= candidate;
            if (!candidate.Covers(host, port)) continue;

            authority = candidate;
            break;
        }

        if (known is null) return new HostCertificateVerdict(HostCertificateOutcome.UnknownAuthority);
        if (authority is null) return new HostCertificateVerdict(HostCertificateOutcome.AuthorityNotForServer, known);

        // This is the check that counts. The library looks at the signature too, but it picks the way to verify by the
        // name the certificate itself gives, and lets one pass that it has no way to verify. Here it is verified with
        // the authority's key and only with an algorithm that key can make, and an update of the library cannot
        // change, unseen, what a server is trusted on.
        //
        // The signature field holds the name of the algorithm and then the signature, and nothing after them.
        ReadOnlySpan<byte> field = certificate.Signature;
        if (!SshWire.TryReadString(ref field, out ReadOnlySpan<byte> algorithm) || !SshWire.TryReadString(ref field, out ReadOnlySpan<byte> signature) || !field.IsEmpty)
            return new HostCertificateVerdict(HostCertificateOutcome.SignatureInvalid, authority);

        if (authority.KeyType == HostAuthority.Rsa && algorithm.SequenceEqual("ssh-rsa"u8)) return new HostCertificateVerdict(HostCertificateOutcome.SignedWithSha1, authority);
        if (!IsSignedBy(authority, algorithm, CertificateSignedData.Of(certificate), signature)) return new HostCertificateVerdict(HostCertificateOutcome.SignatureInvalid, authority);

        // The times are seconds since 1970 as numbers of 64 bits without a sign, and they are compared as such:
        // nothing is added or subtracted, so nothing can wrap around. A clock set before 1970 is before every
        // certificate. The end itself is already outside, as in OpenSSH.
        long second = now.ToUnixTimeSeconds();
        if (second < 0 || (ulong)second < certificate.ValidAfterUnixSeconds) return new HostCertificateVerdict(HostCertificateOutcome.NotYetValid, authority);
        if (certificate.ValidBeforeUnixSeconds != Forever && (ulong)second >= certificate.ValidBeforeUnixSeconds) return new HostCertificateVerdict(HostCertificateOutcome.Expired, authority);

        // A certificate that names no server would stand for every server its authority is trusted for. OpenSSH
        // took it that way for a long time and has refused it since 10.3, and so does Elio.
        if (certificate.ValidPrincipals.Count == 0) return new HostCertificateVerdict(HostCertificateOutcome.NoPrincipals, authority);

        // The name is the user's, lowered as OpenSSH lowers it. A principal may be a pattern, and is compared as it
        // stands: one with a capital letter in it fits no name, which is also how OpenSSH has it.
        string name = HostPatterns.LowerAscii(host);
        bool named = false;
        foreach (string principal in certificate.ValidPrincipals)
        {
            if (!HostPatterns.Matches(principal, name)) continue;

            named = true;
            break;
        }

        if (!named) return new HostCertificateVerdict(HostCertificateOutcome.OtherPrincipals, authority);

        // A critical option is one that must be refused when it is not understood, and for a host there is none to understand.
        if (certificate.CriticalOptions.Count != 0) return new HostCertificateVerdict(HostCertificateOutcome.CriticalOptions, authority);

        return new HostCertificateVerdict(HostCertificateOutcome.Trusted, authority);
    }

    /// <summary>
    /// Whether a signature is one the authority's key made over these bytes, with an algorithm that is that key's own
    /// and is still accepted: Ed25519 for an Ed25519 key, ECDSA on the key's curve for an ECDSA key, and RSA with
    /// SHA-256 or SHA-512 for an RSA key. Anything that cannot be read as such a signature is not one.
    /// </summary>
    private static bool IsSignedBy(HostAuthority authority, ReadOnlySpan<byte> algorithm, byte[] signed, ReadOnlySpan<byte> signature)
    {
        IReadOnlyList<ReadOnlyMemory<byte>> key = authority.KeyParts;
        try
        {
            switch (authority.KeyType)
            {
                case HostAuthority.Ed25519:
                    return algorithm.SequenceEqual("ssh-ed25519"u8)
                        && signature.Length == Ed25519.SignatureSize
                        && Ed25519.Verify(signature.ToArray(), 0, key[0].ToArray(), 0, signed, 0, signed.Length);

                case HostAuthority.Rsa:
                    if (algorithm.SequenceEqual("rsa-sha2-256"u8)) return IsRsaSignature(key[0], key[1], HashAlgorithmName.SHA256, signed, signature);
                    if (algorithm.SequenceEqual("rsa-sha2-512"u8)) return IsRsaSignature(key[0], key[1], HashAlgorithmName.SHA512, signed, signature);
                    return false;

                case HostAuthority.EcdsaP256:
                    return algorithm.SequenceEqual("ecdsa-sha2-nistp256"u8) && IsEcdsaSignature(ECCurve.NamedCurves.nistP256, key[0], key[1], HashAlgorithmName.SHA256, signed, signature);

                case HostAuthority.EcdsaP384:
                    return algorithm.SequenceEqual("ecdsa-sha2-nistp384"u8) && IsEcdsaSignature(ECCurve.NamedCurves.nistP384, key[0], key[1], HashAlgorithmName.SHA384, signed, signature);

                case HostAuthority.EcdsaP521:
                    return algorithm.SequenceEqual("ecdsa-sha2-nistp521"u8) && IsEcdsaSignature(ECCurve.NamedCurves.nistP521, key[0], key[1], HashAlgorithmName.SHA512, signed, signature);

                default:
                    return false;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or InvalidOperationException or PlatformNotSupportedException)
        {
            // The platform could not take the key or the signature as what they are meant to be: a point that is not
            // on the curve, for one. Whatever it was, nothing was verified.
            return false;
        }
    }

    private static bool IsRsaSignature(ReadOnlyMemory<byte> exponent, ReadOnlyMemory<byte> modulus, HashAlgorithmName hash, byte[] signed, ReadOnlySpan<byte> signature)
    {
        // A signature is a number below the modulus. OpenSSH takes a shorter one as that number with its leading
        // zeros left off, and refuses a longer one. The platform wants exactly the length of the modulus.
        if (signature.Length > modulus.Length) return false;

        byte[] whole = new byte[modulus.Length];
        signature.CopyTo(whole.AsSpan(whole.Length - signature.Length));

        using RSA rsa = RSA.Create(new RSAParameters { Exponent = exponent.ToArray(), Modulus = modulus.ToArray() });
        return rsa.VerifyData(signed, whole, hash, RSASignaturePadding.Pkcs1);
    }

    private static bool IsEcdsaSignature(ECCurve curve, ReadOnlyMemory<byte> x, ReadOnlyMemory<byte> y, HashAlgorithmName hash, byte[] signed, ReadOnlySpan<byte> signature)
    {
        // SSH writes the two numbers of an ECDSA signature one after the other, each with its own length. The
        // platform wants them side by side, each as long as the numbers of the curve are.
        int size = x.Length;
        byte[] both = new byte[2 * size];
        if (!TryReadNumber(ref signature, both.AsSpan(0, size)) || !TryReadNumber(ref signature, both.AsSpan(size)) || !signature.IsEmpty) return false;

        using ECDsa ecdsa = ECDsa.Create(new ECParameters { Curve = curve, Q = new ECPoint { X = x.ToArray(), Y = y.ToArray() } });
        return ecdsa.VerifyData(signed, both, hash, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    // One number of a signature, written into a place of fixed length with zeros in front. A number with its sign
    // bit set, or one too long for the place, is no part of a signature.
    private static bool TryReadNumber(ref ReadOnlySpan<byte> from, Span<byte> into)
    {
        if (!SshWire.TryReadString(ref from, out ReadOnlySpan<byte> number)) return false;
        if (!number.IsEmpty && (number[0] & 0x80) != 0) return false;

        number = number.TrimStart((byte)0);
        if (number.Length > into.Length) return false;

        number.CopyTo(into[(into.Length - number.Length)..]);
        return true;
    }

    /// <summary>
    /// Why a certificate did not make its server trusted, in a sentence or two for the user. Null where there is
    /// nothing to say: the certificate is trusted, or the user trusts no authority and so never asked for any of this.
    /// </summary>
    /// <remarks>
    /// Nothing the server wrote is put into the text. What is shown of the certificate are a hash Elio worked out and
    /// a date Elio formatted; the host name and the patterns are the user's own, cut short and without characters
    /// that cannot be seen.
    /// </remarks>
    public static string? Explain(HostCertificateVerdict verdict, Certificate certificate, string host, int port)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        ArgumentNullException.ThrowIfNull(certificate);

        string? reason = verdict.Outcome switch
        {
            HostCertificateOutcome.NotAHostCertificate => L.T("It is a certificate for a user and not for a server."),
            HostCertificateOutcome.UnknownAuthority => L.T("It is signed by an authority that is not trusted on this device ({0}).", FingerprintOf(certificate.CertificateAuthorityKey)),
            HostCertificateOutcome.AuthorityNotForServer => L.T("The authority that signed it ({0}) is trusted for {1}, which does not cover {2}.", verdict.Authority?.Fingerprint, Shown(verdict.Authority?.Patterns), Shown(HostPatterns.NameOf(host, port))),
            HostCertificateOutcome.SignedWithSha1 => L.T("It is signed with RSA and SHA-1 (ssh-rsa), which is no longer accepted from an authority."),
            HostCertificateOutcome.SignatureInvalid => L.T("Its signature is not one the authority made."),
            HostCertificateOutcome.NotYetValid => L.T("It is not valid before {0}.", Date(certificate.ValidAfterUnixSeconds)),
            HostCertificateOutcome.Expired => L.T("It expired on {0}.", Date(certificate.ValidBeforeUnixSeconds)),
            HostCertificateOutcome.NoPrincipals => L.T("It does not name the servers it is for."),
            HostCertificateOutcome.OtherPrincipals => L.T("It is for other servers and not for {0}.", Shown(HostPatterns.LowerAscii(host))),
            HostCertificateOutcome.CriticalOptions => L.T("It has critical options, which a certificate for a server must not have."),
            _ => null,
        };

        return reason is null ? null : L.T("The server showed a certificate, which was not accepted.") + " " + reason;
    }

    /// <summary>The fingerprint of a public key as OpenSSH prints it.</summary>
    internal static string FingerprintOf(ReadOnlySpan<byte> key) => "SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');

    private static string Date(ulong second) =>
        DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(second, LastShownSecond)).ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    private static string Shown(string? text)
    {
        var shown = new StringBuilder();
        foreach (char c in text ?? string.Empty)
        {
            if (shown.Length == MaxShownLength)
            {
                shown.Append('…');
                break;
            }

            if (!char.IsControl(c) && CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)) shown.Append(c);
        }

        return shown.ToString();
    }
}
