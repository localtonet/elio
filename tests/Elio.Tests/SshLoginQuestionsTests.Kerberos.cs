using System.ComponentModel;
using System.Net.Security;
using System.Text;
using Elio.Connections;
using Elio.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Tests;

// Logins with a Kerberos ticket against the same pretend server. The ticket is pretend as well: what is looked at is what
// goes over the wire, in which order, and what a login that gets no further goes on with. That a real ticket opens a real
// server is for SshdKerberosTests, which needs both.
public sealed partial class SshLoginQuestionsTests
{
    // RFC 4462. The first two have the numbers of a question and its answers.
    private const byte TicketResponse = 60;
    private const byte TicketToken = 61;
    private const byte TicketError = 64;
    private const byte TicketErrorToken = 65;
    private const byte TicketSignature = 66;

    /// <summary>The pretend server's side of a login with a ticket.</summary>
    private sealed class TicketCheck
    {
        /// <summary>Kerberos 5 by its number, 1.2.840.113554.1.2.2, as RFC 1964 gives it.</summary>
        public static readonly byte[] Kerberos = Convert.FromHexString("06092A864886F712010202");

        /// <summary>The kind of ticket the server says it takes.</summary>
        public byte[] Mechanism { get; init; } = Kerberos;

        /// <summary>What it says to the first token, to the second, and so on.</summary>
        public Func<int, IEnumerable<Writer>> Says { get; init; } = _ => [new Writer().Byte(TicketToken).Bytes("proof of the server"u8.ToArray())];

        /// <summary>What it says to the signature.</summary>
        public Writer Verdict { get; init; } = new Writer().Byte(LoginSuccess);
    }

    /// <summary>A ticket that gives out what it is told to, and signs in a way that shows what was signed.</summary>
    private sealed class PretendTicket : IGssApiContext
    {
        public List<string> Heard { get; } = [];

        /// <summary>What it sends, one after the other. Null where it has nothing: there is no ticket, or the server's proof is not one.</summary>
        public string?[] Tokens { get; init; } = ["proof of the client", string.Empty];

        public bool Signs { get; init; } = true;

        public bool Disposed { get; private set; }

        public bool IsComplete => Heard.Count >= Tokens.Length;

        public byte[]? Next(byte[] serverToken)
        {
            Heard.Add(Encoding.ASCII.GetString(serverToken));
            return Tokens[Heard.Count - 1] is string token ? Encoding.ASCII.GetBytes(token) : null;
        }

        public byte[]? Sign(byte[] data) => Signs ? [.. "signed:"u8, .. data] : null;

        public void Dispose() => Disposed = true;
    }

    private static readonly TicketCheck TakesTickets = new();

    // Logs in through the SSH library alone, with the ticket first and then whatever else a case gives.
    private static async Task<(Exception? Error, Seen Seen, AuthenticationResult? Outcome)> ShowAsync(PretendTicket ticket, Script script, params AuthenticationMethod[] others)
    {
        using var method = new GssApiAuthenticationMethod("alice", () => ticket);
        return await ShowAsync(method, script, others);
    }

    private static async Task<(Exception? Error, Seen Seen, AuthenticationResult? Outcome)> ShowAsync(GssApiAuthenticationMethod method, Script script, params AuthenticationMethod[] others)
    {
        using var server = new PretendServer(script);
        using var client = new SshClient(new ConnectionInfo("127.0.0.1", server.Port, "alice", [method, .. others]) { Timeout = Patience });

        Exception? error = null;
        try
        {
            await Task.Run(client.Connect).WaitAsync(Patience);
        }
        catch (Exception ex)
        {
            error = ex;
        }

        client.Dispose();
        return (error, await server.Serving.WaitAsync(Patience), method.Outcome);
    }

    private static Script TakesATicket(TicketCheck? tickets = null, params Round[] rounds) =>
        new() { Offers = "gssapi-with-mic,password,keyboard-interactive", Tickets = tickets ?? TakesTickets, Rounds = rounds };

