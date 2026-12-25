using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Elio.Core;

namespace Elio.UI;

/// <content>Putting servers into a group, and taking them out of one, by dragging them there or from their menu.</content>
public sealed partial class HostListView
{
    // How near to its edge the pointer scrolls a long list while something is dragged over it, and how far each time.
    private const double ScrollZone = 26;
    private const double ScrollStep = 9;

    // Lies around the group that what is dragged would come into, the rows of its servers included.
    private readonly Border _dropFrame = new()
    {
        Background = ElioColors.Selection,
        BorderBrush = ElioColors.Accent,
        BorderThickness = new Thickness(1.5),
        CornerRadius = new CornerRadius(ElioStyle.RowRadius),
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
        IsVisible = false,
        Tag = "group-drop",
    };

    private readonly DispatcherTimer _dragScroll = new() { Interval = TimeSpan.FromMilliseconds(25) };
    private double _dragScrollBy;

    // The servers that are being dragged over the list, and how far down in it the pointer is.
    private (List<HostEntry> Servers, double Down)? _over;

    /// <summary>A group servers can be dropped on, or none for the servers that are in none, and the part of the list it takes up.</summary>
    private sealed record DropPlace(Guid? Group, double Top, double Bottom, int Depth);

    /// <summary>The rows of the servers and groups, which scroll and take servers that are dragged onto them.</summary>
    private ScrollViewer ServerRows()
    {
        // Its background is seen by nobody but the pointer, which is still over the list below the last row.
        var list = new ScrollViewer { Background = ElioColors.Transparent, Content = new Panel { Children = { _dropFrame, _rows } } };
        if (AppServices.MobileLayout) return list;

        void Over(object? sender, DragEventArgs e)
        {
            e.Handled = true;
            double down = e.GetPosition(list).Y;
            _over = (SavedAmong(e), down);
            e.DragEffects = ShowPlace(list) is null ? DragDropEffects.None : DragDropEffects.Move;

            _dragScrollBy = down < ScrollZone ? -ScrollStep : down > list.Bounds.Height - ScrollZone ? ScrollStep : 0;
            _dragScroll.IsEnabled = _dragScrollBy != 0;
        }

        // From one row to the next the pointer is said to leave the one and enter the other, with nothing drawn in between.
        DragDrop.SetAllowDrop(list, true);
        DragDrop.AddDragEnterHandler(list, Over);
        DragDrop.AddDragOverHandler(list, Over);
        DragDrop.AddDragLeaveHandler(list, (_, _) => DragIsOver());
        DragDrop.AddDropHandler(list, (_, e) =>
        {
            e.Handled = true;
            _over = (SavedAmong(e), e.GetPosition(list).Y);
            DropPlace? place = ShowPlace(list);
            List<HostEntry> servers = _over.Value.Servers;
            DragIsOver();
            if (place is not null) MoveTo(place.Group, servers);
        });
        _dragScroll.Tick += (_, _) =>
        {
            double before = list.Offset.Y;
            list.Offset = list.Offset.WithY(Math.Clamp(before + _dragScrollBy, 0, Math.Max(0, list.Extent.Height - list.Viewport.Height)));
            if (list.Offset.Y == before) _dragScroll.Stop();
            else ShowPlace(list);
        };
        return list;
    }

    private void DragIsOver()
    {
        _over = null;
        _dropFrame.IsVisible = false;
        _dragScroll.Stop();
    }

    // Devices of a Localtonet account and the shells of this computer can be dragged too, and are in no group.
    private List<HostEntry> SavedAmong(DragEventArgs e) =>
        e.DataTransfer.TryGetValue(HostsFormat) is { } dragged ? _library.Hosts.Where(h => dragged.Any(d => d.Id == h.Id)).ToList() : [];

