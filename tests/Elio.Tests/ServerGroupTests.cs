using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>Servers put into a group, or taken out of theirs: dragged there in the list, or moved from their menu.</summary>
[Collection(WindowCollection.Name)]
public sealed class ServerGroupTests(WindowFixture app)
{
    private static string Unique() => Guid.NewGuid().ToString("N")[..8];

    private static HostEntry Server(string name, HostGroup? group = null) =>
        new() { Name = name, Kind = HostKind.Ssh, Address = "server-list.example.invalid", User = "nobody", GroupId = group?.Id };

    // Runs a test with only these in the list, and puts back what was there. The app keeps the servers it finds when a
    // test first asks for them, so those of another test can be among them.
    private void With(HostGroup[] groups, HostEntry[] servers, Action<WindowDriver> test) => app.Run(window =>
    {
        HostLibrary library = AppServices.Library;
        HostGroup[] groupsBefore = [.. library.Groups];
        HostEntry[] serversBefore = [.. library.Hosts];
        Show(groups, servers);
        window.Settle();
        try
        {
            test(window);
        }
        finally
        {
            Show(groupsBefore, serversBefore);
        }

        void Show(HostGroup[] itsGroups, HostEntry[] itsServers)
        {
            library.Groups.Clear();
            library.Groups.AddRange(itsGroups);
            library.Hosts.Clear();
            library.Hosts.AddRange(itsServers);
            AppServices.SaveLibrary();
        }
    });

    private static Border Row(WindowDriver window, HostEntry server) => window.Find<Border>(server.Id, window.View.HostList);

    private static Border Row(WindowDriver window, HostGroup group) => window.Find<Border>(group.Id, window.View.HostList);

    private static Rect Place(WindowDriver window, Control control) => new(control.TranslatePoint(default, window.Window)!.Value, control.Bounds.Size);

    // ---- Dragged into groups --------------------------------------------------------------------

    /// <summary>Servers on their way over the window, as the system tells of them.</summary>
    private sealed class Drag
    {
        private readonly WindowDriver _window;
        private readonly DataTransfer _data = new();
        private bool _entered;

        public Drag(WindowDriver window, params HostEntry[] servers)
        {
            _window = window;
            _data.Add(DataTransferItem.Create(HostListView.HostsFormat, servers));
            foreach (RoutedEvent<DragEventArgs> told in new[] { DragDrop.DragEnterEvent, DragDrop.DragOverEvent })
                window.Window.AddHandler(told, (_, e) => Effect = e.DragEffects, RoutingStrategies.Bubble, handledEventsToo: true);
        }

        /// <summary>What would become of them where they are now.</summary>
        public DragDropEffects Effect { get; private set; }

        public Drag Over(Point at)
        {
            Effect = DragDropEffects.None;
            Tell(_entered ? RawDragEventType.DragOver : RawDragEventType.DragEnter, at);
            _entered = true;
            return this;
        }

        public Drag Over(Control row) => Over(Place(_window, row).Center);

        public void DropOn(Control row)
        {
            Over(row);
            Tell(RawDragEventType.Drop, Place(_window, row).Center);
            _window.Settle();
        }

        public void Leave() => Tell(RawDragEventType.DragLeave, default);

        private void Tell(RawDragEventType what, Point at) => _window.Window.DragDrop(at, what, _data, DragDropEffects.Copy | DragDropEffects.Move);
    }

    private static Border Frame(WindowDriver window) => Assert.Single(window.Tagged<Border>("group-drop"));

    // The frame lies round these rows, from the first to the last.
    private static void FrameIsRound(WindowDriver window, Border first, Border last)
    {
        window.Settle();
        Assert.True(Frame(window).IsVisible);
        Rect frame = Place(window, Frame(window));
        Assert.Equal((Place(window, first).Top, Place(window, last).Bottom), (frame.Top, frame.Bottom));
    }