    [Fact]
    public async Task ATicket_IsShownInTokens_AndTheSignatureIsOverThisOneConnectionAndUser()
    {
        var ticket = new PretendTicket();

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(ticket, TakesATicket());

        Assert.Null(error);
        Assert.Equal(AuthenticationResult.Success, outcome);
        Assert.Equal(["none", "gssapi-with-mic"], seen.Methods);
        Assert.Equal([string.Empty, "proof of the server"], ticket.Heard);
        Assert.Equal("proof of the client", Encoding.ASCII.GetString(Assert.Single(seen.Tokens)));

        // RFC 4462, section 3.5. With anything else in it, a server could use the login of one connection for another.
        byte[] signed = new Writer().Bytes(seen.SessionId).Byte(LoginRequest).Text("alice").Text("ssh-connection").Text("gssapi-with-mic").ToArray();
        Assert.Equal([.. "signed:"u8, .. signed], seen.Signature!);
        Assert.Equal(32, seen.SessionId.Length);
        Assert.True(ticket.Disposed);
    }

    [Fact]
    public async Task WithoutATicket_TheServerHearsNothingOfIt()
    {
        // The password is taken in answer to the question, since the pretend server turns the plain one down.
        var ticket = new PretendTicket { Tokens = [null] };

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(ticket, TakesATicket(), new PasswordAuthenticationMethod("alice", Password));

        Assert.IsType<SshAuthenticationException>(error);
        Assert.Equal(AuthenticationResult.Failure, outcome);
        Assert.Equal(["none", "password"], seen.Methods);
        Assert.True(ticket.Disposed);
    }

    [Fact]
    public async Task AServerThatTakesNoTickets_IsNotShownOne()
    {
        var ticket = new PretendTicket();

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(ticket, new Script(), new PasswordAuthenticationMethod("alice", Password));

        Assert.IsType<SshAuthenticationException>(error);
        Assert.Null(outcome);
        Assert.Equal(["none", "password"], seen.Methods);
        Assert.Empty(ticket.Heard);
    }

    [Fact]
    public async Task ATicketThatIsTurnedDown_LeavesTheQuestionsAsTheyWere()
    {
        // The messages of the two have the same numbers, so the one has to be cleared away before the other begins.
        var tickets = new TicketCheck { Verdict = Refusal("gssapi-with-mic,password,keyboard-interactive") };
        var questions = new KeyboardInteractiveAuthenticationMethod("alice");
        questions.AuthenticationPrompt += (_, e) =>
        {
            foreach (AuthenticationPrompt prompt in e.Prompts) prompt.Response = Typed;
        };

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(new PretendTicket(), TakesATicket(tickets, AsksForCode), questions);

        Assert.Null(error);
        Assert.Equal(AuthenticationResult.Failure, outcome);
        Assert.Equal(["none", "gssapi-with-mic", "keyboard-interactive"], seen.Methods);
        Assert.Equal([Typed], seen.Answers);
    }

    [Fact]
    public async Task ATicketThatIsOnlyHalfOfALogin_IsFollowedByTheOtherHalf()
    {
        var tickets = new TicketCheck { Verdict = Refusal("keyboard-interactive", partly: true) };
        var questions = new KeyboardInteractiveAuthenticationMethod("alice");
        questions.AuthenticationPrompt += (_, e) =>
        {
            foreach (AuthenticationPrompt prompt in e.Prompts) prompt.Response = Typed;
        };

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(new PretendTicket(), TakesATicket(tickets, AsksForCode), questions);

        Assert.Null(error);
        Assert.Equal(AuthenticationResult.PartialSuccess, outcome);
        Assert.Equal(["none", "gssapi-with-mic", "keyboard-interactive"], seen.Methods);
    }

    [Fact]
    public async Task AServerThatChoosesSomethingElse_IsNotSentTheTicket()
    {
        // The number of SPNEGO, which would let the two sides settle on something that was never offered.
        var tickets = new TicketCheck { Mechanism = Convert.FromHexString("06062B0601050502") };
        var ticket = new PretendTicket();

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(ticket, TakesATicket(tickets), new PasswordAuthenticationMethod("alice", Password));

        Assert.IsType<SshAuthenticationException>(error);
        Assert.Equal(AuthenticationResult.Failure, outcome);
        Assert.Empty(seen.Tokens);
        Assert.Null(seen.Signature);
        Assert.Equal(["none", "gssapi-with-mic", "password"], seen.Methods);
    }

