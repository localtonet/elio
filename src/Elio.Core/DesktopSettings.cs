using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elio.Core;

/// <summary>How much of a remote desktop's looks is sent. The less, the faster it is over a slow connection.</summary>
public enum DesktopQuality
{
    /// <summary>Smooth letters, and nothing that only moves for show.</summary>
    Automatic,

    /// <summary>All of it, as on the computer itself: the wallpaper, the animations, windows drawn while they are dragged.</summary>
    Everything,

    /// <summary>Smooth letters and the usual windows, without the wallpaper and whatever moves for show.</summary>
    Plain,

    /// <summary>Nothing that can be left out.</summary>
    Least,
}

/// <summary>Where the sound of a remote desktop is heard.</summary>
public enum DesktopSound
{
    Here,
    There,
    Nowhere,
}

/// <summary>
/// How the user wants a remote desktop shown, and what it shares with this computer. What is left as it starts out here
/// is left to Elio.
/// </summary>
public sealed class DesktopSettings : CarriesUnknown
{
    // What the protocol takes.
    private const int LeastSide = 200, MostSide = 8192, LeastScale = 100, MostScale = 500;

    public DesktopQuality Quality { get; set; }

    /// <summary>The size of the desktop in its own pixels, whatever the size of its pane. Null in both follows the pane.</summary>
    public int? Width { get; set; }
    public int? Height { get; set; }

    /// <summary>
    /// How large letters and windows are on the desktop, in percent, as Windows has it in its display settings. Null
    /// makes them as large as on the display the desktop is shown on.
    /// </summary>
    public int? Scale { get; set; }

    public DesktopSound Sound { get; set; }

    /// <summary>Whether what is copied on one side stays there, and cannot be pasted on the other.</summary>
    public bool OwnClipboard { get; set; }

    /// <summary>The keyboard layout the computer is to use, by the number Windows has for it. Null is the one of this device.</summary>
    public uint? KeyboardLayout { get; set; }

    /// <summary>The fixed size, or null where there is none that can be asked for.</summary>
    [JsonIgnore]
    public (int Width, int Height)? FixedSize =>
        Width is >= LeastSide and <= MostSide && Height is >= LeastSide and <= MostSide ? (Width.Value, Height.Value) : null;

    /// <summary>Whether the two say the same.</summary>
    public static bool Same(DesktopSettings? one, DesktopSettings? other) => TextOf(one) == TextOf(other);

    /// <summary>All that is said, in a form that can be compared.</summary>
    public static string TextOf(DesktopSettings? settings) =>
        settings is null ? string.Empty : JsonSerializer.Serialize(settings, CoreJsonContext.Default.DesktopSettings);

    /// <summary>
    /// The settings as they are worth keeping: without what is none, as a file from elsewhere or a newer Elio may hold it,
    /// and null when they say nothing.
    /// </summary>
    public static DesktopSettings? Stored(DesktopSettings? given)
    {
        if (given is null) return null;

        (int Width, int Height)? size = given.FixedSize;
        var stored = new DesktopSettings
        {
            Quality = Enum.IsDefined(given.Quality) ? given.Quality : DesktopQuality.Automatic,
            Width = size?.Width,
            Height = size?.Height,
            Scale = given.Scale is >= LeastScale and <= MostScale ? given.Scale : null,
            Sound = Enum.IsDefined(given.Sound) ? given.Sound : DesktopSound.Here,
            OwnClipboard = given.OwnClipboard,
            KeyboardLayout = given.KeyboardLayout is > 0 ? given.KeyboardLayout : null,
            Unknown = given.Unknown,
        };

        bool silent = stored is { Quality: DesktopQuality.Automatic, Width: null, Scale: null, Sound: DesktopSound.Here, OwnClipboard: false, KeyboardLayout: null, Unknown: null or { Count: 0 } };
        return silent ? null : stored;
    }
}
