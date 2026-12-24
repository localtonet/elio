using System.Globalization;
using System.Text;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>
/// The exact command lines a shell file source sends, and what it refuses before there is one. A name from a server or
/// from the user may be anything, and the command may run as root.
/// </summary>
public sealed class ShellCommandLineTests
{
    // Names that would do something if they were ever read as part of a command, and each as it has to be written.
    public static TheoryData<string, string> HostileNames => new()
    {
        { "/h/plain", "'/h/plain'" },
        { "/h/it's", @"'/h/it'\''s'" },
        { "/h/'", @"'/h/'\'''" },
        { "/h/'; touch pwned; '", @"'/h/'\''; touch pwned; '\'''" },
        { "/h/\"; touch pwned; \"", "'/h/\"; touch pwned; \"'" },
        { "/h/$(touch pwned)", "'/h/$(touch pwned)'" },
        { "/h/`touch pwned`", "'/h/`touch pwned`'" },
        { "/h/$HOME ${1} $@", "'/h/$HOME ${1} $@'" },
        { "/h/a;touch pwned", "'/h/a;touch pwned'" },
        { "/h/a&&b||c>d<e&", "'/h/a&&b||c>d<e&'" },
        { "/h/-rf", "'/h/-rf'" },
        { "/h/--", "'/h/--'" },
        { "/h/ spaces ", "'/h/ spaces '" },
        { @"/h/back\slash\", @"'/h/back\slash\'" },
        { @"/h/\'", @"'/h/\'\'''" },
        { "/h/*?[a-z]~!#%", "'/h/*?[a-z]~!#%'" },
        { "/h/tab\tesc\u001b[31m", "'/h/tab\tesc\u001b[31m'" },
        { "/h/日本語 😀", "'/h/日本語 😀'" },
        { "/h/two\nlines; touch pwned", "'/h/two\nlines; touch pwned'" },
    };

    private const string Beginning =
        "exec </dev/null\n" +
        "LC_ALL=C TZ=UTC0 PATH=/usr/bin:/bin:/usr/sbin:/sbin:$PATH\n" +
        "export LC_ALL TZ PATH\n" +
        "unset QUOTING_STYLE TIME_STYLE LS_BLOCK_SIZE BLOCK_SIZE CLICOLOR_FORCE\n" +
        "echo; echo elio-7c0f8a53-begin\n";

    private const string MakeFolder =
        "'" + Beginning +
        "if [ -e \"$1\" ] || [ -L \"$1\" ]; then exit 68; fi\n" +
        "mkdir -- \"$1\"\n" +
        "'";

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void ACommand_HoldsANameOnlyAsOneQuotedArgument(string name, string quoted)
    {
        Assert.Equal($"LC_ALL=C sh -c {MakeFolder} sh {quoted}", ShellCommandLine.Plain(ShellScripts.MakeFolder, name));
        Assert.Equal($"LC_ALL=C sudo -n -u 'root' -- sh -c {MakeFolder} sh {quoted}", ShellCommandLine.Sudo("root", false, ShellScripts.MakeFolder, name));
        Assert.Equal($"LC_ALL=C sudo -k -S -p '' -u 'www-data' -- sh -c {MakeFolder} sh {quoted}", ShellCommandLine.Sudo("www-data", true, ShellScripts.MakeFolder, name));
    }

    [Theory]
    [MemberData(nameof(HostileNames))]
    public void PuttingAFileInPlace_HoldsNamesOnlyAsArguments(string name, string quoted)
    {
        // The received file is opened by the login user's shell, as the output of sudo, and the script that sudo runs is
        // itself an argument here.
        string outer = "'" +
            "if [ ! -f \"$3\" ] || [ ! -r \"$3\" ]; then echo >&2; echo elio-7c0f8a53-begin >&2; exit 72; fi\n" +
            @"LC_ALL=C sudo -k -S -p '\'''\'' -u ""$1"" -- sh -c ""$2"" sh ""$4"" ""$5"" 1< ""$3""" + "\n'";
        string inner = "'" + ShellScripts.Install.Replace("'", @"'\''", StringComparison.Ordinal) + "'";
        Assert.Equal($"LC_ALL=C sh -c {outer} sh 'root' {inner} '/tmp/elio-upload.Ab12Cd' {quoted} '600'", ShellCommandLine.Install("root", true, "/tmp/elio-upload.Ab12Cd", name, "600"));

        string silent = outer.Replace(@"-k -S -p '\'''\''", "-n", StringComparison.Ordinal);
        Assert.Equal($"LC_ALL=C sh -c {silent} sh 'root' {inner} '/tmp/elio-upload.Ab12Cd' {quoted} ''", ShellCommandLine.Install("root", false, "/tmp/elio-upload.Ab12Cd", name, string.Empty));
    }

    [Fact]
    public void ANul_IsNeverSent()
    {
        Assert.Throws<ArgumentException>(() => ShellCommandLine.Plain(ShellScripts.MakeFolder, "/h/a\0b"));
        Assert.Throws<ArgumentException>(() => ShellCommandLine.Sudo("root", true, ShellScripts.MakeFolder, "/h/a\0b"));
        Assert.Throws<ArgumentException>(() => ShellCommandLine.Install("root", true, "/tmp/elio-upload.Ab12Cd", "/h/a\0b", string.Empty));
    }

    /// <summary>
    /// Under <c>sudo -S</c> the input is where the password is written, so no script that sudo runs may leave it open, and
    /// neither may one that is given nothing.
    /// </summary>
    [Fact]
    public void EveryScript_ClosesItsInputFirst_UnlessItIsGivenAFile()
    {
        string[] closed =
        [
            ShellScripts.MakeFolder, ShellScripts.MakeFile, ShellScripts.Move, ShellScripts.DeleteFile, ShellScripts.DeleteFolder, ShellScripts.ChangeMode,
            ShellScripts.WriteEmpty, ShellScripts.Install, ShellScripts.Probe(), ShellScripts.Around("true"),
            .. LsForm.All.SelectMany(form => new[] { ShellScripts.List(form), ShellScripts.ListSome(form), ShellScripts.Stat(form), ShellScripts.Read(form) }),
        ];
        Assert.All(closed, script => Assert.StartsWith("exec </dev/null\n", script, StringComparison.Ordinal));

        // These run as the login user only, and what they read is the file, or the end of the input.
        Assert.All(new[] { ShellScripts.Write, ShellScripts.Keep, ShellScripts.Fill }, script => Assert.StartsWith("LC_ALL=C TZ=UTC0 ", script, StringComparison.Ordinal));
    }

    /// <summary>
    /// sudo quotes the script in what it says when it refuses to run it. That must not look as if the script had run, so
    /// the marker never stands on a line by itself in a script.
    /// </summary>
    [Fact]
    public void NoScript_HoldsTheMarkerAsALineOfItsOwn()
    {
        string[] scripts =
        [
            ShellScripts.MakeFolder, ShellScripts.Write, ShellScripts.WriteEmpty, ShellScripts.Keep, ShellScripts.Fill, ShellScripts.Install,
            ShellScripts.InstallWithPassword, ShellScripts.InstallWithoutPassword, ShellScripts.Probe(), ShellScripts.List(LsForm.Gnu),
        ];
        Assert.All(scripts, script =>
        {
            Assert.Contains(ShellScripts.Marker, script, StringComparison.Ordinal);
            Assert.DoesNotContain(ShellScripts.Marker, script.Split('\n'));
        });
    }

    /// <summary>Dropbear, which is what small devices without SFTP run, takes no command longer than 9000 bytes.</summary>
    [Fact]
    public void EveryCommandLine_FitsASmallServer()
    {
        string path = "/" + string.Join('/', Enumerable.Repeat(new string('a', 100), 20));
        string[] lines =
        [
            .. LsForm.All.SelectMany(form => new[] { ShellScripts.List(form), ShellScripts.ListSome(form), ShellScripts.Stat(form), ShellScripts.Read(form) }).Select(script => ShellCommandLine.Sudo("root", true, script, path)),
            ShellCommandLine.Sudo("root", true, ShellScripts.Probe(), path),
            ShellCommandLine.Sudo("root", true, ShellScripts.Move, path, path),
            ShellCommandLine.Plain(ShellScripts.Write, path, path, "1", ".eliopart.0123456789abcdef", "600"),
            ShellCommandLine.Plain(ShellScripts.Keep),
            ShellCommandLine.Install("root", true, path, path, "600"),
        ];
        Assert.All(lines, line => Assert.InRange(Encoding.UTF8.GetByteCount(line), 1, 8000));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/etc")]
    [InlineData("/h/-rf")]
    [InlineData("/h/...")]
    [InlineData("/h/..a")]
    [InlineData("/h/ ")]
    [InlineData("/h/$(id)")]
    [InlineData("/h/tab\t\u001b[31m")]
    [InlineData("/h/日本語 😀")]
    public void AWholePath_IsTaken(string path) => Assert.Equal(path, ShellPath.Checked(path));

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("-rf")]
    [InlineData("~/a")]
    [InlineData("./a")]
    [InlineData("/h/")]
    [InlineData("//h")]
    [InlineData("/h//a")]
    [InlineData("/h/.")]
    [InlineData("/h/..")]
    [InlineData("/h/../etc")]
    [InlineData("/h/a\0b")]
    [InlineData("/h/a\nb")]
    [InlineData("/h/a\rb")]
    public void AnyOtherPath_IsRefused(string path)
    {
        Assert.Throws<IOException>(() => ShellPath.Checked(path));
        Assert.Throws<IOException>(() => ShellPath.CheckedBelowRoot(path));
    }

    [Fact]
    public void APath_WithHalfACharacter_IsRefused()
    {
        // It would be sent as another character, and name another file.
        Assert.Throws<IOException>(() => ShellPath.Checked("/h/a" + '\ud83d'));
        Assert.Throws<IOException>(() => ShellPath.Checked("/h/" + '\ude00' + "a"));
    }

    [Fact]
    public void TheTopFolder_CanBeListedAndNothingElse()
    {
        Assert.Equal("/", ShellPath.Checked("/"));
        Assert.Throws<IOException>(() => ShellPath.CheckedBelowRoot("/"));
    }

    [Theory]
    [InlineData("root", true)]
    [InlineData("www-data", true)]
    [InlineData("_apt", true)]
    [InlineData("first.last", true)]
    [InlineData("User01", true)]
    [InlineData("abcdefghijklmnopqrstuvwxyz012345", true)]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("-u", false)]
    [InlineData("#0", false)]
    [InlineData("%wheel", false)]
    [InlineData("a b", false)]
    [InlineData("a'b", false)]
    [InlineData("a;b", false)]
    [InlineData("$(id)", false)]
    [InlineData("a\n", false)]
    [InlineData("a\0", false)]
    [InlineData("DOMAIN\\user", false)]
    [InlineData("jörg", false)]
    public void AUser_IsOneOnlyIfTheNameIsPlain(string? name, bool valid)
    {
        Assert.Equal(valid, ShellSudo.IsValidUser(name));
        if (valid || name is null) return;

        Assert.Throws<ArgumentException>(() => new ShellSudo(name));
        Assert.Throws<ArgumentException>(() => ShellCommandLine.Sudo(name, false, ShellScripts.MakeFolder, "/h"));
        Assert.Throws<ArgumentException>(() => ShellCommandLine.Install(name, true, "/tmp/elio-upload.Ab12Cd", "/h", string.Empty));
    }