    [Fact]
    public async Task AServerThatSaysWhatIsWrong_IsListenedToUntilItRefuses()
    {
        var tickets = new TicketCheck
        {
            Says = _ =>
            [
                new Writer().Byte(TicketError).UInt32(851968).UInt32(100001).Text("No key table entry").Text(string.Empty),
                new Writer().Byte(TicketErrorToken).Bytes("why"u8.ToArray()),
                Refusal("gssapi-with-mic,password"),
            ],
        };

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(new PretendTicket(), TakesATicket(tickets), new PasswordAuthenticationMethod("alice", Password));

        Assert.IsType<SshAuthenticationException>(error);
        Assert.Equal(AuthenticationResult.Failure, outcome);
        Assert.Null(seen.Signature);
        Assert.Equal(["none", "gssapi-with-mic", "password"], seen.Methods);
    }

    [Fact]
    public async Task AServerThatKeepsSayingWhatIsWrong_IsNotListenedToForEver()
    {
        var tickets = new TicketCheck { Says = _ => Enumerable.Range(0, 200).Select(_ => new Writer().Byte(TicketErrorToken).Bytes("and"u8.ToArray())) };

        (Exception? error, Seen seen, _) = await ShowAsync(new PretendTicket(), TakesATicket(tickets), new PasswordAuthenticationMethod("alice", Password));

        Assert.NotNull(error);
        Assert.Null(seen.Signature);
        Assert.Empty(seen.Passwords);
    }

    [Fact]
    public async Task AnExchangeThatNeverEnds_IsLeftAfterAFewRounds()
    {
        var ticket = new PretendTicket { Tokens = [.. Enumerable.Repeat("more", 1000)] };

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(ticket, TakesATicket(), new PasswordAuthenticationMethod("alice", Password));

        Assert.IsType<SshAuthenticationException>(error);
        Assert.Equal(AuthenticationResult.Failure, outcome);
        Assert.InRange(seen.Tokens.Count, 2, 20);
        Assert.Null(seen.Signature);
        Assert.Equal(["none", "gssapi-with-mic", "password"], seen.Methods);
    }

