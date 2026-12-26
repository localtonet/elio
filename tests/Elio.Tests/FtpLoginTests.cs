using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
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
        Ways = target.Ways,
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACertificateNobodyVouchesFor_IsAskedAboutBeforeAnythingSecretIsSent(bool withoutSystem)
    {
        FtpWay[] ways = [new FtpWay(WithoutSystem: withoutSystem)];
        using var server = new FtpServer { Certificate = FtpServer.OwnCertificate };
        server.Put("/a.txt", "a");
        string fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(FtpServer.OwnCertificate.RawData)).TrimEnd('=');

        HostKeyRejectedException rejected = await Assert.ThrowsAsync<HostKeyRejectedException>(() => ConnectAsync(server.Aim(trusts: false, ways: ways)));
        Assert.Equal((fingerprint, "This device does not know who issued its certificate."), (rejected.Key.Fingerprint, rejected.Key.CertificateNote));
        Assert.Equal(["AUTH TLS"], server.Commands);

        HostKeyInfo? asked = null;
        using FtpConnection connection = await ConnectAsync(With(server.Aim(ways: ways), allowUnencrypted: false, trust: (place, key) =>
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileFromSomebodyElse_IsNotTaken(bool withoutSystem)
    {
        using X509Certificate2 other = RdpConnectorTests.MakeCertificate();
        using var server = new FtpServer { Certificate = FtpServer.OwnCertificate, OtherCertificate = other };
        server.Put("/a.txt", "a");
        using FtpConnection connection = await ConnectAsync(server.Aim(ways: [new FtpWay(WithoutSystem: withoutSystem)]));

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

        Assert.StartsWith(DemandsTheSession, error.Message);
        Assert.Equal(OperatingSystem.IsMacOS() ? 2 : 3, tried.Count);
        Assert.All(tried, t => Assert.StartsWith("localhost ", t));
        Assert.All(tried.Skip(1), t => Assert.EndsWith("Tls12", t));

        // It is the files that do not go through. The connection itself is there, and is not what is wrong. Whoever asks for
        // the next one hears the same, and all of that is not gone through again.
        Assert.True(connection.IsConnected);
        tried.Clear();
        Assert.StartsWith(DemandsTheSession, (await Assert.ThrowsAsync<FtpException>(() => NamesAsync(connection))).Message);
        Assert.Single(tried);
    }

    private const string DemandsTheSession = "The server demands that the connection for the files goes on with the encrypted session of the login";

    [Fact]
    public async Task AServerThatWantsTheSession_AndKnowsOnlyTheNewestEncryption_IsNotTakenForGone()
    {
        // Not every system has it.
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) return;

        using var server = new FtpServer { Certificate = FtpServer.OwnCertificate, Speaks = SslProtocols.Tls13, Takes = static _ => false };
        server.Put("/a.txt", "a");
        using FtpConnection connection = await ConnectAsync(server.Aim("localhost", ways: [new FtpWay(), new FtpWay(WithoutSystem: true)]));

        Assert.StartsWith(DemandsTheSession, (await Assert.ThrowsAsync<FtpException>(() => NamesAsync(connection))).Message);

        Assert.True(connection.IsConnected);
        await connection.CreateDirectoryAsync("/new", CancellationToken.None).WaitAsync(Patience);
        Assert.NotNull(server["/new"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSessionOfTheLogin_IsGoneOnWithOnEverySystem(bool onlyWithoutSystem)
    {
        var shakes = new List<FtpHandshake>();
        using var server = new FtpServer
        {
            Certificate = FtpServer.OwnCertificate,
            KeepsSessions = true,
            Takes = shake =>
            {
                lock (shakes) shakes.Add(shake);
                return shake.Resumed;
            },
        };
        byte[] large = RandomNumberGenerator.GetBytes(3_000_000);
        server.Put("/large.bin", new FtpNode { Content = large });
        using FtpConnection connection = await ConnectAsync(server.Aim("localhost", ways: onlyWithoutSystem ? [new FtpWay(WithoutSystem: true)] : null));

        for (int round = 0; round < 3; round++)
        {
            string name = $"/{round}.bin";
            Task<byte[]> reading = connection.ReadAsync("/large.bin", int.MaxValue, CancellationToken.None);
            Task<string[]> listing = NamesAsync(connection);
            Task sending = SendAsync(connection, name, large);
            Assert.Equal(large, await reading.WaitAsync(Patience));
            Assert.Contains("large.bin", await listing);
            await sending.WaitAsync(Patience);
            Assert.Equal(large, server[name]!.Content);
        }

        Assert.True(shakes.Count(s => s.Resumed) >= 9);
        Assert.All(shakes, s => Assert.Equal("localhost", s.Name, ignoreCase: true));
        if (onlyWithoutSystem) Assert.All(shakes, s => Assert.True(s.Resumed));
    }

    // Under Linux the server gives the session away as a ticket, and under Windows it keeps it.
    [Fact]
    public async Task TheSessionThatTheSystemServes_IsGoneOnWithWithoutIt()
    {
        // A Mac's keeps none.
        if (OperatingSystem.IsMacOS()) return;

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
        server.Put("/a.txt", "a");
        using FtpConnection connection = await ConnectAsync(server.Aim(ways: [new FtpWay(WithoutSystem: true)]));

        for (int i = 0; i < 3; i++) Assert.Equal(["a.txt"], await NamesAsync(connection));

        Assert.Equal([true, true, true], shakes.Select(s => s.Resumed));
        Assert.All(shakes, s => Assert.Equal(string.Empty, s.Name));
    }

    // A server does not keep a session for ever. That says nothing about the way it was gone on with.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASessionThatTheServerHasForgotten_TakesAnotherLogin(bool givesUp)
    {
        int refused = 0;
        using FtpServer server = OneFileForEachLogin([], () => refused++);
        server.Put("/large.bin", new FtpNode { Content = new byte[3_000_000] });
        using FtpConnection connection = await ConnectAsync(server.Aim(ways: [new FtpWay()]));

        for (int i = 0; i < 3 * FtpLogins.Most; i++)
        {
            if (givesUp) Assert.Equal(1000, (await connection.ReadAsync("/large.bin", 1000, CancellationToken.None).WaitAsync(Patience)).Length);
            else Assert.Equal(["large.bin"], await NamesAsync(connection));
        }

        Assert.NotEqual(0, refused);
    }

    [Fact]
    public async Task FilesForAnotherServer_AlsoComeWhenASessionWasForgotten()
    {
        int refused = 0;
        using FtpServer from = OneFileForEachLogin([], () => refused++), to = new();
        byte[] content = RandomNumberGenerator.GetBytes(300_000);
        from.Put("/a.bin", new FtpNode { Content = content });
        using FtpConnection source = await ConnectAsync(from.Aim(ways: [new FtpWay()])), target = await ConnectAsync(to.Target);

        for (int i = 0; i < 3 * FtpLogins.Most; i++)
        {
            await using CopySource file = await source.OpenAsync("/a.bin", CancellationToken.None).WaitAsync(Patience);
            await target.ReceiveAsync(file, $"/{i}.bin", static _ => { }, static _ => { }, CancellationToken.None).WaitAsync(Patience);
            Assert.Equal(content, to[$"/{i}.bin"]!.Content);
        }

        Assert.NotEqual(0, refused);
    }

    private static FtpServer OneFileForEachLogin(HashSet<int> seen, Action refused) => new()
    {
        Certificate = FtpServer.OwnCertificate,
        Takes = shake =>
        {
            lock (seen)
            {
                if (seen.Add(shake.Login)) return true;
                refused();
                return false;
            }
        },
    };

    [Fact]
    public async Task AServerThatForgetsEverySession_IsNotAskedWithoutEnd()
    {
        // The first connection of each login is for the permissions of the file that is to be replaced, and the second for the new one.
        int asked = 0;
        var seen = new HashSet<int>();
        using var server = new FtpServer
        {
            Certificate = FtpServer.OwnCertificate,
            KnowsMlsd = false,
            Takes = shake =>
            {
                lock (seen)
                {
                    asked++;
                    return seen.Add(shake.Login);
                }
            },
        };
        server.Put("/a.txt", "old");
        using FtpConnection connection = await ConnectAsync(server.Aim(ways: [new FtpWay()]));

        FtpException error = await Assert.ThrowsAsync<FtpException>(() => SendAsync(connection, "/a.txt", "new"u8.ToArray()).WaitAsync(Patience));

        Assert.StartsWith(DemandsTheSession, error.Message);
        Assert.Equal(2 * (FtpLogins.Most + 1), asked);
        Assert.Equal("old", server.TextOf("/a.txt"));
    }

    private static async Task SendAsync(FtpConnection connection, string path, byte[] content)
    {
        string local = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        await File.WriteAllBytesAsync(local, content);
        try
        {
            await connection.UploadFileAsync(local, path, CancellationToken.None);
        }
        finally
        {
            File.Delete(local);
        }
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
