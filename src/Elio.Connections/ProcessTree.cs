using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Elio.Connections;

/// <summary>Which programs are running under a shell, for telling what a terminal is busy with.</summary>
public static partial class ProcessTree
{
    private readonly record struct Entry(int Id, int Parent, string Name);

    /// <summary>
    /// The names of everything started, directly or not, by the given processes. One look at the system
    /// answers for all of them, so asking for every terminal at once costs the same as asking for one.
    /// </summary>
    /// <returns>For each process asked about, the names of what runs under it, without paths or extensions.</returns>
    public static Dictionary<int, List<string>> Descendants(IReadOnlyCollection<int> roots)
    {
        var found = roots.ToDictionary(r => r, _ => new List<string>());
        if (roots.Count == 0) return found;

        List<Entry> all;
        try
        {
            all = OperatingSystem.IsWindows() ? WindowsProcesses() : OperatingSystem.IsLinux() ? LinuxProcesses() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return found;
        }

        ILookup<int, Entry> children = all.ToLookup(e => e.Parent);
        foreach (int root in roots)
        {
            // A process number can be reused, and a parent can be gone: the visited set keeps a loop from forming.
            var visited = new HashSet<int> { root };
            var pending = new Queue<int>([root]);
            while (pending.TryDequeue(out int current))
            {
                foreach (Entry child in children[current])
                {
                    if (!visited.Add(child.Id)) continue;
                    found[root].Add(child.Name);
                    pending.Enqueue(child.Id);
                }
            }
        }

        return found;
    }

