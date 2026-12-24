using System.Globalization;
using System.Net;
using System.Text;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

/// <summary>One forward in the list of tunnels, and where its tunnel is.</summary>
/// <param name="Saved">
/// Whether the server still has this forward. One that was taken off its server while its tunnel ran goes on as it
/// was started, so it stays in the list until it is stopped, and cannot be started again from there.
/// </param>
internal sealed record TunnelLine(PortForward Forward, TunnelStatus Status, bool Saved = true);

/// <summary>A server in the list of tunnels, with its forwards.</summary>
internal sealed record TunnelServer(HostEntry Server, IReadOnlyList<TunnelLine> Lines);

/// <summary>Puts the list of tunnels together from the saved servers and from what is running.</summary>
internal static class TunnelList
{
    /// <summary>
    /// Every server that has port forwards, by name, each forward with the state of its tunnel. A server without
    /// forwards is left out. A tunnel that still runs is always listed, also when its forward or its whole server
    /// was deleted in the meantime: what holds a port open has to stay where it can be seen and stopped.
    /// </summary>
    /// <param name="tunnels">The tunnels that are not simply stopped, as the runner has them.</param>
    public static List<TunnelServer> Build(IEnumerable<HostEntry> servers, IReadOnlyList<TunnelInfo> tunnels)
    {
        ILookup<Guid, TunnelInfo> running = tunnels.ToLookup(tunnel => tunnel.Server.Id);
        var listed = new List<TunnelServer>();
        var seen = new HashSet<Guid>();

        foreach (HostEntry server in servers)
        {
            // A library that was written by hand can hold nothing where a server or a forward belongs.
            if (server is null || !seen.Add(server.Id)) continue;

            var lines = new List<TunnelLine>();
            var keys = new HashSet<ForwardKey>();
            if (server.Kind == HostKind.Ssh)
            {
                foreach (PortForward forward in server.Forwards ?? [])
                {
                    // The same forward written twice is one tunnel.
                    if (forward is null || !keys.Add(ForwardKey.Of(forward))) continue;

                    TunnelInfo? tunnel = running[server.Id].FirstOrDefault(t => ForwardKey.Of(t.Forward) == ForwardKey.Of(forward));
                    lines.Add(new TunnelLine(forward, tunnel?.Status ?? TunnelStatus.Stopped));
                }
            }

            lines.AddRange(Unsaved(running[server.Id], keys));
            if (lines.Count > 0) listed.Add(new TunnelServer(server, lines));
        }

        foreach (IGrouping<Guid, TunnelInfo> gone in running.Where(group => !seen.Contains(group.Key)))
        {
            List<TunnelLine> lines = Unsaved(gone, []);
            if (lines.Count > 0) listed.Add(new TunnelServer(gone.First().Server, lines));
        }

        return [.. listed.OrderBy(entry => entry.Server.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    // The tunnels of a server that run without their forward being among its saved ones. One that failed is not
    // listed any more once its forward is gone: nothing of it is left to stop.
    private static List<TunnelLine> Unsaved(IEnumerable<TunnelInfo> tunnels, HashSet<ForwardKey> saved) =>
        [.. tunnels.Where(tunnel => tunnel.Status.IsActive && saved.Add(ForwardKey.Of(tunnel.Forward))).Select(tunnel => new TunnelLine(tunnel.Forward, tunnel.Status, Saved: false))];
}

/// <summary>
/// What the list of tunnels says about a forward. A forward can come out of a file that someone else wrote, and why
/// a tunnel failed is partly in a server's own words. So nothing is shown as it came: it is put on one line, the
/// characters that cannot be seen or that turn text around are taken out, and it has a longest length. An address
/// that is listened on is shown as the address it is, never as a friendlier word for it, so that a forward which
/// opens a port to the network says 0.0.0.0 in plain sight.
/// </summary>
internal static class TunnelText
{
    /// <summary>The longest name or address shown, which is more than a host name can be.</summary>
    public const int LongestName = 80;

    /// <summary>The longest reason shown for a failure.</summary>
    public const int LongestReason = 240;

    private const string Unknown = "?";

    /// <summary>What listens where, and where it leads.</summary>
    public static string Describe(PortForward forward) => forward.Kind switch
    {
        ForwardKind.Local => L.T("{0} on this computer leads to {1}, reached from the server.", Listens(forward), LeadsTo(forward)),
        ForwardKind.Remote => L.T("{0} on the server leads to {1}, reached from this computer.", Listens(forward), LeadsTo(forward)),
        ForwardKind.Dynamic => L.T("{0} on this computer is a SOCKS proxy that goes out through the server.", Listens(forward)),
        _ => Listens(forward),
    };

    /// <summary>
    /// The address and port a forward listens on. An address is shown as it will be bound and not as it was written:
    /// "*", "0" and nothing at all all stand for 0.0.0.0, every address the computer has, and are shown as that. Only a
    /// name stays a name, since it is not known what it stands for before the forward starts.
    /// </summary>
    public static string Listens(PortForward forward)
    {
        string address = forward.BindAddress is not string written ? Unknown
            : SshPortForwards.ListenAddress(written) is IPAddress bound ? bound.ToString()
            : Clean(written, LongestName);
        return Endpoint(address, forward.BindPort);
    }

    /// <summary>
    /// Whether other computers can connect to what a forward listens on, on this computer. A remote forward listens on
    /// the server and is not judged here. Whatever is not known to be this computer alone counts as open: a name
    /// other than "localhost" may stand for any address, and says which only once the forward listens.
    /// </summary>
    public static bool OpensToOthers(PortForward forward, TunnelStatus status)
    {
        if (forward.Kind == ForwardKind.Remote) return false;

        // What is listened on in fact goes before what was written.
        if (status is { State: TunnelState.Listening, Address: string listening } && IPAddress.TryParse(listening, out IPAddress? actual)) return !IPAddress.IsLoopback(actual);

        // Without an address the forward cannot start at all.
        if (forward.BindAddress is not string written) return false;
        if (SshPortForwards.ListenAddress(written) is IPAddress bound) return !IPAddress.IsLoopback(bound);
        return !written.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Where a tunnel is, in one line: whether it listens and on which port, or why it does not.</summary>
    public static string State(TunnelStatus status) => status.State switch
    {
        TunnelState.Starting when status.Attempt > 0 => L.T("Reconnecting..."),
        TunnelState.Starting => Clean(status.Progress, LongestReason) is { Length: > 0 } doing ? doing : L.T("Connecting..."),
        TunnelState.Listening when status.Address is string address => L.T("Listening on {0}", Endpoint(Clean(address, LongestName), status.Port)),
        TunnelState.Listening => L.T("Listening on the server, port {0}", status.Port),
        TunnelState.Waiting => Lost(status),
        TunnelState.Failed => Clean(status.Reason, LongestReason) is { Length: > 0 } why ? L.T("Failed: {0}", why) : L.T("Failed"),
        _ => L.T("Not running"),
    };

    /// <summary>
    /// A text from elsewhere made fit to show: on one line, without control characters and without the marks that
    /// nobody sees but that turn text around or hide in it, and no longer than asked.
    /// </summary>
    public static string Clean(string? text, int longest)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var kept = new StringBuilder(Math.Min(text.Length, longest));
        bool cut = false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            Rune shown = rune;
            switch (Rune.GetUnicodeCategory(rune))
            {
                // Line breaks and tabs are among these. Each becomes a blank, so that the words on either side stay apart.
                case UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator:
                    shown = new Rune(' ');
                    break;

                // The two joiners belong to the spelling of Persian and of several Indian languages. Every other
                // mark of this kind is invisible and changes how the text around it reads, which is what someone
                // uses to make an address look like another one.
                case UnicodeCategory.Format when rune.Value is not (0x200C or 0x200D):
                    continue;
            }

            // Blanks are not piled up, and none leads.
            if (shown.Value == ' ' && (kept.Length == 0 || kept[^1] == ' ')) continue;
            if (kept.Length + shown.Utf16SequenceLength > longest)
            {
                cut = true;
                break;
            }

            kept.Append(shown.ToString());
        }

        string clean = kept.ToString().TrimEnd();
        return cut ? clean + "…" : clean;
    }

    private static string LeadsTo(PortForward forward) =>
        Endpoint(Clean(forward.TargetHost, LongestName) is { Length: > 0 } target ? target : Unknown, forward.TargetPort);

    // Why the connection went is said after the line a terminal shows for the same thing.
    private static string Lost(TunnelStatus status)
    {
        string waiting = L.T("Connection lost. Trying again in {0} s (attempt {1}).", status.RetrySeconds, status.Attempt);
        return Clean(status.Reason, LongestReason) is { Length: > 0 } why ? $"{waiting} {why}" : waiting;
    }

    // An IPv6 address has colons of its own and goes in brackets, as it does in the server's form.
    private static string Endpoint(string address, int port) =>
        address.Contains(':') && !address.StartsWith('[') ? $"[{address}]:{Number(port)}" : $"{address}:{Number(port)}";

    // Ports are written the same way everywhere, whatever the user's language does with numbers.
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
