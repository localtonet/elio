namespace Elio.UI;

/// <content>Tunnels: the port forwards of servers that run without a terminal.</content>
public partial class MainView
{
    private bool _tunnelsShown;

    /// <summary>Shows the list of tunnels and keeps it up until the user closes it.</summary>
    public async Task ShowTunnelsAsync()
    {
        // Asked for again while it is up, or while it waits to come back: it is there already.
        if (_tunnelsShown) return;

        _tunnelsShown = true;
        try
        {
            // Only one dialog shows at a time. When something else has to be asked, such as the password of a
            // server whose tunnel was just started, the list makes room for it and is shown again afterwards.
            while (await Dialogs.ShowTunnelsAsync(AppServices.Tunnels, (server, forwards) => AppServices.Tunnels.Start(Workspace, server, forwards)) == TunnelsLeft.SteppedAside)
            {
            }
        }
        finally
        {
            _tunnelsShown = false;
        }
    }
}
