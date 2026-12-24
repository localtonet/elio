using System.Net.Sockets;
using System.Text;
using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>The first words with a VNC server, against a stand-in that says what a real one would, and what none should.</summary>
public sealed class VncConnectorTests
{
    private static readonly byte[] Challenge = [.. Enumerable.Range(0, 16).Select(i => (byte)(i * 11))];

    // Lets the viewer try, and returns what the connection ended with.
    private static async Task<Exception> FailsAsync(Func<VncStandIn.Visitor, Task> script, Func<VncTarget, VncTarget>? with = null)
    {
        using var server = new VncStandIn();
        Task serving = server.ServeAsync(script);
        VncTarget target = with is null ? server.Target : with(server.Target);
        Exception failure = await Assert.ThrowsAnyAsync<Exception>(() => VncConnector.ConnectAsync(target, VncStandIn.Patience));
        await serving;
        return failure;
    }

    [Theory]
    [InlineData("003.003", "RFB 003.003\n")]
    [InlineData("003.005", "RFB 003.003\n")]
    [InlineData("003.007", "RFB 003.007\n")]
    [InlineData("003.008", "RFB 003.008\n")]
    [InlineData("003.889", "RFB 003.008\n")]
    [InlineData("004.001", "RFB 003.008\n")]
    [InlineData("005.000", "RFB 003.008\n")]
    public async Task EveryVersionIsAnsweredWithTheNewestThatBothKnow(string version, string answer)
    {
        using var server = new VncStandIn();
        Task<(string, byte[])> serving = server.ServeAsync(async visitor =>
        {
            string said = await visitor.GreetAsync(version);
            bool old = said.EndsWith("3\n", StringComparison.Ordinal);
            if (old)
            {
                await visitor.SendAsync(new Rfb().U32(2));
            }
            else
            {
                await visitor.SendAsync(new Rfb().U8(2, 19, 2));
                Assert.Equal([2], await visitor.ReadAsync(1));
            }

            await visitor.SendAsync(new Rfb().Raw(Challenge));
            byte[] response = await visitor.ReadAsync(16);
            await visitor.SendAsync(new Rfb().U32(0));
            await visitor.OpenAsync(640, 480, "a\u0007 desk\u202E of\nmine");
            return (said, response);
        });

        await using VncSession session = await VncConnector.ConnectAsync(server.Target with { Password = "sesame" }, VncStandIn.Patience);
        (string said, byte[] response) = await serving;
        Assert.Equal(answer, said);
        Assert.Equal(VncAuth.Answer(Challenge, "sesame"), response);

        // The server's own words are cleaned before anyone sees them.
        Assert.Equal("a desk ofmine", session.Name);
    }

    [Theory]
    [InlineData("003.003")]
    [InlineData("003.007")]
    [InlineData("003.008")]
    public async Task AServerWithoutAPasswordIsOpenedOnlyWhenThatWasAgreedTo(string version)
    {
        Exception failure = await FailsAsync(async visitor =>
        {
            await visitor.GreetAsync(version);
            await visitor.SendAsync(version == "003.003" ? new Rfb().U32(1) : new Rfb().U8(1, 1));

            // It goes without another word, and leaves a password that was given to itself too.
            Assert.Equal(0, await visitor.Stream.ReadAsync(new byte[1], VncStandIn.Patience));
        }, target => target with { Password = "sesame" });
        Assert.IsType<VncUnprotectedException>(failure);

        using var server = new VncStandIn();
        Task serving = server.ServeAsync(async visitor =>
        {
            await visitor.GreetAsync(version);
            await visitor.SendAsync(version == "003.003" ? new Rfb().U32(1) : new Rfb().U8(1, 1));
            if (version != "003.003") Assert.Equal([1], await visitor.ReadAsync(1));
            if (version == "003.008") await visitor.SendAsync(new Rfb().U32(0));
            await visitor.OpenAsync(64, 48);
        });
        await using VncSession session = await VncConnector.ConnectAsync(server.Target with { AllowUnprotected = true }, VncStandIn.Patience);
        await serving;
        Assert.Equal("desk", session.Name);
    }

    [Fact]
    public async Task AServerThatAsksForAPasswordIsLeftUntilThereIsOne()
    {
        var needed = Assert.IsType<VncLoginNeededException>(await FailsAsync(Offer(2, 1)));
        Assert.False(needed.NeedsUser);

        // A Mac wants to know who it is. With a name but no password there is still something to ask for.
        Assert.True(Assert.IsType<VncLoginNeededException>(await FailsAsync(Offer(30, 33))).NeedsUser);
        Assert.True(Assert.IsType<VncLoginNeededException>(await FailsAsync(Offer(30), target => target with { Password = "sesame" })).NeedsUser);
        Assert.True(Assert.IsType<VncLoginNeededException>(await FailsAsync(Offer(2, 30), target => target with { User = "someone" })).NeedsUser);

        static Func<VncStandIn.Visitor, Task> Offer(params int[] kinds) => async visitor =>
        {
            await visitor.GreetAsync("003.008");
            await visitor.SendAsync(new Rfb().U8(kinds.Length).U8(kinds));
            Assert.Equal(0, await visitor.Stream.ReadAsync(new byte[1], VncStandIn.Patience));
        };
    }

