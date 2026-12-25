using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Elio.Connections;
using Elio.Core;
using Elio.UI;
using Elio.UI.Files;
using Elio.UI.Rdp;
using Elio.UI.Terminal;

namespace Elio.Tests;

/// <summary>What has to look the same in a language that is written from right to left.</summary>
[Collection(WindowCollection.Name)]
public sealed class RightToLeftTests(WindowFixture app)
{
    /// <summary>
    /// A window in such a language is turned around as a whole, drawings included. A remote desktop, a terminal and a QR
    /// code would then be mirror images of themselves.
    /// </summary>
    [Fact]
    public void WhatIsNoLayoutOfOurs_IsNotTurnedAround() => app.Run(window =>
    {
        var turned = new Border { Width = 40, Height = 20 };
        Control[] straight =
        [
            new RdpView { Width = 80, Height = 60 },
            new TerminalView { Width = 80, Height = 60 },
            new QrView("https://elio.sh"),
            ElioStyle.Mark(24, Brushes.White, Brushes.Gold),
        ];
        var all = new StackPanel { FlowDirection = FlowDirection.RightToLeft };
        all.Children.Add(turned);
        all.Children.AddRange(straight);
        var other = new Window { Content = all, Width = 400, Height = 600 };
        other.Show(window.Window);
        try
        {
            window.Settle();

            // Whether a step to the right in the control is a step to the right on the screen.
            bool Turned(Control control) => control.TransformToVisual(other) is { } matrix ? matrix.M11 < 0 : throw new InvalidOperationException("It is not in the window.");

            Assert.True(Turned(turned));
            Assert.All(straight, control => Assert.False(Turned(control), $"{control.GetType().Name} is a mirror image."));
        }
        finally
        {
            other.Close();
        }
    });

    [Theory]
    [InlineData(".ssh", false)]
    [InlineData("2026-12.log", false)]
    [InlineData("---", false)]
    [InlineData("\u05d3\u05d5\u05d7.txt", true)]
    [InlineData("1 \u062a\u0642\u0631\u064a\u0631.pdf", true)]
    [InlineData("notes \u05d3\u05d5\u05d7", false)]
    public void AName_ReadsAsItsFirstLetterDoes(string name, bool rightToLeft) => Assert.Equal(rightToLeft, FilePanel.ReadsRightToLeft(name));

    /// <summary>Everything that ends a sentence comes after its last word, which from right to left means on the left of it.</summary>
    [Theory]
    [InlineData("\u05d0\u05d9\u05df \u05e9\u05e8\u05ea \"web-1\".")]
    [InlineData("\u0645\u0646 (web-1)\u2026")]
    [InlineData("\u05d0\u05d9\u05df port 22!")]
    public void TheEndOfASentence_ComesAfterItsLastWord(string text) => app.Run(window =>
    {
        var block = new TextBlock { Text = L.WithItsEndInPlace(text), TextWrapping = TextWrapping.Wrap };
        var other = new Window { Content = new StackPanel { FlowDirection = FlowDirection.RightToLeft, Children = { block } }, Width = 400, Height = 200 };
        other.Show(window.Window);
        try
        {
            window.Settle();

            double At(int index) => block.TextLayout.HitTestTextPosition(index).X;
            int last = text.LastIndexOfAny(['1', '2']);
            for (int index = last + 1; index < text.Length; index++) Assert.True(At(index) < At(last), $"Character {index} of \"{text}\" is at {At(index)}, and the word before it ends at {At(last)}.");
        }
        finally
        {
            other.Close();
        }
    });