    // Shells whose commands run as processes of this computer, so that a look at the processes tells a prompt
    // from a job. A way into somewhere else, such as wsl, docker or ssh, is not among them: what runs behind
    // it cannot be seen from here.
    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "fish", "dash", "ash", "ksh", "mksh", "tcsh", "csh", "nu", "elvish", "xonsh", "cmd", "powershell", "pwsh",
    };

    // The shells of Windows carry out a whole script by themselves, with its loops and its pauses, so that no
    // process gives it away. How they wait does.
    private static readonly HashSet<string> RunScriptsThemselves = new(StringComparer.OrdinalIgnoreCase) { "cmd", "powershell", "pwsh" };

    // How often such a shell is looked at, and how far apart. Two looks do for one that is at its prompt. The others
    // are for one whose command has only just ended, and there are few of them, since a window waits to be closed.
    private const int Looks = 6;
    private const int MillisecondsBetweenLooks = 50;

    /// <summary>
    /// Which of the given processes are shells that sit at their prompt, with nothing started from them. A shell
    /// started from the shell counts as part of it, which is also how Git Bash runs: one bash inside another.
    /// </summary>
    /// <remarks>
    /// It is used to decide whether closing a terminal needs a question, so it only ever says "idle" of what it can
    /// see through. A program it does not know as a shell, a shell that leads into another system, and a computer
    /// whose processes it cannot list are all left out: being wrong the other way ends someone's job unasked.
    /// It takes up to a third of a second where PowerShell or cmd is not at its prompt, and less than a tenth where
    /// it is.
    /// </remarks>
    public static HashSet<int> IdleShells(IReadOnlyCollection<int> shells)
    {
        var idle = new HashSet<int>();
        if (shells.Count == 0) return idle;

        List<Entry> processes;
        try
        {
            // The names Linux adds from a program's arguments are listed under the negative of its number.
            processes = (OperatingSystem.IsWindows() ? WindowsProcesses() : OperatingSystem.IsLinux() ? LinuxProcesses() : []).Where(e => e.Id > 0).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return idle;
        }

        ILookup<int, Entry> children = processes.ToLookup(e => e.Parent);
        var undecided = new Dictionary<int, List<int>>();
        foreach (int shell in shells)
        {
            string? name = processes.FirstOrDefault(e => e.Id == shell).Name;
            if (name is null || !Shells.Contains(name)) continue;
            if (OperatingSystem.IsWindows() && name.Equals("bash", StringComparison.OrdinalIgnoreCase) && IsWindowsOwn(shell)) continue;

            // PowerShell runs a job in the background as another PowerShell. That one has a console of its own, which
            // a shell started at the prompt does not have: it uses the one that is there.
            bool hasJobs = name.Equals("powershell", StringComparison.OrdinalIgnoreCase) || name.Equals("pwsh", StringComparison.OrdinalIgnoreCase);

            bool onlyItself = true;
            var innermost = new List<int>();
            var visited = new HashSet<int> { shell };
            var pending = new Queue<int>([shell]);
            while (onlyItself && pending.TryDequeue(out int current))
            {
                int others = pending.Count;
                foreach (Entry child in children[current])
                {
                    if (!visited.Add(child.Id) || (IsConsoleHost(child.Name) && (current == shell || !hasJobs))) continue;
                    if (!child.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        onlyItself = false;
                        break;
                    }

                    pending.Enqueue(child.Id);
                }

                if (pending.Count == others) innermost.Add(current);
            }

            if (!onlyItself) continue;
            if (OperatingSystem.IsWindows() && RunScriptsThemselves.Contains(name)) undecided[shell] = innermost;
            else idle.Add(shell);
        }

        if (OperatingSystem.IsWindows()) AddThoseAtTheirPrompt(undecided, idle);
        return idle;
    }

    /// <summary>
    /// Adds those of the given shells that are at their prompt. There a shell is inside a read of its console and
    /// stays in it until a key is pressed. While it runs a script it is not, even if the script only sleeps. What
    /// looks the same as a prompt is a script that has asked for input itself, or that is held up for a while in the
    /// middle of a read or a write.
    /// </summary>
    /// <param name="shells">For each shell the processes to look at: itself, or the innermost of those started from it.</param>
    [SupportedOSPlatform("windows")]
    private static void AddThoseAtTheirPrompt(Dictionary<int, List<int>> shells, HashSet<int> idle)
    {
        Dictionary<int, ulong> before = [];
        for (int look = 0; look < Looks && shells.Count > 0; look++)
        {
            // Writing to the console looks the same as reading from it, if only for a moment. So one look says
            // nothing: the same thread has to be found waiting again, without having run in between.
            if (look > 0) Thread.Sleep(MillisecondsBetweenLooks);

            HashSet<int> wanted = [.. shells.Values.SelectMany(ids => ids)];
            var still = new HashSet<int>();
            Dictionary<int, ulong> now = [];
            foreach (Process process in Processes())
            {
                using (process)
                {
                    if (!wanted.Contains(process.Id)) continue;

                    // cmd does all of its work in its first thread. Another one is not its own.
                    bool isCmd = process.ProcessName.Equals("cmd", StringComparison.OrdinalIgnoreCase);
                    foreach (ProcessThread thread in process.Threads.Cast<ProcessThread>().Take(isCmd ? 1 : int.MaxValue))
                    {
                        if (RunningTimeIfReading(thread, isCmd) is not ulong time) continue;
                        now[thread.Id] = time;
                        if (before.TryGetValue(thread.Id, out ulong last) && last == time) still.Add(process.Id);
                    }
                }
            }

            before = now;
            foreach ((int shell, List<int> innermost) in shells.ToList())
            {
                if (!innermost.TrueForAll(still.Contains)) continue;
                idle.Add(shell);
                shells.Remove(shell);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static Process[] Processes()
    {
        try
        {
            return Process.GetProcesses();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    // How long a thread has run so far, counted in cycles of the processor, if it waits the way a shell does for its
    // next line. Null if not.
    [SupportedOSPlatform("windows")]
    private static ulong? RunningTimeIfReading(ProcessThread thread, bool ofCmd)
    {
        if (thread.ThreadState != System.Diagnostics.ThreadState.Wait) return null;

        // This is what Windows calls the wait of a read or a write that has not come to its end. The other is a wait
        // that a program asked for, as a script does that sleeps. In cmd there is no such command, but there may be
        // Clink, which waits until there is something to read before it reads it.
        bool reads = thread.WaitReason == ThreadWaitReason.Executive;
        if (!reads && !(ofCmd && thread.WaitReason == ThreadWaitReason.UserRequest)) return null;

        const uint QueryInformation = 0x40;
        nint handle = OpenThread(QueryInformation, false, (uint)thread.Id);
        if (handle == 0) return null;
        try
        {
            // cmd waits in that other way while it copies a file, too. Then a read or a write of it is under way.
            if (!reads && (!GetThreadIOPendingFlag(handle, out bool underWay) || underWay)) return null;
            return QueryThreadCycleTime(handle, out ulong cycles) ? cycles : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    // What Windows starts beside a program to give it a console. It is listed under the program and is no job of it.
    private static bool IsConsoleHost(string name) =>
        OperatingSystem.IsWindows() && (name.Equals("conhost", StringComparison.OrdinalIgnoreCase) || name.Equals("OpenConsole", StringComparison.OrdinalIgnoreCase));

    // Windows has a bash.exe of its own, which is a door into WSL and no shell. Where the file cannot be found
    // out, it is taken for that one.
    [SupportedOSPlatform("windows")]
    private static bool IsWindowsOwn(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return process.MainModule?.FileName is not string file || file.StartsWith(Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return true;
        }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe List<Entry> WindowsProcesses()
    {
        const uint SnapProcess = 0x2;
        var entries = new List<Entry>();

        nint snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == -1) return entries;

        try
        {
            var entry = new ProcessEntry { Size = (uint)sizeof(ProcessEntry) };
            for (bool more = Process32FirstW(snapshot, &entry); more; more = Process32NextW(snapshot, &entry))
            {
                string file = new(entry.File);
                entries.Add(new Entry((int)entry.ProcessId, (int)entry.ParentProcessId, Path.GetFileNameWithoutExtension(file)));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return entries;
    }

    // A script run by node or python shows up under the interpreter's name, so the script's own name is added:
    // "node /usr/lib/node_modules/@scope/tool/cli.js" also answers to "tool".
    [SupportedOSPlatform("linux")]
    private static List<Entry> LinuxProcesses()
    {
        var entries = new List<Entry>();
        foreach (string folder in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(folder), out int id)) continue;

            try
            {
                // "pid (name) state ppid ...": the name may itself contain spaces and brackets.
                string stat = File.ReadAllText(Path.Combine(folder, "stat"));
                int open = stat.IndexOf('(');
                int close = stat.LastIndexOf(')');
                if (open < 0 || close < open) continue;

                string[] rest = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (rest.Length < 2 || !int.TryParse(rest[1], out int parent)) continue;

                entries.Add(new Entry(id, parent, stat[(open + 1)..close]));

                string[] arguments = File.ReadAllText(Path.Combine(folder, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                foreach (string argument in arguments.Take(3))
                {
                    foreach (string part in argument.Split('/', StringSplitOptions.RemoveEmptyEntries).TakeLast(3))
                        entries.Add(new Entry(-id, id, Path.GetFileNameWithoutExtension(part)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It ended while being read, or belongs to someone else.
            }
        }

        return entries;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        public fixed char File[260];
    }

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool Process32FirstW(nint snapshot, ProcessEntry* entry);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool Process32NextW(nint snapshot, ProcessEntry* entry);

    [LibraryImport("kernel32")]
    private static partial nint OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint threadId);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryThreadCycleTime(nint thread, out ulong cycles);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetThreadIOPendingFlag(nint thread, [MarshalAs(UnmanagedType.Bool)] out bool underWay);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}

/// <summary>The command-line AI tools Elio can name when it sees one running in a terminal.</summary>
public static class CodingAgents
{
    // What each tool's process is called, and what to show for it.
    private static readonly (string Process, string Label)[] Known =
    [
        ("claude", "Claude"),
        ("codex", "Codex"),
        ("agy", "Antigravity"),
        ("gemini", "Gemini"),
        ("copilot", "Copilot"),
        ("aider", "Aider"),
        ("cursor-agent", "Cursor"),
    ];

    /// <summary>The tool among these process names, if one of them is one.</summary>
    public static string? Among(IEnumerable<string> processNames)
    {
        foreach (string name in processNames)
        {
            foreach (var (process, label) in Known)
                if (name.Equals(process, StringComparison.OrdinalIgnoreCase)) return label;
        }

        return null;
    }
}
