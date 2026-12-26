using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace Elio.Connections;

/// <summary>What a connection leaves behind for others to go on with: its secret, and what the server knows it by.</summary>
/// <remarks>Not a record: those print every member they have.</remarks>
internal sealed class TlsMemory
{
    /// <summary>What the server called the session, or a name that is made up where it gave a ticket.</summary>
    public required byte[] Id { get; init; }

    /// <summary>The session as the server has sealed it, for servers that keep none themselves.</summary>
    public byte[]? Ticket { get; init; }

    public required byte[] Secret { get; init; }
    public required SessionParameters About { get; init; }
}

/// <summary>
/// An encrypted connection that is made here and not by the system. The systems of Apple and of Android begin a new
/// session with every connection, and many FTP servers only take one for a file that goes on with the session of the
/// login. Everywhere else the system's own are used, as they are where nobody demands this.
/// </summary>
/// <remarks>It speaks TLS 1.2, which all of those servers know. One thing can be read and another written at the same time.</remarks>
internal sealed class ResumingTlsStream : Stream
{
    private const int PieceSize = 64 * 1024;
    private const string ServerPurpose = "1.3.6.1.5.5.7.3.1";

    private readonly Stream _inner;
    private readonly Client _client;
    private readonly TlsClientProtocol _protocol = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sending = new(1);
    private readonly byte[] _received = new byte[PieceSize];
    private bool _saidGoodbye;

    private ResumingTlsStream(Stream inner, Client client)
    {
        _inner = inner;
        _client = client;
    }

    /// <summary>What others can go on with. Null if the server lets nobody do that, or if this one has gone on with a session itself.</summary>
    public TlsMemory? Memory => _client.Left;

