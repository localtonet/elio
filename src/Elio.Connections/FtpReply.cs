using System.Globalization;
using Elio.Core;

namespace Elio.Connections;

/// <summary>What an FTP server answered: a number that says how it went, and words for people.</summary>
/// <param name="lines">The words, line by line, without the number that stands before them.</param>
internal sealed class FtpReply(int code, IReadOnlyList<string> lines)
{
    private const int LongestShown = 300;

    public int Code { get; } = code;
    public IReadOnlyList<string> Lines { get; } = lines;

    /// <summary>It has begun, and there will be another answer once it is over.</summary>
    public bool IsOpening => Code is >= 100 and < 200;

    public bool IsDone => Code is >= 200 and < 300;

    /// <summary>It waits for what belongs to it, such as the password after the name.</summary>
    public bool WantsMore => Code is >= 300 and < 400;

    /// <summary>The server does not know the command, or not with what followed it.</summary>
    public bool IsUnknownCommand => Code is 500 or 501 or 502 or 504;

    /// <summary>All of the words, short enough and clean enough to be shown.</summary>
    public string Words
    {
        get
        {
            string words = string.Concat(string.Join(' ', Lines.Select(l => FtpText.ForPeople(l).Trim()).Where(l => l.Length > 0)).Where(c => !char.IsControl(c) && !char.IsSurrogate(c)));
            return words.Length <= LongestShown ? words : words[..LongestShown] + "…";
        }
    }

    /// <summary>
    /// What the user is told: in their own language where the server says one of the usual things, and otherwise in the
    /// server's words, since they are all there is to go on.
    /// </summary>
    public FtpException Refusal()
    {
        string message = Code is >= 400 and < 600 && Says("no such file", "no such directory", "no files", "not found", "cannot find", "does not exist", "doesn't exist") ? L.T("No such file or folder.")
            : Code is >= 400 and < 600 && Says("permission denied", "access is denied", "access denied") ? L.T("Permission denied.")
            : L.T("The server could not do that: {0}", ToString());
        return new FtpException(message, Code);
    }

    public bool Says(params ReadOnlySpan<string> any)
    {
        string words = Words;
        foreach (string one in any)
            if (words.Contains(one, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public override string ToString() => (Code.ToString(CultureInfo.InvariantCulture) + " " + Words).TrimEnd();
}
