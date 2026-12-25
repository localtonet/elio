using Elio.Connections;

namespace Elio.Tests;

/// <summary>Two copies of Elio on one computer that reach each other under a name.</summary>
public sealed class OwnerPipeTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static string NewAddress() => OwnerPipe.AddressFor("elio-test-" + Guid.NewGuid().ToString("N")[..12]);

    private static async Task<Stream> ConnectAsync(string address) => await OwnerPipe.ConnectAsync(address, Patience, CancellationToken.None) ?? throw new IOException("Nobody answered.");

    private static async Task<string> ReadAsync(Stream stream)
    {
        byte[] buffer = new byte[100];
        int count = await stream.ReadAsync(buffer).AsTask().WaitAsync(Patience);
        return System.Text.Encoding.UTF8.GetString(buffer, 0, count);
    }

    [Fact]
    public async Task SeveralConnect_AndEachIsHeardByItself()
    {
        using var listener = new OwnerPipeListener(NewAddress());
        for (int i = 0; i < 3; i++)
        {
            Task<Stream> accepted = listener.AcceptAsync(CancellationToken.None);
            await using Stream there = await ConnectAsync(listener.Address);
            await using Stream here = await accepted.WaitAsync(Patience);

            await there.WriteAsync("asked"u8.ToArray());
            Assert.Equal("asked", await ReadAsync(here));
            await here.WriteAsync("answered"u8.ToArray());
            Assert.Equal("answered", await ReadAsync(there));

            await here.DisposeAsync();
            Assert.Empty(await ReadAsync(there));
        }
    }

    [Fact]
    public async Task WhereNobodyListens_ThereIsNoConnection()
    {
        Assert.Null(await OwnerPipe.ConnectAsync(NewAddress(), TimeSpan.FromMilliseconds(200), CancellationToken.None));

        string address = NewAddress();
        new OwnerPipeListener(address).Dispose();
        Assert.Null(await OwnerPipe.ConnectAsync(address, TimeSpan.FromMilliseconds(200), CancellationToken.None));
    }

    [Fact]
    public async Task WaitingForSomeone_CanBeGivenUp()
    {
        using var listener = new OwnerPipeListener(NewAddress());
        using var cancel = new CancellationTokenSource();
        Task<Stream> accepted = listener.AcceptAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accepted.WaitAsync(Patience));

        // And the next one is served all the same.
        accepted = listener.AcceptAsync(CancellationToken.None);
        await using Stream there = await ConnectAsync(listener.Address);
        await using Stream here = await accepted.WaitAsync(Patience);
    }

    [UnixFact]
    public void TheSocket_IsForItsOwnerAlone()
    {
        if (OperatingSystem.IsWindows()) return;

        using var listener = new OwnerPipeListener(NewAddress());

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(listener.Address) & ~UnixFileMode.UserExecute);
        UnixFileMode folder = File.GetUnixFileMode(Path.GetDirectoryName(listener.Address)!);
        Assert.Equal(UnixFileMode.None, folder & (UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
    }
}
