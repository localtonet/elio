using System.Security.Cryptography;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// The one place every SSH connection asks whether to go on with the key a server shows: when a certificate lets the
/// server through without a question, when the server is left to its plain key, and what is remembered of it. The
/// keys and certificates reach the gate the way a connection hands them over, through the SSH library's own reading.
/// </summary>
public sealed class HostKeyGateTests : TempDataDirectoryTest
{
    private const string Host = "server.example.com";

    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly ulong Second = (ulong)Now.ToUnixTimeSeconds();

    private readonly TestSshKey _authority = TestSshKey.Ed25519();
    private readonly TestSshKey _server = TestSshKey.Ed25519();
    private readonly List<HostKeyInfo> _asked = [];
    private int _listsRead;

    private static SshEndpoint Endpoint(string host = Host, int port = 22) => new(host, port, "someone", "a password");

    private TestCertificate Certificate(TestSshKey? authority = null, TestSshKey? server = null) =>
        new(authority ?? _authority, server ?? _server) { Principals = [Host], ValidAfter = Second - 3600, ValidBefore = Second + 3600 };

    private static HostAuthority Trust(TestSshKey key, string patterns = "*.example.com") => HostAuthority.Parse($"@cert-authority {patterns} {key.Line}");

    // A policy that notes what it is asked and gives the answer it was made with.
    private HostKeyPolicy Answering(bool answer) => (_, key) =>
    {
        _asked.Add(key);
        return answer;
    };

    private HostKeyGate Gate(HostKeyPolicy policy, IReadOnlyList<HostAuthority> authorities, SshEndpoint? endpoint = null, Func<DateTimeOffset>? clock = null) =>
        new(
            endpoint ?? Endpoint(),
            policy,
            () =>
            {
                _listsRead++;
                return authorities;
            },
            clock ?? (() => Now));

    /// <summary>
    /// Trust on first use as the app does it: a key that is known goes through, one that is new or has changed is
    /// asked about, and a yes is remembered.
    /// </summary>
    private sealed class FirstUse(KnownHosts known, Func<HostKeyStatus, bool> answer)
    {
        public List<HostKeyStatus> Asked { get; } = [];

        public bool Decide(SshEndpoint endpoint, HostKeyInfo key)
        {
            HostKeyStatus status = known.Check(endpoint.Host, endpoint.Port, key.Fingerprint);
            if (status == HostKeyStatus.Trusted) return true;

            Asked.Add(status);
            if (!answer(status)) return false;

            known.Trust(endpoint.Host, endpoint.Port, key.Algorithm, key.Fingerprint);
            return true;
        }
    }

    [Fact]
    public void ServerWithACertificateOfATrustedAuthority_IsLetThroughWithoutAQuestion_AndNothingIsRemembered()
    {
        var known = new KnownHosts();
        var firstUse = new FirstUse(known, _ => true);
        HostKeyGate gate = Gate(firstUse.Decide, [Trust(_authority)]);

        bool accepted = gate.Accepts(ShownHostKey.Of(Certificate()));

        Assert.True(accepted);
        Assert.Empty(firstUse.Asked);
        Assert.Null(gate.Rejected);
        Assert.Empty(known.Entries);
        Assert.Empty(new KnownHosts().Entries);
        Assert.False(File.Exists(Path.Combine(DataDirectory, "known-hosts.json")));
    }

    [Fact]
    public void PolicyThatWouldSayNo_IsNotAsked_AboutAServerAnAuthorityVouchesFor()
    {
        HostKeyGate gate = Gate(Answering(false), [Trust(_authority)]);

        Assert.True(gate.Accepts(ShownHostKey.Of(Certificate())));
        Assert.Empty(_asked);
        Assert.Equal(1, _listsRead);
    }

