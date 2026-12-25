using Elio.Connections;

namespace Elio.Tests;

/// <summary>Finding a program where a terminal of the user's would find it.</summary>
public sealed class LocalProgramsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio-programs-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Make(string folder, string file, bool canStart = true)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(_folder, folder)).FullName, file);
        File.WriteAllText(path, string.Empty);
        if (!OperatingSystem.IsWindows() && canStart) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return path;
    }

    private string In(string folder) => Path.Combine(_folder, folder);

    private static Dictionary<string, string> Path_(params string[] folders) => new() { ["PATH"] = string.Join(Path.PathSeparator, folders) };

    private static string File_(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    [Fact]
    public void TheFirstFolderOnThePath_ThatHasIt_Counts()
    {
        Make("a", "other");
        string first = Make("b", File_("tool"));
        Make("c", File_("tool"));

        Assert.Equal(first, LocalPrograms.Find("tool", Path_(In("a"), In("gone"), In("b"), In("c"))));
        Assert.Null(LocalPrograms.Find("tool", Path_(In("a"))));
    }

    // Where an installer puts it without telling the shell, or before the shell has heard of it.
    [Fact]
    public void AfterThePath_TheUsualFoldersAreLookedIn()
    {
        string usual = Make("usual", File_("tool"));
        Environment.SetEnvironmentVariable("ELIO_TEST_FOLDER", _folder);
        try
        {
            string written = Path.Combine("%ELIO_TEST_FOLDER%", "usual");
            Assert.Equal(usual, LocalPrograms.Find("tool", Path_(In("gone")), written));

            string first = Make("path", File_("tool"));
            Assert.Equal(first, LocalPrograms.Find("tool", Path_(In("path")), written));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ELIO_TEST_FOLDER", null);
        }
    }

    // Anything could lie in the folder Elio happens to be in, or in one that a word on the path names only from there.
    [Theory]
    [InlineData(".")]
    [InlineData("tools")]
    [InlineData("%NO_SUCH_VARIABLE%")]
    public void AFolderThatDependsOnWhereElioIs_IsLeftOut(string onPath)
    {
        string before = Environment.CurrentDirectory;
        Make("tools", File_("tool"));
        Make(".", File_("tool"));
        try
        {
            Environment.CurrentDirectory = _folder;
            Assert.Null(LocalPrograms.Find("tool", Path_(onPath), onPath));
        }
        finally
        {
            Environment.CurrentDirectory = before;
        }
    }

    // npm puts a script for Unix shells beside the batch file, and Windows cannot start that one.
    [WindowsFact]
    public void OnWindows_OnlyWhatWindowsCanStartIsTaken()
    {
        Make("npm", "tool");
        Make("npm", "tool.ps1");
        Assert.Null(LocalPrograms.Find("tool", Path_(In("npm"))));

        string batch = Make("npm", "tool.cmd");
        Assert.Equal(batch, LocalPrograms.Find("tool", Path_($"\"{In("npm")}\"")));

        string program = Make("npm", "tool.exe");
        Assert.Equal(program, LocalPrograms.Find("tool", Path_(In("npm"))));
    }

    [UnixFact]
    public void ElsewhereAFileThatMayNotBeRun_IsNoProgram()
    {
        Make("a", "tool", canStart: false);
        string program = Make("b", "tool");

        Assert.Equal(program, LocalPrograms.Find("tool", Path_(In("a"), In("b"))));
    }

    // ---- What a shell says it has set --------------------------------------------------------

    [Fact]
    public void WhatTheShellPrints_IsReadBetweenTheMarks()
    {
        const string said = "Welcome!\r\n\u001b[1mPATH=/wrong\u001b[0m\r\nm-1\r\nPATH=/usr/bin:/opt/x\0HOME=/home/me\0NOTE=two\r\nlines = one\0EMPTY=\0SHLVL=2\0PWD=/tmp\0m-1\r\n$ LATER=1";

        Dictionary<string, string> environment = LocalPrograms.Parse(said, "m-1")!;

        Assert.Equal(["EMPTY", "HOME", "NOTE", "PATH"], environment.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("/usr/bin:/opt/x", environment["PATH"]);
        Assert.Equal("two\nlines = one", environment["NOTE"]);
        Assert.Equal(string.Empty, environment["EMPTY"]);
    }

    [Fact]
    public void WithoutZeros_ALineThatNamesNothingGoesWithTheOneBefore()
    {
        Dictionary<string, string> environment = LocalPrograms.Parse("m-1\nPATH=/bin\nNOTE=first\n second\nTERM=xterm\nm-1\n", "m-1")!;

        Assert.Equal(["NOTE", "PATH"], environment.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("first\n second", environment["NOTE"]);
    }

    // dash puts the last word of a command into this variable, and the command before was the one that prints the mark.
    [Theory]
    [InlineData("m-1\nHOME=/home/me\0_=m-1\0PATH=/bin\0m-1\n")]
    [InlineData("m-1\nHOME=/home/me\n_=m-1\nPATH=/bin\nm-1\n")]
    public void TheMarkInAVariable_IsNotTheEnd(string said)
    {
        Dictionary<string, string> environment = LocalPrograms.Parse(said, "m-1")!;

        Assert.Equal(["HOME", "PATH"], environment.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("/bin", environment["PATH"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a prompt $ ")]
    [InlineData("m-1")]
    [InlineData("m-1\nPATH=/bin\0")]
    [InlineData("m-1\n_=m-1\0PATH=/bin\0")]
    public void UntilItHasSaidEverything_NothingIsTaken(string said) => Assert.Null(LocalPrograms.Parse(said, "m-1"));

    [UnixFact]
    public async Task AShell_TellsItsEnvironment()
    {
        Dictionary<string, string>? environment = await LocalPrograms.AskShellAsync("/bin/sh", CancellationToken.None);

        Assert.NotNull(environment);
        Assert.NotEmpty(environment["PATH"]);
        Assert.Equal(Environment.GetEnvironmentVariable("HOME"), environment["HOME"]);
        Assert.DoesNotContain("PWD", environment.Keys);
    }

    [UnixFact]
    public async Task AShellThatIsNone_IsNoAnswer()
    {
        Assert.Null(await LocalPrograms.AskShellAsync("/bin/true", CancellationToken.None));
        Assert.Null(await LocalPrograms.AskShellAsync("/no/such/shell", CancellationToken.None));
    }

    [WindowsFact]
    public async Task OnWindows_ThePathIsTheOneElioHas_AndWhatWasAddedSince()
    {
        IReadOnlyDictionary<string, string> environment = await LocalPrograms.EnvironmentAsync(CancellationToken.None);

        string[] own = Environment.GetEnvironmentVariable("PATH")!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.Equal(["PATH"], environment.Keys);
        Assert.Equal(own, environment["PATH"].Split(';').Take(own.Length));
        Assert.EndsWith("cmd.exe", LocalPrograms.Find("cmd", environment), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>A test of what only a system with a Unix shell has.</summary>
internal sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "This is about systems with a Unix shell.";
    }
}
