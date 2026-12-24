using Elio.Core;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace Elio.Connections;

/// <summary>What a look at the certificate a server showed came to.</summary>
/// <param name="Trusted">Whether the certificate makes the server trusted.</param>
/// <param name="Outcome">Which rule decided it. Null where the certificate could not be checked at all.</param>
/// <param name="Authority">The authority that vouches for the server, when one does.</param>
/// <param name="Note">Why the certificate did not count, for the user. Null where it did, and where there is nothing to say.</param>
internal sealed record CertificateFinding(bool Trusted, HostCertificateOutcome? Outcome, HostAuthority? Authority, string? Note);

/// <summary>Decides whether to go on with the key a server shows, for one connection.</summary>
/// <remarks>
/// <para>
/// Every SSH connection Elio makes is made by <see cref="SshChain"/>, and each of them asks here: terminals, file
/// transfers, tunnels, and commands run for the user or for an AI tool. Whoever connects brings a
/// <see cref="HostKeyPolicy"/> for the plain key and has no way around what is decided here before that policy is asked.
/// </para>
/// <para>
/// A server that shows a certificate is first held against the authorities the user trusts. If the certificate makes
/// it trusted, the connection goes on: the policy is not asked and nothing is written to the known hosts, because it
/// is the authority that vouches for the server, each time anew, and not a key remembered from an earlier visit. If
/// it does not, the server is not turned away for that. It is treated exactly as a server that showed no certificate,
/// by its plain key, which is what OpenSSH does, and the policy is told why the certificate did not count.
/// </para>
/// </remarks>
internal sealed class HostKeyGate
{
    private const string CertificateSuffix = "-cert-v01@openssh.com";

    private readonly SshEndpoint _endpoint;
    private readonly HostKeyPolicy _policy;
    private readonly Func<IReadOnlyList<HostAuthority>> _authorities;
    private readonly Func<DateTimeOffset> _now;

    // The public key this connection was let through with.
    private byte[]? _accepted;

    public HostKeyGate(SshEndpoint endpoint, HostKeyPolicy policy)
        : this(endpoint, policy, HostAuthorities.Load, static () => DateTimeOffset.UtcNow)
    {
    }

    /// <param name="authorities">Reads the authorities the user trusts. It is asked each time a certificate is shown, so one that was removed stops counting at once.</param>
    /// <param name="now">The clock a certificate's validity is held against.</param>
    internal HostKeyGate(SshEndpoint endpoint, HostKeyPolicy policy, Func<IReadOnlyList<HostAuthority>> authorities, Func<DateTimeOffset> now) =>
        (_endpoint, _policy, _authorities, _now) = (endpoint, policy, authorities, now);

    /// <summary>The key the policy turned down, once it has turned one down.</summary>
    public HostKeyInfo? Rejected { get; private set; }

    /// <summary>
    /// Whether to go on with what the server showed. The library asks this once the server has proven that it holds
    /// the key. Nothing is taken from it about a certificate: whether its signature is good is found out here.
    /// </summary>
    public bool Accepts(HostKeyEventArgs shown) => Accepts(shown.HostKeyName, shown.HostKey, shown.Certificate);

    /// <param name="algorithm">The name of the host key algorithm the key was shown under.</param>
    /// <param name="key">The server's public key as a known_hosts line holds it, also when it came inside a certificate.</param>
    /// <param name="certificate">The certificate it came in, if it came in one.</param>
    internal bool Accepts(string algorithm, byte[] key, Certificate? certificate)
    {
        // A connection exchanges keys again every so often, and the server shows its key again each time. The key
        // this connection was let through with needs no second decision: the server has just proven once more that
        // it holds it. OpenSSH does the same. Without this, a certificate that runs out while a terminal is open, or
        // an authority taken off the list, would end the connections that are already made at their next exchange.
        if (_accepted is not null && key.AsSpan().SequenceEqual(_accepted)) return true;

        string? note = null;
        if (certificate is not null && !_endpoint.KeyIsPinned)
        {
            CertificateFinding finding = Look(_endpoint.Host, _endpoint.Port, certificate, _authorities, _now());
            if (finding.Trusted)
            {
                _accepted = key;
                return true;
            }

            note = finding.Note;
        }

        // What is remembered of a server, and compared the next time, is the fingerprint of its public key, also when
        // the key came inside a certificate. The library hands over the key the certificate is about, written the
        // way a key without a certificate is, and never the certificate itself; CertifiedHostKeyTests holds it to
        // that. So a server that renews its certificate, or starts or stops showing one, is the same server with the
        // same key and is not asked about again, and one whose key changes is caught as it always was.
        //
        // Elio has taken the fingerprint from these same bytes since its first version. No fingerprint of a whole
        // certificate was ever saved, so there is no older form to accept in place of this one, and none is accepted.
        var plain = new HostKeyInfo(PlainName(algorithm), HostCertificateCheck.FingerprintOf(key)) { CertificateNote = note };
        if (_policy(_endpoint, plain))
        {
            _accepted = key;
            return true;
        }

        Rejected = plain;
        return false;
    }

    /// <summary>Holds a certificate against the authorities the user trusts, and says in words why it did not count.</summary>
    /// <remarks>
    /// Whatever goes wrong on the way, the answer is that the certificate does not count: the list of authorities
    /// that cannot be read, a file from a newer Elio, or a certificate so odd that looking at it fails. A certificate
    /// can only ever add trust, so leaving it out of account is always the safe side, and the server is then asked
    /// about by its plain key like any other.
    /// </remarks>
    internal static CertificateFinding Look(string host, int port, Certificate certificate, Func<IReadOnlyList<HostAuthority>> authorities, DateTimeOffset now)
    {
        try
        {
            HostCertificateVerdict verdict = HostCertificateCheck.Evaluate(host, port, certificate, authorities(), now);
            return new CertificateFinding(verdict.Trusted, verdict.Outcome, verdict.Authority, HostCertificateCheck.Explain(verdict, certificate, host, port));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new CertificateFinding(false, null, null, L.T("The server showed a certificate, which could not be checked."));
        }
    }

    // "ssh-ed25519-cert-v01@openssh.com" is the name a key is shown under when a certificate comes with it. What is
    // asked about and remembered is the key, so it goes by the name it has without one.
    internal static string PlainName(string algorithm) =>
        algorithm.EndsWith(CertificateSuffix, StringComparison.Ordinal) ? algorithm[..^CertificateSuffix.Length] : algorithm;
}
