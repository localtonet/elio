using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Elio.UI.Terminal;

namespace Elio.Tests;

/// <summary>A finger on a terminal, also in a program that takes the whole screen or the mouse.</summary>
[Collection(WindowCollection.Name)]
public sealed class TerminalTouchTests(WindowFixture app)
{
    private const string WholeScreen = "\u001b[?1049h";
    private const string TakesTheMouse = "\u001b[?1000h\u001b[?1006h";
    private static readonly Point Middle = new(350, 150);

    // A terminal in a window of its own, after the program has said this.
    private void WithProgram(string says, Action<WindowDriver, TerminalView, Window, ScriptedTransport> test) => app.Run(window =>
    {
        var transport = new ScriptedTransport { KeepsScreen = true };
        ClearScreenWindowTests.WithTerminal(window, transport, new TerminalView(), (view, own) =>
        {
            transport.Say(says);
            Assert.Empty(ClearScreenWindowTests.Sent(window, transport));
            test(window, view, own, transport);
        });
    });

    // Down on the middle of the screen, moved by so much in steps, as a screen reports it, and lifted.
    private static void Finger(Window own, double down, double right = 0)
    {
        IHeadlessTouchPointer finger = own.TouchBegin(Middle);
        Point at = Middle;
        for (int step = 0; step < 10; step++) own.TouchMove(finger, at += new Point(right / 10, down / 10));
        own.TouchEnd(finger, at);
    }

    private static int Times(string sent, string part) => sent.Split(part).Length - 1;

    [EngineFact]
    public void InAProgramThatTakesTheWholeScreen_ASwipeSendsTheArrows() => WithProgram(WholeScreen, (window, view, own, transport) =>
    {
        double row = view.CellSize.Height;

        // Down, as to see what is above.
        Finger(own, 4 * row + 1);
        string up = ClearScreenWindowTests.Sent(window, transport);
        Assert.Equal(4, Times(up, "\u001b[A"));
        Assert.Equal(4 * 3, up.Length);

        Finger(own, -(2 * row + 1));
        Assert.Equal("\u001b[B\u001b[B", ClearScreenWindowTests.Sent(window, transport));

        // A tap types nothing into such a program.
        Finger(own, 0);
        Assert.Empty(ClearScreenWindowTests.Sent(window, transport));
    });

    [EngineFact]
    public void InAProgramThatTakesTheMouse_ASwipeIsTheWheel_AndATapAClick() => WithProgram(WholeScreen + TakesTheMouse, (window, view, own, transport) =>
    {
        double row = view.CellSize.Height;

        Finger(own, 3 * row + 1);
        string swiped = ClearScreenWindowTests.Sent(window, transport);
        Assert.Equal(3, Times(swiped, "\u001b[<64;"));
        Assert.Equal(3, Times(swiped, "\u001b[<"));

        Finger(own, -(2 * row + 1));
        Assert.Equal(2, Times(ClearScreenWindowTests.Sent(window, transport), "\u001b[<65;"));

        Finger(own, 0);
        string tapped = ClearScreenWindowTests.Sent(window, transport);
        Assert.Matches("^\u001b\\[<0;\\d+;\\d+M\u001b\\[<0;\\d+;\\d+m$", tapped);
    });

    [EngineFact]
    public void AFingerThatGoesSideways_OrASecondOne_ClicksNothing() => WithProgram(TakesTheMouse, (window, view, own, transport) =>
    {
        Finger(own, 0, right: 80);
        Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

        IHeadlessTouchPointer first = own.TouchBegin(Middle);
        IHeadlessTouchPointer second = own.TouchBegin(Middle + new Point(100, 0));
        own.TouchEnd(second, Middle + new Point(100, 0));
        own.TouchEnd(first, Middle);
        Assert.Empty(ClearScreenWindowTests.Sent(window, transport));

        // And the next finger on its own is a click again.
        Finger(own, 0);
        Assert.NotEmpty(ClearScreenWindowTests.Sent(window, transport));
    });

    [EngineFact]
    public void AtAShell_ASwipeStillGoesThroughTheHistory_AndSendsNothing() => WithProgram(string.Concat(Enumerable.Range(1, 80).Select(i => $"line {i}\r\n")), (window, view, own, transport) =>
    {
        long bottom = view.Session!.ScrollPosition.Offset;

        Finger(own, 5 * view.CellSize.Height + 1);

        window.Until(() => view.Session.ScrollPosition.Offset == bottom - 5, "the lines above");
        Assert.Empty(ClearScreenWindowTests.Sent(window, transport));
    });
}
