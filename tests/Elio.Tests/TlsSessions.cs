using System.Collections.Concurrent;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace Elio.Tests;

/// <summary>
/// The server's side of encrypted connections that others can go on with, made without the system: that of a Mac keeps no
/// session, neither for the one side nor for the other. It speaks TLS 1.2.
/// </summary>
internal sealed class TlsSessions
{
    private static readonly Lazy<(AsymmetricKeyParameter Key, byte[] Certificate)> Identity = new(MakeIdentity);

    private readonly ConcurrentDictionary<string, TlsSession> _kept = new();

    private static (AsymmetricKeyParameter Key, byte[] Certificate) MakeIdentity()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 made = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=keeps sessions", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return (PrivateKeyFactory.CreateKey(key.ExportPkcs8PrivateKey()), made.RawData);
    }

    /// <summary>Encrypts what somebody has connected to.</summary>
    public async Task<(TlsServerProtocol Secure, FtpHandshake Shake)> AcceptAsync(Stream inner)
    {
        var secure = new TlsServerProtocol(inner);
        var server = new Server(this);
        await Task.Run(() => secure.Accept(server));
        return (secure, server.Shake!);
    }

    private sealed class Server(TlsSessions all) : DefaultTlsServer(new BcTlsCrypto())
    {
        public FtpHandshake? Shake { get; private set; }

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv12.Only();

        // It has a certificate for no others.
        protected override int[] GetSupportedCipherSuites() => [CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384, CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256];

        // Those who send a file just hang up when it is through.
        public override bool RequiresCloseNotify() => false;

        public override byte[] GetNewSessionID() => RandomNumberGenerator.GetBytes(32);

        public override TlsSession? GetSessionToResume(byte[] sessionID) => all._kept.GetValueOrDefault(Convert.ToHexString(sessionID));

        protected override TlsCredentialedSigner GetECDsaSignerCredentials()
        {
            var crypto = (BcTlsCrypto)Crypto;
            var certificate = new Certificate([crypto.CreateCertificate(Identity.Value.Certificate)]);
            return new BcDefaultTlsCredentialedSigner(new TlsCryptoParameters(m_context), crypto, Identity.Value.Key, certificate, SignatureAndHashAlgorithm.GetInstance(Org.BouncyCastle.Tls.HashAlgorithm.sha256, SignatureAlgorithm.ecdsa));
        }

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            SecurityParameters agreed = m_context.SecurityParameters;
            Shake = new FtpHandshake(agreed.ClientServerNames is [var first, ..] ? Encoding.ASCII.GetString(first.NameData) : string.Empty, agreed.IsResumedSession, SslProtocols.Tls12);
            if (!agreed.IsResumedSession) all._kept[Convert.ToHexString(m_context.Session.SessionID)] = m_context.Session;
        }
    }
}