    [Fact]
    public void AServerDroppedOnAGroup_IsPutInIt()
    {
        HostGroup outer = new() { Name = "a " + Unique() }, inner = new() { Name = "b " + Unique(), ParentId = outer.Id };
        HostEntry deep = Server("deep", inner), high = Server("high", outer), free = Server("free");
        With([outer, inner], [deep, high, free], window =>
        {
            DateTime before = free.ModifiedUtc;

            // Over the group's name, or over any server that is in it.
            var drag = new Drag(window, free);
            drag.Over(Row(window, inner));
            Assert.Equal(DragDropEffects.Move, drag.Effect);
            FrameIsRound(window, Row(window, inner), Row(window, deep));
            drag.Over(Row(window, high));
            FrameIsRound(window, Row(window, outer), Row(window, high));
            drag.Leave();
            Assert.False(Frame(window).IsVisible);
            Assert.Null(free.GroupId);

            drag.DropOn(Row(window, deep));
            Assert.Equal(inner.Id, free.GroupId);
            Assert.True(free.ModifiedUtc > before);
            Assert.False(Frame(window).IsVisible);
            Assert.Equal(inner.Id, WindowDriver.Saved<HostLibrary>("HostStore").Hosts.Single(h => h.Id == free.Id).GroupId);

            new Drag(window, free).DropOn(Row(window, outer));
            Assert.Equal(outer.Id, free.GroupId);
        });
    }

    [Fact]
    public void AServerDroppedOnOneThatIsInNone_OrBelowThemAll_IsTakenOutOfItsGroup()
    {
        var group = new HostGroup { Name = "a " + Unique() };
        HostEntry one = Server("one", group), two = Server("two", group), free = Server("free");
        With([group], [one, two, free], window =>
        {
            new Drag(window, one).DropOn(Row(window, free));
            Assert.Null(one.GroupId);

            ScrollViewer list = Row(window, free).FindAncestorOfType<ScrollViewer>()!;
            Rect whole = Place(window, list);
            var below = new Point(whole.Center.X, whole.Bottom - 4);
            Assert.True(below.Y > Place(window, Row(window, free)).Bottom);
            var drag = new Drag(window, two);
            drag.Over(below);
            Assert.Equal(DragDropEffects.Move, drag.Effect);

            // All of the list is the place then, where there are no rows as well.
            window.Settle();
            Assert.Equal(whole, Place(window, Frame(window)));
            drag.Leave();
        });
    }

    [Fact]
    public void WhereNothingWouldChange_NothingIsTaken()
    {
        HostGroup group = new() { Name = "a " + Unique() }, other = new() { Name = "b " + Unique() };
        HostEntry one = Server("one", group), two = Server("two", other), free = Server("free");
        With([group, other], [one, two, free], window =>
        {
            void IsRefused(Control over, params HostEntry[] dragged)
            {
                var drag = new Drag(window, dragged);
                drag.Over(over);
                Assert.Equal(DragDropEffects.None, drag.Effect);
                Assert.False(Frame(window).IsVisible);
                drag.DropOn(over);
            }

            IsRefused(Row(window, group), one);
            IsRefused(Row(window, one), one);
            IsRefused(Row(window, free), free);

            // A shell of this computer or a device of an account is not one of the servers that are kept here.
            IsRefused(Row(window, group), Server("a device"));

            // The list of matches does not say what is in which group.
            window.Type(window.View.HostList.GetVisualDescendants().OfType<TextBox>().First(), "server-list.example");
            window.Settle();
            IsRefused(Row(window, one), two);
            Assert.Equal([group.Id, other.Id, null], [one.GroupId, two.GroupId, free.GroupId]);

            // With one that is there already, the other one moves.
            window.View.HostList.GetVisualDescendants().OfType<TextBox>().First().Text = string.Empty;
            window.Settle();
            new Drag(window, one, two).DropOn(Row(window, group));
            Assert.Equal([group.Id, group.Id], [one.GroupId, two.GroupId]);
        });
    }

    /// <summary>Stands in for the system's part in a drag, which there is none of without a screen, and notes what is dragged.</summary>
    public class DragSourceStandIn : DispatchProxy
    {
        internal List<HostEntry[]> Dragged { get; } = [];

