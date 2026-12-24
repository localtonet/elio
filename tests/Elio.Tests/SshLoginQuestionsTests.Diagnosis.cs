using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

// What "Diagnose" says of a server that is broken, against the same pretend server.
public sealed partial class SshLoginQuestionsTests
{
    [Theory]
    [InlineData("nothing")]
    [InlineData("a name and no key")]
    [InlineData("a point of one byte")]
    [InlineData("a point that is not on the curve")]
    [InlineData("a curve that does not exist")]
    [InlineData("a length that goes past the end")]
    [InlineData("a length that is less than nothing")]
    public async Task AServerThatShowsNoProperKey_IsSaidToFailThere(string shown)
    {
        byte[] point = [4, .. Enumerable.Repeat((byte)7, 64)];
        byte[] key = shown switch
        {
            "nothing" => [],
            "a name and no key" => new Writer().Text(Wire.HostKeyKind).ToArray(),
            "a point of one byte" => new Writer().Text(Wire.HostKeyKind).Text("nistp256").Bytes([4]).ToArray(),
            "a point that is not on the curve" => new Writer().Text(Wire.HostKeyKind).Text("nistp256").Bytes(point).ToArray(),
            "a curve that does not exist" => new Writer().Text(Wire.HostKeyKind).Text("nistp999").Bytes(point).ToArray(),
            "a length that goes past the end" => [0, 0, 0, 200, 1, 2, 3],
            _ => [255, 255, 255, 255, 1, 2, 3],
        };
        using var server = new StandingServer(new Script(), key);

        List<DiagnosticStep> steps = await ConnectionDiagnostics.RunAsync("127.0.0.1", server.Port, CancellationToken.None);

        Assert.Equal([true, true, true, false], steps.Select(step => step.Passed));
        Assert.Equal(L.T("Host key"), steps[^1].Name);
        Assert.NotEmpty(steps[^1].Detail);
    }

    [Fact]
    public async Task TheKeyOfAServer_IsShownByItsFingerprint()
    {
        using var server = new StandingServer(new Script());

        List<DiagnosticStep> steps = await ConnectionDiagnostics.RunAsync("127.0.0.1", server.Port, CancellationToken.None);

        Assert.Equal(new DiagnosticStep(L.T("Host key"), true, $"{server.HostKey.Algorithm} {server.HostKey.Fingerprint}"), steps[^1]);
    }
}