    [Theory]
    [InlineData(0b110_100_100, "644")]
    [InlineData(0b111_101_101, "755")]
    [InlineData(0, "000")]
    [InlineData(0b100_111_111_111, "777")]
    [InlineData(-1, "777")]
    [InlineData(null, "")]
    public void Permissions_AreThreeDigits_OrNothing(int? mode, string digits) => Assert.Equal(digits, ShellCommandLine.ModeDigits(mode));

    [Fact]
    public void Numbers_AreDigitsInEveryLanguage()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fa-IR");
            Assert.Equal("1234567", ShellCommandLine.Number(1234567));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("/tmp/elio-upload.Ab12Cd", true)]
    [InlineData("/var/folders/a b/T/elio-upload.Ab12CdEf34", true)]
    [InlineData("elio-upload.Ab12Cd", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("/tmp/elio-upload.", false)]
    [InlineData("/tmp/elio-upload.XX", false)]
    [InlineData("/tmp/elio-upload.Ab12C/", false)]
    [InlineData("/tmp/elio-upload.Ab12 Cd", false)]
    [InlineData("/tmp/../etc/elio-upload.Ab12Cd", false)]
    [InlineData("/tmp/x\u001b/elio-upload.Ab12Cd", false)]
    public void TheNameOfAReceivedFile_IsTakenOnlyIfItIsOne(string path, bool taken) => Assert.Equal(taken, ShellConnection.IsReceivedFile(path));

    // What sudo 1.8, 1.9 and sudo-rs really print, and what the shells print where there is no sudo.
    public static TheoryData<string, int, bool, ShellFailure> SudoSays => new()
    {
        { "sudo: a password is required\n", 1, false, ShellFailure.SudoPasswordNeeded },
        { "sudo: a terminal is required to read the password; either use the -S option to read from standard input or configure an askpass helper\nsudo: a password is required\n", 1, false, ShellFailure.SudoPasswordNeeded },
        { "sudo: interactive authentication is required\n", 1, false, ShellFailure.SudoPasswordNeeded },
        { "Sorry, try again.\nsudo: no password was provided\nsudo: 1 incorrect password attempt\n", 1, true, ShellFailure.SudoPasswordWrong },
        { "\nWe trust you have received the usual lecture from the local System\nAdministrator.\n\nSorry, try again.\nsudo: 1 incorrect password attempt\n", 1, true, ShellFailure.SudoPasswordWrong },
        { "sudo: Authentication failed, try again.\nsudo: maximum 3 incorrect authentication attempts\n", 1, true, ShellFailure.SudoPasswordWrong },
        { "elio is not in the sudoers file.  This incident will be reported.\n", 1, true, ShellFailure.SudoNotAllowed },
        { "elio is not in the sudoers file.\nThis incident has been reported to the administrator.\n", 1, true, ShellFailure.SudoNotAllowed },
        { "Sorry, user elio may not run sudo on server.\n", 1, false, ShellFailure.SudoNotAllowed },
        { "Sorry, user elio is not allowed to execute '/bin/sh -c exec </dev/null\necho; echo elio-7c0f8a53-begin\nmkdir -- \"$1\"\n sh /x' as root on server.\n", 1, true, ShellFailure.SudoNotAllowed },
        { "sudo: I'm sorry elio. I'm afraid I can't do that\n", 1, true, ShellFailure.SudoNotAllowed },
        { "sudo: sorry, you must have a tty to run sudo\n", 1, false, ShellFailure.SudoNeedsTerminal },
        { "sudo: unknown user: nobody2\nsudo: unable to initialize policy plugin\n", 1, false, ShellFailure.SudoUnknownUser },
        { "sudo: unknown user nobody2\nsudo: error initializing audit plugin sudoers_audit\n", 1, false, ShellFailure.SudoUnknownUser },
        { "sudo: user 'nobody2' not found\n", 1, false, ShellFailure.SudoUnknownUser },
        { "bash: line 1: sudo: command not found\n", 127, false, ShellFailure.SudoMissing },
        { "sh: 1: sudo: not found\n", 127, false, ShellFailure.SudoMissing },
        { "zsh:1: command not found: sudo\n", 127, false, ShellFailure.SudoMissing },
        { "LC_ALL=C: Command not found.\n", 1, false, ShellFailure.LoginShell },
        { "sudo: error in /etc/sudo.conf, line 0 while loading plugin \"sudoers_policy\"\n", 1, false, ShellFailure.Other },
        { "", 1, true, ShellFailure.Other },
    };

    [Theory]
    [MemberData(nameof(SudoSays))]
    public void WhatSudoSays_IsUnderstood(string said, int exitCode, bool passwordSent, ShellFailure kind)
    {
        ShellFilesException failure = ShellConnection.SudoFailure(said, exitCode, passwordSent, "nobody2");
        Assert.Equal(kind, failure.Kind);
        Assert.NotEqual(string.Empty, failure.Message);
        Assert.DoesNotContain(failure.Message, char.IsControl);
        Assert.InRange(failure.Message.Length, 1, 700);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("\n\n", "")]
    [InlineData("rm: can't remove '/x': Permission denied\n", "rm: can't remove '/x': Permission denied")]
    [InlineData("one\ntwo\nthree\n", "two; three")]
    [InlineData("\u001b[31mred\u001b[0m\a\r\n", "[31mred[0m")]
    [InlineData("name\u202egpj.exe\u2028x", "namegpj.exex")]
    [InlineData("0+0 records in\n0+0 records out\ndd: failed to open '/x': Permission denied\n", "dd: failed to open '/x': Permission denied")]
    [InlineData("12 bytes copied, 0.1 s, 1.2 kB/s\n", "")]
    [InlineData("abcdefghijklmnopqrstuvwxyz", "abcdefghijklmnopqrst…")]
    public void WhatAServerSays_IsMadeFitToShow(string said, string shown) =>
        Assert.Equal(shown, ShellConnection.Shown(said, said.StartsWith("abc", StringComparison.Ordinal) ? 20 : 300));

    [Fact]
    public void AWrongPassword_IsNotTriedAgainByItself()
    {
        var sudo = new ShellSudo("root");
        Assert.False(sudo.HasPassword);
        sudo.UsePassword("first");
        Assert.True(sudo.HasPassword);
        Assert.Null(sudo.RefusalOf("first"));

        sudo.Refused("first", new ShellFilesException(ShellFailure.SudoPasswordWrong, "no"));
        Assert.Equal(ShellFailure.SudoPasswordWrong, sudo.RefusalOf("first")!.Kind);
        Assert.False(sudo.WasAccepted("first"));

        // Another password, or the same one given by the user again, is a new try.
        sudo.UsePassword("second");
        Assert.Null(sudo.RefusalOf("second"));
        sudo.Refused("second", new ShellFilesException(ShellFailure.SudoPasswordWrong, "no"));
        sudo.UsePassword("second");
        Assert.Null(sudo.RefusalOf("second"));

        sudo.Accepted("second");
        Assert.True(sudo.WasAccepted("second"));
        Assert.False(sudo.WasAccepted("first"));
    }
}