        // Avalonia gives out neither the interface nor the place it looks for it, so both are reached by name.
        internal static DragSourceStandIn Install()
        {
            Assembly avalonia = typeof(AvaloniaObject).Assembly;
            Type role = avalonia.GetType("Avalonia.Input.Platform.IPlatformDragSource", throwOnError: true)!;
            Type locator = avalonia.GetType("Avalonia.AvaloniaLocator", throwOnError: true)!;
            object standIn = Create(role, typeof(DragSourceStandIn));
            object binding = locator.GetMethod("Bind")!.MakeGenericMethod(role).Invoke(locator.GetProperty("CurrentMutable")!.GetValue(null), null)!;
            binding.GetType().GetMethod("ToConstant")!.MakeGenericMethod(role).Invoke(binding, [standIn]);
            return (DragSourceStandIn)standIn;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? arguments)
        {
            Dragged.Add(arguments!.OfType<IDataTransfer>().Single().TryGetValue(HostListView.HostsFormat) ?? []);
            return Task.FromResult(DragDropEffects.None);
        }
    }

    private static void Click(WindowDriver window, HostEntry server, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        Point at = Place(window, Row(window, server)).Center;
        window.Window.MouseMove(at, modifiers);
        window.Window.MouseDown(at, MouseButton.Left, modifiers);
        window.Window.MouseUp(at, MouseButton.Left, modifiers);
        window.Settle();
    }

    private static List<string> Selected(WindowDriver window) => window.View.HostList.SelectedHosts.Select(h => h.Name).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void WhatIsSelected_IsDraggedTogether()
    {
        var group = new HostGroup { Name = "a " + Unique() };
        HostEntry one = Server("s1"), two = Server("s2"), three = Server("s3"), four = Server("s4");
        With([group], [one, two, three, four], window =>
        {
            DragSourceStandIn source = DragSourceStandIn.Install();
            void DragFrom(HostEntry server)
            {
                Point at = Place(window, Row(window, server)).Center;
                window.Window.MouseMove(at);
                window.Window.MouseDown(at, MouseButton.Left);
                window.Window.MouseMove(at + new Point(12, 0));
                window.Window.MouseUp(at + new Point(12, 0), MouseButton.Left);
                window.Settle();
            }

            Click(window, one, RawInputModifiers.Control);
            Click(window, three, RawInputModifiers.Control);
            Assert.Equal(["s1", "s3"], Selected(window));

            // Pressed on one of them, the others come along, and all of them stay selected until they are somewhere else.
            DragFrom(one);
            Assert.Equal(["s1", "s3"], Assert.Single(source.Dragged).Select(h => h.Name).Order(StringComparer.Ordinal));
            Assert.Equal(["s1", "s3"], Selected(window));
            new Drag(window, source.Dragged[0]).DropOn(Row(window, group));
            Assert.Equal([group.Id, null, group.Id, null], [one.GroupId, two.GroupId, three.GroupId, four.GroupId]);
            Assert.Empty(Selected(window));

            // One that is not among them goes alone, and nothing is selected any more.
            Click(window, two, RawInputModifiers.Control);
            DragFrom(four);
            Assert.Same(four, Assert.Single(source.Dragged[^1]));
            Assert.Empty(Selected(window));
            Assert.Equal(2, source.Dragged.Count);
        });
    }

