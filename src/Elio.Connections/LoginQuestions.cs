using System.Globalization;
using System.Text;
using Elio.Core;
using Renci.SshNet.Common;

namespace Elio.Connections;

/// <summary>
/// One question a server asked while logging in, which SSH calls keyboard-interactive (RFC 4256). The words are the
/// server's, and they are already what <see cref="LoginQuestions.Clean"/> leaves of them: one line, without
/// control characters, and no longer than <see cref="LoginQuestions.LongestText"/>.
/// </summary>
/// <param name="Text">The question.</param>
/// <param name="Echo">Whether the server said the answer may be shown while it is typed. Without that it is hidden, as a password is.</param>
/// <param name="Instruction">What the server said ahead of its questions, cleaned the same way. Empty when it said nothing.</param>
public sealed record LoginQuestion(string Text, bool Echo, string Instruction);

/// <summary>
/// The user, as far as a login can reach them: the window, which puts a server's question on screen and gives back
/// what was typed. A connection that has one asks it for the one-time code it has no key for. A connection without
/// one, such as those the server for AI tools makes, has nobody to ask and logs in with what is saved or not at all.
/// </summary>
public sealed class LoginAsker
{
    /// <summary>
    /// Puts one question to the user and gives back the answer, or null when the user gave up, which ends the
    /// login attempt. It is called on a thread of the connection and never on the window's, and the connection
    /// waits for the task there, so the window stays free while the user reads and types. The token is cancelled
    /// when the attempt ends for another reason; the question is then to be taken off the screen.
    /// </summary>
    public required Func<LoginQuestion, CancellationToken, Task<string?>> Ask { get; init; }

    /// <summary>
    /// Told that the login now waits this long for the next one-time code, because the code of the current period
    /// has been used. Called on a thread of the connection.
    /// </summary>
    public Action<TimeSpan>? Waiting { get; init; }

    /// <summary>
    /// Told that a login did not succeed in which the server had been given a one-time code. Whoever logs in again
    /// by itself, as a pane does whose connection dropped, stops doing so at this: the user sees no question where
    /// a saved key answers it, so nobody would notice a server being shown one wrong code after the other until it
    /// locks the account. Called on a thread of the connection, before the failure is reported.
    /// </summary>
    public Action? CodeFailed { get; init; }
}

/// <summary>
/// Reads what a server asks during a login: what of its words may be shown, and whether a question asks for a
/// one-time code.
/// </summary>
internal static class LoginQuestions
{
    /// <summary>The most of a server's text that is shown or looked at, in characters.</summary>
    public const int LongestText = 200;

    // Said anywhere in a question, each of these means a one-time code. "One-time" covers the one-time password
    // and the one-time code alike, however the two words are joined.
    private static readonly string[] CodePhrases = ["verification code", "one-time", "one time", "onetime", "second factor"];

    // These mean one only as a word of their own, and only in a question that does not say "password".
    private static readonly string[] CodeWords = ["otp", "totp", "authenticator"];

