using System.Security.Cryptography;
using System.Text;

namespace Elio.Connections;

/// <summary>
/// The programs the user can start by their name in a terminal of their own. Elio itself may know of fewer: an app that is
/// opened from the Dock is given only a few folders to look in, and one that has been open for a while has not heard of a
/// folder that was added since.
/// </summary>
public static class LocalPrograms
{
    // Shells take their time to start where a lot has been set up in them, and one that waits for an answer never would.
    private static readonly TimeSpan ShellPatience = TimeSpan.FromSeconds(10);
    private const int LongestAnswer = 4 * 1024 * 1024;

    // What belongs to the shell that was asked, or to the terminal it was asked in, and says nothing about the next one.
    private static readonly HashSet<string> OfThatShell = new(StringComparer.Ordinal) { "_", "SHLVL", "PWD", "OLDPWD", "TERM", "COLORTERM", "COLUMNS", "LINES", "TTY", "GPG_TTY" };

    /// <summary>
    /// What a terminal of the user's has set that Elio may not: on Windows the folders programs are looked for in as they
    /// are now, elsewhere everything the user's own shell sets when it starts.
    /// </summary>
    /// <returns>Variables to start a program with. None if the shell did not answer.</returns>
    public static async Task<IReadOnlyDictionary<string, string>> EnvironmentAsync(CancellationToken cancellation)
    {
        if (OperatingSystem.IsWindows()) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = PathOnWindows() };
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return new Dictionary<string, string>();

        string shell = Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } own && File.Exists(own) ? own : "/bin/sh";
        return await AskShellAsync(shell, cancellation).ConfigureAwait(false) ?? new Dictionary<string, string>();
    }

    /// <summary>Has a shell start the way it does for a terminal and tell its environment. Null if it does not come to that.</summary>
    internal static async Task<Dictionary<string, string>?> AskShellAsync(string shell, CancellationToken cancellation)
    {
        // The shell may greet, warn or draw a prompt before it gets to this, so what counts is marked on both sides.
        string mark = "elio-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        string script = $"echo {mark}; /usr/bin/env -0 || /usr/bin/env; echo {mark}";
        string[] arguments = Path.GetFileName(shell) is "csh" or "tcsh" ? ["-i", "-c", script] : ["-l", "-i", "-c", script];

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(ShellPatience);
        try
        {
            // In a terminal of its own. An interactive shell expects one, and one that shared Elio's would be stopped by the
            // system for reaching for it.
            await using LocalShellTransport running = LocalShellTransport.StartProgram(shell, arguments, 200, 50);
            var said = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            for (int count; (count = await running.ReadAsync(buffer, limit.Token).ConfigureAwait(false)) > 0 && said.Length < LongestAnswer;)
            {
                said.Write(buffer, 0, count);
                if (Parse(Encoding.UTF8.GetString(said.GetBuffer(), 0, (int)said.Length), mark) is { } environment) return environment;
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException || (ex is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            // Programs are then looked for where Elio itself knows of.
        }

        return null;
    }

    /// <summary>Takes the variables out of what a shell printed. Null as long as it has not said everything.</summary>
    internal static Dictionary<string, string>? Parse(string said, string mark)
    {
        // The terminal turns each line break into two characters on the way.
        said = said.Replace("\r\n", "\n", StringComparison.Ordinal);
        int start = said.IndexOf(mark + "\n", StringComparison.Ordinal);
        if (start < 0) return null;

        // The mark can stand among the variables too: dash keeps the last word of the command before in one, which is it.
        start += mark.Length + 1;
        int end = said.IndexOf(mark, start, StringComparison.Ordinal);
        while (end > start && said[end - 1] is not ('\0' or '\n')) end = said.IndexOf(mark, end + mark.Length, StringComparison.Ordinal);
        if (end < 0) return null;

        string printed = said[start..end];
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        string? last = null;

        // Not every system's env can end each variable with a zero. Without one a value of several lines looks like
        // several variables, and a line that does not begin with a name goes with the one before it.
        bool zeros = printed.Contains('\0');
        foreach (string piece in printed.Split(zeros ? '\0' : '\n'))
        {
            string entry = zeros ? piece : piece.TrimEnd('\r');
            int equals = entry.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0 && IsName(entry.AsSpan(0, equals)))
            {
                last = entry[..equals];
                environment[last] = entry[(equals + 1)..];
            }
            else if (!zeros && last is not null && entry.Length > 0)
            {
                environment[last] += "\n" + entry;
            }
        }

        foreach (string name in OfThatShell) environment.Remove(name);
        return environment;
    }

    private static bool IsName(ReadOnlySpan<char> text)
    {
        if (char.IsAsciiDigit(text[0])) return false;
        foreach (char c in text)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_') return false;
        return true;
    }

    // What Elio was started with, and after that what has been added for new programs since.
    private static string PathOnWindows() =>
        string.Join(Path.PathSeparator, new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.User }
            .SelectMany(from => FoldersOf(Environment.GetEnvironmentVariable("PATH", from)))
            .Distinct(StringComparer.OrdinalIgnoreCase));

    private static IEnumerable<string> FoldersOf(string? path) =>
        (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The file a program is started from when its name is typed.</summary>
    /// <param name="environment">As <see cref="EnvironmentAsync"/> gives it.</param>
    /// <param name="alsoIn">Folders to look in after those, where installers put it without telling the shell.</param>
    /// <returns>Null if there is no such program.</returns>
    public static string? Find(string name, IReadOnlyDictionary<string, string> environment, params IEnumerable<string> alsoIn)
    {
        string path = environment.TryGetValue("PATH", out string? set) ? set : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

        // npm makes three files for each program: one for a Unix shell, one for PowerShell and a batch file, which is the
        // only one of them Windows can start.
        string[] files = OperatingSystem.IsWindows() ? [name + ".exe", name + ".cmd", name + ".bat"] : [name];
        foreach (string folder in FoldersOf(path).Concat(alsoIn))
        {
            // Never a folder that depends on where Elio happens to be: anything could lie there.
            string complete = Environment.ExpandEnvironmentVariables(folder.Trim('"'));
            if (complete.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathFullyQualified(complete)) continue;

            foreach (string file in files)
            {
                string candidate = Path.Combine(complete, file);
                if (File.Exists(candidate) && CanStart(candidate)) return candidate;
            }
        }

        return null;
    }

    private static bool CanStart(string file)
    {
        if (OperatingSystem.IsWindows()) return true;

        try
        {
            return (File.GetUnixFileMode(file) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