    [Theory]
    [InlineData("ssh-ed25519", "ssh-ed25519")]
    [InlineData("ssh-rsa", "rsa-sha2-512")]
    [InlineData("ecdsa-sha2-nistp256", "ecdsa-sha2-nistp256")]
    [InlineData("ecdsa-sha2-nistp384", "ecdsa-sha2-nistp384")]
    [InlineData("ecdsa-sha2-nistp521", "ecdsa-sha2-nistp521")]
    public void ServerOfEachKeyType_IsVouchedFor_AndOtherwiseAskedAboutByItsPlainKey(string type, string plainAlgorithm)
    {
        TestSshKey server = TestSshKey.OfType(type);

        bool vouchedFor = Gate(Answering(false), [Trust(_authority)]).Accepts(ShownHostKey.Of(Certificate(server: server)));
        bool leftToTheKey = Gate(Answering(false), [Trust(_authority, "*.example.org")]).Accepts(ShownHostKey.Of(Certificate(server: server)));
        bool withoutCertificate = Gate(Answering(false), [Trust(_authority)]).Accepts(ShownHostKey.Of(server));

        Assert.True(vouchedFor);
        Assert.False(leftToTheKey);
        Assert.False(withoutCertificate);

        // With a certificate and without one, the key is asked about under the same name and by the same fingerprint.
        Assert.Equal(2, _asked.Count);
        Assert.All(_asked, key =>
        {
            Assert.Equal(plainAlgorithm, key.Algorithm);
            Assert.Equal(server.Fingerprint, key.Fingerprint);
        });
        Assert.NotNull(_asked[0].CertificateNote);
        Assert.Null(_asked[1].CertificateNote);
    }

    public static TheoryData<string> WaysNotToCount() => new()
    {
        "expired",
        "not yet valid",
        "for another server",
        "for no server",
        "for a user",
        "with a critical option",
        "signed by a stranger",
        "authority trusted for other servers",
        "authority trusted for another port",
        "authority excludes the server",
        "signature of another key",
        "authority on a security key",
        "signature the library cannot verify",
    };

    private (TestCertificate Certificate, HostAuthority[] Authorities, int Port) Case(string way) => way switch
    {
        "expired" => (Certificate() with { ValidBefore = Second }, [Trust(_authority)], 22),
        "not yet valid" => (Certificate() with { ValidAfter = Second + 1 }, [Trust(_authority)], 22),
        "for another server" => (Certificate() with { Principals = ["other.example.com"] }, [Trust(_authority)], 22),
        "for no server" => (Certificate() with { Principals = [] }, [Trust(_authority)], 22),
        "for a user" => (Certificate() with { Type = TestCertificate.UserType }, [Trust(_authority)], 22),
        "with a critical option" => (Certificate() with { CriticalOptions = [("force-command", "true")] }, [Trust(_authority)], 22),
        "signed by a stranger" => (Certificate(authority: TestSshKey.Ed25519()), [Trust(_authority)], 22),
        "authority trusted for other servers" => (Certificate(), [Trust(_authority, "*.example.org")], 22),
        "authority trusted for another port" => (Certificate(), [Trust(_authority)], 2222),
        "authority excludes the server" => (Certificate(), [Trust(_authority, "*,!server.example.com")], 22),
        "signature of another key" => (Certificate(authority: TestSshKey.Ed25519()) with { NamedSigner = _authority.Blob }, [Trust(_authority)], 22),
        "authority on a security key" => (Certificate(authority: TestSshKey.OnASecurityKey()), [Trust(_authority)], 22),

        // What the library lets pass unverified, with the key of a trusted authority written in as the signer.
        "signature the library cannot verify" => (Certificate(authority: TestSshKey.OnASecurityKey()) with { NamedSigner = _authority.Blob }, [Trust(_authority)], 22),
        _ => throw new ArgumentOutOfRangeException(nameof(way), way, "Not one of the cases."),
    };

