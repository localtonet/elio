namespace Elio.Core;

/// <summary>Turns the H.264 a Mac sends into pictures. Used from one thread, the one that made it.</summary>
public interface IVideoDecoder : IDisposable
{
    /// <summary>Takes one access unit, as Annex B. True when a picture came out of it, written as RGBA.</summary>
    bool Decode(ReadOnlySpan<byte> accessUnit, byte[] rgba);
}

/// <summary>What the Mac has allowed the helper to do.</summary>
public readonly record struct MacScreenAccess(bool Screen, bool Input);

/// <summary>What the Mac is asked to send. Null leaves it to the helper there.</summary>
/// <param name="MaxWidth">The widest picture, in pixels. A display with more is made smaller before it is sent.</param>
/// <param name="FramesPerSecond">The most pictures in a second.</param>
public readonly record struct MacScreenWish(int? MaxWidth = null, int? FramesPerSecond = null);

/// <summary>What this device shows a Mac's screen with, for an app that brings its own.</summary>
public static class MacScreenSupport
{
    /// <summary>Makes a decoder for pictures of this width and height. Null where the app has none.</summary>
    public static Func<int, int, IVideoDecoder>? Decoder { get; set; }

    /// <summary>What this device can take. Asked when a Mac's screen is opened.</summary>
    public static Func<MacScreenWish> Wish { get; set; } = () => default;
}
