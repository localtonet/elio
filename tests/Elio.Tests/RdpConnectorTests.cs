using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Elio.Core;
using Elio.Rdp;

namespace Elio.Tests;

/// <summary>
/// The first steps of a Remote Desktop connection, against a stand-in that speaks them: the request for TLS, the
/// handshake, and what the client does with the certificate. These run the native library for real.
/// </summary>
public sealed class RdpConnectorTests
{
    // TPKT, then an X.224 Connection Confirm that chooses TLS with Network Level Authentication.
    private static readonly byte[] ChoosesNla =
    [
        0x03, 0x00, 0x00, 0x13,
        0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00,
        0x02, 0x00, 0x08, 0x00, 0x02, 0x00, 0x00, 0x00,
    ];

    private sealed record Seen(string Fingerprint, int BytesAfterHandshake);

    /// <summary>A certificate a stand-in for a server can show, signed by itself as those of Remote Desktop servers are.</summary>
    internal static X509Certificate2 MakeCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=stand-in", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        // Windows will not serve with a key that only lives in memory.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }

    // Answers one client and reports what it sent over TLS before closing.
    private static async Task<Seen> ServeAsync(TcpListener listener, CancellationToken cancellation)
    {
        using X509Certificate2 certificate = MakeCertificate();
        string fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(certificate.RawData)).TrimEnd('=');

        using TcpClient client = await listener.AcceptTcpClientAsync(cancellation);
        NetworkStream stream = client.GetStream();
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellation);
        await stream.ReadExactlyAsync(new byte[((header[2] << 8) | header[3]) - 4], cancellation);
        await stream.WriteAsync(ChoosesNla, cancellation);

        await using var secure = new SslStream(stream);
        await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, cancellation);
        var buffer = new byte[4096];
        int read;
        try
        {
            read = await secure.ReadAsync(buffer, cancellation);
        }
        catch (IOException)
        {
            read = 0;
        }

        return new Seen(fingerprint, read);
    }

    private static async Task<(Seen Seen, string? Asked, Exception? Failure)> TryAsync(bool trusted)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task<Seen> served = ServeAsync(listener, limit.Token);

        string? asked = null;
        var target = new RdpTarget(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port, "someone", "not-a-real-password", 800, 600);
        Exception? failure = await Record.ExceptionAsync(() => new IronRdpConnector().ConnectAsync(
            target,
            fingerprint =>
            {
                asked = fingerprint;
                return Task.FromResult(trusted);
            },
            limit.Token));

        return (await served, asked, failure);
    }

    [Fact]
    public async Task ARefusedCertificate_EndsTheConnectionBeforeAnythingIsSent()
    {
        var (seen, asked, failure) = await TryAsync(trusted: false);

        Assert.Equal(seen.Fingerprint, asked);
        Assert.IsType<RdpCertificateRejectedException>(failure);
        Assert.Equal(0, seen.BytesAfterHandshake);
    }

    [Fact]
    public async Task ATrustedCertificate_IsFollowedByTheLogin()
    {
        var (seen, asked, failure) = await TryAsync(trusted: true);

        Assert.Equal(seen.Fingerprint, asked);
        Assert.True(seen.BytesAfterHandshake > 0);

        // The stand-in hangs up instead of answering the login.
        Assert.NotNull(failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TlsWithoutNetworkLevelAuthenticationIsOfferedOnlyWhenAsked_AndAHangUpIsNoAnswer(bool allowed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        // Reads the request for a connection and hangs up. The protocols the client can do are its last four bytes.
        async Task<int> HangUpAsync()
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(limit.Token);
            var header = new byte[4];
            await client.GetStream().ReadExactlyAsync(header, limit.Token);
            var rest = new byte[((header[2] << 8) | header[3]) - 4];
            await client.GetStream().ReadExactlyAsync(rest, limit.Token);
            return rest[^4];
        }

        Task<int> offered = HangUpAsync();
        var target = new RdpTarget(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port, "someone", "not-a-real-password", 800, 600) { AllowWithoutNla = allowed };
        Exception? failure = await Record.ExceptionAsync(() => new IronRdpConnector().ConnectAsync(target, _ => Task.FromResult(true), limit.Token));

        const int Tls = 1, Nla = 2;
        Assert.Equal(allowed, (await offered & Tls) != 0);
        Assert.NotEqual(0, await offered & Nla);
        Assert.IsType<RdpNoAnswerException>(failure);
        Assert.Equal(L.T("The other side closed the connection."), failure.Message);
    }

    [Fact]
    public void ALinuxWithoutTheSoundLibrary_HearsWhichPackageIsMissing()
    {
        var system = new DllNotFoundException("""
            Unable to load shared library 'DevolutionsIronRdp' or one of its dependencies.
            /opt/elio/DevolutionsIronRdp.so: cannot open shared object file: No such file or directory
            libasound.so.2: cannot open shared object file: No such file or directory
            """);
        Exception said = LibraryErrors.InWords(system);
        Assert.Contains("libasound2t64", said.Message, StringComparison.Ordinal);
        Assert.Same(system, said.InnerException);

        // Anything else that is missing has no words of its own.
        var other = new DllNotFoundException("libz.so.1: cannot open shared object file: No such file or directory");
        Assert.Same(other, LibraryErrors.InWords(other));
    }

    [Fact]
    public async Task AWayThatComesWithTheTargetIsTheOneTaken()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        async Task HangUpAsync()
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(limit.Token);
            await client.GetStream().ReadExactlyAsync(new byte[4], limit.Token);
        }

        // There is no such computer, so only the way that comes with it leads anywhere.
        Task came = HangUpAsync();
        var target = new RdpTarget("nowhere.invalid", 3389, "someone", "not-a-real-password", 800, 600)
        {
            Connect = (client, cancellation) => client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellation).AsTask(),
        };
        Exception? failure = await Record.ExceptionAsync(() => new IronRdpConnector().ConnectAsync(target, _ => Task.FromResult(true), limit.Token));

        await came;
        Assert.IsType<RdpNoAnswerException>(failure);
    }

    [Fact]
    public void APasswordIsNeverPrintedWithTheTarget() =>
        Assert.DoesNotContain("secret-word", new RdpTarget("host", 3389, "user", "secret-word", 800, 600).ToString());
}
