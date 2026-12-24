using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// A real VNC server to test against, named by ELIO_TEST_VNC as host:port:password (the password may itself hold
/// colons). Its desktop should show something that stays as it is, such as a terminal with a listing in it.
/// </summary>
internal static class VncServer
{
    public const string Variable = "ELIO_TEST_VNC";

    public static VncTarget? FromEnvironment()
    {
        string[] parts = (Environment.GetEnvironmentVariable(Variable) ?? string.Empty).Split(':', 3);
        return parts.Length == 3 && int.TryParse(parts[1], out int port) && parts[0].Length > 0 ? new VncTarget(parts[0], port) { Password = parts[2] } : null;
    }
}

/// <summary>Runs only when ELIO_TEST_VNC names a server; skipped, and saying why, everywhere else.</summary>
internal sealed class VncFactAttribute : FactAttribute
{
    public VncFactAttribute()
    {
        if (VncServer.FromEnvironment() is null) Skip = $"Set {VncServer.Variable}=host:port:password to run this against a real VNC server.";
    }
}

/// <summary>
/// Logging in to a real VNC server and reading its picture in every form. Opt-in: these never run unless ELIO_TEST_VNC
/// is set, so the ordinary test run touches no network.
/// </summary>
public sealed class VncServerTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static VncTarget Target => VncServer.FromEnvironment()!;

    // The first whole picture of a desktop.
    private static async Task<(byte[] Pixels, int Width, int Height)> PictureAsync(VncTarget target)
    {
        using var limit = new CancellationTokenSource(Patience);
        await using VncSession session = await VncConnector.ConnectAsync(target, limit.Token);
        var came = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.FrameChanged += () => came.TrySetResult();
        session.Start();
        (byte[], int, int)? picture = null;
        while (picture is null)
        {
            await Task.WhenAny(came.Task, session.Completion).WaitAsync(limit.Token);
            if (session.Completion.IsCompleted) await session.Completion;
            session.ReadFrame((pixels, width, height, changed) =>
            {
                Assert.Equal(new RdpRect(0, 0, width, height), changed);
                picture = (pixels.ToArray(), width, height);
            });
            await Task.Delay(20, limit.Token);
        }

        return picture.Value;
    }

    [VncFact]
    public async Task ThePasswordOpensTheDesktopAndAllOfItIsShown()
    {
        (byte[] pixels, int width, int height) = await PictureAsync(Target);
        Assert.InRange(width, 200, VncLimits.LargestSide);
        Assert.InRange(height, 200, VncLimits.LargestSide);
        Assert.Equal(width * height * 4, pixels.Length);

        // Something is on it, and all of it is opaque.
        Assert.InRange(pixels.Chunk(4).Select(Convert.ToHexString).Distinct().Count(), 2, int.MaxValue);
        for (int alpha = 3; alpha < pixels.Length; alpha += 4) Assert.Equal(255, pixels[alpha]);
    }

    [VncFact]
    public async Task EveryFormOfThePictureShowsTheSame()
    {
        foreach (int encoding in new[] { VncDecoder.Zrle, VncDecoder.Hextile, VncDecoder.Rre })
        {
            // Compared anew if they differ, since the desktop itself may have changed between the two.
            for (int left = 4; left >= 0; left--)
            {
                (byte[] raw, int width, int height) = await PictureAsync(Target with { Encodings = [VncDecoder.Raw] });
                (byte[] pixels, int wide, int high) = await PictureAsync(Target with { Encodings = [encoding, VncDecoder.CopyRect, VncDecoder.Raw] });
                Assert.Equal((width, height), (wide, high));
                if (raw.AsSpan().SequenceEqual(pixels)) break;
                Assert.True(left > 0, VncDecoder.Name(encoding) + " shows another picture than Raw.");
            }
        }
    }

    [VncFact]
    public async Task AWrongPasswordIsRefusedAndTheRightOneStillWorks()
    {
        await Assert.ThrowsAsync<RdpLoginException>(() => PictureAsync(Target with { Password = "not-it" }));
        await Assert.ThrowsAsync<VncLoginNeededException>(() => PictureAsync(Target with { Password = null }));
        await PictureAsync(Target);
    }
}
