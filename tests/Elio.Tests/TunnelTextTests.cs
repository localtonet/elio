using Elio.Connections;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// What the list of tunnels shows: which servers and forwards are in it, and what each line says. The address a
/// forward listens on has to be shown as the address it is, and nothing from a file or a server as it came.
/// </summary>
public sealed class TunnelTextTests
{
    private static PortForward Forward(string line) => PortForward.TryParse(line)!;

    private static PortForward Local(string bind, int port = 8080) =>
        new() { Kind = ForwardKind.Local, BindAddress = bind, BindPort = port, TargetHost = "localhost", TargetPort = 80 };

    private static HostEntry Server(string name, params PortForward[] forwards) =>
        new() { Name = name, Address = name + ".example", User = "elio", Forwards = [.. forwards] };

    private static readonly TunnelStatus Listening = new(TunnelState.Listening, "127.0.0.1", 8080);

    [Fact]
    public void Describe_ALocalForward_SaysWhatListensHereAndWhereItLeads() =>
        Assert.Equal("127.0.0.1:8080 on this computer leads to db.internal:5432, reached from the server.", TunnelText.Describe(Forward("L 8080:db.internal:5432")));

    [Fact]
    public void Describe_ARemoteForward_SaysThatTheServerListens() =>
        Assert.Equal("127.0.0.1:9000 on the server leads to localhost:3000, reached from this computer.", TunnelText.Describe(Forward("R 9000:localhost:3000")));

