using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Elio.Connections;
using Elio.Core;
using Renci.SshNet.Common;

namespace Elio.Tests;

/// <summary>
/// Whole logins in which the server asks questions, over SSH as it goes on the wire, against a pretend server that
/// asks whatever each case needs. Elio's code decides the answers and SSH.NET's carries them, and this is where the
/// two are seen working together: which ways of logging in are tried and in what order, what each question is
/// answered with, what reaches the user, and what a login that goes wrong ends with. The pretend server listens on
/// this computer's loopback address, on a port the system picks, and nothing leaves the machine.
/// </summary>
/// <remarks>
/// The pretend server is not OpenSSH, and nothing here says how OpenSSH with a module for one-time codes behaves.
/// It speaks one key exchange, one kind of host key and one cipher, takes any private key it is shown without
/// looking at the signature, asks what it is told to, and carries a connection on to another port of this computer the
/// way a jump host does, or opens a shell that says nothing: enough to be logged in to, and nothing to copy from.
/// </remarks>
public sealed partial class SshLoginQuestionsTests
{
    private const string Password = "the-password-of-alice";

    // What the user types when asked.
    private const string Typed = "246810";

    // The numbers of the messages the pretend server reads or writes (RFC 4253, 4252, 4256 and 5656).
    private const byte Disconnect = 1;
    private const byte ServiceRequest = 5;
    private const byte ServiceAccept = 6;
    private const byte KexInit = 20;
    private const byte NewKeys = 21;
    private const byte EcdhInit = 30;
    private const byte EcdhReply = 31;
    private const byte LoginRequest = 50;
    private const byte LoginFailure = 51;
    private const byte LoginSuccess = 52;
    private const byte InfoRequest = 60;
    private const byte InfoResponse = 61;
    private const byte ChannelOpen = 90;
    private const byte ChannelOpened = 91;
    private const byte ChannelData = 94;
    private const byte ChannelClose = 97;
    private const byte ChannelRequest = 98;
    private const byte ChannelSuccess = 99;
    private const byte ChannelFailure = 100;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static readonly Round AsksForPassword = new(string.Empty, ("Password: ", false));
    private static readonly Round AsksForCode = new(string.Empty, ("Verification code: ", false));

    /// <summary>What a server asks in one go. SSH lets it put several questions at once, each with its own word on whether the answer may be shown.</summary>
    private sealed record Round(string Instruction, params (string Text, bool Echo)[] Questions);

    /// <summary>How the pretend server takes a login.</summary>
    private sealed class Script
    {
        /// <summary>The ways of logging in that the server names when it turns one down.</summary>
        public string Offers { get; init; } = "password,keyboard-interactive";

        /// <summary>A private key has to be shown before anything is asked, as on a server that wants a key and a code.</summary>
        public bool KeyFirst { get; init; }

        /// <summary>What is asked, one round after the other.</summary>
        public Round[] Rounds { get; init; } = [AsksForPassword, AsksForCode];

        /// <summary>Whether the answers, in the order of the questions, are right. Asked once every round has been answered.</summary>
        public Func<IReadOnlyList<string>, bool> Accepts { get; init; } = _ => true;

        /// <summary>The server says nothing more once it has the last answer.</summary>
        public bool SilentAtTheEnd { get; init; }

        /// <summary>The server ends the connection once it has had this many answers, as OpenSSH does to a login that was wrong too often.</summary>
        public int? HangsUpAfter { get; init; }

        /// <summary>The server is gone without a word once this is done, as every server is when it has waited long enough.</summary>
        public Task? GoneOnce { get; init; }

        /// <summary>What a command it is given says. Null for a server that runs none.</summary>
        public Func<string, string>? Runs { get; init; }

        /// <summary>What the server makes of a Kerberos ticket. Null for one that takes none.</summary>
        public TicketCheck? Tickets { get; init; }
    }

    /// <summary>What the pretend server saw of a login.</summary>
    private sealed class Seen
    {
        /// <summary>The ways of logging in that were tried, in order. "none" is how a client asks what there is.</summary>
        public List<string> Methods { get; } = [];

        /// <summary>The passwords that were sent without being asked for, which is the way of logging in called "password".</summary>
        public List<string> Passwords { get; } = [];

        /// <summary>The answers to the questions, in order.</summary>
        public List<string> Answers { get; } = [];

        /// <summary>What was sent for a login with a ticket.</summary>
        public List<byte[]> Tokens { get; } = [];

        /// <summary>The signature that ends such a login.</summary>
        public byte[]? Signature { get; set; }

        /// <summary>What names this one connection, on both sides.</summary>
        public byte[] SessionId { get; set; } = [];
    }

    /// <summary>What a login ended with, and what the pretend server made of it.</summary>
    /// <param name="After">How long it took until whoever asked for the connection had an answer.</param>
    private sealed record Attempt(Exception? Error, Seen Seen, TimeSpan After);

    /// <summary>Stands in for the window: keeps what it was asked and told, and answers as the case says.</summary>
    private sealed class User
    {
        private int _codesFailed;

        public ConcurrentQueue<LoginQuestion> Asked { get; } = new();

        /// <summary>How often it was told that a login with a one-time code had failed.</summary>
        public int CodesFailed => Volatile.Read(ref _codesFailed);

        public Func<LoginQuestion, CancellationToken, Task<string?>> Answers { get; init; } = (_, _) => Task.FromResult<string?>(Typed);

        public LoginAsker Asker => new()
        {
            Ask = (question, cancellation) =>
            {
                Asked.Enqueue(question);
                return Answers(question, cancellation);
            },
            CodeFailed = () => Interlocked.Increment(ref _codesFailed),
        };
    }

