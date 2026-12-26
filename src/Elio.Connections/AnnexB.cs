namespace Elio.Connections;

/// <summary>Finds its way in H.264 as a Mac sends it: units one after another, each behind a start code of four bytes.</summary>
public static class AnnexB
{
    private const int SequenceSet = 7, PictureSet = 8;

    private static ReadOnlySpan<byte> StartCode => [0, 0, 0, 1];

    /// <summary>
    /// A picture that builds on none before it comes with what a decoder has to know of the video first: a sequence
    /// parameter set, a picture parameter set, and then the picture.
    /// </summary>
    /// <returns>Where the second and the third of these begin. Both are 0 for any other picture.</returns>
    public static (int PictureSets, int Picture) Split(ReadOnlySpan<byte> accessUnit)
    {
        int second = 0, at = 0;
        while (accessUnit.Length > at + StartCode.Length && accessUnit[at..].StartsWith(StartCode))
        {
            int kind = accessUnit[at + StartCode.Length] & 0x1F;
            if (kind is not (SequenceSet or PictureSet)) return second > 0 ? (second, at) : default;
            if (kind == PictureSet && second == 0) second = at;

            int next = accessUnit[(at + StartCode.Length)..].IndexOf(StartCode);
            if (next < 0) break;
            at += StartCode.Length + next;
        }

        return default;
    }
}