    /// <summary>
    /// A certificate that does not count never closes the door. The server is asked about exactly as one that showed
    /// no certificate, by its plain key, and whoever is asked is told why the certificate did not count.
    /// </summary>
    [Theory]
    [MemberData(nameof(WaysNotToCount))]
    public void ServerWhoseCertificateDoesNotCount_IsLeftToItsPlainKey_AndThePolicyIsToldWhy(string way)
    {
        (TestCertificate certificate, HostAuthority[] authorities, int port) = Case(way);
        HostKeyGate accepting = Gate(Answering(true), authorities, Endpoint(port: port));
        HostKeyGate refusing = Gate(Answering(false), authorities, Endpoint(port: port));

        bool accepted = accepting.Accepts(ShownHostKey.Of(certificate));
        bool refused = !refusing.Accepts(ShownHostKey.Of(certificate));

        Assert.True(accepted);
        Assert.True(refused);
        Assert.Equal(2, _asked.Count);
        Assert.All(_asked, key =>
        {
            Assert.Equal("ssh-ed25519", key.Algorithm);
            Assert.Equal(_server.Fingerprint, key.Fingerprint);
            Assert.StartsWith(L.T("The server showed a certificate, which was not accepted.") + " ", key.CertificateNote, StringComparison.Ordinal);
        });
        Assert.Null(accepting.Rejected);
        Assert.Equal(_asked[1], refusing.Rejected);
    }

    [Fact]
    public void ServerWithoutACertificate_IsAskedAboutAsEver_AndTheAuthoritiesAreNotEvenRead()
    {
        HostKeyGate gate = Gate(Answering(true), [Trust(_authority, "*")]);

        Assert.True(gate.Accepts(ShownHostKey.Of(_server)));
        Assert.Equal(new HostKeyInfo("ssh-ed25519", _server.Fingerprint), Assert.Single(_asked));
        Assert.Equal(0, _listsRead);
    }

    [Fact]
    public void WhereNoAuthorityIsTrusted_ACertificateChangesNothing_AndNothingIsSaidOfIt()
    {
        Assert.True(Gate(Answering(true), []).Accepts(ShownHostKey.Of(Certificate())));
        Assert.False(Gate(Answering(false), []).Accepts(ShownHostKey.Of(Certificate())));

        Assert.Equal(2, _asked.Count);
        Assert.All(_asked, key => Assert.Equal(new HostKeyInfo("ssh-ed25519", _server.Fingerprint), key));
    }

    /// <summary>
    /// The private port a Localtonet link is reached through is held to one key that Localtonet recorded. No
    /// certificate opens it, whoever signed it and whatever it names.
    /// </summary>
    [Fact]
    public void ServerHeldToOneKeyGivenBeforehand_IsNotVouchedForByAnyAuthority()
    {
        SshEndpoint pinned = Endpoint() with { KeyIsPinned = true };
        HostKeyGate gate = Gate(Answering(false), [Trust(_authority, "*")], pinned);

        Assert.False(gate.Accepts(ShownHostKey.Of(Certificate())));
        Assert.Equal(new HostKeyInfo("ssh-ed25519", _server.Fingerprint), Assert.Single(_asked));
        Assert.Equal(new HostKeyInfo("ssh-ed25519", _server.Fingerprint), gate.Rejected);
        Assert.Equal(0, _listsRead);
    }