    /// <summary>
    /// What may be shown of a text a server sent, and what its question is judged by. The server is not trusted:
    /// its text goes into a dialog of Elio's, where it must not be able to look like anything but a line of the
    /// server's own. So line breaks and every other kind of space become one plain space, and whatever is not
    /// printed is left out: control characters, the marks that turn the direction of writing around or take up no
    /// room (with which a text can be made to read differently from what it is), halves of a character, and
    /// characters that have no meaning. What is longer than <see cref="LongestText"/> loses its beginning, since
    /// a server that says more than it asks says it first and puts the question last.
    /// </summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var kept = new StringBuilder(Math.Min(text.Length, 2 * LongestText));
        bool gap = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool pair = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);

            if (!pair && char.IsWhiteSpace(c))
            {
                gap = kept.Length > 0;
                continue;
            }

            UnicodeCategory category = pair ? CharUnicodeInfo.GetUnicodeCategory(text, i) : char.GetUnicodeCategory(c);
            bool shown = category is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
            if (shown)
            {
                if (gap) kept.Append(' ');
                gap = false;
                kept.Append(c);
                if (pair) kept.Append(text[i + 1]);
            }

            if (pair) i++;
        }

        if (kept.Length <= LongestText) return kept.ToString();

        // The mark that something was left out counts towards the length, and a character is never cut in two.
        int from = kept.Length - (LongestText - 1);
        if (char.IsLowSurrogate(kept[from])) from++;
        return "…" + kept.ToString(from, kept.Length - from).TrimStart(' ');
    }

    /// <summary>
    /// Whether what a server asked is a question for a one-time code. The list is short on purpose, and a question
    /// it does not know is taken for the password question, which is what every question was taken for before: a
    /// server that asks for its password in another language keeps working, and so does one whose second question
    /// is not for a code of this kind at all, such as Duo's.
    /// </summary>
    /// <remarks>
    /// Only the last line is looked at, cleaned by <see cref="Clean"/>. A server that says more than it asks says
    /// it first, and OpenSSH hands on what its login modules print ahead of a question as lines above it. So a
    /// notice that mentions one-time codes does not turn the password question under it into a question for one.
    /// <para>
    /// This decides which of two things the server is sent, both of which are meant for that server anyway, so a
    /// server gains nothing by wording a question to be misread here: it could have asked for the other outright.
    /// </para>
    /// </remarks>
    public static bool AsksForCode(string? asked)
    {
        string question = Clean(LastLine(asked));

        foreach (string phrase in CodePhrases)
        {
            if (question.Contains(phrase, StringComparison.OrdinalIgnoreCase)) return true;
        }

        // "Password for alice@otp.example.com:" names a server, and asks for a password.
        if (question.Contains("password", StringComparison.OrdinalIgnoreCase)) return false;

        int start = -1;
        for (int i = 0; i <= question.Length; i++)
        {
            bool inWord = i < question.Length && (char.IsLetterOrDigit(question[i]) || question[i] == '_');
            if (inWord)
            {
                if (start < 0) start = i;
                continue;
            }

            if (start < 0) continue;

            ReadOnlySpan<char> word = question.AsSpan(start, i - start);
            foreach (string code in CodeWords)
            {
                if (word.Equals(code, StringComparison.OrdinalIgnoreCase)) return true;
            }

            start = -1;
        }

        return false;
    }

    // What comes after the last line break, not counting the line breaks and spaces a text may end with.
    private static string LastLine(string? asked)
    {
        ReadOnlySpan<char> text = asked.AsSpan().TrimEnd();
        return text[(text.LastIndexOfAny('\n', '\r') + 1)..].ToString();
    }
}

/// <summary>
/// Answers what one server asks during one login attempt, one question at a time. A question for a one-time code
/// gets the code of the saved key, or goes to the user when no key is saved and there is someone to ask, and is
/// never answered with the password. Every other question gets the password, which is what every question got
/// before there were one-time codes here.
/// </summary>
/// <remarks>
/// Everything a question says comes from the server, so nothing here trusts it. The text is cleaned before it is
/// judged or shown. The answers are bounded: a server gets the password, which it is being logged in to with
/// anyway, a code that is good for this one login, or what the user chose to type for it, and nothing else that
/// Elio knows. And the number of questions is bounded, so that a server cannot hold a login open, and the user at
/// a dialog, for as long as it likes. The password and the codes have a lower limit of their own, because an
/// answer that was wrong is wrong again, and each wrong one brings the account closer to being locked.
/// </remarks>
internal sealed class LoginAnswers : IDisposable
{
    /// <summary>
    /// No login asks this many questions. Without a limit a server could keep one attempt going for ever, since
    /// the time Elio takes over an answer is not held against the server.
    /// </summary>
    internal const int MostQuestions = 12;

    /// <summary>
    /// The codes one attempt takes from a saved key. A second code is asked for by a server that asks again after
    /// a wrong password, or whose clock had not reached the period of the first. One that has turned down two is
    /// not going to take a third, and many servers lock an account at the third wrong answer.
    /// </summary>
    internal const int MostCodes = 2;

    /// <summary>
    /// How often one attempt gives the password. More than one question may be for it, where a server checks a
    /// login in two places that each ask. A server that asks more often than this has turned it down.
    /// </summary>
    internal const int MostPasswords = 3;

    private readonly string? _password;
    private readonly OneTimeKey? _key;
    private readonly LoginAsker? _asker;
    private readonly OneTimeCodeTurns _turns;
    private readonly CancellationTokenSource _stop;

    // Taken once, while the source is alive: an answer may still be on its way when the attempt is over and the
    // source disposed, and the token of a disposed source can still be read where the source itself cannot.
    private readonly CancellationToken _ended;

    private int _questions;
    private int _codes;
    private int _passwords;
    private volatile bool _codeFromKey;
    private volatile bool _codeTyped;
    private volatile bool _asking;
    private volatile string? _problem;

    /// <param name="cancellation">Ends the attempt from outside, and with it any wait for the user or for the next code.</param>
    public LoginAnswers(SshEndpoint endpoint, CancellationToken cancellation)
        : this(endpoint, OneTimeCodeTurns.Shared, cancellation)
    {
    }

