using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>A program that says how it was started: this assembly, run by .NET. See <see cref="TestProgram"/>.</summary>
internal static class ProgramStandIn
{
    /// <summary>The program that runs this assembly: the dotnet host the tests themselves were started with.</summary>
    public static string DotnetHost()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host)) return host;

        string root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        return Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    }

    /// <summary>What goes before a program's own arguments when it is started with <see cref="DotnetHost"/>.</summary>
    public static string[] Start { get; } = [typeof(FakePlugin).Assembly.Location, "fake-plugin", "say-how"];

    /// <summary>Makes a file that starts it the way npm's do: a batch file on Windows, a shell script elsewhere.</summary>
    public static string MakeScript(string folder, string name)
    {
        string path = Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".cmd" : name);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, $"@ECHO off\r\n\"{DotnetHost()}\" \"{Start[0]}\" fake-plugin say-how %*\r\n");
        }
        else
        {
            File.WriteAllText(path, $"#!/bin/sh\nexec '{DotnetHost()}' '{Start[0]}' fake-plugin say-how \"$@\"\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    /// <summary>Reads what a program prints until it ends.</summary>
    public static async Task<string> OutputOfAsync(LocalShellTransport program)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using (program)
        {
            using var output = new MemoryStream();
            byte[] buffer = new byte[4096];
            int count;
            while ((count = await program.ReadAsync(buffer, limit.Token)) > 0) output.Write(buffer, 0, count);
            return Encoding.UTF8.GetString(output.ToArray());
        }
    }

    /// <summary>What it said of one kind: "argument", "folder" or "variable".</summary>
    public static List<string> Said(string output, string what)
    {
        // A line longer than the terminal is wide is broken on Windows, and moving the cursor comes in between.
        string text = Regex.Replace(output, @"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\a]*\a|\s", string.Empty);
        return Regex.Matches(text, what + ":([0-9A-F]*);").Select(m => Encoding.UTF8.GetString(Convert.FromHexString(m.Groups[1].Value))).ToList();
    }
}
