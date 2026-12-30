namespace Elio.UI;

/// <summary>Whose keyboard Elio is typed on. A page does not run on macOS, whatever its browser is on.</summary>
public static class DeviceKeyboard
{
    /// <summary>A Mac's, or an iPad's, where Command is what Ctrl is elsewhere. The browser version sets it as it starts.</summary>
    public static bool Mac { get; set; } = OperatingSystem.IsMacOS();
}