    /// <summary>Marks where the servers being dragged would go. Null if that is nowhere, or where all of them are already.</summary>
    private DropPlace? ShowPlace(ScrollViewer list)
    {
        DropPlace? place = null;
        if (_over is var (servers, down) && PlaceAt(down + list.Offset.Y) is DropPlace under && servers.Any(h => h.GroupId != under.Group)) place = under;

        _dropFrame.IsVisible = place is not null;
        if (place is null) return null;

        _dropFrame.Margin = new Thickness(place.Depth * IndentPerLevel, place.Top, 0, 0);
        _dropFrame.Height = place.Bottom - place.Top;
        return place;
    }

    private DropPlace? PlaceAt(double down)
    {
        // A search lists servers from every group one below the other, and does not say which is in what.
        if (!string.IsNullOrWhiteSpace(_filter.Text)) return null;

        // A server stands for the group it is in, so a group is as easy to hit as it is long.
        List<Border> rows = _rows.Children.OfType<Border>().ToList();
        Border? row = rows.Find(r => down >= r.Bounds.Top && down < r.Bounds.Bottom + _rows.Spacing);
        List<Guid> path = row?.Tag is Guid id ? GroupsAround(id, itself: true) : [];
        if (path.Count == 0) return new DropPlace(null, 0, _rows.Bounds.Height, 0);

        int first = rows.FindIndex(r => Equals(r.Tag, path[0]));
        if (first < 0) return null;

        int last = first;
        while (last + 1 < rows.Count && rows[last + 1].Tag is Guid next && GroupsAround(next, itself: false).Contains(path[0])) last++;
        return new DropPlace(path[0], rows[first].Bounds.Top, rows[last].Bounds.Bottom, path.Count - 1);
    }

    /// <summary>The groups a server or a group is in, from the inside out.</summary>
    /// <param name="itself">Whether a group counts as in itself.</param>
    private List<Guid> GroupsAround(Guid id, bool itself)
    {
        HostGroup? group = _library.Groups.Find(g => g.Id == id);
        Guid? around = group is null ? _library.Hosts.Find(h => h.Id == id)?.GroupId : itself ? group.Id : group.ParentId;

        // Two devices that sync can put each of two groups into the other. That would go round without end.
        var path = new List<Guid>();
        while (around is Guid one && !path.Contains(one) && _library.Groups.Find(g => g.Id == one) is HostGroup next)
        {
            path.Add(one);
            around = next.ParentId;
        }

        return path;
    }

    /// <summary>Puts servers into a group, or into none.</summary>
    private void MoveTo(Guid? group, List<HostEntry> servers)
    {
        // By id: a sync can have put other objects in the list since they were picked up, or taken the group away.
        if (group is not null && !_library.Groups.Any(g => g.Id == group)) return;

        DateTime now = DateTime.UtcNow;
        foreach (HostEntry host in _library.Hosts.Where(h => h.GroupId != group && servers.Any(s => s.Id == h.Id)))
        {
            host.GroupId = group;
            host.Changed(now);
        }

        _selected.Clear();
        Commit();
    }

    /// <summary>The groups that servers can be moved to, led by "no group", and at the end one that is yet to be made.</summary>
    private List<Control> GroupsToMoveTo(List<HostEntry> servers)
    {
        var choices = new List<Control>();
        foreach ((Guid? id, string name) in GroupChoices())
        {
            MenuItem choice = NameItem(name, () => MoveTo(id, servers));
            choice.IsEnabled = servers.Any(h => h.GroupId != id);
            choices.Add(choice);
        }

        choices.Add(new Separator());
        choices.Add(Item(L.T("Add group"), async () =>
        {
            if (await AddGroupAsync(null) is HostGroup added) MoveTo(added.Id, servers);
        }));
        return choices;
    }

    /// <summary>A menu entry with a name the user gave. A menu takes a single underscore for the mark of the next letter's key, and hides it.</summary>
    private static MenuItem NameItem(string name, Action action) => Item(name.Replace("_", "__", StringComparison.Ordinal), action);
}
