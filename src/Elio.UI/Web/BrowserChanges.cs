using Elio.Core;
using Elio.Sync;

namespace Elio.UI;

/// <summary>
/// What a browser may not change in the saved servers unless it may run programs here: everything that reaches this
/// computer when the window on it opens a server. Without this a browser could save a command line, and have the
/// desktop app run it.
/// </summary>
internal static class BrowserChanges
{
    /// <summary>Takes out of what a browser sends back whatever it may not change.</summary>
    /// <param name="mine">What is saved here.</param>
    /// <param name="theirs">What the browser has, which is changed.</param>
    public static void Guard(SyncDocument mine, SyncDocument theirs)
    {
        var saved = mine.Hosts.DistinctBy(host => host.Id).ToDictionary(host => host.Id);

        // A local shell is a command line of this computer: the browser neither adds, changes nor removes one.
        theirs.Hosts.RemoveAll(host => host.Kind == HostKind.Local || saved.GetValueOrDefault(host.Id)?.Kind == HostKind.Local);
        foreach (HostEntry local in saved.Values.Where(host => host.Kind == HostKind.Local)) theirs.Deleted.Remove(local.Id);

        foreach (HostEntry host in theirs.Hosts)
        {
            HostEntry? own = saved.GetValueOrDefault(host.Id);

            // What was allowed for one server is not allowed for wherever its entry is pointed next.
            bool stayed = own is not null && own.Kind == host.Kind && own.Port == host.Port && string.Equals(own.Address, host.Address, StringComparison.OrdinalIgnoreCase);

            // The folder of this computer a Windows desktop is given. (Of other servers it is a folder over there.)
            if (host.Kind == HostKind.Rdp && host.Directory is not null) host.Directory = stayed ? own!.Directory : null;
            if (own?.Desktop is { OwnClipboard: true }) (host.Desktop ??= new DesktopSettings()).OwnClipboard = true;

            // Taking any of these away is fine; only putting one there is not.
            if (host.KeyPath is not null) host.KeyPath = own?.KeyPath;
            host.ForwardAgent &= stayed && own!.ForwardAgent;
            host.ForwardX11 &= stayed && own!.ForwardX11;
            host.AllowMcpCommands &= stayed && own!.AllowMcpCommands;
            host.AllowMcpFiles &= stayed && own!.AllowMcpFiles;
            host.AllowMcpRemote &= stayed && own!.AllowMcpRemote;
            host.Forwards.RemoveAll(forward => LibraryFile.OpensToOthers(forward)
                && !(stayed && own!.Forwards.Any(kept => kept.Kind == forward.Kind && kept.ToString() == forward.ToString())));
            host.Proxy = Proxy(own?.Proxy, host.Proxy);
        }

        var groups = mine.Groups.DistinctBy(group => group.Id).ToDictionary(group => group.Id);
        foreach (HostGroup group in theirs.Groups) group.Proxy = Proxy(groups.GetValueOrDefault(group.Id)?.Proxy, group.Proxy);

        // A key this computer already knows a server by is not replaced from a browser: whoever could do that could
        // put a server of their own in the way of the desktop app. New ones are taken.
        foreach (string server in mine.KnownHosts.Keys) theirs.KnownHosts.Remove(server);
    }

    // A proxy command stays only as it is saved here; a browser can put another kind of proxy, or none, in its place.
    private static ProxySettings? Proxy(ProxySettings? own, ProxySettings? theirs) =>
        theirs is { Kind: ProxyKind.Command } && !(own is { Kind: ProxyKind.Command } && own.Command == theirs.Command) ? own : theirs;
}
