using Elio.Core;
using Elio.Rdp;

namespace Elio.Tests;

/// <summary>
/// What a Remote Desktop server is told of the display its desktop is shown on, and of what else the user has chosen.
/// These run the native library for real, against a stand-in for the server.
/// </summary>
public sealed class RdpDisplayTests
{
    private static async Task WithDesktopAsync(RdpServer server, RdpTarget target, CancellationToken limit, Func<IRdpSession, Task> use)
    {
        Task serving = server.OpenDesktopAsync();
        IRdpSession session;
        try
        {
            session = await new IronRdpConnector().ConnectAsync(target, _ => Task.FromResult(true), limit);
        }
        catch when (serving.IsFaulted)
        {
            // What the server did not like says more than that it hung up.
            await serving;
            throw;
        }

        try
        {
            session.Start();
            await use(session);
        }
        finally
        {
            await session.DisposeAsync();
            await serving;
        }
    }

    [Fact]
    public async Task ANewSize_IsToldToTheServer_AndTheDesktopComesBackInIt()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new RdpServer(limit.Token) { ListensToSizes = true };
        await WithDesktopAsync(server, server.Target, limit.Token, async session =>
        {
            session.Resize(1024, 768);
            Assert.Equal(new RdpMonitor(1024, 768, 271, 203, 100, 100), await server.Monitors.ReadAsync(limit.Token));

            session.Resize(640, 512);
            Assert.Equal((640, 512), Size(await server.Monitors.ReadAsync(limit.Token)));
            Assert.False(session.Completion.IsCompleted);
        });

        Assert.Equal((768, 576), Size(server.First));
    }

    private static readonly Version Server2022 = new(10, 0, 20348), Server2012 = new(6, 2, 9200);

    [Fact]
    public async Task Windows_IsToldFromTheBeginning_HowLargeEverythingIsToBe()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new RdpServer(limit.Token) { ListensToSizes = true, Windows = Server2022 };
        await WithDesktopAsync(server, server.Target with { Scaled = (1501, 1050, 150) }, limit.Token, async session =>
        {
            Assert.True(session.Scales);
            Assert.Equal(new RdpMonitor(1500, 1050, 265, 185, 150, 140), server.First);

            // What it knows already it is not told again, only what is new.
            session.Resize(1501, 1050, 150);
            session.Resize(1501, 1050, 200);
            Assert.Equal(new RdpMonitor(1500, 1050, 198, 139, 200, 180), await server.Monitors.ReadAsync(limit.Token));
            session.Resize(3000, 2000, 200);
            Assert.Equal(new RdpMonitor(3000, 2000, 397, 265, 200, 180), await server.Monitors.ReadAsync(limit.Token));
        });
    }

    [Fact]
    public async Task AWindowsThatDrawsNothingLarger_GetsTheSmallerDesktop()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new RdpServer(limit.Token) { Windows = Server2012 };
        await WithDesktopAsync(server, server.Target with { Scaled = (1600, 1200, 200) }, limit.Token, session =>
        {
            Assert.False(session.Scales);
            return Task.CompletedTask;
        });

        Assert.Equal((800, 600, 0), (server.First.Width, server.First.Height, server.First.Scale));
    }

    [Fact]
    public async Task AServerThatForgets_IsToldAgain_ButNotForEver()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // It asks while it still builds the desktop up in its new size, so this is also about hearing it then.
        using var server = new RdpServer(limit.Token) { ListensToSizes = true, Windows = Server2022, Forgets = true };
        await WithDesktopAsync(server, server.Target with { Scaled = (800, 600, 125) }, limit.Token, async session =>
        {
            session.Resize(1000, 700, 150);
            for (int i = 0; i < 3; i++) Assert.Equal((1000, 700), Size(await server.Monitors.ReadAsync(limit.Token)));
            session.Resize(900, 650, 150);
            Assert.Equal((900, 650), Size(await server.Monitors.ReadAsync(limit.Token)));
        });
    }

    // What there is to choose from, as [MS-RDPBCGR] 2.2.1.11.1.1.1 numbers it.
    [Flags]
    private enum Effect : uint
    {
        NoWallpaper = 0x01, NoFullWindowDrag = 0x02, NoMenuAnimations = 0x04, NoThemes = 0x08, NoPointerShadow = 0x20, SmoothLetters = 0x80, Glass = 0x100,
    }

    [Theory]
    [InlineData(DesktopQuality.Automatic, true, Effect.SmoothLetters | Effect.NoFullWindowDrag | Effect.NoMenuAnimations)]
    [InlineData(DesktopQuality.Automatic, false, Effect.SmoothLetters | Effect.NoFullWindowDrag | Effect.NoMenuAnimations | Effect.NoWallpaper | Effect.NoPointerShadow)]
    [InlineData(DesktopQuality.Everything, false, Effect.SmoothLetters | Effect.Glass)]
    [InlineData(DesktopQuality.Plain, true, Effect.SmoothLetters | Effect.NoFullWindowDrag | Effect.NoMenuAnimations | Effect.NoWallpaper | Effect.NoPointerShadow)]
    [InlineData(DesktopQuality.Least, true, Effect.NoFullWindowDrag | Effect.NoMenuAnimations | Effect.NoWallpaper | Effect.NoPointerShadow | Effect.NoThemes)]
    private async Task TheServerHears_WhatThePictureIsToLeaveOut(DesktopQuality quality, bool windows, Effect expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new RdpServer(limit.Token) { Windows = windows ? Server2022 : null };
        await WithDesktopAsync(server, server.Target with { Quality = quality }, limit.Token, _ => Task.CompletedTask);

        Assert.Equal(expected, (Effect)server.Effects);
    }

    [Theory]
    [InlineData(DesktopSound.There, true)]
    [InlineData(DesktopSound.Nowhere, false)]
    public async Task TheServerHears_WhereSoundIsToBePlayed(DesktopSound sound, bool there)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new RdpServer(limit.Token) { Windows = Server2022 };
        await WithDesktopAsync(server, server.Target with { Sound = sound }, limit.Token, _ => Task.CompletedTask);

        // The first says that nothing is to be sent here, the second that it is to be heard there.
        Assert.NotEqual(0u, server.LoginFlags & 0x80000);
        Assert.Equal(there, (server.LoginFlags & 0x2000) != 0);
    }

    [Fact]
    public async Task TheServerHears_WhichKeyboardIsTypedOn()
    {
        const uint TurkishF = 0x0001041F;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var server = new RdpServer(limit.Token) { Windows = Server2022 };
        await WithDesktopAsync(server, server.Target with { KeyboardLayout = TurkishF }, limit.Token, _ => Task.CompletedTask);
        Assert.Equal(TurkishF, server.KeyboardLayout);

        // Without a choice it is the one of this computer, which always has one on Windows.
        using var another = new RdpServer(limit.Token) { Windows = Server2022 };
        await WithDesktopAsync(another, another.Target, limit.Token, _ => Task.CompletedTask);
        if (OperatingSystem.IsWindows()) Assert.NotEqual(0u, another.KeyboardLayout);
    }

    private static (int Width, int Height) Size(RdpMonitor monitor) => (monitor.Width, monitor.Height);
}