    [Theory]
    [InlineData("003.003", "", "")]
    [InlineData("003.007", "", "")]
    [InlineData("003.008", "", "")]
    [InlineData("003.008", "Authentication\u001B[31m failed", "Authentication[31m failed")]
    public async Task AWrongPasswordIsSaidToBeOne(string version, string reason, string shown)
    {
        var refused = Assert.IsType<RdpLoginException>(await FailsAsync(async visitor =>
        {
            await visitor.GreetAsync(version);
            if (version == "003.003")
            {
                await visitor.SendAsync(new Rfb().U32(2));
            }
            else
            {
                await visitor.SendAsync(new Rfb().U8(1, 2));
                await visitor.ReadAsync(1);
            }

            await visitor.SendAsync(new Rfb().Raw(Challenge));
            await visitor.ReadAsync(16);
            await visitor.SendAsync(new Rfb().U32(1));
            if (reason.Length > 0) await visitor.SendAsync(new Rfb().Text(reason));
        }, target => target with { Password = "wrong" }));

        Assert.StartsWith("The server did not accept the login.", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith(shown, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong", refused.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("003.003")]
    [InlineData("003.008")]
    public async Task AServerThatRefusesIsQuoted(string version)
    {
        // Longer than any reason needs to be. A line of it is shown.
        string reason = "Too many security failures" + new string('!', 5000);
        var refused = Assert.IsType<VncException>(await FailsAsync(async visitor =>
        {
            await visitor.GreetAsync(version);
            await visitor.SendAsync((version == "003.003" ? new Rfb().U32(0) : new Rfb().U8(0)).Text(reason));
        }));
        Assert.Contains("Too many security failures", refused.Message, StringComparison.Ordinal);
        Assert.InRange(refused.Message.Length, 100, 300);
    }

    [Fact]
    public async Task KindsOfLoginThatElioCannotDoAreNamed()
    {
        var refused = Assert.IsType<VncException>(await FailsAsync(async visitor =>
        {
            await visitor.GreetAsync("003.008");
            await visitor.SendAsync(new Rfb().U8(4, 19, 18, 77, 77));
        }));
        Assert.Contains(": VeNCrypt, TLS, 77.", refused.Message, StringComparison.Ordinal);

        Assert.Contains(": 5000.", (await FailsAsync(async visitor =>
        {
            await visitor.GreetAsync("003.003");
            await visitor.SendAsync(new Rfb().U32(5000));
        })).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SSH-2.0-OpenSSH_9.6\r\n")]
    [InlineData("HTTP/1.1 400 Bad Request\r\n\r\n")]
    [InlineData("RFB 002.002\n")]
    [InlineData("RFB 00x.008\n")]
    [InlineData("RFB 000.000\n")]
    public async Task WhatIsNotVncIsSaidToBeNone(string greeting)
    {
        var refused = Assert.IsType<VncException>(await FailsAsync(visitor => visitor.Stream.WriteAsync(Encoding.ASCII.GetBytes(greeting), VncStandIn.Patience).AsTask()));
        Assert.Equal("The server at this address does not speak VNC.", refused.Message);
    }

    [Fact]
    public async Task AConnectionThatEndsIsToldApartFromOneThatNeverBegan()
    {
        Assert.IsType<VncNoAnswerException>(await FailsAsync(_ => Task.CompletedTask));
        Assert.IsType<VncException>(await FailsAsync(async visitor =>
        {
            await visitor.GreetAsync("003.008");
            await visitor.SendAsync(new Rfb().U8(3, 1));
        }));
    }

    [Fact]
    public async Task AServerThatSaysNothingIsNotWaitedForForever()
    {
        // Not a word, and then a word now and then, which every single wait is patient enough for.
        Exception silent = await FailsAsync(Silence, target => target with { HandshakeStep = TimeSpan.FromMilliseconds(200) });
        Assert.IsType<TimeoutException>(silent);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Exception slow = await FailsAsync(async visitor =>
        {
            try
            {
                foreach (byte letter in "RFB 003.008\nand so on"u8.ToArray())
                {
                    await visitor.Stream.WriteAsync(new[] { letter }, VncStandIn.Patience);
                    await Task.Delay(100);
                }
            }
            catch (IOException)
            {
            }
        }, target => target with { Handshake = TimeSpan.FromMilliseconds(500) });
        Assert.IsType<TimeoutException>(slow);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(10));

        static async Task Silence(VncStandIn.Visitor visitor) => Assert.Equal(0, await visitor.Stream.ReadAsync(new byte[1], VncStandIn.Patience));
    }

    [Fact]
    public async Task GivingUpEndsTheWaitAtOnce()
    {
        using var server = new VncStandIn();
        using var given = new CancellationTokenSource();
        Task serving = server.ServeAsync(async visitor =>
        {
            await visitor.GreetAsync("003.008");
            given.Cancel();
            Assert.Equal(0, await visitor.Stream.ReadAsync(new byte[1], VncStandIn.Patience));
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VncConnector.ConnectAsync(server.Target, given.Token));
        await serving;
    }

    [Fact]
    public async Task NothingListeningIsTheSystemsOwnError()
    {
        int port;
        using (var server = new VncStandIn()) port = server.Port;
        await Assert.ThrowsAsync<SocketException>(() => VncConnector.ConnectAsync(new VncTarget("127.0.0.1", port), VncStandIn.Patience));
    }

    [Fact]
    public async Task ADesktopThatIsTooLargeOrHasAnEndlessNameIsRefused()
    {
        Assert.Contains("9000", (await FailsAsync(Opens(9000, 100, 4), Agreed)).Message, StringComparison.Ordinal);
        Assert.IsType<VncException>(await FailsAsync(Opens(100, 100, uint.MaxValue), Agreed));

        static VncTarget Agreed(VncTarget target) => target with { AllowUnprotected = true };

        static Func<VncStandIn.Visitor, Task> Opens(int width, int height, uint name) => async visitor =>
        {
            await visitor.GreetAsync("003.008");
            await visitor.SendAsync(new Rfb().U8(1, 1));
            await visitor.ReadAsync(1);
            await visitor.SendAsync(new Rfb().U32(0));
            await visitor.ReadAsync(1);
            await visitor.SendAsync(new Rfb().U16(width, height).Raw(new byte[16]).U32(name).Raw("desk"u8));
        };
    }

    [Fact]
    public async Task AMacIsLoggedInToWithAnAccount()
    {
        byte[] prime = Convert.FromHexString(
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
            "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
            "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE65381FFFFFFFFFFFFFFFF");
        using var server = new VncStandIn();
        Task<byte[]> serving = server.ServeAsync(async visitor =>
        {
            await visitor.GreetAsync("003.889");
            await visitor.SendAsync(new Rfb().U8(4, 30, 33, 36, 2));
            Assert.Equal([30], await visitor.ReadAsync(1));
            await visitor.SendAsync(new Rfb().U16(2, 128).Raw(prime).Raw(new byte[127]).U8(4));
            byte[] answer = await visitor.ReadAsync(256);
            await visitor.SendAsync(new Rfb().U32(0));
            await visitor.OpenAsync(1440, 900);
            return answer;
        });

        await using VncSession session = await VncConnector.ConnectAsync(server.Target with { User = "someone", Password = "sesame" }, VncStandIn.Patience);
        byte[] answer = await serving;
        Assert.DoesNotContain("someone", Encoding.Latin1.GetString(answer), StringComparison.Ordinal);
        Assert.DoesNotContain("sesame", Encoding.Latin1.GetString(answer), StringComparison.Ordinal);

        // An exchange of numbers that no one could want, before anything secret was sent.
        foreach (int length in new[] { 0, 64, 65535 })
        {
            Assert.IsType<VncException>(await FailsAsync(async visitor =>
            {
                await visitor.GreetAsync("003.889");
                await visitor.SendAsync(new Rfb().U8(1, 30));
                await visitor.ReadAsync(1);
                await visitor.SendAsync(new Rfb().U16(2, length));
            }, target => target with { User = "someone", Password = "sesame" }));
        }
    }

    [Fact]
    public async Task WhateverAServerAnswersEndsInTime()
    {
        var random = new Random(20262);
        byte[] valid = new Rfb().Raw("RFB 003.008\n"u8).U8(1, 1).U32(0).U16(640, 480).Raw(new byte[16]).Text("desk").Bytes;
        using var server = new VncStandIn();
        for (int i = 0; i < 300; i++)
        {
            byte[] said = Fuzz.Mutate(random, valid);
            Task serving = server.ServeAsync(async visitor =>
            {
                await visitor.Stream.WriteAsync(said, VncStandIn.Patience);
                visitor.Stream.Socket.Shutdown(SocketShutdown.Send);
                try
                {
                    while (await visitor.Stream.ReadAsync(new byte[64], VncStandIn.Patience) > 0)
                    {
                    }
                }
                catch (IOException)
                {
                }
            });

            try
            {
                await using VncSession session = await VncConnector.ConnectAsync(server.Target with { AllowUnprotected = true, Password = "sesame", HandshakeStep = TimeSpan.FromSeconds(5) }, VncStandIn.Patience);
            }
            catch (Exception ex) when (ex is IOException or VncUnprotectedException or VncLoginNeededException or RdpLoginException)
            {
            }

            await serving;
        }
    }
}