    internal LoginAnswers(SshEndpoint endpoint, OneTimeCodeTurns turns, CancellationToken cancellation)
    {
        _password = endpoint.Password;

        // A key that cannot be read is no key: the login then goes on as if none were saved.
        _key = OneTimeKey.Read(endpoint.OneTimeKey);
        Kerberos = endpoint.UseKerberos ? new KerberosLogin(endpoint) : null;
        _asker = endpoint.Asker;
        _turns = turns;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _ended = _stop.Token;
    }

    /// <summary>Whether a key for one-time codes is saved for this login.</summary>
    public bool HasKey => _key is not null;

    /// <summary>
    /// The login with this computer's Kerberos ticket. It answers no question, but it belongs to this one attempt as the
    /// answers do, and what became of it is part of what the user is told when the attempt fails. Null where none is wanted.
    /// </summary>
    public KerberosLogin? Kerberos { get; }

    /// <summary>Whether the server was given a one-time code during this attempt, from the key or typed by the user.</summary>
    public bool CodeSent => _codeFromKey || _codeTyped;

    /// <summary>Whether a question is with the user at this moment, who has not answered it yet.</summary>
    public bool Asking => _asking;

    /// <summary>
    /// What to tell the user about a login the server refused, where the questions have something to add to the
    /// usual words. Null where they have not.
    /// </summary>
    public string? Refusal => _problem
        ?? (_codeFromKey ? L.T("The sign-in was not accepted. Check the user name, the password and the key for one-time codes. The clock of this device has to be right as well.")
            : _codeTyped ? L.T("The sign-in was not accepted. Check the user name, the password and the one-time code.")
            : null);

    /// <summary>
    /// Answers the questions of one round, in the order the server put them. This is what SSH.NET calls, on a
    /// thread of its own for each round; an exception thrown here ends the login attempt.
    /// </summary>
    public void Answer(object? sender, AuthenticationPromptEventArgs e)
    {
        // A round without a question is allowed, and is counted as one so that a server cannot go on asking nothing.
        if (e.Prompts.Count == 0) Count();

        string instruction = LoginQuestions.Clean(e.Instruction);
        foreach (AuthenticationPrompt prompt in e.Prompts.OrderBy(p => p.Id))
        {
            prompt.Response = AnswerTo(prompt.Request, prompt.IsEchoed, instruction);
        }
    }

    /// <summary>The answer to one question.</summary>
    /// <param name="asked">The question as the server sent it. Nothing is done with it before it is cleaned.</param>
    /// <param name="echo">Whether the server said the answer may be shown while it is typed.</param>
    /// <param name="instruction">What the server said ahead of its questions, cleaned already.</param>
    /// <exception cref="OperationCanceledException">The user gave up, or the attempt ended while the question was open.</exception>
    /// <exception cref="SshAuthenticationException">There is nothing to answer with, or the server asked too often.</exception>
    /// <exception cref="IOException">Every code of the saved key that could be waited for is taken by another login.</exception>
    internal string AnswerTo(string? asked, bool echo = false, string instruction = "")
    {
        // A login that was given up runs on until SSH.NET is through with it. Nothing more is said for it.
        _ended.ThrowIfCancellationRequested();
        Count();

        if (LoginQuestions.AsksForCode(asked))
        {
            if (_key is not null) return NextCode(_key);
            if (_asker is not null) return Ask(_asker, new LoginQuestion(LoginQuestions.Clean(asked), echo, instruction));

            // No key and nobody to ask. Before such questions were told apart this one got the password, which the
            // server then turned down and counted as a wrong code. The login ends here instead, as refused as it
            // was then, without giving the password to a question that is not for it, and says what is missing.
            throw Stopped(L.T("The server asks for a one-time code, and no key for one-time codes is saved for this login."));
        }

        // Never an empty answer in place of a password that is not there: the server would count it as a wrong one.
        // The login ends as a refused one instead, which is reported in the usual words for that and not in these.
        if (_password is null) throw new SshAuthenticationException("The server asks a question that nothing saved for it answers.");

        if (Interlocked.Increment(ref _passwords) > MostPasswords) throw Stopped(KeptAsking());
        return _password;
    }

    private void Count()
    {
        if (Interlocked.Increment(ref _questions) > MostQuestions) throw Stopped(KeptAsking());
    }

    private static string KeptAsking() => L.T("The server kept asking questions, so the login was stopped.");

    // Ends the login as a refused one, in words that say more than the usual ones for that.
    private SshAuthenticationException Stopped(string problem)
    {
        _problem = problem;
        return new SshAuthenticationException(problem);
    }

    private string NextCode(OneTimeKey key)
    {
        if (Interlocked.Increment(ref _codes) > MostCodes)
            throw Stopped(L.T("The server kept asking for a one-time code. Check the key saved for it and the clock of this device."));

        // Waited for on this thread, which is the connection's and not the window's. The wait is bounded, and
        // ends at once when the attempt does.
        string code = _turns.NextAsync(key, _asker?.Waiting, _ended).GetAwaiter().GetResult();
        _codeFromKey = true;
        return code;
    }

