namespace Elio.Core;

/// <summary>Logging in with a Kerberos ticket, as far as it has to be known before there is a connection.</summary>
public static class Kerberos
{
    /// <summary>
    /// Whether this device can have a ticket at all. A phone cannot, so a server that is set to log in with one asks for
    /// its password there, as it would without that setting.
    /// </summary>
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();
}