    /// <param name="inner">What everything goes over. It is closed together with this.</param>
    /// <param name="name">The server's name, or null where only its address is known.</param>
    /// <param name="memory">The session to go on with, if the server still knows it.</param>
    /// <param name="judge">Whether the certificate is the server's. It is not shown again where a session is gone on with, since nobody else has its secret.</param>
    /// <exception cref="AuthenticationException">The two could not agree.</exception>
    public static async Task<ResumingTlsStream> ConnectAsync(Stream inner, string? name, TlsMemory? memory, Func<X509Certificate2?, SslPolicyErrors, bool> judge, CancellationToken cancellation)
    {
        var stream = new ResumingTlsStream(inner, new Client(name, memory, judge));
        try
        {
            stream._protocol.Connect(stream._client);
            await stream.SendAsync(cancellation).ConfigureAwait(false);
            while (stream._protocol.IsHandshaking) await stream.ReceiveAsync(cancellation).ConfigureAwait(false);
            return stream;
        }
        catch (Exception ex) when (ex is TlsException or CryptographicException)
        {
            // The server is told why, if it still listens.
            await stream.SendAsync(cancellation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new AuthenticationException(ex.Message, ex);
        }
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (buffer.Length > 0)
        {
            lock (_gate)
            {
                int there = Math.Min(_protocol.GetAvailableInputBytes(), buffer.Length);
                if (there > 0) return _protocol.ReadApplicationData(buffer.Span[..there]);

                // The other side has said goodbye. It may wait for this one to hang up, and so nothing else is waited for.
                if (_protocol.IsClosed && !_saidGoodbye) return 0;
            }

            if (!await ReceiveAsync(cancellationToken).ConfigureAwait(false)) break;
        }

        return 0;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (buffer.Length > 0)
        {
            int length = Math.Min(buffer.Length, PieceSize);
            lock (_gate) _protocol.WriteApplicationData(buffer.Span[..length]);
            await SendAsync(cancellationToken).ConfigureAwait(false);
            buffer = buffer[length..];
        }
    }

    /// <summary>Says that nothing more will come. What the other side still says after that is passed over until it hangs up.</summary>
    public Task ShutdownAsync(CancellationToken cancellation)
    {
        lock (_gate)
        {
            _saidGoodbye = true;
            _protocol.Close();
        }

        return SendAsync(cancellation);
    }

    // What there is to send is sent in the order in which it was made, whoever made it.
    private async Task SendAsync(CancellationToken cancellation)
    {
        await _sending.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            byte[] bytes;
            lock (_gate)
            {
                bytes = new byte[_protocol.GetAvailableOutputBytes()];
                _protocol.ReadOutput(bytes, 0, bytes.Length);
            }

            if (bytes.Length > 0) await _inner.WriteAsync(bytes, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <returns>False at the end.</returns>
    private async Task<bool> ReceiveAsync(CancellationToken cancellation)
    {
        int length = await _inner.ReadAsync(_received, cancellation).ConfigureAwait(false);
        lock (_gate)
        {
            if (_protocol.IsClosed) return length > 0;
            if (length > 0) _protocol.OfferInput(_received, 0, length);
            else if (_protocol.IsHandshaking) throw new EndOfStreamException();
            else _protocol.CloseInput();
            if (_protocol.GetAvailableOutputBytes() == 0) return length > 0;
        }

        try
        {
            await SendAsync(cancellation).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Nobody hears the answer any more. What was said before that counts all the same, and the rest shows when nothing else comes.
        }

        return length > 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private sealed class Client(string? name, TlsMemory? memory, Func<X509Certificate2?, SslPolicyErrors, bool> judge) : DefaultTlsClient(new BcTlsCrypto()), TlsAuthentication
    {
        private byte[]? _ticket;

        public TlsMemory? Left { get; private set; }

        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv12.Only();

        protected override IList<ServerName>? GetSniServerNames() => name is null ? null : [new ServerName(NameType.host_name, Encoding.ASCII.GetBytes(name))];

        // Whether a certificate is good is for the system to say, and for the user where the system does not know. A file
        // is known to be whole by its size, and many servers just hang up after it.
        public override bool ShouldCheckSigAlgOfPeerCerts() => false;
        public override bool RequiresCloseNotify() => false;

        // An older server may know nothing of the newer way to make the secret. Its sessions can be gone on with all the same.
        public override bool AllowLegacyResumption() => true;

        public override IDictionary<int, byte[]> GetClientExtensions()
        {
            // Empty, it asks for a ticket.
            IDictionary<int, byte[]> extensions = base.GetClientExtensions();
            extensions[ExtensionType.session_ticket] = memory?.Ticket ?? [];
            return extensions;
        }

        public override TlsSession? GetSessionToResume()
        {
            if (memory is null) return null;

            // Made anew each time, since a connection that fails takes what it had with it.
            SessionParameters about = new SessionParameters.Builder()
                .SetCipherSuite(memory.About.CipherSuite)
                .SetExtendedMasterSecret(memory.About.IsExtendedMasterSecret)
                .SetMasterSecret(Crypto.CreateSecret([.. memory.Secret]))
                .SetNegotiatedVersion(memory.About.NegotiatedVersion)
                .SetPeerCertificate(memory.About.PeerCertificate)
                .SetServerExtensions(memory.About.ReadServerExtensions())
                .Build();
            return TlsUtilities.ImportSession([.. memory.Id], about);
        }

        public override void NotifyNewSessionTicket(NewSessionTicket newSessionTicket)
        {
            base.NotifyNewSessionTicket(newSessionTicket);
            _ticket = newSessionTicket.Ticket;
        }

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            if (m_context.SecurityParameters.IsResumedSession) return;

            // A server that takes a ticket says so by calling the session what the client has called it.
            TlsSession session = m_context.Session;
            byte[] id = _ticket is { Length: > 0 } ? RandomNumberGenerator.GetBytes(32) : session.SessionID ?? [];
            SessionParameters? about = id.Length > 0 ? session.ExportSessionParameters() : null;
            Left = about is null ? null : new TlsMemory { Id = id, Ticket = _ticket, Secret = about.MasterSecret.Extract(), About = about };
        }

        public override TlsAuthentication GetAuthentication() => this;

        public TlsCredentials? GetClientCredentials(Org.BouncyCastle.Tls.CertificateRequest certificateRequest) => null;

        public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
        {
            // The server's own comes first, and then those of who vouches for it.
            var certificates = new X509Certificate2Collection();
            foreach (var one in serverCertificate.Certificate.GetCertificateList()) certificates.Add(X509CertificateLoader.LoadCertificate(one.GetEncoded()));
            X509Certificate2? shown = certificates.Count > 0 ? certificates[0] : null;
            try
            {
                // As the system does it for connections of its own.
                using var chain = new X509Chain();
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerPurpose));
                chain.ChainPolicy.ExtraStore.AddRange(certificates);
                SslPolicyErrors errors = shown is null ? SslPolicyErrors.RemoteCertificateNotAvailable : chain.Build(shown) ? SslPolicyErrors.None : SslPolicyErrors.RemoteCertificateChainErrors;
                if (!judge(shown, errors)) throw new TlsFatalAlert(AlertDescription.bad_certificate);
            }
            finally
            {
                foreach (X509Certificate2 certificate in certificates) certificate.Dispose();
            }
        }
    }
}
