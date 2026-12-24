using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

/// <summary>How the list of tunnels left the screen.</summary>
public enum TunnelsLeft
{
    /// <summary>The user closed it.</summary>
    Closed,

    /// <summary>It made room for another dialog, and is to be shown again after that one.</summary>
    SteppedAside,
}

/// <content>
/// The list of tunnels: the servers that have port forwards, where each forward is, and Start and Stop for it. On screen it
/// is called "Port forwards", as the field in the server's form is: to someone who uses Localtonet, a tunnel is something else.
/// </content>
public sealed partial class DialogHost
{
    // Set while the dialog on screen is one that stays for as long as the user likes and asks nothing itself. Only
    // one dialog shows at a time, so such a one makes room when another is asked for. Without that, a login that
    // needs a password would wait unseen behind the very list it was started from.
    private Action? _stepAside;

    // The parts of a forward's line that change while the list is up.
    private sealed class TunnelRow(string description, TextBlock note, TextBlock state, Button toggle, TunnelLine line)
    {
        /// <summary>The line as it was last shown, which is what a press of its button goes by.</summary>
        public TunnelLine Shown { get; private set; } = line;

        public void Show(TunnelLine now)
        {
            Shown = now;
            bool active = now.Status.IsActive;
            note.IsVisible = TunnelText.OpensToOthers(now.Forward, now.Status);
            state.Text = TunnelText.State(now.Status);
            state.Foreground = now.Status.State switch
            {
                TunnelState.Failed => ElioColors.Danger,
                TunnelState.Listening => ElioColors.Text,
                _ => ElioColors.TextMuted,
            };

            string action = active ? L.T("Stop") : L.T("Start");
            toggle.Content = action;

            // A forward that was taken off its server while it ran can be stopped, and not started again from here.
            toggle.IsVisible = active || now.Saved;

            // Every line has the same button. A screen reader says which forward each one is for.
            Avalonia.Automation.AutomationProperties.SetName(toggle, action + ": " + description);
        }
    }