    [Fact]
    public async Task ATicketWithNothingLeftToSay_ThatIsNotDone_IsLeftAtOnce()
    {
        // Each side would wait for the other until the login times out.
        var ticket = new PretendTicket { Tokens = ["proof of the client", string.Empty, "never sent"] };

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(ticket, TakesATicket(), new PasswordAuthenticationMethod("alice", Password));

        Assert.IsType<SshAuthenticationException>(error);
        Assert.Equal(AuthenticationResult.Failure, outcome);
        Assert.Single(seen.Tokens);
        Assert.Equal(["none", "gssapi-with-mic", "password"], seen.Methods);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AServerWhoseProofIsNotOne_OrALoginThatCannotBeSigned_EndsWithoutASignature(bool proves, bool signs)
    {
        var ticket = new PretendTicket { Tokens = ["proof of the client", proves ? string.Empty : null], Signs = signs };

        (Exception? error, Seen seen, AuthenticationResult? outcome) = await ShowAsync(ticket, TakesATicket(), new PasswordAuthenticationMethod("alice", Password));

        Assert.IsType<SshAuthenticationException>(error);
        Assert.Equal(AuthenticationResult.Failure, outcome);
        Assert.Null(seen.Signature);
        Assert.Equal(["none", "gssapi-with-mic", "password"], seen.Methods);
    }

    // The system's Kerberos when it goes wrong, which it does in more ways than it has words for.

    private static KeyboardInteractiveAuthenticationMethod ThePassword()
    {
        var questions = new KeyboardInteractiveAuthenticationMethod("alice");
        questions.AuthenticationPrompt += (_, e) =>
        {
            foreach (AuthenticationPrompt prompt in e.Prompts) prompt.Response = Password;
        };
        return questions;
    }

    [Theory]
    [InlineData(typeof(Win32Exception))]
    [InlineData(typeof(ArgumentException))]
    [InlineData(typeof(DllNotFoundException))]
    public async Task AKerberosThatCannotBeOpened_LeavesTheLoginToThePassword(Type failure)
    {
        var kerberos = new KerberosLogin(Login(), _ => throw (Exception)Activator.CreateInstance(failure)!);

        (Exception? error, Seen seen, _) = await ShowAsync(kerberos.Method, TakesATicket(TakesTickets, AsksForPassword), ThePassword());

        Assert.Null(error);
        Assert.Equal(["none", "keyboard-interactive"], seen.Methods);
        Assert.Equal([Password], seen.Answers);
        Assert.Contains("Kerberos", kerberos.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AKerberosThatFailsInTheMiddle_LeavesTheLoginToThePassword()
    {
        // One that is gone already answers every call with an error, and not with a status.
        var kerberos = new KerberosLogin(Login(), options =>
        {
            var gone = new NegotiateAuthentication(options);
            gone.Dispose();
            return gone;
        });

        (Exception? error, Seen seen, _) = await ShowAsync(kerberos.Method, TakesATicket(TakesTickets, AsksForPassword), ThePassword());

        Assert.Null(error);
        Assert.Equal(["none", "keyboard-interactive"], seen.Methods);
        Assert.Contains("Kerberos", kerberos.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(OutOfMemoryException))]
    public async Task ALoginThatIsGivenUp_AndAComputerWithoutMemory_EndTheLogin(Type failure)
    {
        var kerberos = new KerberosLogin(Login(), _ => throw (Exception)Activator.CreateInstance(failure)!);

        (Exception? error, Seen seen, _) = await ShowAsync(kerberos.Method, TakesATicket(TakesTickets, AsksForPassword), ThePassword());

        Assert.IsType(failure, error);
        Assert.Empty(seen.Answers);
    }

    // From here on it is Elio that makes the login, with the Kerberos of the computer the tests run on. That one has no
    // ticket for the loopback address, whether or not it has any other.

    [Fact]
    public async Task ElioWithoutATicket_GoesOnWithThePassword()
    {
        Script script = TakesATicket(TakesTickets, AsksForPassword);

        Attempt attempt = await LogInAsync(Login() with { UseKerberos = true }, script);

        Assert.Null(attempt.Error);
        Assert.Equal(["none", "password", "keyboard-interactive"], attempt.Seen.Methods);
    }

    [Fact]
    public async Task ElioWithoutATicketAndWithoutAPassword_SaysWhatIsWrongWithTheTicket()
    {
        Attempt attempt = await LogInAsync(Login() with { UseKerberos = true, Password = null }, TakesATicket());

        var refused = Assert.IsType<LoginRefusedException>(attempt.Error);
        Assert.Contains("Kerberos", refused.Message, StringComparison.Ordinal);
        Assert.Equal(refused.Message, refused.KerberosProblem);
        Assert.Equal(["none"], attempt.Seen.Methods);
    }

    [Fact]
    public async Task ElioAtAServerThatTakesNoTickets_SaysSo_NextToTheUsualWords()
    {
        Attempt attempt = await LogInAsync(Login() with { UseKerberos = true }, new Script { Offers = "password" });

        var refused = Assert.IsType<LoginRefusedException>(attempt.Error);
        Assert.Equal(L.T("The server takes no login with Kerberos."), refused.KerberosProblem);
        Assert.Equal(L.T("The sign-in was not accepted. Check the user name, password or key.") + " " + refused.KerberosProblem, refused.Message);
    }

    [Fact]
    public async Task WithoutKerberosInTheLogin_NothingIsSaidOfIt()
    {
        Attempt attempt = await LogInAsync(Login(), TakesATicket());

        var refused = Assert.IsType<LoginRefusedException>(attempt.Error);
        Assert.Null(refused.KerberosProblem);
        Assert.DoesNotContain("Kerberos", refused.Message, StringComparison.Ordinal);
    }
}
