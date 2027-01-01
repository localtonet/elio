using System.Globalization;
using Elio.Core;

namespace Elio.UI;

internal static class RawTcpEndpoint
{
    // Each line has its own port. There is no default or group port to fall back to.
    public static bool TryApply(HostEntry entry, string? port, string? name)
    {
        if (!int.TryParse(port, out int number) || number is < 1 or > 65535 ||
            Uri.CheckHostName(entry.Address) == UriHostNameType.Unknown) return false;

        entry.Port = number;
        if (string.IsNullOrWhiteSpace(name)) entry.Name = Display(entry.Address, number);
        return true;
    }

    public static string Display(string address, int port)
    {
        if (address.Contains(':') && !address.StartsWith('[')) address = $"[{address}]";
        return address + ":" + port.ToString(CultureInfo.InvariantCulture);
    }
}
