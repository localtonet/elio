using System.Diagnostics;
using System.Text;
using Elio.Connections;
using Elio.Terminal;

namespace Elio.Tests;

/// <summary>The programs of lrzsz, which are what Xmodem and Ymodem meet on a server.</summary>
internal static class Lrzsz
{
    private static readonly Lazy<string?> Lacking = new(() =>
    {
        string[] folders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        string ending = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        string[] missing = ((string[])["sx", "sb", "rx", "rb"]).Where(program => !folders.Any(folder => File.Exists(Path.Combine(folder, program + ending)))).ToArray();
        return missing.Length == 0 ? null : $"Needs the programs of lrzsz, and these are not on PATH: {string.Join(", ", missing)}. The package is called lrzsz nearly everywhere.";
    });

    /// <summary>Why a test that runs them cannot run here, or null if it can.</summary>
    public static string? Missing => Lacking.Value;
}

/// <summary>Runs only where the programs of lrzsz are installed; skipped, and saying why, everywhere else.</summary>
internal sealed class LrzszFactAttribute : FactAttribute
{
    public LrzszFactAttribute() => Skip = Lrzsz.Missing;
}

/// <inheritdoc cref="LrzszFactAttribute" />
internal sealed class LrzszTheoryAttribute : TheoryAttribute
{
    public LrzszTheoryAttribute() => Skip = Lrzsz.Missing;
}

/// <summary>The same for a test that also runs the real terminal engine.</summary>
internal sealed class LrzszEngineFactAttribute : FactAttribute
{
    public LrzszEngineFactAttribute() => Skip = Lrzsz.Missing ?? (Engine.IsAvailable ? null : Engine.Missing);
}

/// <inheritdoc cref="LrzszEngineFactAttribute" />
internal sealed class LrzszEngineTheoryAttribute : TheoryAttribute
{
    public LrzszEngineTheoryAttribute() => Skip = Lrzsz.Missing ?? (Engine.IsAvailable ? null : Engine.Missing);
}

/// <summary>
/// Xmodem and Ymodem against the programs most servers have for them, with the time limits the app uses. Each program
/// runs on this computer, and what it reads and writes is the line. The last few run in a shell on a real pseudo terminal.
/// </summary>
public sealed class LrzszTests : TempDataDirectoryTest
{
    private const byte Padding = 0x1A;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string _theirs;

    public LrzszTests()
    {
        _theirs = Path.Combine(DataDirectory, "theirs");
        Directory.CreateDirectory(_theirs);
    }

    /// <summary>Keeps what arrives in memory, and says yes to every file.</summary>
    private sealed class Host : IModemHost
    {
        public List<(string Name, long Size, DateTimeOffset? Modified, MemoryStream Content, bool Complete)> Files { get; } = [];

        public Action<long>? OnProgress { get; set; }

        public string? Problem { get; private set; }

        private (string Name, long Size, DateTimeOffset? Modified) _offered;

        public Task<Stream?> AcceptFileAsync(string name, long size, DateTimeOffset? modified, CancellationToken cancellation)
        {
            _offered = (name, size, modified);
            return Task.FromResult<Stream?>(new MemoryStream());
        }

        public void FinishFile(Stream file, bool complete) => Files.Add((_offered.Name, _offered.Size, _offered.Modified, (MemoryStream)file, complete));

        public void ShowProgress(string name, long done, long total) => OnProgress?.Invoke(done);

        public void Finished(string? problem) => Problem = problem;
    }