    [Fact]
    public void Describe_ADynamicForward_SaysThatItIsAProxy() =>
        Assert.Equal("127.0.0.1:1080 on this computer is a SOCKS proxy that goes out through the server.", TunnelText.Describe(Forward("D 1080")));

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("*")]
    [InlineData("")]
    [InlineData("0")]
    public void Describe_AForwardOnEveryAddress_ShowsTheZeroesHoweverItWasWritten(string bind) =>
        Assert.StartsWith("0.0.0.0:8080 on this computer", TunnelText.Describe(Local(bind)));

    [Theory]
    [InlineData("::", "[::]:8080")]
    [InlineData("[::]", "[::]:8080")]
    [InlineData("::1", "[::1]:8080")]
    [InlineData("127.1", "127.0.0.1:8080")]
    [InlineData("192.168.1.20", "192.168.1.20:8080")]
    [InlineData("localhost", "localhost:8080")]
    [InlineData("my-pc.lan", "my-pc.lan:8080")]
    public void Listens_ShowsAnAddressAsItIsBound_AndANameAsItIsWritten(string bind, string shown) =>
        Assert.Equal(shown, TunnelText.Listens(Local(bind)));

    [Fact]
    public void Listens_WithAPortLeftToTheSystem_ShowsTheZero() =>
        Assert.Equal("127.0.0.1:0", TunnelText.Listens(Local("127.0.0.1", 0)));

    [Fact]
    public void Describe_AForwardFromAFileThatLeftPartsOut_DoesNotFail()
    {
        var broken = new PortForward { Kind = ForwardKind.Local, BindAddress = null!, BindPort = 8080, TargetHost = null!, TargetPort = 80 };

        Assert.Equal("?:8080 on this computer leads to ?:80, reached from the server.", TunnelText.Describe(broken));
        Assert.False(TunnelText.OpensToOthers(broken, TunnelStatus.Stopped));
    }

    [Fact]
    public void Describe_TakesOutWhatAFileHidInAName()
    {
        // The override would make what follows read backwards, and the line break would start a line of its own.
        var forward = new PortForward { Kind = ForwardKind.Local, BindAddress = "pc\u202E0.0.0.0", BindPort = 8080, TargetHost = "web\r\nListening on 127.0.0.1", TargetPort = 80 };

        Assert.Equal("pc0.0.0.0:8080 on this computer leads to web Listening on 127.0.0.1:80, reached from the server.", TunnelText.Describe(forward));
    }

    [Fact]
    public void Describe_CutsANameThatIsTooLong()
    {
        string shown = TunnelText.Describe(Local(new string('a', 500)));

        Assert.StartsWith(new string('a', TunnelText.LongestName) + "…:8080 on this computer", shown);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.1", false)]
    [InlineData("127.9.9.9", false)]
    [InlineData("::1", false)]
    [InlineData("[::1]", false)]
    [InlineData("localhost", false)]
    [InlineData("LocalHost", false)]
    [InlineData("0.0.0.0", true)]
    [InlineData("0", true)]
    [InlineData("", true)]
    [InlineData("*", true)]
    [InlineData("::", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("my-pc.lan", true)]
    [InlineData("localhost.", true)]
    [InlineData("localhost\u200B", true)]
    [InlineData(" 127.0.0.1", true)]
    public void OpensToOthers_OnlyWhatIsKnownToBeThisComputerAloneIsNot(string bind, bool open)
    {
        Assert.Equal(open, TunnelText.OpensToOthers(Local(bind), TunnelStatus.Stopped));
        Assert.Equal(open, TunnelText.OpensToOthers(new PortForward { Kind = ForwardKind.Dynamic, BindAddress = bind, BindPort = 1080 }, TunnelStatus.Stopped));
    }

    [Fact]
    public void OpensToOthers_OnceItListens_GoesByTheAddressThatWasBound()
    {
        PortForward named = Local("my-pc.lan");

        Assert.False(TunnelText.OpensToOthers(named, new TunnelStatus(TunnelState.Listening, "127.0.0.1", 8080)));
        Assert.False(TunnelText.OpensToOthers(named, new TunnelStatus(TunnelState.Listening, "::1", 8080)));
        Assert.True(TunnelText.OpensToOthers(named, new TunnelStatus(TunnelState.Listening, "192.168.1.20", 8080)));
        Assert.True(TunnelText.OpensToOthers(Local("localhost"), new TunnelStatus(TunnelState.Listening, "0.0.0.0", 8080)));
    }

    [Fact]
    public void OpensToOthers_IsNotSaidOfARemoteForward_WhichListensOnTheServer() =>
        Assert.False(TunnelText.OpensToOthers(Forward("R 0.0.0.0:9000:localhost:3000"), TunnelStatus.Stopped));

    [Fact]
    public void State_SaysWhereATunnelIs()
    {
        Assert.Equal("Not running", TunnelText.State(TunnelStatus.Stopped));
        Assert.Equal("Connecting...", TunnelText.State(new TunnelStatus(TunnelState.Starting)));
        Assert.Equal("Asking Localtonet about build...", TunnelText.State(new TunnelStatus(TunnelState.Starting, Progress: "Asking Localtonet about build...")));
        Assert.Equal("Reconnecting...", TunnelText.State(new TunnelStatus(TunnelState.Starting, Attempt: 2)));
        Assert.Equal("Listening on 127.0.0.1:8080", TunnelText.State(Listening));
        Assert.Equal("Listening on 0.0.0.0:49152", TunnelText.State(new TunnelStatus(TunnelState.Listening, "0.0.0.0", 49152)));
        Assert.Equal("Listening on [::1]:8080", TunnelText.State(new TunnelStatus(TunnelState.Listening, "::1", 8080)));
        Assert.Equal("Listening on the server, port 9000", TunnelText.State(new TunnelStatus(TunnelState.Listening, null, 9000)));
        Assert.Equal("Failed", TunnelText.State(new TunnelStatus(TunnelState.Failed)));
        Assert.Equal(
            "Failed: The port is in use by another program, or access is not allowed.",
            TunnelText.State(new TunnelStatus(TunnelState.Failed, Reason: "The port is in use by another program, or access is not allowed.")));
    }

    [Fact]
    public void State_WhileWaiting_SaysWhenTheNextTryIsAndWhatWentWrong()
    {
        Assert.Equal(
            "Connection lost. Trying again in 4 s (attempt 3).",
            TunnelText.State(new TunnelStatus(TunnelState.Waiting, RetrySeconds: 4, Attempt: 3)));
        Assert.Equal(
            "Connection lost. Trying again in 30 s (attempt 9). The network cannot reach the server.",
            TunnelText.State(new TunnelStatus(TunnelState.Waiting, Reason: "The network cannot reach the server.", RetrySeconds: 30, Attempt: 9)));
    }

    [Fact]
    public void State_ShowsWhatAServerSaid_OnOneLineAndNoLongerThanItMay()
    {
        // A server words its own refusal, and may put into it whatever it likes.
        string said = "The server could not do that: no\r\n\u001b[2JListening on 127.0.0.1:8080\u202E" + new string('x', 1000);

        string shown = TunnelText.State(new TunnelStatus(TunnelState.Failed, Reason: said));

        Assert.StartsWith("Failed: The server could not do that: no [2JListening on 127.0.0.1:8080xxx", shown);
        Assert.DoesNotContain('\n', shown);
        Assert.DoesNotContain('\u001b', shown);
        Assert.DoesNotContain('\u202E', shown);
        Assert.EndsWith("…", shown);
        Assert.Equal("Failed: ".Length + TunnelText.LongestReason + 1, shown.Length);
    }

    [Fact]
    public void Clean_PutsATextOnOneLine_AndTakesOutWhatCannotBeSeen()
    {
        // In one test and not one for each line: several of these texts cannot be part of a test's name.
        (string? Text, string Clean)[] cases =
        [
            (null, ""),
            ("", ""),
            ("plain", "plain"),
            ("  two   words  ", "two words"),

            // Line breaks, tabs and the other control characters, each a blank and never two in a row.
            ("a\tb\nc\r\nd", "a b c d"),
            ("a\u0000b\u0007c\u007Fd\u0085e", "a b c d e"),
            ("a\u2028b\u2029c", "a b c"),
            ("a\u00A0b\u3000c", "a b c"),

            // What turns text around, and what hides in it: overrides, marks, a zero-width blank, a soft hyphen, a tag.
            ("abc\u202Edef\u202C", "abcdef"),
            ("a\u200Bb\u200Ec\u200Fd\uFEFFe\u2066f\u2069g\u00ADh", "abcdefgh"),
            ("a\U000E0041b", "ab"),

            // The joiner that Persian is spelled with stays, and so does everything that is simply writing.
            ("می\u200Cخواهم", "می\u200Cخواهم"),
            ("Zoë 🙂 服务器", "Zoë 🙂 服务器"),
        ];

        Assert.All(cases, one => Assert.Equal(one.Clean, TunnelText.Clean(one.Text, 80)));
    }

    [Fact]
    public void Clean_CutsAtTheLongestLength_AndSaysThatItDid()
    {
        Assert.Equal("abcde", TunnelText.Clean("abcde", 5));
        Assert.Equal("abcde…", TunnelText.Clean("abcdef", 5));

        // Cut before the blank, not after it.
        Assert.Equal("abcd…", TunnelText.Clean("abcd efgh", 5));
    }

    [Fact]
    public void Clean_DoesNotCutACharacterInHalf()
    {
        // The face takes two places, and the fifth place is only the first of them.
        string clean = TunnelText.Clean("abcd🙂efg", 5);

        Assert.Equal("abcd…", clean);
        Assert.DoesNotContain(clean, c => char.IsSurrogate(c));
    }

    [Fact]
    public void Clean_ReplacesHalfACharacter_RatherThanShowIt()
    {
        string clean = TunnelText.Clean("a\uD83Db", 80);

        Assert.Equal("a\uFFFDb", clean);
    }

    [Fact]
    public void List_LeavesOutServersWithoutForwards_AndThoseThatAreNotReachedBySsh()
    {
        HostEntry with = Server("with", Forward("L 8080:localhost:80"));
        HostEntry without = Server("without");
        HostEntry telnet = Server("telnet", Forward("L 8081:localhost:80"));
        telnet.Kind = HostKind.Telnet;

        List<TunnelServer> listed = TunnelList.Build([with, without, telnet], []);

        TunnelServer only = Assert.Single(listed);
        Assert.Same(with, only.Server);
        TunnelLine line = Assert.Single(only.Lines);
        Assert.Same(with.Forwards[0], line.Forward);
        Assert.Equal(TunnelState.Stopped, line.Status.State);
        Assert.True(line.Saved);
    }

    [Fact]
    public void List_WithNoServerThatHasForwards_IsEmpty() =>
        Assert.Empty(TunnelList.Build([Server("one"), Server("two")], []));

    [Fact]
    public void List_IsInTheOrderOfTheNames_WhateverTheirCase()
    {
        PortForward web = Forward("L 8080:localhost:80");

        List<TunnelServer> listed = TunnelList.Build([Server("zeta", web), Server("Alpha", web), Server("beta", web)], []);

        Assert.Equal(["Alpha", "beta", "zeta"], listed.Select(entry => entry.Server.Name));
    }

    [Fact]
    public void List_GivesEachForwardTheStateOfItsOwnTunnel()
    {
        PortForward web = Forward("L 8080:localhost:80");
        PortForward proxy = Forward("D 1080");
        HostEntry server = Server("build", web, proxy);
        HostEntry other = Server("other", web);
        var failed = new TunnelStatus(TunnelState.Failed, Reason: "The port is in use by another program, or access is not allowed.");

        // The runner knows a forward by what it says, and holds a copy of its own.
        List<TunnelServer> listed = TunnelList.Build(
            [server, other],
            [new TunnelInfo(server, Forward("L 8080:localhost:80"), Listening), new TunnelInfo(server, Forward("D 1080"), failed)]);

        Assert.Equal(2, listed.Count);
        Assert.Equal([Listening, failed], listed[0].Lines.Select(line => line.Status));
        Assert.All(listed[0].Lines, line => Assert.True(line.Saved));
        Assert.Equal(TunnelState.Stopped, Assert.Single(listed[1].Lines).Status.State);
    }

    [Fact]
    public void List_AForwardWrittenTwice_IsOneLine()
    {
        HostEntry server = Server("build", Forward("L 8080:localhost:80"), Forward("L 8080:localhost:80"), Forward("L 8081:localhost:80"));

        Assert.Equal(2, Assert.Single(TunnelList.Build([server], [])).Lines.Count);
    }

    [Fact]
    public void List_ATunnelThatRunsWithoutItsForwardBeingSavedAnyMore_StaysToBeStopped()
    {
        PortForward kept = Forward("L 8080:localhost:80");
        PortForward removed = Forward("L 0.0.0.0:9090:localhost:80");
        HostEntry server = Server("build", kept);

        List<TunnelServer> listed = TunnelList.Build([server], [new TunnelInfo(server, removed, new TunnelStatus(TunnelState.Listening, "0.0.0.0", 9090))]);

        IReadOnlyList<TunnelLine> lines = Assert.Single(listed).Lines;
        Assert.Equal(2, lines.Count);
        Assert.True(lines[0].Saved);
        Assert.Same(removed, lines[1].Forward);
        Assert.False(lines[1].Saved);
        Assert.Equal(TunnelState.Listening, lines[1].Status.State);
    }

    [Fact]
    public void List_ATunnelThatRunsOnAServerWhoseLastForwardWasTakenAway_StillListsTheServer()
    {
        HostEntry server = Server("build");
        PortForward removed = Forward("D 1080");

        List<TunnelServer> listed = TunnelList.Build([server], [new TunnelInfo(server, removed, new TunnelStatus(TunnelState.Waiting, RetrySeconds: 2, Attempt: 2))]);

        TunnelLine line = Assert.Single(Assert.Single(listed).Lines);
        Assert.False(line.Saved);
        Assert.Equal(TunnelState.Waiting, line.Status.State);
    }

    [Fact]
    public void List_ATunnelThatRunsOnADeletedServer_IsListedUnderTheServerItWasStartedAs()
    {
        HostEntry deleted = Server("gone", Forward("L 8080:localhost:80"));
        HostEntry kept = Server("kept", Forward("D 1080"));

        List<TunnelServer> listed = TunnelList.Build([kept], [new TunnelInfo(deleted, deleted.Forwards[0], Listening)]);

        Assert.Equal(["gone", "kept"], listed.Select(entry => entry.Server.Name));
        TunnelLine line = Assert.Single(listed[0].Lines);
        Assert.False(line.Saved);
        Assert.Equal(Listening, line.Status);
    }

    [Fact]
    public void List_AFailedTunnelWhoseForwardOrServerIsGone_IsNotListed()
    {
        HostEntry deleted = Server("gone", Forward("L 8080:localhost:80"));
        HostEntry kept = Server("kept", Forward("D 1080"));
        var failed = new TunnelStatus(TunnelState.Failed, Reason: "Login cancelled.");

        List<TunnelServer> listed = TunnelList.Build(
            [kept],
            [new TunnelInfo(deleted, deleted.Forwards[0], failed), new TunnelInfo(kept, Forward("L 9090:localhost:80"), failed)]);

        Assert.Same(kept, Assert.Single(listed).Server);
        Assert.Equal(TunnelState.Stopped, Assert.Single(listed[0].Lines).Status.State);
    }

    [Fact]
    public void List_ALibraryWrittenByHand_WithNothingWhereAForwardBelongs_IsReadAllTheSame()
    {
        HostEntry holes = Server("holes", Forward("L 8080:localhost:80"));
        holes.Forwards.Insert(0, null!);
        HostEntry none = Server("none");
        none.Forwards = null!;

        List<TunnelServer> listed = TunnelList.Build([holes, null!, none], []);

        Assert.Same(holes, Assert.Single(listed).Server);
        Assert.Single(listed[0].Lines);
    }

    [Fact]
    public void List_TheSameServerTwice_IsListedOnce()
    {
        HostEntry server = Server("build", Forward("L 8080:localhost:80"));

        Assert.Single(TunnelList.Build([server, server], []));
    }
}