    private static SshEndpoint Login(OneTimeKey? key = null, LoginAsker? asker = null) =>
        new("127.0.0.1", 0, "alice", Password, OneTimeKey: key?.Write(), Asker: asker);

    // A key of its own for every login. Elio keeps count, for the whole program, of the codes it has given out, and
    // a login whose key another test had a code from in the same half minute would wait for the next one.
    private static OneTimeKey FreshKey() => OneTimeKey.Parse(Base32.Encode(RandomNumberGenerator.GetBytes(20)), out _)!;

    // As a server checks a code: against the period it is in, and the one before for a code that was on its way.
    private static bool IsCodeOf(OneTimeKey key, string code)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return code == key.CodeAt(now) || code == key.CodeAt(now - TimeSpan.FromSeconds(key.Period));
    }

    /// <summary>One pretend server. It takes a single connection, on a port of the loopback address that the system picks.</summary>
    private sealed class PretendServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public PretendServer(Script script)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Serving = Task.Run(async () =>
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync();
                await using NetworkStream stream = client.GetStream();
                return await ServeAsync(stream, script);
            });
        }

        public int Port { get; }

        /// <summary>What the server saw, once its connection is over. Never comes for a server nobody connected to.</summary>
        public Task<Seen> Serving { get; }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>A pretend server that stays: it takes any number of connections, also several at a time, and shows each of them the same key.</summary>
    private sealed class StandingServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        /// <param name="shown">What it shows for its key, for a server that is broken. Null for the key itself.</param>
        public StandingServer(Script script, byte[]? shown = null)
        {
            ECParameters key;
            using (var made = ECDsa.Create(ECCurve.NamedCurves.nistP256)) key = made.ExportParameters(true);
            HostKey = new HostKeyInfo(Wire.HostKeyKind, "SHA256:" + Convert.ToBase64String(SHA256.HashData(Wire.KeyBlob(key))).TrimEnd('='));
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true) _ = AnswerAsync(await _listener.AcceptTcpClientAsync());
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    // The test is over.
                }
            });

            async Task AnswerAsync(TcpClient client)
            {
                using (client)
                {
                    await using NetworkStream stream = client.GetStream();
                    await ServeAsync(stream, script, key, shown);
                }
            }
        }

        public int Port { get; }

        public HostKeyInfo HostKey { get; }

        public void Dispose() => _listener.Dispose();
    }

    private static async Task<Attempt> LogInAsync(SshEndpoint login, Script script, TimeSpan? timeout = null, CancellationToken cancellation = default)
    {
        using var server = new PretendServer(script);

        Exception? error = null;
        var clock = Stopwatch.StartNew();
        try
        {
            // The pretend server's key is one it made a moment ago, and is taken as it comes.
            using SshChain chain = await SshChain.OpenAsync([login with { Port = server.Port }], (_, _) => true, timeout ?? Patience, cancellation);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        TimeSpan after = clock.Elapsed;
        return new Attempt(error, await server.Serving.WaitAsync(Patience), after);
    }

    [Fact]
    public async Task ASavedKey_AnswersThePasswordQuestionWithThePassword_AndTheCodeQuestionWithACode()
    {
        OneTimeKey key = FreshKey();
        var script = new Script { Accepts = answers => answers is [Password, string code] && IsCodeOf(key, code) };

        Attempt attempt = await LogInAsync(Login(key), script);

        Assert.Null(attempt.Error);
        Assert.Equal(2, attempt.Seen.Answers.Count);
        Assert.Equal(Password, attempt.Seen.Answers[0]);
        Assert.Matches("^[0-9]{6}$", attempt.Seen.Answers[1]);

        // With a key saved the questions come first, so the plain password is never tried on a server that wants more.
        Assert.Equal(["none", "keyboard-interactive"], attempt.Seen.Methods);
        Assert.Empty(attempt.Seen.Passwords);
    }

    [Fact]
    public async Task QuestionsThatComeTogether_AreEachAnsweredWithTheirOwn()
    {
        OneTimeKey key = FreshKey();
        var script = new Script
        {
            Rounds = [new Round(string.Empty, ("Verification code: ", true), ("Password: ", false))],
            Accepts = answers => answers is [string code, Password] && IsCodeOf(key, code),
        };

        Attempt attempt = await LogInAsync(Login(key), script);

        Assert.Null(attempt.Error);
        Assert.Equal(2, attempt.Seen.Answers.Count);
    }

    [Fact]
    public async Task WithoutAKey_TheQuestionForACodeGoesToTheUser_AndTheirAnswerToTheServer()
    {
        var user = new User();
        var script = new Script
        {
            Rounds = [AsksForPassword, new Round("Two-step login", ("Verification code: ", true))],
            Accepts = answers => answers is [Password, Typed],
        };

        Attempt attempt = await LogInAsync(Login(asker: user.Asker), script);

        Assert.Null(attempt.Error);
        Assert.Equal([Password, Typed], attempt.Seen.Answers);
        Assert.Equal(new LoginQuestion("Verification code:", Echo: true, "Two-step login"), Assert.Single(user.Asked));

        // Without a key the order is the one it always was: the plain password first, which this server turns down.
        Assert.Equal(["none", "password", "keyboard-interactive"], attempt.Seen.Methods);
        Assert.Equal([Password], attempt.Seen.Passwords);
    }

    [Fact]
    public async Task WithoutAKeyOrAnyoneToAsk_TheLoginIsRefused_AndTheQuestionForACodeDoesNotGetThePassword()
    {
        Attempt attempt = await LogInAsync(Login(), new Script());

        Assert.Equal([Password], attempt.Seen.Answers);
        var refused = Assert.IsType<LoginRefusedException>(attempt.Error);
        Assert.False(refused.CodeSent);
        Assert.Equal(L.T("The server asks for a one-time code, and no key for one-time codes is saved for this login."), refused.Message);
    }

    [Fact]
    public async Task WithoutAKeyOrAnyoneToAsk_AQuestionInAnotherLanguageGetsThePassword_AsItAlwaysDid()
    {
        var script = new Script { Rounds = [new Round(string.Empty, ("Mot de passe : ", false))], Accepts = answers => answers is [Password] };

        Attempt attempt = await LogInAsync(Login(), script);

        Assert.Null(attempt.Error);
        Assert.Equal([Password], attempt.Seen.Answers);
    }

    [Fact]
    public async Task ThroughAJumpHost_EachServerIsGivenItsOwnPasswordAndItsOwnCode()
    {
        const string jumpPassword = "the-password-of-the-jump-host";
        const string targetPassword = "the-password-of-the-target";
        OneTimeKey jumpKey = FreshKey();
        OneTimeKey targetKey = FreshKey();
        using var jump = new PretendServer(new Script { Accepts = answers => answers is [jumpPassword, string code] && IsCodeOf(jumpKey, code) });
        using var target = new PretendServer(new Script { Accepts = answers => answers is [targetPassword, string code] && IsCodeOf(targetKey, code) });
        SshEndpoint[] path =
        [
            new("127.0.0.1", jump.Port, "alice", jumpPassword, OneTimeKey: jumpKey.Write()),
            new("127.0.0.1", target.Port, "bob", targetPassword, OneTimeKey: targetKey.Write()),
        ];

        using (await SshChain.OpenAsync(path, (_, _) => true, Patience, CancellationToken.None))
        {
            // Both have let the login in, so each was given what it wanted.
        }

        Seen atJump = await jump.Serving.WaitAsync(Patience);
        Seen atTarget = await target.Serving.WaitAsync(Patience);
        Assert.Equal(jumpPassword, atJump.Answers[0]);
        Assert.Equal(targetPassword, atTarget.Answers[0]);
        Assert.True(IsCodeOf(jumpKey, atJump.Answers[1]) && IsCodeOf(targetKey, atTarget.Answers[1]));
        Assert.Equal((2, 2), (atJump.Answers.Count, atTarget.Answers.Count));

        // And neither saw a password by the other way of sending one.
        Assert.Empty(atJump.Passwords);
        Assert.Empty(atTarget.Passwords);
    }

    [Fact]
    public async Task ThroughAJumpHost_TheUserIsAskedForEachServerApart()
    {
        var atTheJumpHost = new User { Answers = (_, _) => Task.FromResult<string?>("111111") };
        var atTheTarget = new User { Answers = (_, _) => Task.FromResult<string?>("222222") };
        using var jump = new PretendServer(new Script { Accepts = answers => answers is ["one", "111111"] });
        using var target = new PretendServer(new Script { Accepts = answers => answers is ["two", "222222"] });
        SshEndpoint[] path =
        [
            new("127.0.0.1", jump.Port, "alice", "one", Asker: atTheJumpHost.Asker),
            new("127.0.0.1", target.Port, "bob", "two", Asker: atTheTarget.Asker),
        ];

        using (await SshChain.OpenAsync(path, (_, _) => true, Patience, CancellationToken.None))
        {
            Assert.Single(atTheJumpHost.Asked);
            Assert.Single(atTheTarget.Asked);
        }

        Assert.Equal(["one", "111111"], (await jump.Serving.WaitAsync(Patience)).Answers);
        Assert.Equal(["two", "222222"], (await target.Serving.WaitAsync(Patience)).Answers);
    }

    [Fact]
    public async Task AJumpHostThatWantsACode_IsNotGivenTheOneOfTheServerBehindIt()
    {
        OneTimeKey targetKey = FreshKey();
        using var jump = new PretendServer(new Script());
        using var target = new PretendServer(new Script());
        SshEndpoint[] path =
        [
            new("127.0.0.1", jump.Port, "alice", "one"),
            new("127.0.0.1", target.Port, "bob", "two", OneTimeKey: targetKey.Write()),
        ];

        var refused = await Assert.ThrowsAsync<LoginRefusedException>(() => SshChain.OpenAsync(path, (_, _) => true, Patience, CancellationToken.None));

        Assert.Equal(jump.Port, refused.Endpoint.Port);
        Assert.False(refused.CodeSent);
        Assert.Equal(["one"], (await jump.Serving.WaitAsync(Patience)).Answers);

        // The server behind it was never reached.
        Assert.False(target.Serving.IsCompleted);
    }

    [Fact]
    public async Task APrivateKeyFirst_ThenACodeTheUserTypes()
    {
        var user = new User();
        var script = new Script { KeyFirst = true, Rounds = [AsksForCode], Accepts = answers => answers is [Typed] };
        var login = new SshEndpoint("127.0.0.1", 0, "alice", PrivateKeyText: SshKeys.Generate(SshKeyType.Ed25519, "test", null).PrivateKey, Asker: user.Asker);

        Attempt attempt = await LogInAsync(login, script);

        Assert.Null(attempt.Error);
        Assert.Equal(["none", "publickey", "keyboard-interactive"], attempt.Seen.Methods);
        Assert.Equal([Typed], attempt.Seen.Answers);
        Assert.Single(user.Asked);
    }

    [Fact]
    public async Task APrivateKeyFirst_ThenACodeFromTheSavedKey()
    {
        OneTimeKey key = FreshKey();
        var script = new Script { KeyFirst = true, Rounds = [AsksForCode], Accepts = answers => answers is [string code] && IsCodeOf(key, code) };
        var login = new SshEndpoint("127.0.0.1", 0, "alice", PrivateKeyText: SshKeys.Generate(SshKeyType.Ed25519, "test", null).PrivateKey, OneTimeKey: key.Write());

        Attempt attempt = await LogInAsync(login, script);

        Assert.Null(attempt.Error);
        Assert.Equal(["none", "publickey", "keyboard-interactive"], attempt.Seen.Methods);
        Assert.Single(attempt.Seen.Answers);
    }

    [Fact]
    public async Task AUserWhoTakesLongerThanTheTimeout_StillLogsIn()
    {
        // The timeout is what the server is given for each of its steps. It used to be all the time there was for
        // the questions as well, the user's reading and typing included, and this login then failed.
        TimeSpan timeout = TimeSpan.FromSeconds(2);
        TimeSpan typing = TimeSpan.FromSeconds(2.6);
        var user = new User
        {
            Answers = async (_, cancellation) =>
            {
                await Task.Delay(typing, cancellation);
                return Typed;
            },
        };

        Attempt attempt = await LogInAsync(Login(asker: user.Asker), new Script { Accepts = answers => answers is [Password, Typed] }, timeout);

        Assert.Null(attempt.Error);
        Assert.True(attempt.After > timeout, $"Took {attempt.After}.");
    }

    [Fact]
    public async Task AServerThatSaysNothingOnceItHasTheAnswers_IsStillGivenUpOn()
    {
        var script = new Script { SilentAtTheEnd = true };

        Attempt attempt = await LogInAsync(Login(asker: new User().Asker), script, timeout: TimeSpan.FromSeconds(1));

        Assert.IsType<SshOperationTimeoutException>(attempt.Error);
        Assert.Equal([Password, Typed], attempt.Seen.Answers);
        Assert.True(attempt.After < TimeSpan.FromSeconds(10), $"Took {attempt.After}.");
    }

    [Fact]
    public async Task AServerThatHangsUpOnACode_HasRefusedTheLogin()
    {
        // Were it a connection that dropped, a pane or the transfer queue would come back with one code after the other.
        Attempt fromTheKey = await LogInAsync(Login(FreshKey()), new Script { HangsUpAfter = 2 });
        Attempt typed = await LogInAsync(Login(asker: new User().Asker), new Script { HangsUpAfter = 2 });

        foreach (Attempt attempt in new[] { fromTheKey, typed })
        {
            Assert.Equal(2, attempt.Seen.Answers.Count);
            Assert.True(Assert.IsType<LoginRefusedException>(attempt.Error).CodeSent);
        }

        Assert.Contains("key for one-time codes", fromTheKey.Error!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALoginThatFailsAfterACode_IsMadeKnown_HoweverItFailed()
    {
        // This is what stops a pane, which logs in again by itself when its connection drops, from showing a
        // server one wrong code after the other.
        (Script Script, int Told)[] cases =
        [
            (new Script(), 0),
            (new Script { HangsUpAfter = 1 }, 0),
            (new Script { HangsUpAfter = 2 }, 1),
            (new Script { Accepts = _ => false }, 1),
            (new Script { SilentAtTheEnd = true }, 1),
        ];

        foreach ((Script script, int told) in cases)
        {
            var user = new User();
            await LogInAsync(Login(FreshKey(), user.Asker), script, script.SilentAtTheEnd ? TimeSpan.FromSeconds(2) : Patience);

            Assert.Equal(told, user.CodesFailed);
            Assert.Empty(user.Asked);
        }
    }

    [Fact]
    public async Task AJumpHostThatTookItsCode_IsNotToBlameForTheServerBehindIt()
    {
        // The pane goes on trying then, as it always did: the codes are right, and the server may only be starting.
        OneTimeKey jumpKey = FreshKey();
        var atTheJumpHost = new User();
        var atTheTarget = new User();
        using var jump = new PretendServer(new Script());
        using var target = new PretendServer(new Script { HangsUpAfter = 1 });
        SshEndpoint[] path =
        [
            new("127.0.0.1", jump.Port, "alice", "one", OneTimeKey: jumpKey.Write(), Asker: atTheJumpHost.Asker),
            new("127.0.0.1", target.Port, "bob", "two", Asker: atTheTarget.Asker),
        ];

        await Assert.ThrowsAsync<SshConnectionException>(() => SshChain.OpenAsync(path, (_, _) => true, Patience, CancellationToken.None));

        Assert.True(IsCodeOf(jumpKey, (await jump.Serving.WaitAsync(Patience)).Answers[1]));
        Assert.Equal((0, 0), (atTheJumpHost.CodesFailed, atTheTarget.CodesFailed));
    }

    [Fact]
    public async Task AServerThatHangsUpBeforeItWasGivenACode_IsAConnectionThatDropped()
    {
        Attempt attempt = await LogInAsync(Login(FreshKey()), new Script { HangsUpAfter = 1 });

        Assert.IsType<SshConnectionException>(attempt.Error);
        Assert.Equal([Password], attempt.Seen.Answers);
    }

    [Fact]
    public async Task AServerThatStopsWaitingForTheUser_EndsTheLoginAsAClosedQuestionDoes()
    {
        // Nobody is at the window. Taken for a connection that dropped, the question would come back each time.
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takenAway = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var user = new User
        {
            Answers = async (_, cancellation) =>
            {
                await using CancellationTokenRegistration ended = cancellation.Register(() => takenAway.TrySetResult());
                open.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellation);
                return null;
            },
        };

        Attempt attempt = await LogInAsync(Login(asker: user.Asker), new Script { GoneOnce = open.Task });

        var ended = Assert.IsType<OperationCanceledException>(attempt.Error);
        Assert.Equal(L.T("The other side closed the connection."), ended.Message);
        Assert.Equal([Password], attempt.Seen.Answers);
        await takenAway.Task.WaitAsync(Patience);
    }

    [Fact]
    public async Task ASecondLoginThatFindsNoCodeLeft_EndsBeforeTheServerIsShownAUsedOne()
    {
        // Codes that are good for most of a day, so that the next one is far off however long the test takes. Of
        // the two lengths at least one is nowhere near its end.
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int period = new[] { 86400, 80000 }.First(p => p - (now % p) > 600);
        string secret = Base32.Encode(RandomNumberGenerator.GetBytes(20));
        OneTimeKey key = OneTimeKey.Parse($"otpauth://totp/x?secret={secret}&period={period}", out _)!;

        Attempt first = await LogInAsync(Login(key), new Script { Accepts = answers => answers is [Password, string code] && IsCodeOf(key, code) });
        Attempt second = await LogInAsync(Login(key), new Script());

        Assert.Null(first.Error);
        Assert.Equal([Password], second.Seen.Answers);

        // Not a refused login: nothing was sent that could be wrong, so trying again later is right.
        var ended = Assert.IsType<IOException>(second.Error);
        Assert.DoesNotContain(secret, ended.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Each one-time code can be used only once", ended.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AUserWhoGivesUp_EndsTheLogin_AndTheServerGetsNoAnswerToThatQuestion()
    {
        var user = new User { Answers = (_, _) => Task.FromResult<string?>(null) };

        Attempt attempt = await LogInAsync(Login(asker: user.Asker), new Script());

        var given = Assert.IsAssignableFrom<OperationCanceledException>(attempt.Error);
        Assert.Equal(L.T("Login cancelled."), given.Message);
        Assert.Equal([Password], attempt.Seen.Answers);
        Assert.Single(user.Asked);
    }

    [Fact]
    public async Task ALoginEndedFromOutside_WhileAQuestionIsOpen_TakesTheQuestionAway()
    {
        using var cancel = new CancellationTokenSource();
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takenAway = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var user = new User
        {
            // A dialog nobody answers: it goes when its token says the login is over, and not before.
            Answers = (_, cancellation) =>
            {
                var never = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellation.Register(() =>
                {
                    takenAway.TrySetResult();
                    never.TrySetCanceled(cancellation);
                });
                open.TrySetResult();
                return never.Task;
            },
        };

        Task<Attempt> login = LogInAsync(Login(asker: user.Asker), new Script(), cancellation: cancel.Token);
        await open.Task.WaitAsync(Patience);
        await cancel.CancelAsync();
        Attempt attempt = await login;

        Assert.IsAssignableFrom<OperationCanceledException>(attempt.Error);
        await takenAway.Task.WaitAsync(Patience);
        Assert.Equal([Password], attempt.Seen.Answers);
        Assert.True(attempt.After < Patience, $"Took {attempt.After}.");
    }

    [Fact]
    public async Task ARefusedLoginThatSentACodeOfTheKey_SaysToLookAtTheKeyAndTheClock()
    {
        Attempt attempt = await LogInAsync(Login(FreshKey()), new Script { Accepts = _ => false });

        var refused = Assert.IsType<LoginRefusedException>(attempt.Error);
        Assert.True(refused.CodeSent);
        Assert.Equal(L.T("The sign-in was not accepted. Check the user name, the password and the key for one-time codes. The clock of this device has to be right as well."), refused.Message);

        // The plain password is what is left to try once the questions have got nowhere.
        Assert.Equal(["none", "keyboard-interactive", "password"], attempt.Seen.Methods);
        Assert.Equal([Password], attempt.Seen.Passwords);
    }

    [Fact]
    public async Task ARefusedLoginThatSentACodeTheUserTyped_SaysToLookAtTheCode()
    {
        Attempt attempt = await LogInAsync(Login(asker: new User().Asker), new Script { Accepts = _ => false });

        var refused = Assert.IsType<LoginRefusedException>(attempt.Error);
        Assert.True(refused.CodeSent);
        Assert.Equal(L.T("The sign-in was not accepted. Check the user name, the password and the one-time code."), refused.Message);
    }

    [Fact]
    public async Task AServerThatKeepsAsking_IsStopped()
    {
        var script = new Script { Rounds = [.. Enumerable.Repeat(AsksForPassword, 40)] };

        Attempt attempt = await LogInAsync(Login(), script);

        var refused = Assert.IsType<LoginRefusedException>(attempt.Error);
        Assert.Equal(L.T("The server kept asking questions, so the login was stopped."), refused.Message);
        Assert.Equal(LoginAnswers.MostPasswords, attempt.Seen.Answers.Count);
        Assert.All(attempt.Seen.Answers, answer => Assert.Equal(Password, answer));
    }

    [Fact]
    public async Task WhatTheServerWrote_ReachesTheUserAsOnePlainLine()
    {
        // An escape sequence that would clear a terminal, a bell, line breaks, and a mark that turns the direction
        // of writing around: none of it is to reach the dialog.
        var user = new User();
        var script = new Script
        {
            Rounds = [new Round("\u001b[31mNotice\u0007\r\nof the server", ("Last login: never.\r\n\u001b[2K\u202eVerification code: ", false))],
        };

        Attempt attempt = await LogInAsync(Login(asker: user.Asker), script);

        Assert.Null(attempt.Error);
        Assert.Equal(new LoginQuestion("Last login: never. [2KVerification code:", Echo: false, "[31mNotice of the server"), Assert.Single(user.Asked));
        Assert.Equal([Typed], attempt.Seen.Answers);
    }

    /// <summary>
    /// The pretend server, for one connection: the key exchange, and then the login for as long as the client goes
    /// on with it. Whoever is logged in can do two things: be taken on to another port of this computer, and have a shell.
    /// </summary>
    private static async Task<Seen> ServeAsync(NetworkStream stream, Script script, ECParameters? key = null, byte[]? shown = null)
    {
        var seen = new Seen();
        using var wire = new Wire(stream, key, shown);
        using var patience = new CancellationTokenSource();
        var onward = new Dictionary<uint, TcpClient>();
        _ = script.GoneOnce?.ContinueWith(_ => patience.Cancel(), TaskScheduler.Default);

        try
        {
            if (!await wire.ExchangeKeysAsync()) return seen;
            seen.SessionId = wire.SessionId;

            int round = 0;
            while (await wire.ReceiveAsync(patience.Token) is byte[] message)
            {
                var read = new Reader(message);
                switch (read.Byte())
                {
                    case ServiceRequest:
                        await wire.SendAsync(new Writer().Byte(ServiceAccept).Text(read.Text()));
                        break;

                    case LoginRequest:
                        _ = read.Text();
                        _ = read.Text();
                        string method = read.Text();
                        seen.Methods.Add(method);

                        switch (method)
                        {
                            case "publickey" when script.KeyFirst:
                                // Any key will do and its signature is not looked at: the key is not what is tried here.
                                await wire.SendAsync(Refusal("keyboard-interactive", partly: true));
                                break;

                            case "gssapi-with-mic" when script.Tickets is { } tickets:
                                Assert.Equal(1u, read.UInt32());
                                Assert.Equal(TicketCheck.Kerberos, read.Bytes());
                                await wire.SendAsync(new Writer().Byte(TicketResponse).Bytes(tickets.Mechanism));
                                break;

                            case "keyboard-interactive" when script.Rounds.Length > 0:
                                round = 0;
                                await wire.SendAsync(Asking(script.Rounds[0]));
                                break;

                            case "password":
                                // The password comes after a byte that says it is not a change of password.
                                _ = read.Byte();
                                seen.Passwords.Add(read.Text());
                                await wire.SendAsync(Refusal(script.Offers));
                                break;

                            default:
                                await wire.SendAsync(Refusal(script.KeyFirst ? "publickey" : script.Offers));
                                break;
                        }

                        break;

                    // The same number as the answers to questions have. Which of the two it is depends on what was asked for.
                    case TicketToken when seen.Methods[^1] == "gssapi-with-mic":
                        seen.Tokens.Add(read.Bytes());
                        foreach (Writer said in script.Tickets!.Says(seen.Tokens.Count)) await wire.SendAsync(said);
                        break;

                    case TicketSignature:
                        seen.Signature = read.Bytes();
                        await wire.SendAsync(script.Tickets!.Verdict);
                        break;

                    case InfoResponse:
                        for (uint left = read.UInt32(); left > 0; left--) seen.Answers.Add(read.Text());

                        if (script.HangsUpAfter == seen.Answers.Count)
                        {
                            await wire.SendAsync(new Writer().Byte(Disconnect).UInt32(2).Text("Too many authentication failures").Text(string.Empty));
                            return seen;
                        }

                        if (++round < script.Rounds.Length) await wire.SendAsync(Asking(script.Rounds[round]));
                        else if (!script.SilentAtTheEnd) await wire.SendAsync(script.Accepts(seen.Answers) ? new Writer().Byte(LoginSuccess) : Refusal(script.Offers));
                        break;

                    case ChannelOpen:
                        // What kind of channel this is, its number, which is the one used in both directions here, and
                        // how much it takes.
                        string kind = read.Text();
                        uint channel = read.UInt32();
                        _ = read.UInt32();
                        _ = read.UInt32();
                        if (kind != "session")
                        {
                            // A jump host's part: a connection to the port it is told, whose bytes go back and forth.
                            Assert.Equal("direct-tcpip", kind);
                            Assert.Equal("127.0.0.1", read.Text());
                            await (onward[channel] = new TcpClient()).ConnectAsync(IPAddress.Loopback, (int)read.UInt32());
                        }

                        await wire.SendAsync(new Writer().Byte(ChannelOpened).UInt32(channel).UInt32(channel).UInt32(1 << 21).UInt32(1 << 15));
                        if (kind != "session") _ = CarryBackAsync(onward[channel].GetStream(), wire, channel);
                        break;

                    case ChannelRequest:
                        uint asking = read.UInt32();
                        string wanted = read.Text();
                        bool answered = read.Byte() != 0;
                        string? output = wanted == "exec" ? script.Runs?.Invoke(read.Text()) : null;
                        if (answered) await wire.SendAsync(new Writer().Byte(wanted is "pty-req" or "shell" || output is not null ? ChannelSuccess : ChannelFailure).UInt32(asking));
                        if (output is null) break;

                        await wire.SendAsync(new Writer().Byte(ChannelData).UInt32(asking).Text(output));
                        await wire.SendAsync(new Writer().Byte(ChannelRequest).UInt32(asking).Text("exit-status").Flag(false).UInt32(0));
                        await wire.SendAsync(new Writer().Byte(ChannelClose).UInt32(asking));
                        break;

                    case ChannelData:
                        if (onward.TryGetValue(read.UInt32(), out TcpClient? next)) await next.GetStream().WriteAsync(read.Bytes());
                        break;

                    case ChannelClose:
                        // What carries back finds its connection gone then, and says so to the client.
                        uint closed = read.UInt32();
                        if (onward.TryGetValue(closed, out TcpClient? done)) done.Dispose();
                        else await wire.SendAsync(new Writer().Byte(ChannelClose).UInt32(closed));
                        break;

                    case Disconnect:
                        return seen;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The client hung up in the middle of something, or the server has waited long enough. That is how the
            // cases that end badly end.
        }
        finally
        {
            foreach (TcpClient next in onward.Values) next.Dispose();
        }

        return seen;
    }

    // What the server behind a jump host says, on its way to the client, until either hangs up.
    private static async Task CarryBackAsync(NetworkStream from, Wire wire, uint channel)
    {
        byte[] buffer = new byte[16384];
        try
        {
            while (await from.ReadAsync(buffer) is > 0 and int read) await wire.SendAsync(new Writer().Byte(ChannelData).UInt32(channel).Bytes(buffer[..read]));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Closed by the client, or cut off by the server behind.
        }

        try
        {
            await wire.SendAsync(new Writer().Byte(ChannelClose).UInt32(channel));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The connection to the jump host is over as well.
        }
    }

    private static Writer Refusal(string offers, bool partly = false) => new Writer().Byte(LoginFailure).Text(offers).Flag(partly);

    private static Writer Asking(Round round)
    {
        // A name, which servers leave empty, then what is said ahead of the questions, then a language, also empty.
        Writer message = new Writer().Byte(InfoRequest).Text(string.Empty).Text(round.Instruction).Text(string.Empty).UInt32((uint)round.Questions.Length);
        foreach ((string text, bool echo) in round.Questions) message.Text(text).Flag(echo);
        return message;
    }

    /// <summary>
    /// The packets of SSH for the one set of algorithms the pretend server offers: ECDH and ECDSA on the curve
    /// P-256, and AES-GCM, all of which .NET has.
    /// </summary>
    private sealed class Wire(NetworkStream stream, ECParameters? key = null, byte[]? shown = null) : IDisposable
    {
        public const string HostKeyKind = "ecdsa-sha2-nistp256";
        private const string Version = "SSH-2.0-Pretend";
        private const string Cipher = "aes128-gcm@openssh.com";
        private const int TagLength = 16;

        // The packets of several channels must not get into each other.
        private readonly SemaphoreSlim _sending = new(1, 1);

        private AesGcm? _in;
        private AesGcm? _out;
        private byte[] _inNonce = [];
        private byte[] _outNonce = [];

        /// <summary>What names this connection on both sides: the hash of its first key exchange.</summary>
        public byte[] SessionId { get; private set; } = [];

        /// <summary>Everything up to where both sides encrypt. False when the client hung up before that.</summary>
        public async Task<bool> ExchangeKeysAsync()
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(Version + "\r\n"));
            if (await ReadLineAsync() is not string clientVersion) return false;

            // One of each, so that there is nothing to choose. The hash names are never used: this cipher needs none.
            byte[] ownOffer = new Writer().Byte(KexInit).Raw(RandomNumberGenerator.GetBytes(16))
                .Text("ecdh-sha2-nistp256").Text(HostKeyKind)
                .Text(Cipher).Text(Cipher)
                .Text("hmac-sha2-256").Text("hmac-sha2-256")
                .Text("none").Text("none")
                .Text(string.Empty).Text(string.Empty)
                .Flag(false).UInt32(0).ToArray();
            await SendAsync(ownOffer);

            if (await ReceiveAsync() is not byte[] theirOffer || await ReceiveAsync() is not byte[] opening) return false;
            Assert.Equal(KexInit, theirOffer[0]);
            Assert.Equal(EcdhInit, opening[0]);
            byte[] theirPoint = new Reader(opening[1..]).Bytes();

            using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            using var theirs = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = theirPoint[1..33], Y = theirPoint[33..65] },
            });
            byte[] secret = Number(own.DeriveRawSecretAgreement(theirs.PublicKey));
            byte[] ownPoint = Point(own.ExportParameters(false));

            using ECDsa hostKey = key is { } lasting ? ECDsa.Create(lasting) : ECDsa.Create(ECCurve.NamedCurves.nistP256);
            byte[] hostKeyBlob = shown ?? KeyBlob(hostKey.ExportParameters(false));

            // What the server signs and both sides make their keys from: everything said so far, and the secret.
            byte[] hash = SHA256.HashData(new Writer().Text(clientVersion).Text(Version).Bytes(theirOffer).Bytes(ownOffer)
                .Bytes(hostKeyBlob).Bytes(theirPoint).Bytes(ownPoint).Bytes(secret).ToArray());

            SessionId = hash;
            byte[] signed = hostKey.SignData(hash, HashAlgorithmName.SHA256);
            byte[] signature = new Writer().Text(HostKeyKind).Bytes(new Writer().Bytes(Number(signed[..32])).Bytes(Number(signed[32..])).ToArray()).ToArray();

            await SendAsync(new Writer().Byte(EcdhReply).Bytes(hostKeyBlob).Bytes(ownPoint).Bytes(signature));
            await SendAsync(new Writer().Byte(NewKeys));

            // The first exchange's hash is also what names the session, which is why it is in there twice.
            byte[] Derived(char letter) => SHA256.HashData(new Writer().Bytes(secret).Raw(hash).Byte((byte)letter).Raw(hash).ToArray());
            (_out, _outNonce) = (new AesGcm(Derived('D')[..16], TagLength), Derived('B')[..12]);

            if (await ReceiveAsync() is not byte[] theirNewKeys) return false;
            Assert.Equal(NewKeys, theirNewKeys[0]);
            (_in, _inNonce) = (new AesGcm(Derived('C')[..16], TagLength), Derived('A')[..12]);
            return true;
        }

        /// <summary>A key the way a server shows it.</summary>
        public static byte[] KeyBlob(ECParameters key) => new Writer().Text(HostKeyKind).Text("nistp256").Bytes(Point(key)).ToArray();

        public async Task SendAsync(Writer message)
        {
            await _sending.WaitAsync();
            try
            {
                await SendAsync(message.ToArray());
            }
            finally
            {
                _sending.Release();
            }
        }

        private async Task SendAsync(byte[] payload)
        {
            // A packet is its length, the length of its padding, what it says, and at least four bytes of padding
            // up to a whole number of blocks. Under this cipher the length stays readable and is not counted in.
            int block = _out is null ? 8 : 16;
            int counted = (_out is null ? 4 : 0) + 1 + payload.Length;
            int padding = block - (counted % block);
            if (padding < 4) padding += block;

            byte[] length = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)(1 + payload.Length + padding));
            byte[] body = [(byte)padding, .. payload, .. new byte[padding]];

            if (_out is null)
            {
                await stream.WriteAsync((byte[])[.. length, .. body]);
                return;
            }

            byte[] closed = new byte[body.Length];
            byte[] tag = new byte[TagLength];
            _out.Encrypt(_outNonce, body, closed, tag, length);
            Count(_outNonce);
            await stream.WriteAsync((byte[])[.. length, .. closed, .. tag]);
        }

        /// <summary>What the next packet says, or null when the client has hung up.</summary>
        public async Task<byte[]?> ReceiveAsync(CancellationToken patience = default)
        {
            byte[] length = new byte[4];
            if (!await FillAsync(length, patience)) return null;

            int size = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(length), int.MaxValue);
            Assert.InRange(size, 2, 35000);
            byte[] body = new byte[size + (_in is null ? 0 : TagLength)];
            if (!await FillAsync(body, patience)) return null;

            if (_in is not null)
            {
                byte[] opened = new byte[size];
                _in.Decrypt(_inNonce, body.AsSpan(0, size), body.AsSpan(size), opened, length);
                Count(_inNonce);
                body = opened;
            }

            return body[1..(size - body[0])];
        }

        // The line a client says who it is with, without what ends the line. Null when it never came.
        private async Task<string?> ReadLineAsync()
        {
            var line = new List<byte>();
            byte[] one = new byte[1];
            while (await stream.ReadAsync(one) == 1)
            {
                if (one[0] == '\n') return Encoding.ASCII.GetString([.. line]).TrimEnd('\r');
                line.Add(one[0]);
            }

            return null;
        }

        private async Task<bool> FillAsync(byte[] buffer, CancellationToken patience)
        {
            for (int have = 0; have < buffer.Length;)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(have), patience);
                if (read == 0) return false;
                have += read;
            }

            return true;
        }

        // The last eight bytes of the nonce count the packets, in each direction for itself.
        private static void Count(byte[] nonce) =>
            BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), BinaryPrimitives.ReadUInt64BigEndian(nonce.AsSpan(4)) + 1);

        // A point of the curve the way SSH writes it: a four, then its two coordinates.
        private static byte[] Point(ECParameters key) => [4, .. key.Q.X!, .. key.Q.Y!];

        // A number the way SSH writes it: no more bytes than it needs, and a zero in front where it would otherwise read as negative.
        private static byte[] Number(byte[] unsigned) => new BigInteger(unsigned, isUnsigned: true, isBigEndian: true).ToByteArray(isBigEndian: true);

        public void Dispose()
        {
            _in?.Dispose();
            _out?.Dispose();
        }
    }

    /// <summary>Writes a message of SSH: single bytes, numbers of four bytes, and texts with their length in front.</summary>
    private sealed class Writer
    {
        private readonly List<byte> _bytes = [];

        public Writer Byte(byte value)
        {
            _bytes.Add(value);
            return this;
        }

        public Writer Flag(bool value) => Byte(value ? (byte)1 : (byte)0);

        public Writer UInt32(uint value)
        {
            byte[] four = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(four, value);
            return Raw(four);
        }

        /// <summary>Bytes as they are, without their length.</summary>
        public Writer Raw(byte[] value)
        {
            _bytes.AddRange(value);
            return this;
        }

        public Writer Bytes(byte[] value) => UInt32((uint)value.Length).Raw(value);

        public Writer Bytes(Writer value) => Bytes(value.ToArray());

        public Writer Text(string value) => Bytes(Encoding.UTF8.GetBytes(value));

        public byte[] ToArray() => [.. _bytes];
    }

    /// <summary>Reads a message of SSH from where it starts.</summary>
    private sealed class Reader(byte[] message)
    {
        private int _at;

        public byte Byte() => message[_at++];

        public uint UInt32()
        {
            uint value = BinaryPrimitives.ReadUInt32BigEndian(message.AsSpan(_at));
            _at += 4;
            return value;
        }

        public byte[] Bytes()
        {
            int length = (int)UInt32();
            byte[] value = message[_at..(_at + length)];
            _at += length;
            return value;
        }

        public string Text() => Encoding.UTF8.GetString(Bytes());
    }
}
