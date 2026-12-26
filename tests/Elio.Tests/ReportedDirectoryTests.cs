using System.Diagnostics;
using System.Text;
using Elio.Connections;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>The folder a shell says it is in, and the lines that make a shell say it.</summary>
public sealed class ReportedDirectoryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("elio-reported-").FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("file://web1/home/me", "web1", "/home/me")]
    [InlineData("file://web1/home/me/", "web1", "/home/me")]
    [InlineData("FILE://web1/a%20b%25c%C3%A9", "web1", "/a b%cé")]
    [InlineData("file:///home/me", "", "/home/me")]
    [InlineData("file://localhost/", "", "/")]
    [InlineData("/home/me", "", "/home/me")]
    [InlineData("/", "", "/")]
    [InlineData(" /home/me ", "", "/home/me")]
    [InlineData(@"C:\Users\me", "", "/C:/Users/me")]
    [InlineData("C:/", "", "/C:/")]
    [InlineData(@"C:\", "", "/C:/")]
    [InlineData("C:", "", "/C:/")]
    [InlineData("file://PC/C:/Users/my%20name", "PC", "/C:/Users/my name")]
    [InlineData("file:///C:/", "", "/C:/")]
    public void OnAServer_ItIsAPathAsSftpHasThem(string reported, string computer, string path) =>
        Assert.Equal((computer, path), ReportedDirectory.OnServer(reported));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("~")]
    [InlineData("home/me")]
    [InlineData("file://web1")]
    [InlineData(@"HKLM:\Software")]
    [InlineData(@"\\server\share")]
    [InlineData("/a\0b")]
    [InlineData("/a\nb")]
    [InlineData("file://web1/a%0Ab")]
    [InlineData("file://web1/a%1B[31m")]
    public void OnAServer_WhatIsNoWholePath_IsNone(string reported) => Assert.Null(ReportedDirectory.OnServer(reported));

    [Theory]
    [InlineData("file://PC/C:/Users/me", @"C:\Users\me")]
    [InlineData("file:///c/Users/my%20name", @"C:\Users\my name")]
    [InlineData(@"C:\Users\me", @"C:\Users\me")]
    [InlineData("/d", @"D:\")]
    [InlineData("file://web1/home/me", @"\home\me")]
    [InlineData("file://web1", null)]
    [InlineData("", null)]
    public void HereOnWindows_ItIsAPathOfWindows(string reported, string? path)
    {
        if (OperatingSystem.IsWindows()) Assert.Equal(path, ReportedDirectory.ToLocalPath(reported));
    }

    [Fact]
    public void Bash_SaysWhereItIs_BesideItsMarks()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/bash")) return;

        string odd = Directory.CreateDirectory(Path.Combine(_folder, "it's %41 é")).FullName;
        string said = Say("/bin/bash", ["--noprofile", "--norc", "-i"], ShellIntegration.Bash + "\n" + ShellIntegration.Bash + $"\ncd \"{odd}\"\nfalse\n");
        IsSaid(said, odd);
        Assert.Contains("\u001b]133;D;1\u0007\u001b]133;A\u0007", said, StringComparison.Ordinal);
    }

    [Fact]
    public void Zsh_SaysWhereItIs_BesideItsMarks()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/zsh")) return;

        string odd = Directory.CreateDirectory(Path.Combine(_folder, "it's %41 é")).FullName;
        string said = Say("/bin/zsh", ["-f", "-i"], ShellIntegration.Zsh + "\n" + ShellIntegration.Zsh + $"\ncd \"{odd}\"\nfalse\n");
        IsSaid(said, odd);
        Assert.Contains("\u001b]133;D;1\u0007\u001b]133;A\u0007", said, StringComparison.Ordinal);
    }

    [Fact]
    public void PowerShell_SaysWhereItIs_BesideItsMarks()
    {
        if (!OperatingSystem.IsWindows()) return;

        string odd = Directory.CreateDirectory(Path.Combine(_folder, "it's %41 é")).FullName;
        string script = $"{ShellIntegration.PowerShell}; {ShellIntegration.PowerShell}; Set-Location -LiteralPath '{odd.Replace("'", "''", StringComparison.Ordinal)}'; Write-Output (prompt); Set-Location HKLM:; Write-Output (prompt)";
        string said = Say("powershell.exe", ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], string.Empty);
        IsSaid(said, odd);
        Assert.Contains("\u001b]133;D;0\u0007\u001b]133;A\u0007", said, StringComparison.Ordinal);
        Assert.Equal(2, said.Split("\u001b]7;").Length - 1);

        // Where the shell is in the registry, it is the last folder that counts.
        Assert.Equal(odd, ReportedDirectory.ToLocalPath(Reported(said, last: true)));
    }

    private static string Reported(string said, bool last = false)
    {
        int start = (last ? said.LastIndexOf("\u001b]7;", StringComparison.Ordinal) : said.IndexOf("\u001b]7;", StringComparison.Ordinal)) + 4;
        Assert.True(start > 3, said);
        return said[start..said.IndexOf('\u0007', start)];
    }

    // The last folder said is this one, whichever of the two ways to read it is asked.
    private static void IsSaid(string said, string folder)
    {
        string reported = Reported(said, last: true);
        Assert.StartsWith("file://", reported, StringComparison.Ordinal);
        Assert.Equal(folder, ReportedDirectory.ToLocalPath(reported));
        Assert.Equal(OperatingSystem.IsWindows() ? "/" + folder.Replace('\\', '/') : folder, ReportedDirectory.OnServer(reported)?.Path);
    }

    private string Say(string program, string[] arguments, string typed)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(program, arguments)
            {
                WorkingDirectory = _folder,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            },
        };

        // In the language a terminal of Elio's would have it start in.
        if (OperatingSystem.IsMacOS() && MacLocale.Missing(process.StartInfo.Environment.ToDictionary(v => v.Key, v => v.Value ?? string.Empty)) is { } locale)
            process.StartInfo.Environment[locale.Name] = locale.Value;

        process.Start();
        _ = process.StandardError.ReadToEndAsync();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        process.StandardInput.Write(typed);
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(TimeSpan.FromSeconds(60)));
        return output.Result;
    }
}
