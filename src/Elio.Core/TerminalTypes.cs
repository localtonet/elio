namespace Elio.Core;

/// <summary>
/// The name a terminal gives a server for itself. The server puts it in TERM, and the programs there look it up to
/// learn which escape sequences the terminal understands. Elio calls itself xterm-256color unless a server entry
/// names something else, for a system that has never heard of that name.
/// </summary>
/// <remarks>
/// The name can come from a server file someone else made, and it is sent before the user has typed anything: as a
/// field of the SSH or Telnet handshake, and for Mosh as a word of a command line. So only the characters such names
/// are made of are taken. None of them means anything to a shell, none is a control character a terminal or a log
/// could act on, and none is the byte Telnet reads as a command.
/// </remarks>
public static class TerminalTypes
{
    /// <summary>What Elio calls itself where a server entry says nothing else.</summary>
    public const string Default = "xterm-256color";

    /// <summary>The longest name taken. The names in use are a fraction of this, and servers keep a smaller limit of their own.</summary>
    public const int MaxLength = 64;

    /// <summary>
    /// Whether a kind of connection is told a name at all. SSH and Telnet ask for one, and so does Mosh, which SSH
    /// starts. A local shell is told xterm-256color in its environment, and a serial line is told nothing.
    /// </summary>
    public static bool AppliesTo(HostKind kind) => kind is HostKind.Ssh or HostKind.Telnet;

    /// <summary>
    /// Whether a name is one that can be sent: letters and digits of ASCII and <c>. _ + -</c>, at least one of them
    /// and at most <see cref="MaxLength"/>.
    /// </summary>
    public static bool IsValid(string? name)
    {
        if (name is not { Length: > 0 and <= MaxLength }) return false;

        foreach (char c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '+' or '-')) return false;
        }

        return true;
    }

    /// <summary>
    /// The name to give a server: the entry's own when it is one that can be sent, and the usual one for anything
    /// else, so that a wrong name never keeps a connection from being made.
    /// </summary>
    public static string For(string? name) => IsValid(name) ? name! : Default;

    /// <summary>
    /// What a server entry keeps for a name: the name itself when it can be sent and is not the usual one, and
    /// nothing otherwise, which means the usual one.
    /// </summary>
    public static string? Stored(string? name) => IsValid(name) && name != Default ? name : null;
}
