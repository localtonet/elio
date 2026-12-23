namespace Elio.Core;

/// <summary>Turns the H.264 a Mac sends into pictures. Used from one thread, the one that made it.</summary>
public interface IVideoDecoder : IDisposable
{
    /// <summary>Takes one access unit, as Annex B. True when a picture came out of it, written as RGBA.</summary>
    bool Decode(ReadOnlySpan<byte> accessUnit, byte[] rgba);
}

/// <summary>What the Mac has allowed the helper to do.</summary>
public readonly record struct MacScreenAccess(bool Screen, bool Input);