    /// <summary>
    /// The name and port a certificate is held against are the ones the user asked to be connected to. That is all
    /// the gate knows of the server, so nothing the server says of itself can take their place.
    /// </summary>
    [Fact]
    public void Certificate_IsHeldAgainstTheNameAndPortTheUserAskedFor()
    {
        HostAuthority[] authorities = [Trust(_authority, "[*.example.com]:2222,elsewhere.example.net")];

        bool asked = Gate(Answering(false), authorities, Endpoint("SERVER.Example.com", 2222)).Accepts(ShownHostKey.Of(Certificate()));
        bool otherPort = Gate(Answering(false), authorities, Endpoint("server.example.com", 22)).Accepts(ShownHostKey.Of(Certificate()));
        bool otherName = Gate(Answering(false), authorities, Endpoint("elsewhere.example.net", 22)).Accepts(ShownHostKey.Of(Certificate()));

        Assert.True(asked);
        Assert.False(otherPort);
        Assert.False(otherName);
        Assert.Equal(2, _asked.Count);
        Assert.Contains("server.example.com", _asked[0].CertificateNote, StringComparison.Ordinal);
        Assert.Equal(
            L.T("The server showed a certificate, which was not accepted.") + " " + L.T("It is for other servers and not for {0}.", "elsewhere.example.net"),
            _asked[1].CertificateNote);
    }

    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(UnauthorizedAccessException))]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(FormatException))]
    [InlineData(typeof(NullReferenceException))]
    public void ListOfAuthoritiesThatCannotBeRead_CountsAsNoAuthority_AndSaysSo(Type failure)
    {
        var gate = new HostKeyGate(Endpoint(), Answering(true), () => throw (Exception)Activator.CreateInstance(failure)!, () => Now);

        Assert.True(gate.Accepts(ShownHostKey.Of(Certificate())));
        HostKeyInfo asked = Assert.Single(_asked);
        Assert.Equal(_server.Fingerprint, asked.Fingerprint);
        Assert.Equal(L.T("The server showed a certificate, which could not be checked."), asked.CertificateNote);
    }

    [Fact]
    public void ListWrittenByANewerElio_CountsAsNoAuthority()
    {
        File.WriteAllText(Path.Combine(DataDirectory, "host-authorities.json"), """{ "SchemaVersion": 2, "Authorities": [] }""");
        var gate = new HostKeyGate(Endpoint(), Answering(false));

        Assert.False(gate.Accepts(ShownHostKey.Of(Certificate())));
        Assert.Equal(L.T("The server showed a certificate, which could not be checked."), Assert.Single(_asked).CertificateNote);
    }

    /// <summary>
    /// The gate a connection gets reads the user's own list and the computer's own clock. The list is read anew for
    /// each certificate, so an authority counts from the moment it is added and no longer once it is removed.
    /// </summary>
    [Fact]
    public void AuthorityOnTheUsersList_CountsFromWhenItIsAdded_AndNoLongerOnceItIsRemoved()
    {
        HostAuthority authority = Trust(_authority);
        ulong today = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        TestCertificate certificate = Certificate() with { ValidAfter = today - 600, ValidBefore = today + 600 };
        TestCertificate expired = Certificate() with { ValidAfter = today - 600, ValidBefore = today - 300 };

        bool before = new HostKeyGate(Endpoint(), Answering(false)).Accepts(ShownHostKey.Of(certificate));
        HostAuthorities.Add(authority);
        bool listed = new HostKeyGate(Endpoint(), Answering(false)).Accepts(ShownHostKey.Of(certificate));
        bool listedButExpired = new HostKeyGate(Endpoint(), Answering(false)).Accepts(ShownHostKey.Of(expired));
        HostAuthorities.Remove(authority);
        bool after = new HostKeyGate(Endpoint(), Answering(false)).Accepts(ShownHostKey.Of(certificate));

        Assert.False(before);
        Assert.True(listed);
        Assert.False(listedButExpired);
        Assert.False(after);
        Assert.Equal(3, _asked.Count);
        Assert.Null(_asked[0].CertificateNote);
        Assert.StartsWith(L.T("The server showed a certificate, which was not accepted."), _asked[1].CertificateNote, StringComparison.Ordinal);
        Assert.Null(_asked[2].CertificateNote);
    }

    /// <summary>
    /// A connection exchanges keys again every so often and the server shows its key again each time. The key the
    /// connection was let through with needs no second decision, or a terminal that is open would be closed when
    /// its server's certificate runs out or its authority is taken off the list.
    /// </summary>
    [Fact]
    public void KeyTheConnectionWasLetThroughWith_NeedsNoSecondDecision_WhenKeysAreExchangedAgain()
    {
        DateTimeOffset clock = Now;
        var authorities = new List<HostAuthority> { Trust(_authority) };
        HostKeyGate gate = Gate(Answering(false), authorities, clock: () => clock);
        TestCertificate certificate = Certificate();

        Assert.True(gate.Accepts(ShownHostKey.Of(certificate)));

        clock = Now.AddDays(1);
        authorities.Clear();

        Assert.True(gate.Accepts(ShownHostKey.Of(certificate)));
        Assert.True(gate.Accepts(ShownHostKey.Of(_server)));
        Assert.Empty(_asked);

        // The next connection is judged as it finds things.
        Assert.False(Gate(Answering(false), authorities, clock: () => clock).Accepts(ShownHostKey.Of(certificate)));
        Assert.Single(_asked);
    }

    [Fact]
    public void AnotherKeyInTheMiddleOfAConnection_IsJudgedLikeAnyKey()
    {
        HostKeyGate gate = Gate(Answering(false), [Trust(_authority)]);
        TestSshKey other = TestSshKey.Ed25519();

        Assert.True(gate.Accepts(ShownHostKey.Of(Certificate())));
        Assert.False(gate.Accepts(ShownHostKey.Of(other)));
        Assert.False(gate.Accepts(ShownHostKey.Of(Certificate(server: other) with { Principals = ["other.example.com"] })));
        Assert.True(gate.Accepts(ShownHostKey.Of(Certificate(server: other))));

        Assert.Equal(2, _asked.Count);
        Assert.All(_asked, key => Assert.Equal(other.Fingerprint, key.Fingerprint));
    }

    [Fact]
    public void KeyThePolicyAccepted_IsNotAskedAboutAgain_AndOneItRefusedIsAskedAboutEachTime()
    {
        HostKeyGate accepting = Gate(Answering(true), []);
        Assert.True(accepting.Accepts(ShownHostKey.Of(_server)));
        Assert.True(accepting.Accepts(ShownHostKey.Of(_server)));
        Assert.True(accepting.Accepts(ShownHostKey.Of(Certificate())));
        Assert.Single(_asked);

        _asked.Clear();
        HostKeyGate refusing = Gate(Answering(false), []);
        Assert.False(refusing.Accepts(ShownHostKey.Of(_server)));
        Assert.False(refusing.Accepts(ShownHostKey.Of(_server)));
        Assert.Equal(2, _asked.Count);
    }

    [Theory]
    [InlineData("ssh-ed25519-cert-v01@openssh.com", "ssh-ed25519")]
    [InlineData("rsa-sha2-512-cert-v01@openssh.com", "rsa-sha2-512")]
    [InlineData("rsa-sha2-256-cert-v01@openssh.com", "rsa-sha2-256")]
    [InlineData("ecdsa-sha2-nistp256-cert-v01@openssh.com", "ecdsa-sha2-nistp256")]
    [InlineData("ssh-ed25519", "ssh-ed25519")]
    [InlineData("rsa-sha2-512", "rsa-sha2-512")]
    [InlineData("", "")]
    [InlineData("-cert-v01@openssh.com", "")]
    [InlineData("ssh-ed25519-CERT-v01@openssh.com", "ssh-ed25519-CERT-v01@openssh.com")]
    [InlineData("ssh-ed25519-cert-v01@openssh.com.example", "ssh-ed25519-cert-v01@openssh.com.example")]
    public void Key_GoesByTheNameItHasWithoutACertificate(string shownUnder, string name) =>
        Assert.Equal(name, HostKeyGate.PlainName(shownUnder));

    /// <summary>
    /// What is remembered of a server is the fingerprint of its public key, also when the key came inside a
    /// certificate. So a server that renews its certificate, gets one from another authority, or stops showing one
    /// is the same server and is not asked about again, and a server whose key changes is caught as ever.
    /// </summary>
    [Fact]
    public void ServerFirstSeenWithACertificate_IsRememberedByItsPlainKey_SoARenewedCertificateIsNotAChangedKey()
    {
        var known = new KnownHosts();
        var firstUse = new FirstUse(known, status => status == HostKeyStatus.Unknown);
        HostKeyGate Connection() => Gate(firstUse.Decide, []);

        // The user trusts no authority, so the first visit is a question like for any new server.
        Assert.True(Connection().Accepts(ShownHostKey.Of(Certificate() with { Serial = 1 })));
        Assert.Equal([HostKeyStatus.Unknown], firstUse.Asked);
        Assert.Equal(_server.Fingerprint, new KnownHosts().Fingerprint(Host, 22));

        // The certificate is renewed, then comes from another authority, then is gone. No question.
        Assert.True(Connection().Accepts(ShownHostKey.Of(Certificate() with { Serial = 2, ValidBefore = Second + 86400 })));
        Assert.True(Connection().Accepts(ShownHostKey.Of(Certificate(authority: TestSshKey.Ecdsa(256)))));
        Assert.True(Connection().Accepts(ShownHostKey.Of(_server)));
        Assert.Equal([HostKeyStatus.Unknown], firstUse.Asked);

        // Another key in the server's place is a changed key, with a certificate as much as without one.
        TestSshKey other = TestSshKey.Ed25519();
        Assert.False(Connection().Accepts(ShownHostKey.Of(Certificate(server: other))));
        Assert.False(Connection().Accepts(ShownHostKey.Of(other)));
        Assert.Equal([HostKeyStatus.Unknown, HostKeyStatus.Changed, HostKeyStatus.Changed], firstUse.Asked);
        Assert.Equal(_server.Fingerprint, new KnownHosts().Fingerprint(Host, 22));
    }

    [Fact]
    public void ServerKnownByItsPlainKey_ThatStartsToShowACertificate_IsTheSameServer()
    {
        var known = new KnownHosts();
        known.Trust(Host, 22, "ssh-ed25519", _server.Fingerprint);
        var firstUse = new FirstUse(known, _ => false);

        Assert.True(Gate(firstUse.Decide, []).Accepts(ShownHostKey.Of(Certificate())));
        Assert.True(Gate(firstUse.Decide, [Trust(TestSshKey.Ed25519(), "*")]).Accepts(ShownHostKey.Of(Certificate())));
        Assert.True(Gate(firstUse.Decide, [Trust(_authority)]).Accepts(ShownHostKey.Of(Certificate() with { ValidBefore = Second })));
        Assert.Empty(firstUse.Asked);
        Assert.Equal(_server.Fingerprint, new KnownHosts().Fingerprint(Host, 22));
    }

    /// <summary>
    /// No Elio ever remembered a server by the fingerprint of its whole certificate: the library has always handed
    /// over the key the certificate is about. So there is no older form to accept in place of the key's own
    /// fingerprint, and none is accepted. A fingerprint of a certificate that got into the known hosts some other
    /// way is not the server's key, and the server is asked about like one whose key changed.
    /// </summary>
    [Fact]
    public void FingerprintOfAWholeCertificate_InTheKnownHosts_IsNotTakenForTheServersKey()
    {
        byte[] sent = Certificate().Build();
        string ofTheCertificate = "SHA256:" + Convert.ToBase64String(SHA256.HashData(sent)).TrimEnd('=');
        var known = new KnownHosts();
        known.Trust(Host, 22, "ssh-ed25519-cert-v01@openssh.com", ofTheCertificate);
        var firstUse = new FirstUse(known, _ => false);

        bool accepted = Gate(firstUse.Decide, []).Accepts(ShownHostKey.Of("ssh-ed25519-cert-v01@openssh.com", sent));

        Assert.False(accepted);
        Assert.Equal([HostKeyStatus.Changed], firstUse.Asked);
        Assert.Equal(ofTheCertificate, new KnownHosts().Fingerprint(Host, 22));
    }

    /// <summary>
    /// An authority vouches for its server each time anew, whatever was remembered of the server before. That is
    /// what OpenSSH does: with a certificate its authority stands behind, the plain keys in known_hosts are not
    /// looked at. What was remembered stays as it was.
    /// </summary>
    [Fact]
    public void AuthorityVouchesForAServer_AlsoWhereAnotherKeyIsRememberedForIt()
    {
        string remembered = TestSshKey.Ed25519().Fingerprint;
        var known = new KnownHosts();
        known.Trust(Host, 22, "ssh-ed25519", remembered);
        var firstUse = new FirstUse(known, _ => false);

        Assert.True(Gate(firstUse.Decide, [Trust(_authority)]).Accepts(ShownHostKey.Of(Certificate())));
        Assert.Empty(firstUse.Asked);
        Assert.Equal(remembered, new KnownHosts().Fingerprint(Host, 22));
    }

    /// <summary>The fingerprint a user is shown and Elio remembers is the one <c>ssh-keygen -lf</c> prints for the server's key.</summary>
    [Fact]
    public void FingerprintAskedAbout_IsTheOneOpenSshPrintsForTheServersKey_WithACertificateAndWithout()
    {
        Gate(Answering(true), []).Accepts(ShownHostKey.Of("ssh-ed25519-cert-v01@openssh.com", OpenSshVectors.Blob(OpenSshVectors.CertificateByEd25519)));
        Gate(Answering(true), []).Accepts(ShownHostKey.Of("ssh-ed25519-cert-v01@openssh.com", OpenSshVectors.Blob(OpenSshVectors.CertificateByRsaSha512)));
        Gate(Answering(true), []).Accepts(ShownHostKey.Of("ssh-ed25519", OpenSshVectors.Blob(OpenSshVectors.HostKey)));

        Assert.Equal(3, _asked.Count);
        Assert.All(_asked, key => Assert.Equal(new HostKeyInfo("ssh-ed25519", OpenSshVectors.HostKeyFingerprint), key));
    }

    [Fact]
    public void CertificateOfOpenSsh_LetsItsServerThrough_WhenItsAuthorityIsTrustedForIt()
    {
        HostAuthority authority = HostAuthority.Parse($"@cert-authority *.example.com,*.internal.example {OpenSshVectors.Ed25519Authority}");
        byte[] certificate = OpenSshVectors.Blob(OpenSshVectors.CertificateByEd25519);
        HostKeyGate For(string host) => Gate(Answering(false), [authority], Endpoint(host));

        Assert.True(For("server.example.com").Accepts(ShownHostKey.Of("ssh-ed25519-cert-v01@openssh.com", certificate)));
        Assert.True(For("DB.internal.example").Accepts(ShownHostKey.Of("ssh-ed25519-cert-v01@openssh.com", certificate)));
        Assert.Empty(_asked);
        Assert.False(For("other.example.com").Accepts(ShownHostKey.Of("ssh-ed25519-cert-v01@openssh.com", certificate)));
        Assert.Single(_asked);
    }

    [Fact]
    public void MessageForWhoeverCannotAsk_SaysWhyTheCertificateDidNotCount()
    {
        var plain = new HostKeyRejectedException(Endpoint(), new HostKeyInfo("ssh-ed25519", _server.Fingerprint));
        var noted = new HostKeyRejectedException(Endpoint(), new HostKeyInfo("ssh-ed25519", _server.Fingerprint) { CertificateNote = "The certificate ran out." });

        Assert.Equal(L.T("The host key is not known. Connect once first."), plain.NotKnownMessage);
        Assert.Equal(L.T("The host key is not known. Connect once first.") + " The certificate ran out.", noted.NotKnownMessage);
    }
}