    /// <summary>Runs one of the programs, and a transfer that talks to it, until both are done.</summary>
    /// <returns>How the program ended, and what it had to say.</returns>
    private async Task<(int ExitCode, string Said)> RunAsync(string program, string[] arguments, Func<Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>, ModemTransfer> begin)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(program, arguments) { WorkingDirectory = _theirs, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true },
        };
        process.Start();
        try
        {
            Task<string> said = process.StandardError.ReadToEndAsync();
            Stream line = process.StandardInput.BaseStream;
            ModemTransfer transfer = begin(async (data, cancellation) =>
            {
                await line.WriteAsync(data, cancellation);
                await line.FlushAsync(cancellation);
            });
            Task reading = Task.Run(async () =>
            {
                byte[] buffer = new byte[4096];
                int count;
                while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer)) > 0) await transfer.ReceiveAsync(buffer[..count], CancellationToken.None);
                transfer.ConnectionEnded();
            });

            await transfer.RunAsync().WaitAsync(Patience);
            transfer.TakeLeftovers();

            // The program has to know by itself that it is over: its line stays open until it has gone.
            await process.WaitForExitAsync().WaitAsync(Patience);
            await reading.WaitAsync(Patience);
            return (process.ExitCode, await said);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    // Every byte value many times over, the ones the protocols give a meaning to included.
    private static byte[] Content(int length)
    {
        byte[] content = new byte[length];
        new Random(length).NextBytes(content);
        return content;
    }

    private string Give(string name, byte[] content, DateTime? modified = null)
    {
        string path = Path.Combine(_theirs, name);
        File.WriteAllBytes(path, content);
        if (modified is { } time) File.SetLastWriteTimeUtc(path, time);
        return path;
    }

    private static ModemFile InMemory(string name, byte[] content, DateTimeOffset? modified = null) =>
        new(name, content.Length, modified, _ => Task.FromResult<Stream>(new MemoryStream(content)));

    /// <summary>Xmodem does not say how long a file is, so what arrives is the file and the padding of its last block.</summary>
    private static void AssertIsWithPadding(byte[] content, byte[] arrived)
    {
        Assert.Equal(content, arrived.AsSpan(0, Math.Min(arrived.Length, content.Length)).ToArray());
        Assert.InRange(arrived.Length - content.Length, 0, 1023);
        Assert.Equal(0, arrived.Length % 128);
        Assert.All(arrived.AsSpan(content.Length).ToArray(), value => Assert.Equal(Padding, value));
    }

    public static TheoryData<ModemProtocol, string, int> ToRx()
    {
        // Without -c the program asks for the older checksum, with it for the CRC. Few sizes, because it takes a second
        // over the end of every file.
        var data = new TheoryData<ModemProtocol, string, int>();
        foreach (ModemProtocol protocol in (ModemProtocol[])[ModemProtocol.Xmodem, ModemProtocol.Xmodem1K])
        {
            foreach (string check in (string[])["", "-c"])
            {
                foreach (int length in (int[])[128, 70_000]) data.Add(protocol, check, length);
            }
        }

        return data;
    }

    [LrzszTheory]
    [MemberData(nameof(ToRx))]
    public async Task Xmodem_SentToRx_Arrives(ModemProtocol protocol, string check, int length)
    {
        byte[] content = Content(length);
        var host = new Host();

        var (exit, said) = await RunAsync("rx", check.Length > 0 ? [check, "got.bin"] : ["got.bin"], send => ModemTransfer.Sending(protocol, [InMemory("ours.bin", content)], send, host));

        Assert.Null(host.Problem);
        Assert.True(exit == 0, $"rx ended with {exit}: {said}");
        AssertIsWithPadding(content, File.ReadAllBytes(Path.Combine(_theirs, "got.bin")));
    }

    [LrzszTheory]
    [InlineData("", 1)]
    [InlineData("", 128)]
    [InlineData("", 70_000)]
    [InlineData("-k", 1)]
    [InlineData("-k", 5000)]
    [InlineData("-k", 300_000)]
    public async Task Xmodem_SentBySx_Arrives(string blocks, int length)
    {
        byte[] content = Content(length);
        Give("theirs.bin", content);
        var host = new Host();

        var (exit, said) = await RunAsync("sx", blocks.Length > 0 ? [blocks, "theirs.bin"] : ["theirs.bin"], send => ModemTransfer.Receiving(ModemProtocol.Xmodem, send, host));

        Assert.Null(host.Problem);
        Assert.True(exit == 0, $"sx ended with {exit}: {said}");
        var file = Assert.Single(host.Files);
        Assert.True(file.Complete);
        AssertIsWithPadding(content, file.Content.ToArray());
    }

    [LrzszFact]
    public async Task Ymodem_SentToRb_ArrivesWithNamesSizesAndTimes()
    {
        var time = new DateTimeOffset(2021, 3, 4, 5, 6, 7, TimeSpan.Zero);
        (string Name, byte[] Content)[] files = [("f\u00fcrst f\u015fle.bin", Content(5000)), ("empty", []), ("large.bin", Content(300_000))];
        var host = new Host();

        var (exit, said) = await RunAsync("rb", [], send => ModemTransfer.Sending(ModemProtocol.Ymodem, files.Select(file => InMemory(file.Name, file.Content, time)).ToList(), send, host));

        Assert.Null(host.Problem);
        Assert.True(exit == 0, $"rb ended with {exit}: {said}");
        Assert.Equal(files.Select(file => file.Name).Order(StringComparer.Ordinal), Directory.GetFiles(_theirs).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal));
        foreach (var (name, content) in files)
        {
            string path = Path.Combine(_theirs, name);
            Assert.Equal(content, File.ReadAllBytes(path));
            Assert.Equal(time.UtcDateTime, File.GetLastWriteTimeUtc(path));
        }
    }

    [LrzszTheory]
    [InlineData("")]
    [InlineData("-k")]
    public async Task Ymodem_SentBySb_ArrivesWithNamesSizesAndTimes(string blocks)
    {
        var time = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        (string Name, byte[] Content)[] files = [("f\u00fcrst f\u015fle.bin", Content(5000)), ("empty", []), ("large.bin", Content(300_000))];
        foreach (var (name, content) in files) Give(name, content, time);
        var host = new Host();

        string[] arguments = [.. files.Select(file => file.Name)];
        var (exit, said) = await RunAsync("sb", blocks.Length > 0 ? [blocks, .. arguments] : arguments, send => ModemTransfer.Receiving(ModemProtocol.Ymodem, send, host));

        Assert.Null(host.Problem);
        Assert.True(exit == 0, $"sb ended with {exit}: {said}");
        Assert.Equal(files.Select(file => file.Name), host.Files.Select(file => file.Name));
        Assert.Equal(files.Select(file => (long)file.Content.Length), host.Files.Select(file => file.Size));
        for (int i = 0; i < files.Length; i++)
        {
            Assert.True(host.Files[i].Complete);
            Assert.Equal(files[i].Content, host.Files[i].Content.ToArray());
            Assert.Equal(new DateTimeOffset(time), host.Files[i].Modified);
        }
    }

    [LrzszTheory]
    [InlineData("rb", true)]
    [InlineData("rx", true)]
    [InlineData("sb", false)]
    [InlineData("sx", false)]
    public async Task Cancelled_TheProgramEndsToo(string program, bool elioSends)
    {
        byte[] content = Content(500_000);
        Give("theirs.bin", content);
        ModemProtocol protocol = program.EndsWith('b') ? ModemProtocol.Ymodem : ModemProtocol.Xmodem1K;
        ModemTransfer? transfer = null;
        var host = new Host();
        host.OnProgress = done =>
        {
            if (done > 20_000) transfer!.Cancel();
        };

        // That this comes back at all is the point: a program that had not understood would go on waiting for its line.
        var clock = Stopwatch.StartNew();
        var (exit, _) = await RunAsync(program, program == "rx" ? ["got.bin"] : elioSends ? [] : ["theirs.bin"], send => transfer = elioSends
            ? ModemTransfer.Sending(protocol, [InMemory("ours.bin", content)], send, host)
            : ModemTransfer.Receiving(protocol, send, host));

        Assert.Null(host.Problem);
        Assert.NotEqual(0, exit);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"{program} took {clock.Elapsed} to give up");
        Assert.All(host.Files, file => Assert.False(file.Complete));
    }

    [LrzszTheory]
    [InlineData("rb", true, 100)]
    [InlineData("rb", true, 700)]
    [InlineData("rb", true, 1300)]
    [InlineData("rb", true, 1900)]
    [InlineData("sb", false, 50)]
    [InlineData("sb", false, 200)]
    [InlineData("sb", false, 350)]
    public async Task CancelledAmongSmallFiles_TheProgramEndsToo(string program, bool elioSends, int delay)
    {
        // Between two files rb throws away what it is told, and sb takes it for "say that again". Small files leave little
        // else, and the moments tried here are spread over the two seconds one of them takes.
        string[] names = [.. Enumerable.Range(1, 20).Select(number => $"small{number}.txt")];
        if (!elioSends) foreach (string name in names) Give(name, Content(100));
        ModemTransfer? transfer = null;
        var clock = new Stopwatch();
        int steps = 0;
        var host = new Host();
        host.OnProgress = done =>
        {
            if (Interlocked.Increment(ref steps) != 2) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(delay);
                clock.Start();
                transfer!.Cancel();
            });
        };

        var (exit, _) = await RunAsync(program, elioSends ? [] : names, send => transfer = elioSends
            ? ModemTransfer.Sending(ModemProtocol.Ymodem, [.. names.Select(name => InMemory(name, Content(100)))], send, host)
            : ModemTransfer.Receiving(ModemProtocol.Ymodem, send, host));

        Assert.Null(host.Problem);
        Assert.NotEqual(0, exit);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), $"{program} took {clock.Elapsed} to give up");
    }

    // ---- In a shell on a real pseudo terminal ----------------------------------------------------

    // With a C in it, the letter that asks a sender for blocks. rx and rb often take their last answer with them as they
    // leave, and then this is what follows the end of a file.
    private const string Prompt = "[me@CentOS ~]$";

    private TerminalSession OpenShell()
    {
        // A shell that leaves its line to the system, as those of small devices do. One that edits its line itself forgives more.
        var terminal = new TerminalSession(LocalShellTransport.Start("/bin/sh", 80, 24, _theirs, new Dictionary<string, string> { ["PS1"] = Prompt + " ", ["ENV"] = string.Empty }), 80, 24);
        terminal.Start();
        return terminal;
    }

    private static string Screen(TerminalSession terminal) => string.Join('\n', Enumerable.Range(0, 24).Select(row => string.Concat(terminal.RowCells(row) ?? []).TrimEnd())).TrimEnd();

    private static async Task UntilAsync(TerminalSession terminal, Func<string, bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition(Screen(terminal)))
        {
            if (clock.Elapsed > Patience) Assert.Fail($"Waited in vain for this: {what}. On the screen:\n{Screen(terminal)}");
            await Task.Delay(20);
        }
    }

    /// <summary>Types the command that starts the other side, and waits until the shell has taken it.</summary>
    private static async Task StartAsync(TerminalSession terminal, string command)
    {
        await UntilAsync(terminal, screen => screen.EndsWith(Prompt, StringComparison.Ordinal), "the shell's prompt");

        // rx and rb ask as they start, and then only every ten seconds, so Elio had better listen by then.
        terminal.SendText($"clear; {(command.StartsWith('r') ? "sleep 1; " : string.Empty)}{command}\r");
        await UntilAsync(terminal, screen => screen.Length == 0, "an empty screen");
    }

    /// <summary>
    /// The terminal is the user's again, and soon: the prompt is there, nothing stands on the line behind it, and what is
    /// typed arrives as typed.
    /// </summary>
    private static async Task AssertIsATerminalAgainAsync(TerminalSession terminal, bool atTheTop = false)
    {
        var clock = Stopwatch.StartNew();
        while (terminal.ModemActive && clock.Elapsed < Patience) await Task.Delay(10);
        Assert.False(terminal.ModemActive);
        await UntilAsync(terminal, screen => screen.EndsWith(Prompt, StringComparison.Ordinal), "the prompt, and nothing behind it");
        if (atTheTop) Assert.Equal(Prompt, Screen(terminal));

        terminal.SendText("echo $((40 + 2)) things\r");
        await UntilAsync(terminal, screen => screen.EndsWith($"\n42 things\n{Prompt}", StringComparison.Ordinal), "the shell runs a command");
    }

    [LrzszEngineFact]
    public async Task Terminal_SendsAndReceives_AndIsATerminalAfterwards()
    {
        byte[] content = Content(100_000);
        await using TerminalSession terminal = OpenShell();

        await StartAsync(terminal, "rx -c alone.bin");
        var single = new Host();
        Assert.True(terminal.SendWithModem(ModemProtocol.Xmodem1K, [InMemory("up.bin", content)], single));
        await AssertIsATerminalAgainAsync(terminal);
        Assert.Null(single.Problem);
        AssertIsWithPadding(content, File.ReadAllBytes(Path.Combine(_theirs, "alone.bin")));

        await StartAsync(terminal, "rb");
        var sending = new Host();
        Assert.True(terminal.SendWithModem(ModemProtocol.Ymodem, [InMemory("up.bin", content), InMemory("second.bin", content[..777])], sending));
        await AssertIsATerminalAgainAsync(terminal);
        Assert.Null(sending.Problem);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_theirs, "up.bin")));
        Assert.Equal(content[..777], File.ReadAllBytes(Path.Combine(_theirs, "second.bin")));

        await StartAsync(terminal, "sb up.bin second.bin");
        var receiving = new Host();
        Assert.True(terminal.ReceiveWithModem(ModemProtocol.Ymodem, receiving));
        await AssertIsATerminalAgainAsync(terminal, atTheTop: true);
        Assert.Null(receiving.Problem);
        Assert.Equal(["up.bin", "second.bin"], receiving.Files.Select(file => file.Name));
        Assert.Equal(content, receiving.Files[0].Content.ToArray());
        Assert.Equal(content[..777], receiving.Files[1].Content.ToArray());
    }

    [LrzszEngineFact]
    public async Task Terminal_WhoseTransferIsCancelledHalfway_IsATerminalAfterwards()
    {
        byte[] content = Content(2_000_000);
        Give("down.bin", content);
        await using TerminalSession terminal = OpenShell();
        foreach (string command in (string[])["rx -c got.bin", "sb down.bin"])
        {
            bool sends = command.StartsWith("rx", StringComparison.Ordinal);
            await StartAsync(terminal, command);
            var host = new Host();
            host.OnProgress = done =>
            {
                if (done > 50_000) terminal.CancelModem();
            };
            Assert.True(sends ? terminal.SendWithModem(ModemProtocol.Xmodem1K, [InMemory("up.bin", content)], host) : terminal.ReceiveWithModem(ModemProtocol.Ymodem, host));
            await AssertIsATerminalAgainAsync(terminal);
            Assert.Null(host.Problem);
            Assert.All(host.Files, file => Assert.False(file.Complete));
        }
    }

    [LrzszEngineTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Terminal_WithOnlyTheShellOnTheLine_IsATerminalAfterwards(bool cancelled)
    {
        // The user forgot to start the other side. The letters it is asked with are typed into the shell meanwhile.
        await using TerminalSession terminal = OpenShell();
        await UntilAsync(terminal, screen => screen == Prompt, "the shell's prompt");
        var host = new Host();
        Assert.True(terminal.ReceiveWithModem(ModemProtocol.Ymodem, host));
        if (cancelled)
        {
            await Task.Delay(700);
            terminal.CancelModem();
        }

        await AssertIsATerminalAgainAsync(terminal, atTheTop: true);
        Assert.Equal(cancelled, host.Problem is null);
        Assert.Empty(host.Files);
    }
}
