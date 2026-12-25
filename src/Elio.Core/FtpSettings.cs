using System.Text.Json;

namespace Elio.Core;

/// <summary>How what goes to an FTP server and comes from it is kept from being read on the way.</summary>
public enum FtpEncryption
{
    /// <summary>With TLS where the server offers it. Where it does not, the user is asked once.</summary>
    WhenOffered,

    /// <summary>With TLS, or there is no connection.</summary>
    Required,

    /// <summary>With TLS from the first byte on, on a port of its own, as it was before a server could be asked for it.</summary>
    FromTheStart,

    /// <summary>Not at all. Whoever is on the way can read everything, the password included.</summary>
    None,
}

/// <summary>What there is to choose about an FTP server. What is left as it starts out here is left to Elio.</summary>
public sealed class FtpSettings : CarriesUnknown
{
    public const int UsualPort = 21;

    /// <summary>Where a server listens for connections that are encrypted from the start.</summary>
    public const int UsualEncryptedPort = 990;

    public FtpEncryption Encryption { get; set; }

    public static int PortFor(FtpEncryption encryption) => encryption == FtpEncryption.FromTheStart ? UsualEncryptedPort : UsualPort;

    /// <summary>All that is said, in a form that can be compared.</summary>
    public static string TextOf(FtpSettings? settings) =>
        settings is null ? string.Empty : JsonSerializer.Serialize(settings, CoreJsonContext.Default.FtpSettings);

    /// <summary>
    /// The settings as they are worth keeping: without what is none, as a file from elsewhere or a newer Elio may hold it,
    /// and null when they say nothing.
    /// </summary>
    public static FtpSettings? Stored(FtpSettings? given)
    {
        if (given is null) return null;

        var stored = new FtpSettings { Encryption = Enum.IsDefined(given.Encryption) ? given.Encryption : FtpEncryption.WhenOffered, Unknown = given.Unknown };
        return stored is { Encryption: FtpEncryption.WhenOffered, Unknown: null or { Count: 0 } } ? null : stored;
    }
}
