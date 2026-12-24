using Avalonia.Controls;
using Elio.UI.Terminal;

namespace Elio.UI;

/// <content>
/// The window asks the system to show what is behind it only while Settings ask for a see-through terminal.
/// Otherwise it asks for what it always asked for, and none of this changes anything.
/// </content>
public partial class MainWindow
{
    // What the window asks the system for when nothing is to show through.
    private IReadOnlyList<WindowTransparencyLevel> _usualBackdrop = [];
    private bool _showsThrough;

    /// <summary>
    /// Keeps what the window asks the system for in step with the setting, from now until the window closes.
    /// Called once the usual backdrop has been asked for.
    /// </summary>
    private void FollowSeeThroughSetting()
    {
        _usualBackdrop = TransparencyLevelHint;
        AppServices.SettingsChanged += MatchSeeThroughSetting;
        Closed += (_, _) => AppServices.SettingsChanged -= MatchSeeThroughSetting;
        MatchSeeThroughSetting();
    }

    // A window that shows what is behind it, point by point, comes before the blur the sidebar likes: the system
    // gives one or the other. The window then paints itself as it does wherever there is no blur, so its bars and
    // side panels stay solid, and only a terminal lets anything through (see SeeThrough). Where the system has no
    // such window, the list goes on as before and so does everything else.
    private void MatchSeeThroughSetting()
    {
        bool wanted = SeeThrough.IsOn(AppServices.Settings.BackgroundOpacity, AppServices.MobileLayout);
        if (wanted == _showsThrough) return;

        _showsThrough = wanted;
        TransparencyLevelHint = wanted ? [WindowTransparencyLevel.Transparent, .. _usualBackdrop] : _usualBackdrop;
    }
}
