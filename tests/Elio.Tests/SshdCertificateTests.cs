using System.Globalization;
using System.Text;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.UI;
using Renci.SshNet;

namespace Elio.Tests;

/// <summary>
/// A real sshd that shows host certificates, named by ELIO_TEST_SSHD_CA as host:port:user:password. It is another
/// server than the one of ELIO_TEST_SSHD: the tests change what it shows while they run, so nothing else may use it.
/// </summary>
/// <remarks>
/// The image the other tests run against in CI does, once two of its settings are changed:
/// <code>
/// docker run -d --name elio-test-sshd-ca -p 127.0.0.1:2223:2222 -e PUID=1000 -e PGID=1000 -e USER_NAME=elio
///     -e USER_PASSWORD=elio-integration-password -e PASSWORD_ACCESS=true lscr.io/linuxserver/openssh-server:latest
/// docker exec elio-test-sshd-ca sh -c "cd /config/sshd; sed -i 's/^AllowTcpForwarding no/AllowTcpForwarding yes/' sshd_config;
///     echo 'HostCertificate /config/ssh_host_keys/ssh_host_ed25519_key-cert.pub' >> sshd_config"
/// docker restart elio-test-sshd-ca
/// ELIO_TEST_SSHD_CA='127.0.0.1:2223:elio:elio-integration-password'
///     dotnet test tests/Elio.Tests -c Release --filter "FullyQualifiedName~SshdCertificateTests"
/// </code>
/// The image writes its settings when it first starts, so the second command has to wait a moment for the first. The
/// first setting lets the server be its own jump host. The second names the certificate sshd shows, which need not be
/// there yet: the tests make it. They do so as the user they log in as, which takes a server where sshd runs as that
/// user, as it does in this image.
/// </remarks>
internal static class CertifiedSshd
{
    public const string Variable = "ELIO_TEST_SSHD_CA";

    public static SshdTarget? Target => SshdTarget.Parse(Environment.GetEnvironmentVariable(Variable));
}

/// <summary>Runs only when ELIO_TEST_SSHD_CA names a server; skipped, and saying why, everywhere else.</summary>
internal sealed class CertifiedSshdFactAttribute : FactAttribute
{
    public CertifiedSshdFactAttribute()
    {
        if (CertifiedSshd.Target is null) Skip = $"Set {CertifiedSshd.Variable}=host:port:user:password to run this against a real sshd that shows host certificates.";
    }
}

