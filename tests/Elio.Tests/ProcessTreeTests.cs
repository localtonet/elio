using System.Diagnostics;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>
/// Telling a shell that sits at its prompt from one with a job in it, which decides whether closing its window
/// needs a question. It may only ever say "idle" of what it can see through, so the tests lean on the other side:
/// anything unknown is not idle.
/// </summary>
public sealed class ProcessTreeTests
{
    // PowerShell alone can take many seconds to start on a busy computer.
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

    private static bool CanSeeProcesses => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    // A shell kept waiting on its input, and one that is running a program for half a minute.
    private static Process Start(bool busy)
    {
        ProcessStartInfo start = OperatingSystem.IsWindows()
            ? new("cmd.exe", busy ? "/d /c \"ping -n 30 127.0.0.1 > NUL & rem\"" : "/d /k")
            : new("sh", busy ? "-c \"sleep 30; :\"" : "-s");
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        return Process.Start(start) ?? throw new InvalidOperationException("The shell did not start.");
    }

    private static void End(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It ended by itself.
        }

        process.Dispose();
    }

    // Asked again for a while: a process takes a moment to show up in the list, and a job a moment to start.
    private static bool Eventually(Func<bool> holds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < Patience)
        {
            if (holds()) return true;
            Thread.Sleep(50);
        }

        return holds();
    }

    [Fact]
    public void AProgramThatIsNoShell_IsNeverCalledIdle() =>
        Assert.Empty(ProcessTree.IdleShells([Environment.ProcessId]));

    [Fact]
    public void AProcessThatIsNotThere_IsNeverCalledIdle() =>
        Assert.Empty(ProcessTree.IdleShells([int.MaxValue - 7]));

    [Fact]
    public void NoShells_NoAnswer() =>
        Assert.Empty(ProcessTree.IdleShells([]));

    [Fact]
    public void AShellWaitingAtItsPrompt_IsIdle_WhereProcessesCanBeSeen()
    {
        Process shell = Start(busy: false);
        try
        {
            if (CanSeeProcesses) Assert.True(Eventually(() => ProcessTree.IdleShells([shell.Id]).Contains(shell.Id)));
            else Assert.Empty(ProcessTree.IdleShells([shell.Id]));
        }
        finally
        {
            End(shell);
        }
    }

    [Fact]
    public void AShellRunningAProgram_IsNotIdle()
    {
        Process shell = Start(busy: true);
        try
        {
            Assert.True(Eventually(() => !ProcessTree.IdleShells([shell.Id]).Contains(shell.Id)));

            // And it stays that way for as long as the program runs, not only at the moment it was first seen.
            Thread.Sleep(300);
            Assert.DoesNotContain(shell.Id, ProcessTree.IdleShells([shell.Id]));
        }
        finally
        {
            End(shell);
        }
    }

    // Says that it runs by making one file, and goes on until there is another one.
    private const string PowerShellScript = "Set-Content runs 1; while (-not (Test-Path ends)) { Start-Sleep -Milliseconds 100 }";
    private const string PowerShellJob = "Start-Job { Set-Location $args[0]; " + PowerShellScript + " } -ArgumentList $pwd.Path";

    /// <summary>
    /// A script that PowerShell or cmd carries out itself starts no process, and may well sleep most of the time.
    /// Its shell is at work all the same, until it is over. So is one with a job in the background.
    /// </summary>
    [Theory]
    [InlineData(@"cmd.exe /d /k .\script.bat")]
    [InlineData("powershell.exe -NoLogo -NoProfile -NoExit -Command \"" + PowerShellScript + "\"")]
    [InlineData("powershell.exe -NoLogo -NoProfile -NoExit -Command \"" + PowerShellJob + "\"")]
    [InlineData("pwsh.exe -NoLogo -NoProfile -NoExit -Command \"" + PowerShellScript + "\"")]
    [InlineData("pwsh.exe -NoLogo -NoProfile -NoExit -Command \"" + PowerShellJob + " | Wait-Job\"")]
    public async Task AShellOfWindowsRunningAScriptOfItsOwn_IsNotIdle_UntilItIsOver(string commandLine)
    {
        if (!OperatingSystem.IsWindows()) return;

        string folder = Directory.CreateDirectory(Path.Combine(TestData.Root, Guid.NewGuid().ToString("N"))).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "script.bat"), "@echo off\r\necho 1 > runs\r\n:again\r\nif not exist ends goto again\r\n");
        LocalShellTransport shell;
        try
        {
            shell = LocalShellTransport.Start(commandLine, 80, 25, folder);
        }
        catch (IOException) when (commandLine.StartsWith("pwsh", StringComparison.Ordinal))
        {
            // Unlike the other two, this one is not on every computer.
            return;
        }

        await using (shell)
        {
            _ = TakeOutputAsync(shell);
            Assert.True(Eventually(() => File.Exists(Path.Combine(folder, "runs"))), "The script did not start.");
            for (int i = 0; i < 3; i++) Assert.Empty(ProcessTree.IdleShells([shell.ProcessId]));

            await File.WriteAllTextAsync(Path.Combine(folder, "ends"), "1");
            Assert.True(Eventually(() => ProcessTree.IdleShells([shell.ProcessId]).Contains(shell.ProcessId)), "The shell is at its prompt again, but is not called idle.");
        }
    }

    /// <summary>A shell started at the prompt of another one of its kind is one more prompt, not a job.</summary>
    [Theory]
    [InlineData("cmd.exe /d /k cmd.exe /d /k")]
    [InlineData("powershell.exe -NoLogo -NoProfile -NoExit -Command powershell.exe -NoLogo -NoProfile")]
    public async Task AShellInsideAShellOfWindows_IsIdleAtItsPrompt(string commandLine)
    {
        if (!OperatingSystem.IsWindows()) return;

        await using LocalShellTransport shell = LocalShellTransport.Start(commandLine, 80, 25);
        _ = TakeOutputAsync(shell);
        Assert.True(Eventually(() => ProcessTree.IdleShells([shell.ProcessId]).Contains(shell.ProcessId)));
    }

    // What a terminal does with it, since a shell whose output nobody takes comes to a stop.
    private static Task TakeOutputAsync(LocalShellTransport shell) => Task.Run(async () =>
    {
        byte[] buffer = new byte[4096];
        while (await shell.ReadAsync(buffer, CancellationToken.None) > 0)
        {
        }
    });

    [Fact]
    public void EachShellIsAnsweredForOnItsOwn()
    {
        if (!CanSeeProcesses) return;

        Process waiting = Start(busy: false);
        Process working = Start(busy: true);
        try
        {
            Assert.True(Eventually(() =>
            {
                HashSet<int> idle = ProcessTree.IdleShells([waiting.Id, working.Id]);
                return idle.Contains(waiting.Id) && !idle.Contains(working.Id);
            }));
        }
        finally
        {
            End(waiting);
            End(working);
        }
    }

    /// <summary>A tab is named after the tool and not after its command, which for Antigravity CLI tells nobody much.</summary>
    [Theory]
    [InlineData("agy", "Antigravity")]
    [InlineData("gemini", "Gemini")]
    public void AnAiToolUnderAShell_IsCalledByItsName(string command, string name) =>
        Assert.Equal(name, CodingAgents.Among(["conhost", command]));
}
