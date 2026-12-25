using System.Text;
using System.Text.RegularExpressions;
using Elio.Connections;

namespace Elio.Tests;

/// <summary>Programs on a real pseudo terminal of the system the tests run on.</summary>
public sealed class LocalShellTransportTests
{
    // What a program prints until it ends.
    private static async Task<string> OutputOfAsync(string commandLine, int columns, int rows)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using LocalShellTransport program = LocalShellTransport.Start(commandLine, columns, rows);
        using var output = new MemoryStream();
        byte[] buffer = new byte[4096];
        int count;
        while ((count = await program.ReadAsync(buffer, limit.Token)) > 0) output.Write(buffer, 0, count);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    /// <summary>
    /// The size is passed on again only when it changes, so one that did not arrive at the start stays wrong until then.
    /// macOS refuses a size that comes too early, and a shell there took its terminal to be 0 by 0.
    /// </summary>
    [Fact]
    public async Task AProgramKnowsTheSizeOfItsTerminal_WithoutAResize()
    {
        string said = await OutputOfAsync(OperatingSystem.IsWindows() ? "cmd.exe /d /c mode con" : "sh -c \"sleep 0.3; stty size\"", 111, 33);

        // Without what Windows adds to move the cursor, which has numbers of its own.
        string text = Regex.Replace(said, @"\x1b\[[0-9;?]*[ -/]*[@-~]", " ");
        Assert.Matches(@"\b33\D+111\b", text);
    }

    [Fact]
    public async Task AProgramThatEndsAtOnce_KeepsItsOutput()
    {
        for (int i = 0; i < 20; i++) Assert.Contains($"line-{i}", await OutputOfAsync(OperatingSystem.IsWindows() ? $"cmd.exe /d /c echo line-{i}" : $"echo line-{i}", 80, 25));
    }
}