    private string Ask(LoginAsker asker, LoginQuestion question)
    {
        // The same: this thread waits, the window does not. Ending the attempt ends the wait even if whoever was
        // asked never answers.
        _asking = true;
        string? answer = asker.Ask(question, _ended).WaitAsync(_ended).GetAwaiter().GetResult();
        _asking = false;
        if (answer is null) throw new OperationCanceledException(L.T("Login cancelled."));

        _codeTyped = true;
        return answer;
    }

    /// <summary>Ends the attempt: whoever is still being asked, and any wait for a code, is let go.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}

/// <summary>
/// Gives out the one-time codes of saved keys so that no code goes out twice. A code is good for one login: a
/// server that keeps track turns down the second login that shows it, and counts that as a failed one. So a login
/// that needs a code in a period whose code has gone out already waits for the next period and takes that one, and
/// where that is too far off it is told so rather than given a used code.
/// </summary>
/// <remarks>
/// One record for the whole program, kept by key and not by server: a key that several servers share is checked in
/// one place more often than not, and the code is then used up for all of them. What cannot be seen from here is
/// a code used by another program or on another device, including a second Elio.
/// </remarks>
internal sealed class OneTimeCodeTurns(Func<DateTimeOffset> clock, Func<TimeSpan, CancellationToken, Task> delay)
{
    /// <summary>
    /// The longest a login waits for a period to begin: two of the usual periods and a little. A server does not
    /// wait much longer than that for an answer. A wait that would be longer comes from a key with a very long
    /// period or from more logins at once than there are periods to go round, and the login then ends with a
    /// message that says when to try again. A used code is never sent instead: servers that keep track of codes
    /// count it as a wrong one, and a few logins at once would be enough to lock an account.
    /// </summary>
    internal static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(65);

    /// <summary>How far into the period its code is sent, so that a server whose clock is a moment behind has got there too.</summary>
    internal static readonly TimeSpan Margin = TimeSpan.FromSeconds(1);

    // For each key, by its fingerprint and never by the key itself: the last period whose code was given out or
    // is being waited for.
    private readonly Dictionary<string, long> _given = [];

    /// <summary>The record every connection of this program goes by.</summary>
    public static OneTimeCodeTurns Shared { get; } = new(() => DateTimeOffset.UtcNow, (wait, cancellation) => Task.Delay(wait, cancellation));

    /// <summary>The next code of a key that has not been given out, after waiting for its period to begin where it has to.</summary>
    /// <param name="waiting">Told how long the wait is, before it starts. Not called when there is none.</param>
    /// <exception cref="OperationCanceledException">The wait was cancelled. The period it was for is free again.</exception>
    /// <exception cref="IOException">
    /// The next free code is further off than <see cref="LongestWait"/>. The message says so to the user. It is not
    /// a refused login, since nothing was sent: whoever tries again later, by itself or not, does right.
    /// </exception>
    public async Task<string> NextAsync(OneTimeKey key, Action<TimeSpan>? waiting, CancellationToken cancellation)
    {
        long step;
        long before;
        bool taken;
        TimeSpan wait = TimeSpan.Zero;

        // The period is chosen and written down in one go, so that two logins that ask at the same moment are
        // given two periods and never the same code.
        lock (_given)
        {
            DateTimeOffset now = clock();
            long current = key.StepAt(now);

            // No period is given out further ahead than the longest wait, so a record that is further ahead than
            // that was made before the clock was set back. It says nothing about the periods of now.
            taken = _given.TryGetValue(key.Fingerprint, out before) && before >= current && key.Until(before, now) <= LongestWait;
            step = taken ? before + 1 : current;

            if (taken)
            {
                TimeSpan until = key.Until(step, now);
                wait = until + Margin;
                if (until > LongestWait)
                    throw new IOException(L.T("Each one-time code can be used only once, and the next free one comes in {0} s. Try again then.", (int)Math.Ceiling(wait.TotalSeconds)));
            }

            _given[key.Fingerprint] = step;
        }

        if (!taken) return key.CodeFor(step);

        try
        {
            waiting?.Invoke(wait);
            await delay(wait, cancellation).ConfigureAwait(false);
        }
        catch
        {
            // The code was never sent, so its period is given back, unless a later login has taken the one after it.
            lock (_given)
            {
                if (_given.TryGetValue(key.Fingerprint, out long latest) && latest == step) _given[key.Fingerprint] = before;
            }

            throw;
        }

        return key.CodeFor(step);
    }
}