/// <summary>
/// Host certificates from end to end: OpenSSH's own ssh-keygen makes the authorities and signs, a real sshd shows the
/// certificates, and Elio connects the way it always does. Opt-in, see <see cref="CertifiedSshd"/> for the server.
/// </summary>
public sealed class SshdCertificateTests : TempDataDirectoryTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static SshdTarget Target => CertifiedSshd.Target!;

    /// <summary>The server as a pattern of known_hosts names it.</summary>
    private static string Here => $"[{Target.Host}]:{Target.Port}";

    /// <summary>How ssh-keygen is told to sign a certificate that is good for this server.</summary>
    private static string ForThisServer => $"-h -n {Target.Host}";

    /// <summary>Stands in for the user, who is asked about a key: keeps what was asked and always gives the same answer.</summary>
    private sealed class Questions(bool answer)
    {
        public List<(SshEndpoint Server, HostKeyInfo Key)> Asked { get; } = [];

        public bool Ask(SshEndpoint server, HostKeyInfo key)
        {
            lock (Asked) Asked.Add((server, key));
            return answer;
        }
    }

    /// <summary>
    /// The server, with a folder on it for one test, in which ssh-keygen works. What the server showed before the test
    /// it shows again afterwards.
    /// </summary>
    /// <remarks>
    /// All of it goes over one connection that is open from the start to the end. A test that fails because Elio cannot
    /// get past a certificate could otherwise not have it taken away again, and would leave a server nobody gets into.
    /// </remarks>
    private sealed class CertifyingServer : IDisposable
    {
        private const string HostKey = "/config/ssh_host_keys/ssh_host_ed25519_key";
        private const string Shown = HostKey + "-cert.pub";

        // sshd reads the certificate again when it is told to, and for a moment the old one is still shown, or nobody
        // answers. So this waits until sshd shows what the file holds, or no certificate where there is no file.
        private static readonly string HaveItShown = $$"""
            kill -HUP $(cat /config/sshd.pid) || exit 1
            port=${SSH_CONNECTION##* }
            expected=$(cut -d' ' -f2 {{Shown}} 2>/dev/null)
            for attempt in $(seq 100); do
              shown=$(ssh-keyscan -c -t ed25519 -p $port 127.0.0.1 2>/dev/null | grep -v '^#' | cut -d' ' -f2)
              if [ "$shown" = "$expected" ] && ssh-keyscan -t ed25519 -p $port 127.0.0.1 2>/dev/null | grep -q ' ssh-ed25519 '; then exit 0; fi
              sleep 0.1
            done
            echo 'sshd does not show the certificate it was given' >&2
            exit 1
            """.ReplaceLineEndings("\n");

        private readonly SshClient _connection = new(Target.Host, Target.Port, Target.User, Target.Password);
        private readonly string _folder;

        public CertifyingServer()
        {
            _connection.Connect();

            // The folder is removed at the end, so it has to be one that was made here: without one, nothing goes on.
            string[] told = Run(
                $"folder=$(mktemp -d) && cd $folder && cp {HostKey}.pub host.pub && if [ -e {Shown} ]; then cp {Shown} before; fi && echo $folder && cat host.pub && ssh-keygen -lf host.pub && echo ${{SSH_CONNECTION##* }}").Split('\n');
            (_folder, KeyLine, Fingerprint, InnerPort) = (told[0], told[1], told[2].Split(' ')[1], int.Parse(told[3], CultureInfo.InvariantCulture));
        }

        /// <summary>The server's own key as a line of a .pub file.</summary>
        public string KeyLine { get; }

        /// <summary>The fingerprint of the server's own key as ssh-keygen prints it.</summary>
        public string Fingerprint { get; }

        /// <summary>The port sshd listens on where it runs, which a container shows to the outside under another number.</summary>
        public int InnerPort { get; }

        /// <summary>Makes a key for an authority and gives its public half, as a line of a .pub file.</summary>
        /// <param name="type">The type of key as ssh-keygen is told it.</param>
        public string MakeAuthority(string name, string type = "ed25519") =>
            Run($"cd {_folder} && ssh-keygen -q -t {type} -N '' -C {name} -f {name} && cat {name}.pub").Trim();

        /// <summary>Has an authority sign the server's key, and the server show the certificate.</summary>
        /// <param name="options">What ssh-keygen is told about the certificate: -h for a server, -n for the names, -V for the time.</param>
        public void Certify(string authority, string options) =>
            Run($"cd {_folder} && ssh-keygen -q -s {authority} -I made-by-a-test {options} host.pub && cat host-cert.pub > {Shown} && {HaveItShown}");

        /// <summary>Has the server show a certificate that was made here.</summary>
        public void Show(TestCertificate certificate) =>
            Run($"echo '{certificate.Name} {Convert.ToBase64String(certificate.Build())}' > {Shown} && {HaveItShown}");

        public void ShowNoCertificate() => Run($"rm -f {Shown} && {HaveItShown}");

        public void Dispose()
        {
            using (_connection)
                Run($"cd {_folder} && if [ -e before ]; then cat before > {Shown}; else rm -f {Shown}; fi; cd / && rm -rf {_folder} && {HaveItShown}");
        }

        private string Run(string command)
        {
            using SshCommand ran = _connection.RunCommand(command);
            Assert.True(ran.ExitStatus == 0, $"{command}\n{ran.Error}");
            return ran.Result;
        }
    }

    /// <summary>Trusts this authority for these servers, and no other authority for anything.</summary>
    private static void TrustOnly(string patterns, string authority)
    {
        foreach (HostAuthority earlier in HostAuthorities.Load()) HostAuthorities.Remove(earlier);
        Assert.True(HostAuthorities.Add(HostAuthority.Parse($"@cert-authority {patterns} {authority}")));
    }

    private static Task<CommandResult> SayInAsync(HostKeyPolicy policy, params SshEndpoint[] path) =>
        SshCommandRunner.RunAsync(path.Length > 0 ? path : [Target.Endpoint()], "echo in", policy, CancellationToken.None).WaitAsync(Patience);

    // Connects, and makes sure that the user was asked, once, by the server's own key as OpenSSH prints it, and that
    // a yes opens the connection. Gives what the question said about the certificate.
    private static async Task<string?> QuestionAsync(CertifyingServer server)
    {
        var user = new Questions(answer: true);
        CommandResult result = await SayInAsync(user.Ask);

        Assert.True(result.Succeeded, result.Failure);
        (_, HostKeyInfo key) = Assert.Single(user.Asked);
        Assert.Equal("ssh-ed25519", key.Algorithm);
        Assert.Equal(server.Fingerprint, key.Fingerprint);
        return key.CertificateNote;
    }

    // Without this, a variable written wrongly would quietly skip every test below and the run would still pass.
    [Fact]
    public void Variable_WhenSet_IsUnderstood()
    {
        if (Environment.GetEnvironmentVariable(CertifiedSshd.Variable) is { Length: > 0 } value)
            Assert.True(CertifiedSshd.Target is not null, $"{CertifiedSshd.Variable} is set but is not host:port:user:password: {value.Split(':')[0]}:...");
    }

    [CertifiedSshdFact]
    public async Task CertificateOfATrustedAuthority_LetsEveryKindOfConnectionInWithoutAQuestion()
    {
        using var server = new CertifyingServer();
        var user = new Questions(answer: false);

        // Every type of key an authority can have, each signing the way OpenSSH signs with it.
        foreach ((string name, string type) in new[] { ("a", "rsa -b 2048"), ("b", "ecdsa -b 256"), ("c", "ecdsa -b 384"), ("d", "ecdsa -b 521"), ("e", "ed25519") })
        {
            TrustOnly(Here, server.MakeAuthority(name, type));
            server.Certify(name, ForThisServer);

            CommandResult result = await SayInAsync(user.Ask);
            Assert.True(result.Succeeded, $"{type}: {result.Failure}");
            Assert.Equal("in\n", result.Output);
        }

        using SftpConnection files = await SftpConnection.ConnectAsync([Target.Endpoint()], user.Ask, CancellationToken.None).WaitAsync(Patience);
        Assert.NotEmpty(files.HomeDirectory);
        await using SshTransport shell = await SshTransport.ConnectAsync([Target.Endpoint()], 80, 24, user.Ask, null, CancellationToken.None).WaitAsync(Patience);
        Assert.False(shell.ConnectionLost);

        Assert.Empty(user.Asked);
    }

    [CertifiedSshdFact]
    public async Task CertificateThatDoesNotCount_LeavesTheQuestionAboutTheServersOwnKey()
    {
        using var server = new CertifyingServer();
        string ours = server.MakeAuthority("ours");
        string ourOld = server.MakeAuthority("our-old", "rsa -b 2048");
        string another = server.MakeAuthority("another");

        // Nobody is trusted to vouch for servers, so a certificate is nothing the user has to hear about.
        server.Certify("ours", ForThisServer);
        Assert.Null(await QuestionAsync(server));

        // The authority is not one the user trusts, or not one they trust for this server.
        TrustOnly(Here, another);
        Assert.Contains("signed by an authority that is not trusted on this device", await QuestionAsync(server), StringComparison.Ordinal);
        foreach (string patterns in new[] { Target.Host, $"[{Target.Host}]:{Target.Port + 1}", "*.example.com", $"*,!{Here}" })
        {
            TrustOnly(patterns, ours);
            Assert.Contains($"is trusted for {patterns}, which does not cover {Here}.", await QuestionAsync(server), StringComparison.Ordinal);
        }

        // The authority is trusted for this server, and what it signed is not a certificate for this server now.
        TrustOnly(Here, ours);
        foreach ((string options, string reason) in new[]
        {
            ("-h -n other.example.com", $"It is for other servers and not for {Target.Host}."),
            ("-h", "It does not name the servers it is for."),
            ($"{ForThisServer} -V 20200101:20200102", "It expired on "),
            ($"{ForThisServer} -V 20900101:20910101", "It is not valid before "),
            ($"{ForThisServer} -O critical:made-up@example.com=1", "It has critical options"),
            ($"-n {Target.Host}", "It is a certificate for a user and not for a server."),
        })
        {
            server.Certify("ours", options);
            Assert.Contains(reason, await QuestionAsync(server), StringComparison.Ordinal);
        }

        // An authority that still signs with SHA-1.
        TrustOnly(Here, ourOld);
        server.Certify("our-old", "-t ssh-rsa " + ForThisServer);
        Assert.Contains("It is signed with RSA and SHA-1", await QuestionAsync(server), StringComparison.Ordinal);

        // An authority on a FIDO security key, which the SSH library has no way to verify.
        server.Show(new TestCertificate(TestSshKey.OnASecurityKey(), TestSshKey.PublicOnly(server.KeyLine)) { Principals = [Target.Host] });
        Assert.Contains("signed by an authority that is not trusted on this device", await QuestionAsync(server), StringComparison.Ordinal);
    }

    [CertifiedSshdFact]
    public async Task KeyTheUserTrusted_IsTheSameKeyWithARenewedCertificateWithAnotherAuthoritysAndWithNone()
    {
        using var server = new CertifyingServer();
        server.MakeAuthority("first");
        server.MakeAuthority("second");

        var known = new KnownHosts();
        server.Certify("first", $"{ForThisServer} -z 1");
        CommandResult result = await SayInAsync((endpoint, key) =>
        {
            known.Trust(endpoint.Host, endpoint.Port, key.Algorithm, key.Fingerprint);
            return true;
        });
        Assert.True(result.Succeeded, result.Failure);
        Assert.Equal(server.Fingerprint, known.Fingerprint(Target.Host, Target.Port));

        foreach (Action change in new Action[]
        {
            () => server.Certify("first", $"{ForThisServer} -z 2"),
            () => server.Certify("second", $"{ForThisServer} -z 1"),
            server.ShowNoCertificate,
            () => server.Certify("first", $"{ForThisServer} -z 3"),
        })
        {
            change();
            var statuses = new List<HostKeyStatus>();
            result = await SayInAsync((endpoint, key) =>
            {
                statuses.Add(known.Check(endpoint.Host, endpoint.Port, key.Fingerprint));
                return true;
            });

            Assert.True(result.Succeeded, result.Failure);
            Assert.Equal([HostKeyStatus.Trusted], statuses);
        }
    }

    // The server behind a jump host is reached through a port of this computer's own. What counts is the name the
    // user has for it, and never that of the port, for which any certificate for 127.0.0.1 would do.
    [CertifiedSshdFact]
    public async Task ServerBehindAJumpHost_IsHeldAgainstTheNameTheUserGaveIt()
    {
        using var server = new CertifyingServer();
        string authority = server.MakeAuthority("ours");
        SshEndpoint[] path = [Target.Endpoint(), new SshEndpoint("localhost", server.InnerPort, Target.User, Target.Password)];
        string behind = $"[localhost]:{server.InnerPort}";
        string anyPort = $"[{Target.Host}]:*,[127.0.0.1]:*";

        // Trusted for every port of this computer and of the jump host, and certified as both, but not as "localhost".
        server.Certify("ours", $"{ForThisServer},127.0.0.1");
        foreach ((string patterns, string reason) in new[] { (anyPort, $"which does not cover {behind}."), ($"{anyPort},{behind}", "It is for other servers and not for localhost.") })
        {
            TrustOnly(patterns, authority);
            var asked = new Questions(answer: true);
            CommandResult result = await SayInAsync(asked.Ask, path);

            Assert.True(result.Succeeded, result.Failure);
            (SshEndpoint about, HostKeyInfo key) = Assert.Single(asked.Asked);
            Assert.Equal(("localhost", server.InnerPort), (about.Host, about.Port));
            Assert.Contains(reason, key.CertificateNote, StringComparison.Ordinal);
        }

        server.Certify("ours", $"{ForThisServer},localhost");
        var never = new Questions(answer: false);
        CommandResult both = await SayInAsync(never.Ask, path);

        Assert.True(both.Succeeded, both.Failure);
        Assert.Empty(never.Asked);
    }

    [CertifiedSshdFact]
    public async Task Diagnostics_SayWhatTheCertificateComesTo()
    {
        using var server = new CertifyingServer();
        string authority = server.MakeAuthority("ours");
        string key = $"ssh-ed25519 {server.Fingerprint}";

        server.Certify("ours", ForThisServer);
        Assert.Equal($"{key}\nThe server shows a certificate. No certificate authority is trusted on this device.", await KeyStepAsync());

        TrustOnly(Here, authority);
        Assert.Equal(
            $"{key}\nThe server shows a certificate signed by an authority that is trusted on this device ({Assert.Single(HostAuthorities.Load()).Fingerprint}), so it is trusted without a question.",
            await KeyStepAsync());

        server.Certify("ours", $"{ForThisServer} -V 20200101:20200102");
        Assert.StartsWith($"{key}\nThe server showed a certificate, which was not accepted. It expired on ", await KeyStepAsync(), StringComparison.Ordinal);

        server.ShowNoCertificate();
        Assert.Equal(key, await KeyStepAsync());

        static async Task<string> KeyStepAsync()
        {
            DiagnosticStep step = (await ConnectionDiagnostics.RunAsync(Target.Host, Target.Port, CancellationToken.None).WaitAsync(Patience))[^1];
            Assert.Equal("Host key", step.Name);
            Assert.True(step.Passed, step.Detail);
            return step.Detail;
        }
    }

    // Nobody can be asked while an AI tool works, so a server that is not known is refused, unless an authority the
    // user trusts vouches for it.
    [CertifiedSshdFact]
    public async Task AiTool_ReachesAServerNobodyWasAskedAbout_OnlyThroughATrustedAuthority()
    {
        using var server = new CertifyingServer();
        string authority = server.MakeAuthority("ours");
        server.Certify("ours", ForThisServer);

        using var keys = new TestVaultKeys();
        AppSettings settings = Stores.Settings().Load();
        settings.McpRunCommands = true;
        Stores.Settings().Save(settings);
        HostLibrary library = Stores.Hosts().Load();
        var host = new HostEntry { Name = "Certified", Kind = HostKind.Ssh, Address = Target.Host, Port = Target.Port, User = Target.User, AllowMcpCommands = true };
        library.Hosts.Add(host);
        Stores.Hosts().Save(library);
        new Vault().Set(host.Id, Target.Password);

        (string text, bool failed) = await RunCommandAsync();
        Assert.True(failed, text);
        Assert.Contains("The host key is not known. Connect once first.", text, StringComparison.Ordinal);

        TrustOnly(Here, authority);
        (text, failed) = await RunCommandAsync();
        Assert.False(failed, text);
        Assert.Contains("reached 42", text, StringComparison.Ordinal);
        Assert.Empty(new KnownHosts().Entries);

        TrustOnly("*.example.com", authority);
        (text, failed) = await RunCommandAsync();
        Assert.True(failed, text);
        Assert.Contains($"which does not cover {Here}.", text, StringComparison.Ordinal);

        static async Task<(string Text, bool Failed)> RunCommandAsync()
        {
            string call = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "run_command", arguments = new { server = "Certified", command = "echo reached $((40 + 2))" } } });
            using var output = new MemoryStream();
            Assert.Equal(0, await McpServer.RunAsync(new MemoryStream(Encoding.UTF8.GetBytes(call + "\n")), output).WaitAsync(Patience));

            using JsonDocument answer = JsonDocument.Parse(output.ToArray());
            JsonElement result = answer.RootElement.GetProperty("result");
            return (result.GetProperty("content")[0].GetProperty("text").GetString()!, result.GetProperty("isError").GetBoolean());
        }
    }
}
