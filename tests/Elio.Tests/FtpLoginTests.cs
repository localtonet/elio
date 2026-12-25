using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>Getting into an FTP server: who is let see the password, how the way there is encrypted, and what is said when it does not work.</summary>
public class FtpLoginTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static Task<FtpConnection> ConnectAsync(FtpTarget target) => FtpConnection.ConnectAsync(target, CancellationToken.None).WaitAsync(Patience);

    private static async Task<string[]> NamesAsync(FtpConnection connection, string folder = "/") =>
        [.. (await connection.ListAsync(folder, CancellationToken.None).WaitAsync(Patience)).Select(e => e.Name)];

    private static FtpTarget With(FtpTarget target, bool allowUnencrypted, HostKeyPolicy? trust = null, TimeSpan? patience = null) => new()
    {
        Host = target.Host,
        Port = target.Port,
        User = target.User,
        Password = target.Password,
        Encryption = target.Encryption,
        AllowUnencrypted = allowUnencrypted,
        Trust = trust,
        Patience = patience ?? target.Patience,
    };

    [Fact]
    public async Task AServerWithoutEncryption_HearsNoPassword_UntilSomebodyAgrees()
    {
        using var server = new FtpServer();
        server.Put("/a.txt", "a");

        await Assert.ThrowsAsync<FtpUnencryptedException>(() => ConnectAsync(With(server.Target, allowUnencrypted: false)));
        Assert.Equal(["AUTH TLS"], server.Commands);

        using FtpConnection connection = await ConnectAsync(server.Target);
        Assert.Null(connection.Certificate);
        Assert.Equal(["a.txt"], await NamesAsync(connection));
    }

    [Fact]
    public async Task EncryptionThatIsRequired_IsNotGivenUpFor_WhateverWasAgreedTo()
    {
        using var server = new FtpServer();

        FtpException refused = await Assert.ThrowsAsync<FtpException>(() => ConnectAsync(server.Aim(encryption: FtpEncryption.Required)));

        Assert.Equal("This server offers no encryption.", refused.Message);
        Assert.Equal(["AUTH TLS"], server.Commands);
    }

    [Fact]
    public async Task WithNoneChosen_TheServerIsNotEvenAsked()
    {
        using var server = new FtpServer { Certificate = FtpServer.OwnCertificate };
        server.Put("/a.txt", "a");

        using FtpConnection connection = await ConnectAsync(With(server.Aim(encryption: FtpEncryption.None), allowUnencrypted: false));

        Assert.Equal(["a.txt"], await NamesAsync(connection));
        Assert.DoesNotContain("AUTH TLS", server.Commands);
        Assert.Null(connection.Certificate);
    }

    [Fact]
    public async Task ACertificateNobodyVouchesFor_IsAskedAboutBeforeAnythingSecretIsSent()
    {
        using var server = new FtpServer { Certificate = FtpServer.OwnCertificate };
        server.Put("/a.txt", "a");
        string fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(FtpServer.OwnCertificate.RawData)).TrimEnd('=');

        HostKeyRejectedException rejected = await Assert.ThrowsAsync<HostKeyRejectedException>(() => ConnectAsync(server.Aim(trusts: false)));
        Assert.Equal((fingerprint, "This device does not know who issued its certificate."), (rejected.Key.Fingerprint, rejected.Key.CertificateNote));
        Assert.Equal(["AUTH TLS"], server.Commands);

        HostKeyInfo? asked = null;
        using FtpConnection connection = await ConnectAsync(With(server.Target, allowUnencrypted: false, trust: (place, key) =>
        {
            Assert.Equal(("127.0.0.1", server.Port, "deploy"), (place.Host, place.Port, place.User));
            Assert.Null(place.Password);
            asked = key;
            return true;
        }));

        Assert.Equal(fingerprint, asked?.Fingerprint);
        Assert.Equal(fingerprint, connection.Certificate?.Fingerprint);
        Assert.Equal(["a.txt"], await NamesAsync(connection));

        // The files are to be encrypted as well as the login, and that is settled before the first of them.
        string[] commands = server.Commands[1..];
        Assert.Equal(["AUTH TLS", "USER deploy", "PASS", "PBSZ 0", "PROT P"], commands[..5]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncryptionFromTheStart_WorksWithoutBeingAskedFor(bool encryptsFirst)
    {
        using var server = new FtpServer { Certificate = FtpServer.OwnCertificate, EncryptsFromTheStart = true, EncryptsBeforeItSaysSo = encryptsFirst };
        server.Put("/a.txt", "from the server");

        using FtpConnection connection = await ConnectAsync(server.Aim(encryption: FtpEncryption.FromTheStart));

        Assert.NotNull(connection.Certificate);
        Assert.Equal(["a.txt"], await NamesAsync(connection));
        Assert.Equal("from the server", Encoding.UTF8.GetString(await connection.ReadAsync("/a.txt", 1000, CancellationToken.None)));
        Assert.DoesNotContain("AUTH TLS", server.Commands);
        Assert.Contains("PROT P", server.Commands);
        Assert.False(server.LeftWaiting);
    }

    [Fact]
    public async Task AFileFromSomebodyElse_IsNotTaken()
    {
        using X509Certificate2 other = RdpConnectorTests.MakeCertificate();
        using var server = new FtpServer { Certificate = FtpServer.OwnCertificate, OtherCertificate = other };
        server.Put("/a.txt", "a");
        using FtpConnection connection = await ConnectAsync(server.Target);

        FtpException refused = await Assert.ThrowsAsync<FtpException>(() => NamesAsync(connection));

        Assert.Equal("The server showed another certificate on the connection for the files.", refused.Message);
    }

    [Fact]
    public async Task ALoginThatIsRefused_SaysWhatTheServerSaid()
    {
        using var server = new FtpServer();

        LoginRefusedException refused = await Assert.ThrowsAsync<LoginRefusedException>(() => ConnectAsync(server.Aim(password: "wrong")));

        Assert.Contains("530 Login incorrect.", refused.Message);
        Assert.DoesNotContain("wrong", refused.ToString());
    }

    [Fact]
    public async Task WithoutAUser_ItLogsInAsAnyoneMay()
    {
        using var server = new FtpServer();
        server.Put("/pub/a.txt", "a");

        using FtpConnection connection = await ConnectAsync(server.Aim(user: "", password: null));

        Assert.Equal(["a.txt"], await NamesAsync(connection, "/pub"));
        Assert.Contains("USER anonymous", server.Commands);
    }

    [Fact]
    public async Task AServerThatIsFull_SaysSo_AndIsNotTakenForOneThatRefusesTheLogin()
    {
        using var server = new FtpServer { MostLogins = 0 };

        FtpException refused = await Assert.ThrowsAsync<FtpException>(() => ConnectAsync(server.Target));

        Assert.Equal(421, refused.Code);
        Assert.Contains("too many connected users", refused.Message);
    }

    [Theory]
    [InlineData("SSH-2.0-OpenSSH_9.9\r\n", "This is an SSH server. Add it as one, and its files open over SFTP.")]
    [InlineData("HTTP/1.1 400 Bad Request\r\n\r\n", "The server at this address does not speak FTP.")]
    [InlineData("\n\n\n", "The server at this address does not speak FTP.")]
    public async Task SomethingElseAtThatAddress_IsNamed(string says, string message)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Task serving = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync();
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(says));
            await client.Client.ReceiveAsync(new byte[100]);
        });

        FtpException error = await Assert.ThrowsAsync<FtpException>(() => ConnectAsync(new FtpTarget { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port }));

        Assert.Equal(message, error.Message);
        await serving.WaitAsync(Patience).ContinueWith(static _ => { });
    }

    [Fact]
    public async Task AServerThatSaysNothing_IsNotWaitedForWithoutEnd()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var target = new FtpTarget { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Patience = TimeSpan.FromMilliseconds(300) };

        FtpLostException error = await Assert.ThrowsAsync<FtpLostException>(() => ConnectAsync(target));

        Assert.Equal("The server stopped answering.", error.Message);
    }

    // As vsftpd, ProFTPD and FileZilla Server say it when a connection for a file does not go on with the session of its login.
    public static TheoryData<bool, string> Refusals => new()
    {
        { false, "522 SSL connection failed; session reuse required: see require_ssl_reuse option in vsftpd.conf man page" },
        { true, "425 Unable to build data connection: Operation not permitted" },
        { true, "425 Unable to build data connection: TLS session of data connection not resumed." },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task AServerThatWantsTheSessionOfTheLogin_GetsWhatThereIsToTry_AndThenTheUserIsTold(bool encryptsFirst, string refusal)
    {
        var tried = new List<string>();
        using var server = new FtpServer
        {
            Certificate = FtpServer.OwnCertificate,
            EncryptsBeforeItSaysSo = encryptsFirst,
            NotTaken = refusal,
            Takes = shake =>
            {
                lock (tried) tried.Add($"{shake.Name.ToLowerInvariant()} {shake.Protocol}");
                return false;
            },
        };
        server.Put("/a.txt", "a");
        using FtpConnection connection = await ConnectAsync(server.Aim("localhost"));

        FtpException error = await Assert.ThrowsAsync<FtpException>(() => NamesAsync(connection));

        Assert.StartsWith("The server demands that the connection for the files goes on with the encrypted session of the login", error.Message);
        Assert.Equal(2, tried.Count);
        Assert.All(tried, t => Assert.StartsWith("localhost ", t));
        Assert.EndsWith("Tls12", tried[1]);

        // It is the files that do not go through. The connection itself is there, and is not what is wrong.
        Assert.True(connection.IsConnected);
    }

    // Whether a session is found again is up to the system on both sides, and this is the one that serves here.
    private static async Task<bool> CanResumeAsync(string host, string name)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        SslStreamCertificateContext identity = SslStreamCertificateContext.Create(FtpServer.OwnCertificate, null);
        var seen = new List<bool>();
        for (int i = 0; i < 2; i++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using TcpClient served = await listener.AcceptTcpClientAsync();
            var watched = new FtpServer.WatchedStream(served.GetStream());
            await using var there = new SslStream(watched);
            await using var here = new SslStream(client.GetStream());
            Task serving = Task.Run(async () =>
            {
                await there.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = identity });
                await there.WriteAsync("x"u8.ToArray());
            });
            await here.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = name, RemoteCertificateValidationCallback = static (_, _, _, _) => true });
            await here.ReadExactlyAsync(new byte[1]);
            await serving;
            seen.Add(watched.IsResumed());
        }

        return seen[1];
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    public async Task TheSessionOfTheLogin_IsGoneOnWith_AlsoWithSeveralLoginsAtOnce(string host)
    {
        if (!await CanResumeAsync(host, "stand-in.example")) return;

        var shakes = new List<FtpHandshake>();
        using var server = new FtpServer
        {
            Certificate = FtpServer.OwnCertificate,
            Takes = shake =>
            {
                lock (shakes) shakes.Add(shake);
                return shake.Resumed;
            },
        };
        byte[] large = RandomNumberGenerator.GetBytes(3_000_000);
        server.Put("/large.bin", new FtpNode { Content = large });
        server.Put("/a.txt", "a");
        using FtpConnection connection = await ConnectAsync(server.Aim(host));

        for (int round = 0; round < 3; round++)
        {
            Task<byte[]>[] reading = [.. Enumerable.Range(0, 2).Select(_ => connection.ReadAsync("/large.bin", int.MaxValue, CancellationToken.None))];
            Task<string[]> listing = NamesAsync(connection);
            foreach (byte[] read in await Task.WhenAll(reading).WaitAsync(Patience)) Assert.Equal(large, read);
            Assert.Equal(["a.txt", "large.bin"], await listing);
        }

        // Turned away at most as often as there are ways to try.
        Assert.InRange(shakes.Count(s => !s.Resumed), 0, 6);
        Assert.True(shakes.Count(s => s.Resumed) >= 9);
    }

    [Fact]
    public void EveryLogin_GoesByANameOfItsOwn_ThatIsStillTheServers()
    {
        string[] names = [.. Enumerable.Range(0, 5).Select(i => FtpLine.NameFor("ftp-1.example.com", i, ownName: false))];

        Assert.Equal(["ftp-1.example.com", "Ftp-1.example.com", "fTp-1.example.com", "FTp-1.example.com", "ftP-1.example.com"], names);
        Assert.Equal(Enumerable.Range(0, 200).Count(), Enumerable.Range(0, 200).Select(i => FtpLine.NameFor("ftp.example.com", i, ownName: false)).Distinct(StringComparer.Ordinal).Count());

        // Letters of other languages are another word in the certificate and in the handshake.
        Assert.Equal("xn--mnchen-3ya.example", FtpLine.NameFor("münchen.example", 0, ownName: false));

        // An address has no capitals. It is either as it is or a name that belongs to nobody.
        Assert.Equal("192.0.2.7", FtpLine.NameFor("192.0.2.7", 3, ownName: false));
        Assert.Equal("login3.elio.invalid", FtpLine.NameFor("192.0.2.7", 3, ownName: true));
    }

    [Fact]
    public void ACertificate_IsHeldToTheAddressTheUserGave()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=ftp.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("ftp.example.com");
        names.AddIpAddress(IPAddress.Parse("192.0.2.7"));
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        const SslPolicyErrors Name = SslPolicyErrors.RemoteCertificateNameMismatch;
        const string Unknown = "This device does not know who issued its certificate.", Other = "Its certificate is for another address.";

        Assert.Null(FtpLine.ProblemWith(certificate, SslPolicyErrors.None, "ftp.example.com"));

        // What the system says about the name is about the one the connection was made under.
        Assert.Null(FtpLine.ProblemWith(certificate, Name, "FTP.Example.com"));
        Assert.Null(FtpLine.ProblemWith(certificate, Name, "192.0.2.7"));
        Assert.Equal(Other, FtpLine.ProblemWith(certificate, SslPolicyErrors.None, "www.example.com"));
        Assert.Equal(Other, FtpLine.ProblemWith(certificate, Name, "192.0.2.8"));
        Assert.Equal(Unknown, FtpLine.ProblemWith(certificate, SslPolicyErrors.RemoteCertificateChainErrors, "ftp.example.com"));
        Assert.Equal(Unknown, FtpLine.ProblemWith(certificate, SslPolicyErrors.RemoteCertificateChainErrors | Name, "www.example.com"));
        Assert.NotNull(FtpLine.ProblemWith(null, SslPolicyErrors.RemoteCertificateNotAvailable, "ftp.example.com"));
    }
}
