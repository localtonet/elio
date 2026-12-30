using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Elio.Connections;
using Elio.Core;
using Elio.UI;
using Elio.UI.Rdp;

namespace Elio.Tests;

/// <summary>
/// What is copied and pasted between a browser and a Mac's screen. A page may read the clipboard only when a key asks
/// for it, so this is done when Command+V is pressed.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class MacClipboardOnPasteTests(WindowFixture app)
{
    [Fact]
    public void WhatIsOnTheClipboardGoesToTheMacWhenItIsPasted_AndNotOverWhatTheMacHasCopiedSince() => app.Run(window =>
    {
        var mac = new FakeMacScreen();
        var pane = new RdpPane(new HostEntry { Name = "mac" }, macScreen: true) { Session = mac };
        var around = new Window { Content = pane.Frame, Width = 600, Height = 400 };
        around.Show(window.Window);
        IClipboard clipboard = around.Clipboard!;

        void Copy(string text)
        {
            Task copying = clipboard.SetTextAsync(text);
            window.Until(() => copying.IsCompleted, "the clipboard");
        }

        string? Held()
        {
            Task<string?> reading = clipboard.TryGetTextAsync();
            window.Until(() => reading.IsCompleted, "the clipboard");
            return reading.Result;
        }

        // Command+V as the view hands it on: kept from the Mac until what belongs there is there.
        void Paste()
        {
            int before = mac.Heard.Count(h => h == "paste");
            Assert.True(mac.Pasting!());
            window.Until(() => mac.Heard.Count(h => h == "paste") > before, "the paste");
        }

        try
        {
            WorkspaceView.ShareClipboardOnPaste(pane, mac);

            Copy("one\r\ntwo");
            Paste();
            Assert.Equal(["clipboard one\ntwo", "paste"], mac.Heard);

            mac.Copy("from the mac");
            window.Until(() => Held() == "from the mac", "what the Mac copied");
            mac.Heard.Clear();
            Paste();
            Assert.Equal(["paste"], mac.Heard);

            Copy("something new");
            mac.Heard.Clear();
            Paste();
            Assert.Equal(["clipboard something new", "paste"], mac.Heard);
        }
        finally
        {
            around.Close();
        }
    });

    [Fact]
    public void OnAMacsKeyboard_CommandIsCommandOnTheOtherMac_AndNothingStaysDownWithIt() => app.Run(window =>
    {
        var mac = new FakeMacScreen();
        var view = new RdpView { MacKeyboard = true };
        var around = new Window { Content = view, Width = 400, Height = 300 };
        around.Show(window.Window);
        try
        {
            view.Attach(mac);
            view.Focus();
            around.KeyPressQwerty(PhysicalKey.MetaLeft, RawInputModifiers.Meta);
            around.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Meta);
            around.KeyReleaseQwerty(PhysicalKey.MetaLeft, RawInputModifiers.None);
            around.KeyPressQwerty(PhysicalKey.AltLeft, RawInputModifiers.Alt);
            around.KeyReleaseQwerty(PhysicalKey.AltLeft, RawInputModifiers.None);

            Assert.Equal(["key 56 True", "key 46 True", "key 46 False", "key 56 False", $"key {0xE05B} True", $"key {0xE05B} False"], mac.Heard);
        }
        finally
        {
            view.Detach();
            around.Close();
        }
    });
}

/// <summary>A Mac's screen that shows nothing, and remembers what is done with it.</summary>
internal sealed class FakeMacScreen : IMacScreenSession
{
    private readonly TaskCompletionSource _done = new();

    /// <summary>What it was told, in order. Taken with the list as a lock.</summary>
    public List<string> Heard { get; } = [];

    public event Action? FrameChanged { add { } remove { } }
    public event Action<RdpCursorKind, RdpCursor?>? CursorChanged { add { } remove { } }
    public event Action<MacScreenAccess>? AccessChanged { add { } remove { } }
    public event Action<string>? ClipboardReceived;

    public Task Completion => _done.Task;
    public bool AtLoginWindow => false;
    public string Home => "/Users/me";
    public bool Paused { set { } }
    public Func<bool>? Pasting { get; set; }

    /// <summary>Somebody copies this on the Mac.</summary>
    public void Copy(string text) => ClipboardReceived?.Invoke(text);

    public void Paste() => Hear("paste");
    public void SetClipboard(string text) => Hear("clipboard " + text);
    public void Start() { }
    public void ReadFrame(RdpFrameReader reader) { }
    public void MouseMove(int x, int y) { }
    public void MouseButton(RdpPointerButton button, bool pressed) { }
    public void Wheel(bool vertical, int units) { }
    public void Key(int scancode, bool pressed) => Hear($"key {scancode} {pressed}");
    public void Text(string text) { }
    public void ReleaseAll() { }
    public void Resize(int width, int height, int scale = 100) { }

    public ValueTask DisposeAsync()
    {
        _done.TrySetResult();
        return default;
    }

    private void Hear(string what)
    {
        lock (Heard) Heard.Add(what);
    }
}
