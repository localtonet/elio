using Elio.Connections;
using Elio.Core;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Elio.Tests;

/// <summary>
/// What a server asks while logging in: which questions are taken to ask for a one-time code, what of the server's
/// words may be shown, how each question is answered with and without a saved key and with and without someone to
/// ask, and that a code is given out once only. Nothing here connects anywhere: the questions are handed over as a
/// server would send them, and the clock is one the test sets.
/// </summary>
public sealed class LoginQuestionsTests
{
    private const string Password = "the-password-of-alice";
    private const string Secret = "JBSWY3DPEHPK3PXP";

    private static readonly string KeyText = OneTimeKey.Parse(Secret, out _)!.Write();
    private static readonly OneTimeKey Key = OneTimeKey.Read(KeyText)!;

    // Ten seconds into a period of thirty.
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1699999980 + 10);

    /// <summary>A clock the test sets, and a wait that takes no time and moves the clock on instead.</summary>
    private sealed class FakeTime
    {
        public DateTimeOffset Now { get; set; } = Start;

        public List<TimeSpan> Waits { get; } = [];

        /// <summary>Whether a wait moves the clock on by its length, as a real one would.</summary>
        public bool Passes { get; set; } = true;

        /// <summary>What a wait does where it is not simply over at once.</summary>
        public Func<TimeSpan, CancellationToken, Task>? Delay { get; set; }

        public OneTimeCodeTurns Turns() => new(() => Now, (wait, cancellation) =>
        {
            Waits.Add(wait);
            if (Delay is not null) return Delay(wait, cancellation);

            cancellation.ThrowIfCancellationRequested();
            if (Passes) Now += wait;
            return Task.CompletedTask;
        });
    }

    /// <summary>Stands in for the user at the window: remembers what it was asked and answers what the test says.</summary>
    private sealed class Person
    {
        public List<LoginQuestion> Asked { get; } = [];

        public List<CancellationToken> Tokens { get; } = [];

        public List<TimeSpan> Waits { get; } = [];

        public Func<LoginQuestion, CancellationToken, Task<string?>> Reply { get; set; } = (_, _) => Task.FromResult<string?>("246810");

        public LoginAsker Asker => new()
        {
            Ask = (question, cancellation) =>
            {
                Asked.Add(question);
                Tokens.Add(cancellation);
                return Reply(question, cancellation);
            },
            Waiting = Waits.Add,
        };
    }

    private static SshEndpoint Endpoint(string? password = Password, string? key = null, LoginAsker? asker = null) =>
        new("server.example.com", 22, "alice", password, OneTimeKey: key, Asker: asker);

    private static LoginAnswers Answers(FakeTime time, string? password = Password, string? key = null, LoginAsker? asker = null, CancellationToken cancellation = default) =>
        new(Endpoint(password, key, asker), time.Turns(), cancellation);

    // Which questions ask for a one-time code.

    [Theory]
    [InlineData("Verification code: ")]
    [InlineData("verification code:")]
    [InlineData("VERIFICATION CODE: ")]
    [InlineData("Password & verification code: ")]
    [InlineData("Enter Your Microsoft verification code")]
    [InlineData("One-time password (OATH) for `alice': ")]
    [InlineData("One-time password: ")]
    [InlineData("one-time code: ")]
    [InlineData("Enter one-time passcode: ")]
    [InlineData("One Time Password: ")]
    [InlineData("Onetime password:")]
    [InlineData("OTP: ")]
    [InlineData("otp:")]
    [InlineData("Your OTP: ")]
    [InlineData("Enter OTP: ")]
    [InlineData("[OTP Code]: ")]
    [InlineData("TOTP: ")]
    [InlineData("TOTP code for alice: ")]
    [InlineData("otp-md5 498 gr4269 ext, Response: ")]
    [InlineData("Authenticator code: ")]
    [InlineData("Enter the code from your authenticator app: ")]
    [InlineData("Google Authenticator: ")]
    [InlineData("Second Factor: ")]
    [InlineData("Second factor (optional): ")]
    public void AsksForCode_AQuestionForAOneTimeCode_IsOne(string question)
    {
        Assert.True(LoginQuestions.AsksForCode(question));
    }

    [Theory]
    [InlineData("Password: ")]
    [InlineData("password: ")]
    [InlineData("Password:")]
    [InlineData("Password for alice@server.example.com: ")]
    [InlineData("alice@server.example.com's password: ")]
    [InlineData("(alice@server) Password: ")]
    [InlineData("Password for alice@otp.example.com: ")]
    [InlineData("alice@totp-gateway's password: ")]
    [InlineData("Enter OTP password: ")]
    [InlineData("New password: ")]
    [InlineData("Passcode or option (1-3): ")]
    [InlineData("Passcode: ")]
    [InlineData("Enter PASSCODE: ")]
    [InlineData("PIN: ")]
    [InlineData("Token: ")]
    [InlineData("Response: ")]
    [InlineData("Code: ")]
    [InlineData("MFA code: ")]
    [InlineData("YubiKey for `alice': ")]
    [InlineData("First Factor: ")]
    [InlineData("Press ENTER when ready.")]
    [InlineData("footprint: ")]
    [InlineData("hotplug: ")]
    [InlineData("Laptop PIN: ")]
    [InlineData("otpx: ")]
    [InlineData("_otp_: ")]
    [InlineData("authenticators: ")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(": ")]
    public void AsksForCode_AnyOtherQuestion_IsNot(string question)
    {
        Assert.False(LoginQuestions.AsksForCode(question));
    }

    [Theory]
    [InlineData("Mot de passe : ")]
    [InlineData("Mot de passe pour alice : ")]
    [InlineData("Passwort: ")]
    [InlineData("Kennwort für alice: ")]
    [InlineData("Contraseña: ")]
    [InlineData("Senha: ")]
    [InlineData("Wachtwoord: ")]
    [InlineData("Hasło: ")]
    [InlineData("Parola: ")]
    [InlineData("Şifre: ")]
    [InlineData("Пароль: ")]
    [InlineData("Κωδικός πρόσβασης: ")]
    [InlineData("كلمة المرور: ")]
    [InlineData("סיסמה: ")]
    [InlineData("パスワード:")]
    [InlineData("密码：")]
    [InlineData("암호: ")]
    [InlineData("Code de vérification : ")]
    [InlineData("Código de verificación: ")]
    [InlineData("Bestätigungscode: ")]
    [InlineData("Doğrulama kodu: ")]
    [InlineData("Einmalpasswort: ")]
    [InlineData("Mot de passe à usage unique : ")]
    [InlineData("Код подтверждения: ")]
    [InlineData("確認コード:")]
    [InlineData("验证码：")]
    public void AsksForCode_AQuestionInAnotherLanguage_IsNot_SoItGetsThePasswordAsBefore(string question)
    {
        Assert.False(LoginQuestions.AsksForCode(question));
    }

    [Fact]
    public void AsksForCode_DuosQuestion_IsNot_HoweverMuchOfItArrives()
    {
        const string whole = "Duo two-factor login for alice\n\nEnter a passcode or select one of the following options:\n\n 1. Duo Push to XXX-XXX-1234\n 2. Phone call to XXX-XXX-1234\n 3. SMS passcodes to XXX-XXX-1234\n\nPasscode or option (1-3): ";

        Assert.False(LoginQuestions.AsksForCode(whole));
        Assert.False(LoginQuestions.AsksForCode("Duo two-factor login for alice\n\nEnter a passcode or select one of the following options:\n\n 1. Duo Push to XXX-XXX-1234\n\nPasscode or option (1-1): "));
        Assert.False(LoginQuestions.AsksForCode("Passcode or option (1-3): "));
    }

    [Fact]
    public void AsksForCode_OnlyTheLastLineIsTheQuestion()
    {
        // OpenSSH hands on what the login modules print ahead of a question as lines above it.
        Assert.True(LoginQuestions.AsksForCode("Last login failed.\nThere were 2 failed attempts.\nVerification code: "));
        Assert.True(LoginQuestions.AsksForCode("Invalid verification code for alice\r\nVerification code: \r\n"));
        Assert.True(LoginQuestions.AsksForCode("Verification code: \n\n  \n"));

        // A notice that mentions the code does not make the password question under it a question for one.
        Assert.False(LoginQuestions.AsksForCode("Type your password, then your one-time code.\nPassword: "));
        Assert.False(LoginQuestions.AsksForCode("This server asks for a verification code after the password.\r\nPassword for alice: "));
        Assert.False(LoginQuestions.AsksForCode("Verification code\nor something else entirely: "));
    }

    [Fact]
    public void AsksForCode_IsJudgedOnWhatIsLeftAfterCleaning()
    {
        // Marks that take up no room, or colours, cannot hide a question from the rule or dress another one up.
        Assert.True(LoginQuestions.AsksForCode("Veri\u200bfication\u00a0code: "));
        Assert.True(LoginQuestions.AsksForCode("\u001b[1mVerification code:\u001b[0m "));
        Assert.True(LoginQuestions.AsksForCode("O\0T\u0007P: "));
        Assert.False(LoginQuestions.AsksForCode("Pass\u200bword for alice@otp.example.com: "));
    }

    [Fact]
    public void AsksForCode_Nothing_IsNot()
    {
        Assert.False(LoginQuestions.AsksForCode(null));
    }

    [Fact]
    public void AsksForCode_AnyText_NeverThrows()
    {
        const string alphabet = "verification code one-time otp totp authenticator password second factor \r\n\t\0\u200b\u202e\ud83d\ude00\ud800:";
        var random = new Random(4256);
        for (int round = 0; round < 5000; round++)
        {
            char[] text = new char[random.Next(400)];
            for (int i = 0; i < text.Length; i++) text[i] = random.Next(6) == 0 ? (char)random.Next(char.MaxValue + 1) : alphabet[random.Next(alphabet.Length)];
            string asked = new(text);

            Exception? thrown = Record.Exception(() =>
            {
                _ = LoginQuestions.AsksForCode(asked);
                string cleaned = LoginQuestions.Clean(asked);
                Assert.True(cleaned.Length <= LoginQuestions.LongestText);
                Assert.Equal(cleaned, LoginQuestions.Clean(cleaned));
            });
            Assert.True(thrown is null, $"Round {round} threw {thrown?.GetType().Name}: {thrown?.Message}");
        }
    }

    // What of a server's words may be shown.

    // Not theories: what is cleaned away here would otherwise end up in the names of the tests.

    [Fact]
    public void Clean_MakesOneLine_WithSingleSpaces()
    {
        (string? Sent, string Shown)[] cases =
        [
            (null, ""),
            ("", ""),
            ("   ", ""),
            ("\r\n\t", ""),
            ("Verification code: ", "Verification code:"),
            ("  Password:\t", "Password:"),
            ("one\r\ntwo\n\nthree\tfour", "one two three four"),
            ("one\vtwo\fthree", "one two three"),

            // Spaces of other widths and the other ways of ending a line are spaces as well.
            ("a\u00a0b\u2003c\u2028d\u2029e\u0085f\u3000g", "a b c d e f g"),
        ];

        foreach ((string? sent, string shown) in cases) Assert.Equal(shown, LoginQuestions.Clean(sent));
    }

    [Fact]
    public void Clean_LeavesOutWhatIsNotPrinted()
    {
        (string Sent, string Shown)[] cases =
        [
            // What is left of a colour or of clearing the screen is a few harmless characters.
            ("\u001b[2J\u001b[31mPassword:\u0007", "[2J[31mPassword:"),
            ("Pass\0word\b\b\b: ", "Password:"),
            ("\u009bPassword\u009c:", "Password:"),
            ("Pass\u007fword:", "Password:"),

            // The marks that turn the direction of writing around, and the ones that take up no room.
            ("\u202eevil\u202c", "evil"),
            ("\u2066left\u2069 \u061cright\u200e\u200f", "left right"),
            ("a\u200bb\u200cc\u200dd\u2060e\ufefff\u00adg", "abcdefg"),

            // Characters set aside for private use, and ones that are no character.
            ("x\ue000y\uf8ffz", "xyz"),
            ("x\uffffy\ufffez", "xyz"),
        ];

        foreach ((string sent, string shown) in cases) Assert.Equal(shown, LoginQuestions.Clean(sent));
    }

    [Fact]
    public void Clean_KeepsWholeCharactersAndDropsHalves()
    {
        Assert.Equal("code \ud83d\ude00:", LoginQuestions.Clean("code \ud83d\ude00:"));
        Assert.Equal("ab", LoginQuestions.Clean("a\ud83db"));
        Assert.Equal("ab", LoginQuestions.Clean("a\ude00b"));
        Assert.Equal("a", LoginQuestions.Clean("a\ud83d"));
        Assert.Equal("ab", LoginQuestions.Clean("a\ude00\ud83db"));

        // A character from the planes set aside for private use is a pair, and goes as one.
        Assert.Equal("ab", LoginQuestions.Clean("a\udb80\udc00b"));
    }

    [Fact]
    public void Clean_KeepsLettersOfEveryScript()
    {
        Assert.Equal("Contraseña: パスワード 密码 Пароль كلمة", LoginQuestions.Clean("Contraseña: パスワード 密码 Пароль كلمة"));
    }

    [Fact]
    public void Clean_TextLongerThanTheLimit_KeepsItsEnd_WhereTheQuestionIs()
    {
        string sent = new string('a', 300) + " and then the question. Verification code: ";

        string shown = LoginQuestions.Clean(sent);

        Assert.Equal(LoginQuestions.LongestText, shown.Length);
        Assert.StartsWith("…", shown, StringComparison.Ordinal);
        Assert.EndsWith("and then the question. Verification code:", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void Clean_TextOfExactlyTheLimit_IsLeftWhole()
    {
        string sent = new('a', LoginQuestions.LongestText);

        Assert.Equal(sent, LoginQuestions.Clean(sent));
        Assert.Equal(LoginQuestions.LongestText, LoginQuestions.Clean(sent + "b").Length);
        Assert.StartsWith("…", LoginQuestions.Clean(sent + "b"), StringComparison.Ordinal);
    }

    [Fact]
    public void Clean_ACutNeverSplitsACharacter()
    {
        // The cut falls on the second half of a character here, whichever way the count comes out.
        foreach (string lead in new[] { string.Empty, "x" })
        {
            string shown = LoginQuestions.Clean(lead + string.Concat(Enumerable.Repeat("\ud83d\ude00", 150)));

            Assert.True(shown.Length <= LoginQuestions.LongestText);
            Assert.StartsWith("…", shown, StringComparison.Ordinal);
            for (int i = 1; i < shown.Length; i += 2)
            {
                Assert.True(char.IsHighSurrogate(shown[i]) && char.IsLowSurrogate(shown[i + 1]), $"Half a character at {i}.");
            }
        }
    }

    [Fact]
    public void Clean_AMegabyteOfNothing_IsNothing()
    {
        Assert.Equal(string.Empty, LoginQuestions.Clean(new string('\0', 1 << 20)));
        Assert.Equal(string.Empty, LoginQuestions.Clean(new string('\n', 1 << 20)));
    }

    // How each question is answered.

    [Fact]
    public void AnswerTo_ACodeQuestion_WithASavedKey_GetsTheCodeOfThisMoment()
    {
        var time = new FakeTime();
        var person = new Person();
        using LoginAnswers answers = Answers(time, key: KeyText, asker: person.Asker);

        string answer = answers.AnswerTo("Verification code: ");

        Assert.Equal(Key.CodeAt(Start), answer);
        Assert.Empty(person.Asked);
        Assert.Empty(time.Waits);
        Assert.True(answers.HasKey);
        Assert.True(answers.CodeSent);
    }

    [Fact]
    public void AnswerTo_ACodeQuestion_WithASavedKeyAndNobodyToAsk_GetsTheCodeToo()
    {
        var time = new FakeTime();
        using LoginAnswers answers = Answers(time, key: KeyText);

        Assert.Equal(Key.CodeAt(Start), answers.AnswerTo("One-time password (OATH) for `alice': "));
    }

    [Fact]
    public void AnswerTo_ACodeQuestion_WithoutAKey_GoesToTheUser_InTheServersCleanedWords()
    {
        var person = new Person();
        using LoginAnswers answers = Answers(new FakeTime(), asker: person.Asker);

        string answer = answers.AnswerTo("Welcome.\n\u001b[1mVerification code:\u001b[0m ", echo: true, instruction: "Two-step login");

        Assert.Equal("246810", answer);
        LoginQuestion asked = Assert.Single(person.Asked);
        Assert.Equal(new LoginQuestion("Welcome. [1mVerification code:[0m", true, "Two-step login"), asked);
        Assert.False(answers.HasKey);
        Assert.True(answers.CodeSent);
    }

    [Fact]
    public void AnswerTo_ACodeQuestion_PassesOnWhetherTheAnswerMayBeShown()
    {
        var person = new Person();
        using LoginAnswers answers = Answers(new FakeTime(), asker: person.Asker);

        answers.AnswerTo("Verification code: ", echo: false);
        answers.AnswerTo("Verification code: ", echo: true);

        Assert.Equal([false, true], person.Asked.Select(q => q.Echo));
    }

    [Fact]
    public void AnswerTo_ACodeQuestion_WithoutAKeyAndWithNobodyToAsk_EndsTheLogin_AndDoesNotGetThePassword()
    {
        using LoginAnswers answers = Answers(new FakeTime());

        Assert.Equal(Password, answers.AnswerTo("Password: "));
        Assert.Throws<SshAuthenticationException>(() => answers.AnswerTo("Verification code: "));

        Assert.False(answers.CodeSent);
        Assert.Equal(L.T("The server asks for a one-time code, and no key for one-time codes is saved for this login."), answers.Refusal);
    }

    [Theory]
    [InlineData("Password: ")]
    [InlineData("Password for alice@server.example.com: ")]
    [InlineData("Passcode or option (1-3): ")]
    [InlineData("Mot de passe : ")]
    [InlineData("パスワード:")]
    [InlineData("Code de vérification : ")]
    [InlineData("")]
    public void AnswerTo_AnyOtherQuestion_GetsThePassword_WhateverElseIsThere(string question)
    {
        var time = new FakeTime();
        var person = new Person();

        using LoginAnswers plain = Answers(time);
        using LoginAnswers withKey = Answers(time, key: KeyText);
        using LoginAnswers withPerson = Answers(time, asker: person.Asker);
        using LoginAnswers withBoth = Answers(time, key: KeyText, asker: person.Asker);

        foreach (LoginAnswers answers in new[] { plain, withKey, withPerson, withBoth })
        {
            Assert.Equal(Password, answers.AnswerTo(question));
            Assert.False(answers.CodeSent);
        }

        Assert.Empty(person.Asked);
        Assert.Empty(time.Waits);
    }

    [Fact]
    public void AnswerTo_NeverGivesAServerTheKeyItself()
    {
        string[] questions = ["Password: ", "Verification code: ", "Key for one-time codes: ", "otpauth: ", "Secret: ", "OTP: ", "Enter your key: "];

        foreach (string question in questions)
        {
            // A login of its own for each question, since one login does not answer this many.
            using LoginAnswers answers = Answers(new FakeTime(), key: KeyText);
            string answer = answers.AnswerTo(question);

            Assert.DoesNotContain(Secret, answer, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("otpauth", answer, StringComparison.OrdinalIgnoreCase);
            Assert.True(answer == Password || (answer.Length == 6 && answer.All(char.IsAsciiDigit)), "A server gets the password or a code, and nothing else.");
        }
    }

    [Fact]
    public void AnswerTo_AQuestionThatNothingAnswers_EndsTheLogin_RatherThanAnsweringWithNothing()
    {
        // A login with a private key, where the server asks for a password nobody has.
        var person = new Person();
        using LoginAnswers answers = Answers(new FakeTime(), password: null, key: KeyText, asker: person.Asker);

        Assert.Throws<SshAuthenticationException>(() => answers.AnswerTo("Password: "));
        Assert.Empty(person.Asked);
    }

    [Fact]
    public void AnswerTo_ACodeQuestion_WithoutAPassword_IsStillAnswered()
    {
        // The same login, asked for what it has: the key's code, or the user's.
        var person = new Person();
        using LoginAnswers withKey = Answers(new FakeTime(), password: null, key: KeyText);
        using LoginAnswers withPerson = Answers(new FakeTime(), password: null, asker: person.Asker);

        Assert.Equal(Key.CodeAt(Start), withKey.AnswerTo("Verification code: "));
        Assert.Equal("246810", withPerson.AnswerTo("Verification code: "));
    }

    [Fact]
    public void AnswerTo_TheUserGivingUp_EndsTheLogin()
    {
        var person = new Person { Reply = (_, _) => Task.FromResult<string?>(null) };
        using LoginAnswers answers = Answers(new FakeTime(), asker: person.Asker);

        var given = Assert.Throws<OperationCanceledException>(() => answers.AnswerTo("Verification code: "));

        Assert.Equal(L.T("Login cancelled."), given.Message);
        Assert.False(answers.CodeSent);
    }

    [Fact]
    public void AnswerTo_AnEmptyAnswer_IsAnAnswer()
    {
        // Some servers take an empty answer to mean "send me a code another way". Only closing the question gives up.
        var person = new Person { Reply = (_, _) => Task.FromResult<string?>(string.Empty) };
        using LoginAnswers answers = Answers(new FakeTime(), asker: person.Asker);

        Assert.Equal(string.Empty, answers.AnswerTo("Verification code: "));
    }

    [Fact]
    public async Task AnswerTo_TheLoginEndingFromOutside_LetsGoOfAQuestionNobodyAnswers()
    {
        using var outside = new CancellationTokenSource();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var person = new Person
        {
            Reply = (_, _) =>
            {
                asked.SetResult();
                return new TaskCompletionSource<string?>().Task;
            },
        };
        using LoginAnswers answers = Answers(new FakeTime(), asker: person.Asker, cancellation: outside.Token);

        Task<string> answering = Task.Run(() => answers.AnswerTo("Verification code: "));
        await asked.Task.WaitAsync(Fuzz.Patience);
        Assert.False(answering.IsCompleted);
        outside.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answering.WaitAsync(Fuzz.Patience));

        // The window is told as well, so that the question does not stay on screen.
        Assert.True(Assert.Single(person.Tokens).IsCancellationRequested);
    }

    [Theory]
    [InlineData("Password:")]
    [InlineData("Verification code:")]
    public void AnswerTo_ALoginThatWasGivenUp_IsToldNothingMore(string question)
    {
        // SSH.NET cannot be stopped in the middle of a login. What the server asks after the user has given up gets
        // neither the password nor a code.
        using var gaveUp = new CancellationTokenSource();
        using LoginAnswers answers = Answers(new FakeTime(), key: KeyText, cancellation: gaveUp.Token);
        gaveUp.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => answers.AnswerTo(question));
        Assert.False(answers.CodeSent);
    }

    [Fact]
    public async Task Dispose_LetsGoOfAQuestionNobodyAnswers()
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var person = new Person
        {
            Reply = (_, _) =>
            {
                asked.SetResult();
                return new TaskCompletionSource<string?>().Task;
            },
        };
        LoginAnswers answers = Answers(new FakeTime(), asker: person.Asker);

        Task<string> answering = Task.Run(() => answers.AnswerTo("Verification code: "));
        await asked.Task.WaitAsync(Fuzz.Patience);
        answers.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answering.WaitAsync(Fuzz.Patience));
        Assert.True(Assert.Single(person.Tokens).IsCancellationRequested);
    }

    [Fact]
    public void AnswerTo_AServerThatKeepsAskingForThePassword_IsStopped()
    {
        // The same wrong password over and over is what gets an account locked.
        using LoginAnswers answers = Answers(new FakeTime());

        for (int i = 0; i < LoginAnswers.MostPasswords; i++) Assert.Equal(Password, answers.AnswerTo("Password: "));

        Assert.Throws<SshAuthenticationException>(() => answers.AnswerTo("Password: "));
        Assert.Equal(L.T("The server kept asking questions, so the login was stopped."), answers.Refusal);

        // And it stays stopped, whatever words the server finds for the question.
        Assert.Throws<SshAuthenticationException>(() => answers.AnswerTo("Mot de passe : "));
    }

    [Fact]
    public void AnswerTo_AServerThatKeepsAskingTheUser_IsStopped()
    {
        var person = new Person();
        using LoginAnswers answers = Answers(new FakeTime(), asker: person.Asker);

        for (int i = 0; i < LoginAnswers.MostQuestions; i++) answers.AnswerTo("Verification code: ");

        Assert.Throws<SshAuthenticationException>(() => answers.AnswerTo("Verification code: "));
        Assert.Equal(L.T("The server kept asking questions, so the login was stopped."), answers.Refusal);
        Assert.Equal(LoginAnswers.MostQuestions, person.Asked.Count);
    }

    [Fact]
    public void AnswerTo_AServerThatKeepsAskingForCodes_GetsTwo_AndThenTheLoginIsStopped()
    {
        var time = new FakeTime();
        var person = new Person();
        using LoginAnswers answers = Answers(time, key: KeyText, asker: person.Asker);

        string[] codes = [.. Enumerable.Range(0, LoginAnswers.MostCodes).Select(_ => answers.AnswerTo("Verification code: "))];

        Assert.Equal(2, codes.Distinct().Count());
        Assert.Throws<SshAuthenticationException>(() => answers.AnswerTo("Verification code: "));
        Assert.Equal(L.T("The server kept asking for a one-time code. Check the key saved for it and the clock of this device."), answers.Refusal);
        Assert.Single(time.Waits);

        // The user is not asked in the key's place.
        Assert.Empty(person.Asked);
    }

    [Fact]
    public void Asking_IsSoOnlyWhileAQuestionIsWithTheUser()
    {
        LoginAnswers? answers = null;
        var during = new List<bool>();
        var person = new Person
        {
            Reply = (_, _) =>
            {
                during.Add(answers!.Asking);
                return Task.FromResult<string?>("246810");
            },
        };
        using (answers = Answers(new FakeTime(), asker: person.Asker))
        {
            Assert.False(answers.Asking);
            answers.AnswerTo("Password: ");
            answers.AnswerTo("Verification code: ");

            Assert.Equal([true], during);
            Assert.False(answers.Asking);
        }
    }

    [Fact]
    public void AnswerTo_ASecondCodeInTheSamePeriod_WaitsForTheNextOne_AndSaysSo()
    {
        var time = new FakeTime();
        var person = new Person();
        using LoginAnswers answers = Answers(time, key: KeyText, asker: person.Asker);

        string first = answers.AnswerTo("Verification code: ");
        string second = answers.AnswerTo("Verification code: ");

        Assert.Equal(Key.CodeAt(Start), first);
        Assert.Equal(Key.CodeAt(Start.AddSeconds(30)), second);
        Assert.NotEqual(first, second);

        // Twenty seconds are left of the period, and one more for a server whose clock is a moment behind.
        Assert.Equal([TimeSpan.FromSeconds(21)], time.Waits);
        Assert.Equal([TimeSpan.FromSeconds(21)], person.Waits);
    }

    [Fact]
    public void AnswerTo_AWaitForTheNextCode_EndsWhenTheLoginDoes()
    {
        using var outside = new CancellationTokenSource();
        var time = new FakeTime
        {
            Delay = (_, cancellation) =>
            {
                outside.Cancel();
                return Task.FromCanceled(cancellation);
            },
        };
        using LoginAnswers answers = Answers(time, key: KeyText, cancellation: outside.Token);
        answers.AnswerTo("Verification code: ");

        Assert.ThrowsAny<OperationCanceledException>(() => answers.AnswerTo("Verification code: "));
    }

    [Fact]
    public void AKeyThatCannotBeRead_IsNoKey()
    {
        var person = new Person();
        using LoginAnswers answers = Answers(new FakeTime(), key: "not a key at all", asker: person.Asker);

        Assert.False(answers.HasKey);
        Assert.Equal("246810", answers.AnswerTo("Verification code: "));
        Assert.Single(person.Asked);
    }

    [Fact]
    public void Refusal_SaysWhatToLookAt_WhenACodeWasPartOfTheLogin()
    {
        var person = new Person();
        using LoginAnswers plain = Answers(new FakeTime());
        using LoginAnswers withKey = Answers(new FakeTime(), key: KeyText);
        using LoginAnswers typed = Answers(new FakeTime(), asker: person.Asker);

        plain.AnswerTo("Password: ");
        withKey.AnswerTo("Verification code: ");
        typed.AnswerTo("Verification code: ");

        Assert.Null(plain.Refusal);
        Assert.Contains("key for one-time codes", withKey.Refusal, StringComparison.Ordinal);
        Assert.Contains("clock", withKey.Refusal, StringComparison.Ordinal);
        Assert.Contains("one-time code", typed.Refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("clock", typed.Refusal, StringComparison.Ordinal);
    }

    // A round of questions, as SSH.NET hands it over.

    private static AuthenticationPromptEventArgs Round(string instruction, params AuthenticationPrompt[] prompts) => new("alice", instruction, string.Empty, prompts);

    [Fact]
    public void Answer_ARoundOfTwoQuestions_AnswersEachInItsOwnWay()
    {
        var person = new Person();
        using LoginAnswers answers = Answers(new FakeTime(), asker: person.Asker);
        var password = new AuthenticationPrompt(0, false, "Password: ");
        var code = new AuthenticationPrompt(1, true, "Verification code: ");

        answers.Answer(null, Round("Two-step\r\nlogin\u0007", password, code));

        Assert.Equal(Password, password.Response);
        Assert.Equal("246810", code.Response);
        Assert.Equal(new LoginQuestion("Verification code:", true, "Two-step login"), Assert.Single(person.Asked));
    }

    [Fact]
    public void Answer_WithASavedKey_ThePasswordQuestionGetsThePassword_AndTheCodeQuestionTheCode()
    {
        // What OpenSSH with google-authenticator asks, in the two rounds it asks it in.
        var time = new FakeTime();
        using LoginAnswers answers = Answers(time, key: KeyText);
        var password = new AuthenticationPrompt(0, false, "Password: ");
        var code = new AuthenticationPrompt(0, false, "Verification code: ");

        answers.Answer(null, Round(string.Empty, password));
        answers.Answer(null, Round(string.Empty, code));

        Assert.Equal(Password, password.Response);
        Assert.Equal(Key.CodeAt(Start), code.Response);
    }

    [Fact]
    public void Answer_QuestionsAreTakenInTheServersOrder()
    {
        var person = new Person { Reply = (question, _) => Task.FromResult<string?>("answer to " + question.Text) };
        using LoginAnswers answers = Answers(new FakeTime(), asker: person.Asker);
        var second = new AuthenticationPrompt(1, false, "Second factor: ");
        var first = new AuthenticationPrompt(0, false, "OTP: ");

        answers.Answer(null, Round(string.Empty, second, first));

        Assert.Equal(["OTP:", "Second factor:"], person.Asked.Select(q => q.Text));
        Assert.Equal("answer to OTP:", first.Response);
        Assert.Equal("answer to Second factor:", second.Response);
    }

    [Fact]
    public void Answer_RoundsWithoutAQuestion_AreCountedToo()
    {
        using LoginAnswers answers = Answers(new FakeTime());

        for (int i = 0; i < LoginAnswers.MostQuestions; i++) answers.Answer(null, Round("Nothing to ask."));

        Assert.Throws<SshAuthenticationException>(() => answers.Answer(null, Round("Nothing to ask.")));
    }

    // Which ways of logging in a server is offered, and in which order.

    private static string[] Methods(SshEndpoint endpoint)
    {
        using var answers = new LoginAnswers(endpoint, CancellationToken.None);
        AuthenticationMethod[] methods = SshChain.AuthenticationMethods(endpoint, answers);
        try
        {
            return [.. methods.Select(method => method.Name)];
        }
        finally
        {
            foreach (AuthenticationMethod method in methods) (method as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void Methods_WithoutAKeyForCodes_AreWhatTheyAlwaysWere()
    {
        var person = new Person();

        Assert.Equal(["password", "keyboard-interactive"], Methods(Endpoint()));
        Assert.Equal(["password", "keyboard-interactive"], Methods(Endpoint(asker: person.Asker)));
        Assert.Equal(["none"], Methods(Endpoint(password: null)));

        // Nothing to log in with: the user is asked for the password first, as before, and not for a code.
        Assert.Equal(["none"], Methods(Endpoint(password: null, asker: person.Asker)));
    }

    [Fact]
    public void Methods_WithAKeyForCodes_TakeTheQuestionsBeforeThePlainPassword()
    {
        Assert.Equal(["keyboard-interactive", "password"], Methods(Endpoint(key: KeyText)));
        Assert.Equal(["keyboard-interactive"], Methods(Endpoint(password: null, key: KeyText)));

        // A key that cannot be read changes nothing.
        Assert.Equal(["password", "keyboard-interactive"], Methods(Endpoint(key: "not a key at all")));
    }

    [Fact]
    public void Methods_WithAPrivateKey_TakeQuestionsOnlyWhereSomethingAnswersThem()
    {
        string privateKey = SshKeys.Generate(SshKeyType.Ed25519, "test", null).PrivateKey;
        var person = new Person();
        SshEndpoint WithKey(string? password = null, string? key = null, LoginAsker? asker = null) =>
            new("server.example.com", 22, "alice", password, PrivateKeyText: privateKey, OneTimeKey: key, Asker: asker);

        Assert.Equal(["publickey"], Methods(WithKey()));
        Assert.Equal(["publickey", "password", "keyboard-interactive"], Methods(WithKey(password: Password)));
        Assert.Equal(["publickey", "keyboard-interactive"], Methods(WithKey(asker: person.Asker)));
        Assert.Equal(["publickey", "keyboard-interactive"], Methods(WithKey(key: KeyText)));
        Assert.Equal(["publickey", "keyboard-interactive", "password"], Methods(WithKey(password: Password, key: KeyText)));
    }

    // A code is used once.

    [Fact]
    public async Task NextAsync_TheFirstCodeOfAPeriod_IsGivenAtOnce()
    {
        var time = new FakeTime();
        var told = new List<TimeSpan>();

        string code = await time.Turns().NextAsync(Key, told.Add, CancellationToken.None);

        Assert.Equal(Key.CodeAt(Start), code);
        Assert.Empty(time.Waits);
        Assert.Empty(told);
    }

    [Fact]
    public async Task NextAsync_ASecondCodeInTheSamePeriod_IsTheNextPeriods_AfterWaitingForIt()
    {
        var time = new FakeTime();
        var told = new List<TimeSpan>();
        OneTimeCodeTurns turns = time.Turns();

        string first = await turns.NextAsync(Key, told.Add, CancellationToken.None);
        string second = await turns.NextAsync(Key, told.Add, CancellationToken.None);

        Assert.Equal(Key.CodeFor(Key.StepAt(Start)), first);
        Assert.Equal(Key.CodeFor(Key.StepAt(Start) + 1), second);
        Assert.Equal([TimeSpan.FromSeconds(21)], time.Waits);
        Assert.Equal([TimeSpan.FromSeconds(21)], told);

        // The clock has moved into the period the code is for.
        Assert.Equal(Key.StepAt(Start) + 1, Key.StepAt(time.Now));
    }

    [Fact]
    public async Task NextAsync_OnceThePeriodIsOver_TheNextCodeIsGivenAtOnce()
    {
        var time = new FakeTime();
        OneTimeCodeTurns turns = time.Turns();

        string first = await turns.NextAsync(Key, null, CancellationToken.None);
        time.Now = Start.AddSeconds(20);
        string second = await turns.NextAsync(Key, null, CancellationToken.None);
        time.Now = Start.AddSeconds(95);
        string third = await turns.NextAsync(Key, null, CancellationToken.None);

        Assert.Equal(Key.CodeAt(Start), first);
        Assert.Equal(Key.CodeAt(Start.AddSeconds(20)), second);
        Assert.Equal(Key.CodeAt(Start.AddSeconds(95)), third);
        Assert.Empty(time.Waits);
    }

    [Fact]
    public async Task NextAsync_ManyAtOnce_EachGetsAPeriodOfItsOwn_AndNoneAUsedCode()
    {
        // The clock stands still, as it does for logins that all ask within the same moment.
        var time = new FakeTime { Passes = false };
        OneTimeCodeTurns turns = time.Turns();
        long step = Key.StepAt(Start);

        string first = await turns.NextAsync(Key, null, CancellationToken.None);
        string second = await turns.NextAsync(Key, null, CancellationToken.None);
        string third = await turns.NextAsync(Key, null, CancellationToken.None);

        string[] given = [first, second, third];
        Assert.Equal([Key.CodeFor(step), Key.CodeFor(step + 1), Key.CodeFor(step + 2)], given);
        Assert.Equal([TimeSpan.FromSeconds(21), TimeSpan.FromSeconds(51)], time.Waits);

        // Eighty seconds is longer than a login is held up for. The rest are told when to come back.
        Assert.True(TimeSpan.FromSeconds(80) > OneTimeCodeTurns.LongestWait);
        for (int i = 0; i < 2; i++)
        {
            var told = await Assert.ThrowsAsync<IOException>(() => turns.NextAsync(Key, null, CancellationToken.None));
            Assert.Equal(L.T("Each one-time code can be used only once, and the next free one comes in {0} s. Try again then.", 81), told.Message);
        }

        // Coming back then gets them the code nobody has had, without another wait.
        time.Waits.Clear();
        time.Now = Start.AddSeconds(81);
        Assert.Equal(Key.CodeFor(step + 3), await turns.NextAsync(Key, null, CancellationToken.None));
        Assert.Empty(time.Waits);
    }

    [Fact]
    public async Task NextAsync_TwoLoginsAtTheSameMoment_NeverGetTheSameCode()
    {
        var waits = new List<TaskCompletionSource>();
        var time = new FakeTime
        {
            Delay = (_, _) =>
            {
                var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waits.Add(wait);
                return wait.Task;
            },
        };
        OneTimeCodeTurns turns = time.Turns();
        long step = Key.StepAt(Start);

        string first = await turns.NextAsync(Key, null, CancellationToken.None);
        Task<string> second = turns.NextAsync(Key, null, CancellationToken.None);
        Task<string> third = turns.NextAsync(Key, null, CancellationToken.None);

        Assert.Equal(2, waits.Count);
        Assert.False(second.IsCompleted || third.IsCompleted);
        waits[1].SetResult();
        waits[0].SetResult();

        Assert.Equal(Key.CodeFor(step), first);
        Assert.Equal(Key.CodeFor(step + 1), await second.WaitAsync(Fuzz.Patience));
        Assert.Equal(Key.CodeFor(step + 2), await third.WaitAsync(Fuzz.Patience));
    }

    [Fact]
    public async Task NextAsync_KeysDoNotWaitForEachOther()
    {
        var time = new FakeTime();
        OneTimeCodeTurns turns = time.Turns();
        OneTimeKey other = OneTimeKey.Parse("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", out _)!;

        await turns.NextAsync(Key, null, CancellationToken.None);
        string code = await turns.NextAsync(other, null, CancellationToken.None);

        Assert.Equal(other.CodeAt(Start), code);
        Assert.Empty(time.Waits);
    }

    [Fact]
    public async Task NextAsync_TheSameKeySavedInTwoPlaces_IsOneKey()
    {
        // Saved for a server and for an identity, say, or typed once as the bare key and once as an address.
        var time = new FakeTime();
        OneTimeCodeTurns turns = time.Turns();
        OneTimeKey again = OneTimeKey.Parse($"otpauth://totp/Example:alice?secret={Secret.ToLowerInvariant()}&issuer=Example", out _)!;

        string first = await turns.NextAsync(Key, null, CancellationToken.None);
        string second = await turns.NextAsync(again, null, CancellationToken.None);

        Assert.NotEqual(first, second);
        Assert.Single(time.Waits);
    }

    [Fact]
    public async Task NextAsync_AWaitThatIsCancelled_GivesItsPeriodBack()
    {
        var time = new FakeTime();
        OneTimeCodeTurns turns = time.Turns();
        long step = Key.StepAt(Start);
        await turns.NextAsync(Key, null, CancellationToken.None);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => turns.NextAsync(Key, null, cancelled.Token));

        // The code of the next period was never sent, so the login after this one gets it, and waits no longer for it.
        time.Waits.Clear();
        Assert.Equal(Key.CodeFor(step + 1), await turns.NextAsync(Key, null, CancellationToken.None));
        Assert.Equal([TimeSpan.FromSeconds(21)], time.Waits);
    }

    [Fact]
    public async Task NextAsync_AWaitThatIsCancelled_LeavesALaterLoginsPeriodAlone()
    {
        var waits = new List<TaskCompletionSource>();
        var time = new FakeTime
        {
            Delay = (_, _) =>
            {
                var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waits.Add(wait);
                return wait.Task;
            },
        };
        OneTimeCodeTurns turns = time.Turns();
        long step = Key.StepAt(Start);

        await turns.NextAsync(Key, null, CancellationToken.None);
        Task<string> second = turns.NextAsync(Key, null, CancellationToken.None);
        Task<string> third = turns.NextAsync(Key, null, CancellationToken.None);
        waits[0].SetCanceled();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Fuzz.Patience));
        waits[1].SetResult();

        Assert.Equal(Key.CodeFor(step + 2), await third.WaitAsync(Fuzz.Patience));
    }

    [Fact]
    public async Task NextAsync_WhoeverIsToldOfTheWaitFailing_GivesThePeriodBackToo()
    {
        var time = new FakeTime();
        OneTimeCodeTurns turns = time.Turns();
        long step = Key.StepAt(Start);
        await turns.NextAsync(Key, null, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => turns.NextAsync(Key, _ => throw new InvalidOperationException("The window is gone."), CancellationToken.None));

        Assert.Empty(time.Waits);
        Assert.Equal(Key.CodeFor(step + 1), await turns.NextAsync(Key, null, CancellationToken.None));
    }

    [Fact]
    public async Task NextAsync_AClockThatWasSetBack_DoesNotHoldALoginUp()
    {
        var time = new FakeTime();
        OneTimeCodeTurns turns = time.Turns();
        await turns.NextAsync(Key, null, CancellationToken.None);

        time.Now = Start.AddMinutes(-10);
        string code = await turns.NextAsync(Key, null, CancellationToken.None);

        Assert.Equal(Key.CodeAt(Start.AddMinutes(-10)), code);
        Assert.Empty(time.Waits);
    }

    [Fact]
    public async Task NextAsync_AClockThatWasSetBackALittle_StillGivesNoCodeTwice()
    {
        var time = new FakeTime();
        OneTimeCodeTurns turns = time.Turns();
        string first = await turns.NextAsync(Key, null, CancellationToken.None);

        time.Now = Start.AddSeconds(-20);
        string second = await turns.NextAsync(Key, null, CancellationToken.None);

        Assert.NotEqual(first, second);
        Assert.Equal(Key.CodeFor(Key.StepAt(Start) + 1), second);
        Assert.Equal([TimeSpan.FromSeconds(41)], time.Waits);
    }

    [Fact]
    public async Task NextAsync_AKeyWhoseCodesLastLongerThanTheWait_GivesEachCodeOnceAsWell()
    {
        var time = new FakeTime();
        OneTimeCodeTurns turns = time.Turns();
        OneTimeKey slow = OneTimeKey.Parse($"otpauth://totp/x?secret={Secret}&period=300", out _)!;

        string first = await turns.NextAsync(slow, null, CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => turns.NextAsync(slow, null, CancellationToken.None));
        Assert.Empty(time.Waits);

        time.Now = Start.AddSeconds(300);
        string second = await turns.NextAsync(slow, null, CancellationToken.None);

        Assert.Equal(slow.CodeAt(Start), first);
        Assert.Equal(slow.CodeAt(Start.AddSeconds(300)), second);
        Assert.Empty(time.Waits);
    }

    [Fact]
    public async Task NextAsync_TheLongestWait_IsTwoUsualPeriodsAndALittle()
    {
        // The last second of a period: the code after the next is 31 seconds away, and the one after that 61.
        var time = new FakeTime { Now = DateTimeOffset.FromUnixTimeSeconds(1699999980 + 29), Passes = false };
        OneTimeCodeTurns turns = time.Turns();

        for (int i = 0; i < 4; i++) await turns.NextAsync(Key, null, CancellationToken.None);

        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(32), TimeSpan.FromSeconds(62)], time.Waits);
        Assert.All(time.Waits, wait => Assert.True(wait <= OneTimeCodeTurns.LongestWait + OneTimeCodeTurns.Margin));
    }

    [Fact]
    public async Task Shared_GoesByTheRealClock()
    {
        // A key of its own, so that nothing else in this run has had a code of it.
        OneTimeKey fresh = OneTimeKey.Parse(Base32.Encode(System.Security.Cryptography.RandomNumberGenerator.GetBytes(20)), out _)!;

        DateTimeOffset before = DateTimeOffset.UtcNow;
        string code = await OneTimeCodeTurns.Shared.NextAsync(fresh, null, CancellationToken.None);
        DateTimeOffset after = DateTimeOffset.UtcNow;

        Assert.Contains(code, new[] { fresh.CodeAt(before), fresh.CodeAt(after) });
    }
}