    [Fact]
    public void Clicks_SelectOneByOneAndFromOneToAnother()
    {
        var group = new HostGroup { Name = "a " + Unique() };
        HostEntry one = Server("s1", group), two = Server("s2", group), three = Server("s3"), four = Server("s4");
        With([group], [one, two, three, four], window =>
        {
            // From the one that was clicked last, whether that made it selected or not.
            Click(window, two);
            Assert.Empty(Selected(window));
            Click(window, four, RawInputModifiers.Shift);
            Assert.Equal(["s2", "s3", "s4"], Selected(window));
            Click(window, one, RawInputModifiers.Shift);
            Assert.Equal(["s1", "s2"], Selected(window));

            Click(window, four, RawInputModifiers.Control);
            Assert.Equal(["s1", "s2", "s4"], Selected(window));
            Click(window, two, RawInputModifiers.Control);
            Assert.Equal(["s1", "s4"], Selected(window));

            // A click on one of them is still a click.
            Click(window, one);
            Assert.Empty(Selected(window));

            // Where the first is not on show any more, this one takes its place.
            group.Collapsed = true;
            AppServices.SaveLibrary();
            window.Settle();
            Click(window, three, RawInputModifiers.Shift);
            Assert.Equal(["s3"], Selected(window));
            Click(window, four, RawInputModifiers.Shift);
            Assert.Equal(["s3", "s4"], Selected(window));
        });
    }

    // ---- Moved from the menu --------------------------------------------------------------------

    // Opens the menu of a server and what is under "Move to group" in it.
    private static List<MenuItem> GroupsInMenu(WindowDriver window, HostEntry server)
    {
        Border row = Row(window, server);
        window.Click(row, MouseButton.Right);
        MenuItem move = row.ContextMenu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, L.T("Move to group")));
        window.Click(move);
        window.Settle();
        Assert.True(move.IsSubMenuOpen);
        return move.Items.OfType<MenuItem>().ToList();
    }

    [Fact]
    public void TheMenu_MovesWhatIsSelected()
    {
        // A menu takes an underscore for the mark of a key, unless it is told not to.
        string name = "web_servers " + Unique();
        var group = new HostGroup { Name = name };
        HostEntry one = Server("s1"), two = Server("s2"), three = Server("s3");
        With([group], [one, two, three], window =>
        {
            Click(window, one, RawInputModifiers.Control);
            Click(window, two, RawInputModifiers.Control);
            List<MenuItem> choices = GroupsInMenu(window, two);
            Assert.False(choices.Single(item => Equals(item.Header, L.T("No group"))).IsEnabled);
            MenuItem into = choices.Single(item => ((string)item.Header!).StartsWith("web", StringComparison.Ordinal));
            Assert.Equal(name, into.GetVisualDescendants().OfType<TextBlock>().Select(ShownText).First(text => text.Length > 0));
            window.Click(into);
            window.Settle();
            Assert.Equal([group.Id, group.Id, null], [one.GroupId, two.GroupId, three.GroupId]);

            // There it is the other way round.
            choices = GroupsInMenu(window, one);
            Assert.False(choices.Single(item => ((string)item.Header!).StartsWith("web", StringComparison.Ordinal)).IsEnabled);
            window.Click(choices.Single(item => Equals(item.Header, L.T("No group"))));
            window.Settle();
            Assert.Null(one.GroupId);
        });
    }

    // What a text block draws, which for a menu's text is not all it was given.
    private static string ShownText(TextBlock text) => string.Concat(text.TextLayout.TextLines.SelectMany(line => line.TextRuns).Select(run => run.Text.ToString()));

    [Fact]
    public void TheMenu_MakesAGroupToMoveTo()
    {
        HostEntry one = Server("s1"), two = Server("s2");
        string name = "new " + Unique();
        With([], [one, two], window =>
        {
            // Backed out of, nothing has happened.
            window.Click(GroupsInMenu(window, one).Single(item => Equals(item.Header, L.T("Add group"))));
            window.Settle();
            window.Press(PhysicalKey.Escape);
            window.Settle();
            Assert.False(window.Dialogs.IsVisible);
            Assert.Null(one.GroupId);

            window.Click(GroupsInMenu(window, one).Single(item => Equals(item.Header, L.T("Add group"))));
            window.Settle();
            window.Type(window.Find<TextBox>("group-name", window.Dialogs), name);
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();
            HostGroup made = AppServices.Library.Groups.Single(g => g.Name == name);
            Assert.Equal([made.Id, null], [one.GroupId, two.GroupId]);
            Assert.True(Place(window, Row(window, one)).Top > Place(window, Row(window, made)).Top);
        });
    }

}