    /// <summary>
    /// Lists every server that has port forwards, each forward with what it does, where its tunnel is, and a button
    /// that starts or stops it. The list follows the tunnels for as long as it is up. It makes room for any other
    /// dialog that is asked for meanwhile, such as a password its own Start led to, and then says so.
    /// </summary>
    /// <param name="start">Starts forwards of a server from the window this list is in, where the login asks what it has to ask.</param>
    public Task<TunnelsLeft> ShowTunnelsAsync(AppTunnels tunnels, Action<HostEntry, IReadOnlyList<PortForward>> start) => Enqueue(TunnelsLeft.Closed, result =>
    {
        // Something was asked for while this list was itself waiting for its turn, such as the password of a second
        // server that was started along with the first. It goes first: behind the list it would not be seen.
        if (_waiting.Count > 0)
        {
            result.TrySetResult(TunnelsLeft.SteppedAside);
            return new Border();
        }

        var servers = new StackPanel { Spacing = 18 };
        var rows = new Dictionary<(Guid Server, ForwardKey Forward), TunnelRow>();
        var groups = new Dictionary<Guid, (Button StartAll, Button StopAll)>();
        List<string> shape = [];

        // What is listed, without the states: as long as this stays the same, the lines stay where they are.
        static string Shape(TunnelServer entry)
        {
            IEnumerable<string> lines = entry.Lines.Select(line => $"{ForwardKey.Of(line.Forward)} {line.Saved}");
            return string.Join('\u001F', lines.Prepend(HostListView.Describe(entry.Server)).Prepend(entry.Server.Name).Prepend(entry.Server.Id.ToString("N")));
        }

        void Build(List<TunnelServer> listed)
        {
            servers.Children.Clear();
            rows.Clear();
            groups.Clear();

            if (listed.Count == 0)
            {
                TextBlock none = Paragraph(L.T("No server has port forwards yet. Edit a server, open Advanced and fill in the port forwards."));
                none.Tag = "tunnels-none";
                servers.Children.Add(none);
                return;
            }

            foreach (TunnelServer entry in listed)
            {
                HostEntry server = entry.Server;
                IReadOnlyList<PortForward> saved = [.. entry.Lines.Where(line => line.Saved).Select(line => line.Forward)];

                Button startAll = SmallButton(L.T("Start all"), "tunnels-start-all");
                Button stopAll = SmallButton(L.T("Stop all"), "tunnels-stop-all");
                startAll.Click += (_, _) => start(server, saved);
                stopAll.Click += (_, _) => tunnels.Stop(server.Id);
                groups[server.Id] = (startAll, stopAll);

                var both = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { startAll, stopAll } };
                var names = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = TunnelText.Clean(server.Name, TunnelText.LongestName), Foreground = ElioColors.Text, FontSize = ElioStyle.BaseFontSize, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = TunnelText.Clean(HostListView.Describe(server), TunnelText.LongestReason), Foreground = ElioColors.TextMuted, FontSize = ElioStyle.SmallFontSize, Margin = new Thickness(0, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                };
                var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { names, both } };
                Grid.SetColumn(both, 1);

                var lines = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 0) };
                foreach (TunnelLine line in entry.Lines)
                {
                    PortForward forward = line.Forward;
                    string description = TunnelText.Describe(forward);
                    var note = new TextBlock { Text = L.T("Other computers on the network can connect to this port."), Foreground = ElioColors.Accent, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), Tag = "tunnel-open" };
                    var state = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), Tag = "tunnel-state" };
                    Button toggle = SmallButton(L.T("Start"), "tunnel-toggle");
                    toggle.VerticalAlignment = VerticalAlignment.Center;
                    toggle.MinWidth = 52;
                    toggle.HorizontalContentAlignment = HorizontalAlignment.Center;

                    var row = new TunnelRow(description, note, state, toggle, line);
                    rows[(server.Id, ForwardKey.Of(forward))] = row;
                    toggle.Click += (_, _) =>
                    {
                        // By what the button said when it was pressed, which is what the user answered to.
                        if (row.Shown.Status.IsActive) tunnels.Stop(server.Id, forward);
                        else start(server, [forward]);
                    };

                    var words = new StackPanel { Children = { Paragraph(description), note, state } };
                    var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10, Children = { words, toggle } };
                    Grid.SetColumn(toggle, 1);
                    lines.Children.Add(new Border { Background = ElioColors.Surface, CornerRadius = new CornerRadius(ElioStyle.ControlRadius), Padding = new Thickness(10, 7), Child = body, Tag = "tunnel" });
                }

                servers.Children.Add(new StackPanel { Tag = "tunnel-server", Children = { header, lines } });
            }
        }

        void Refresh()
        {
            List<TunnelServer> listed = TunnelList.Build(AppServices.Library.Hosts, tunnels.Tunnels);

            // Built anew only when what is listed changed. While only the states change the lines stay as they
            // are, so that no button goes from under the pointer between its press and its release.
            List<string> now = [.. listed.Select(Shape)];
            if (rows.Count == 0 || !now.SequenceEqual(shape))
            {
                shape = now;
                Build(listed);
            }

            foreach (TunnelServer entry in listed)
            {
                foreach (TunnelLine line in entry.Lines)
                {
                    if (rows.TryGetValue((entry.Server.Id, ForwardKey.Of(line.Forward)), out TunnelRow? row)) row.Show(line);
                }

                // With one forward, its own button does all there is to do.
                if (!groups.TryGetValue(entry.Server.Id, out (Button StartAll, Button StopAll) all)) continue;
                bool several = entry.Lines.Count > 1;
                all.StartAll.IsVisible = several && entry.Lines.Any(line => line.Saved && !line.Status.IsActive);
                all.StopAll.IsVisible = several && entry.Lines.Any(line => line.Status.IsActive);
            }
        }

        TextBlock intro = Paragraph(L.T("The port forwards of your servers. One that is started here needs no terminal open, and runs until you stop it or close Elio."));
        intro.Foreground = ElioColors.TextMuted;

        Button close = MakeButton(L.T("Close"), primary: false);
        close.Click += (_, _) => result.TrySetResult(TunnelsLeft.Closed);

        Control frame = Frame(
            L.T("Port forwards"),
            new ScrollViewer { MaxHeight = 560, Margin = ScrollOutset, Content = new StackPanel { Margin = ScrollInset, Spacing = 16, Children = { intro, servers } } },
            close);
        if (frame is Border card) card.Width = 560;

        Action aside = () => result.TrySetResult(TunnelsLeft.SteppedAside);
        frame.AttachedToVisualTree += (_, _) =>
        {
            tunnels.Changed += Refresh;
            AppServices.LibraryChanged += Refresh;
            _stepAside = aside;
        };
        frame.DetachedFromVisualTree += (_, _) =>
        {
            tunnels.Changed -= Refresh;
            AppServices.LibraryChanged -= Refresh;
            if (_stepAside == aside) _stepAside = null;
        };

        Refresh();
        return frame;
    });
}