    [Fact]
    public void PathsNamesAndPermissions_KeepTheirSignsWhereTheyAre() => app.Run(window =>
    {
        string folder = Directory.CreateTempSubdirectory("elio-rtl-").FullName;
        File.WriteAllText(Path.Combine(folder, ".profile"), "x");
        File.WriteAllText(Path.Combine(folder, "\u05d3\u05d5\u05d7.txt"), "x");

        var files = new FilesView(new FileServer("nowhere", async cancellation =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            throw new OperationCanceledException(cancellation);
        }), null, window.Dialogs);
        var other = new Window { Content = new Panel { FlowDirection = FlowDirection.RightToLeft, Children = { files } }, Width = 900, Height = 500 };
        other.Show(window.Window);
        try
        {
            Task listed = files.Local.NavigateAsync(folder);
            window.Until(() => listed.IsCompleted, "the folder to be listed");
            window.Settle();

            TextBlock Name(string name) => files.Local.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == name);

            Assert.Equal(FlowDirection.LeftToRight, window.Tagged<TextBox>("panel-path", files.Local).Single().FlowDirection);
            Assert.Equal(FlowDirection.LeftToRight, Name(".profile").FlowDirection);
            Assert.Equal(FlowDirection.RightToLeft, Name("\u05d3\u05d5\u05d7.txt").FlowDirection);

            // Both stand next to their icons, on the right.
            double Right(TextBlock block) => block.TransformToVisual(other)!.Value.Transform(new Point(block.Bounds.Width, 0)).X;
            Assert.Equal(Right(Name("\u05d3\u05d5\u05d7.txt")), Right(Name(".profile")), 1.0);
        }
        finally
        {
            other.Close();
            Task ended = files.CloseAsync();
            window.Until(() => ended.IsCompleted, "the pane to end");
            Directory.Delete(folder, recursive: true);
        }
    });

    /// <summary>A path begins with a slash in every language. In a box that is turned around, that slash would be at its end.</summary>
    [Theory]
    [InlineData(HostKind.Ssh, "key")]
    [InlineData(HostKind.Local, "folder")]
    [InlineData(HostKind.Rdp, "shared-folder")]
    public void APathInAForm_ReadsFromTheLeft(HostKind kind, string field) => app.Run(window =>
    {
        // Only Windows shares a folder with a desktop, so only there is the form asking for one.
        if (kind == HostKind.Rdp && !OperatingSystem.IsWindows()) return;

        window.View.FlowDirection = FlowDirection.RightToLeft;
        _ = window.Dialogs.EditHostAsync(null, [], []);
        window.Settle();
        window.Find<ComboBox>("kind", window.Dialogs).SelectedIndex = (int)kind;
        window.Settle();

        Assert.Equal(FlowDirection.LeftToRight, window.Find<TextBox>(field, window.Dialogs).FlowDirection);
        Assert.Equal(FlowDirection.RightToLeft, window.Find<TextBox>("name", window.Dialogs).FlowDirection);
    });

    /// <summary>
    /// The sidebar is on the right then, with Elio's name in the corner. The window's own buttons are not part of the layout,
    /// and only leave that corner when the window is turned around too.
    /// </summary>
    [Fact]
    public void TheWindow_TurnsWithItsLayout() => app.Run(window =>
    {
        Assert.Equal(window.View.FlowDirection, window.Window.FlowDirection);

        window.View.FlowDirection = FlowDirection.RightToLeft;

        Assert.Equal(FlowDirection.RightToLeft, window.Window.FlowDirection);
    });

    /// <summary>A terminal's lines begin on the left of the screen in every language, and a button there would cover them.</summary>
    [Fact]
    public void TheButtonThatClosesATerminal_IsNotWhereItsLinesBegin() => app.Run(window =>
    {
        var pane = new TerminalPane(new HostEntry { Name = "shell" });
        WorkspaceView.AddCloseButton(pane);
        var other = new Window { Content = new Panel { FlowDirection = FlowDirection.RightToLeft, Children = { pane.Frame } }, Width = 800, Height = 400 };
        other.Show(window.Window);
        try
        {
            Button close = window.Tagged<Button>("pane-close", pane.Frame).Single();
            close.IsVisible = true;
            window.Settle();

            double left = close.TransformToVisual(other)!.Value.Transform(default).X;
            Assert.InRange(left, 700, 800);
        }
        finally
        {
            other.Close();
        }
    });
}
