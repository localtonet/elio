using System.Diagnostics;

namespace Elio.UI;

/// <summary>
/// Shows a notification by starting the program the system has for it: osascript on a Mac, notify-send on Linux.
/// Where that program is missing nothing is shown, and nothing is said about it.
/// </summary>
/// <remarks>
/// What a notification says is a server's choice, and here it is handed to a program. So the title and the text
/// travel as arguments of their own, never as part of a script or of a command line, and no shell reads them on the
/// way: nothing in them can be taken for a command. Neither program can take one for an option of its own either,
/// which is seen to for each of them below. The program is started by its complete path, is never waited for on the
/// thread the windows live on, and is ended if it takes too long.
/// </remarks>
public static class ProgramNotifications
{
    // Where macOS keeps it, on every Mac.
    private const string OsaScript = "/usr/bin/osascript";

    // Part of libnotify, which most desktops bring along. Looked for along the PATH, since each kind of Linux keeps it elsewhere.
    private const string NotifySend = "notify-send";

    // Put in front of each text handed to osascript.
    private const string MacMark = ":";

    /// <summary>How the script reads the title, the first thing it is handed: all of it but the mark in front.</summary>
    internal const string MacTitle = "(text 2 thru -1 of (item 1 of argv))";

    /// <summary>How the script reads the text, the second thing it is handed.</summary>
    internal const string MacText = "(text 2 thru -1 of (item 2 of argv))";

    // Either program is done in a fraction of a second. One still running after this is waiting for a desktop that does not answer.
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(10);

    // Each notification is a process of its own. More of them at once than anyone could read are not started at all.
    private const int MostAtOnce = 4;

    private static int _running;

    /// <summary>
    /// Shows the notification, if this system has a program for it. Comes back at once: the program is started, and
    /// waited for, on another thread.
    /// </summary>
    public static void Show(SystemNotification notification)
    {
        if (Interlocked.Increment(ref _running) > MostAtOnce)
        {
            Interlocked.Decrement(ref _running);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (CommandFor(notification) is var (program, arguments)) await RunAsync(program, arguments, TimeLimit).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        });
    }

    /// <summary>The program to start on this system and what to hand it, or null where there is none.</summary>
    internal static (string Program, IReadOnlyList<string> Arguments)? CommandFor(SystemNotification notification)
    {
        if (OperatingSystem.IsMacOS()) return (OsaScript, MacArguments(notification));
        if (OperatingSystem.IsLinux() && FindOnPath(NotifySend, Environment.GetEnvironmentVariable("PATH")) is string program) return (program, LinuxArguments(notification));
        return null;
    }

    /// <summary>
    /// What osascript is started with. The script is the same every time and holds no text of the notification: it
    /// shows the two things it is handed, the title and then the text.
    /// </summary>
    /// <remarks>
    /// An argument that begins with a dash is an option to osascript, and "-e" is the option that hands it a line of
    /// script to run. A text from a server may begin with anything, so neither text is handed over as it is: each
    /// has a mark in front, which the script takes off again ("text 2 thru -1") before it shows the rest. A cleaned
    /// text does not begin with an accent or a joiner, which would count as one character with the mark and come
    /// off with it. Were one ever to, the notification would lose that character or not be shown, and nothing
    /// worse. The notification comes under Script Editor's name, because that is the program macOS takes osascript
    /// for.
    /// </remarks>
    internal static IReadOnlyList<string> MacArguments(SystemNotification notification) =>
    [
        "-e", "on run argv",
        "-e", "display notification " + MacText + " with title " + MacTitle,
        "-e", "end run",
        MacMark + notification.Title,
        MacMark + notification.Text,
    ];

    /// <summary>
    /// What notify-send is started with: Elio's name and icon, which a desktop that knows Elio's menu entry shows
    /// with the notification, then the title and the text. The "--" ends the options, so a title or a text that
    /// begins with a dash stays what it is.
    /// </summary>
    internal static IReadOnlyList<string> LinuxArguments(SystemNotification notification) =>
    [
        "--app-name=Elio",
        "--icon=elio",
        "--hint=string:desktop-entry:elio",
        "--",
        notification.Title,
        LinuxBody(notification.Text),
    ];

    /// <summary>
    /// The text as notify-send and the desktop behind it take the body of a notification, so that it is shown
    /// character for character as it is.
    /// </summary>
    /// <remarks>
    /// Two things read the body before it is shown. notify-send takes a backslash and what follows it for a character
    /// to put in its place ("\n" a new line, "\033" an escape), which would bring back the line breaks and control
    /// characters that were cleaned out; a backslash written twice comes out as one. Most desktops then read the
    /// body as markup: a "&lt;b&gt;" from a server would turn the rest bold, and a tag that is never closed can cost
    /// the whole text. The three characters that mean something there are written the way markup writes them. The
    /// title is read as neither, and is left alone.
    /// </remarks>
    internal static string LinuxBody(string text) =>
        text.Replace("\\", "\\\\").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>
    /// Where a program is among the folders of a PATH, or null if it is in none of them. Only folders named in full
    /// are looked in, never one that means wherever Elio happens to be working.
    /// </summary>
    /// <remarks>
    /// Given only a name, .NET would look beside Elio and then in the folder Elio is working in before it looks
    /// along the PATH, and a file of that name lying in a folder someone opened Elio from would be run.
    /// </remarks>
    internal static string? FindOnPath(string program, string? path)
    {
        foreach (string folder in (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(folder)) continue;

            string candidate = Path.Combine(folder, program);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    /// <summary>
    /// Starts a program with these arguments, without a shell, and waits for it no longer than the limit. Whatever
    /// goes wrong is kept quiet: a notification that could not be shown is nothing to trouble the user with.
    /// </summary>
    /// <returns>Whether the program ran, and ended well, in time.</returns>
    internal static async Task<bool> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan limit)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);

        try
        {
            using Process? process = Process.Start(start);
            if (process is null) return false;

            // Nothing is typed to it. What it prints is taken and dropped, so that it shows up nowhere, such as in a
            // terminal Elio was started from, and so that the program never waits for room to print more.
            process.StandardInput.Close();
            _ = DrainAsync(process.StandardOutput);
            _ = DrainAsync(process.StandardError);

            using var time = new CancellationTokenSource(limit);
            try
            {
                await process.WaitForExitAsync(time.Token).ConfigureAwait(false);
                return process.ExitCode == 0;
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The program is missing or may not be run, or it ended while it was being dealt with. Nobody waits for
            // this task, and an error left in it would be written up as a failure of Elio's.
            return false;
        }
    }

    private static async Task DrainAsync(StreamReader output)
    {
        char[] dropped = new char[1024];
        try
        {
            while (await output.ReadAsync(dropped).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The program is gone and its output with it, which is all this was waiting for.
        }
    }
}
