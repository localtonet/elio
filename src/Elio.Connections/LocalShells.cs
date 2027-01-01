using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Elio.Core;
using Microsoft.Win32;

namespace Elio.Connections;

/// <summary>The shells installed on this computer.</summary>
public static class LocalShells
{
    private const string AndroidShell = "/system/bin/sh";

    /// <summary>In a browser, the shells the computer serving the page lets it open.</summary>
    public static IReadOnlyList<HostEntry> Elsewhere { get; set; } = [];

    /// <summary>
    /// Finds the shells that can be opened here, the usual one first. They are not saved with the servers,
    /// because another computer has other shells, so each gets an id that stays the same between runs.
    /// </summary>
    public static List<HostEntry> Detect()
    {
        var found = new List<HostEntry>();

        // A page in a browser starts nothing itself.
        if (OperatingSystem.IsBrowser()) found.AddRange(Elsewhere);
        else if (OperatingSystem.IsWindows()) AddWindowsShells(found);
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) AddUnixShells((name, command) => found.Add(Shell(name, command)));

        // A phone has one shell, and it is not listed anywhere. What it is started with came with Android 9.
        else if (OperatingSystem.IsAndroidVersionAtLeast(28) && File.Exists(AndroidShell)) found.Add(Shell("sh", AndroidShell));
        return [.. found.DistinctBy(shell => shell.Id)];
    }

    private static HostEntry Shell(string name, string commandLine, string? msystem = null)
    {
        // The environments share one Bash. Keep the old id for MSYS so saved tabs still open.
        string key = "elio-local-shell:" + commandLine.ToLowerInvariant();
        if (msystem is not (null or "MSYS")) key += "\nMSYSTEM=" + msystem;
        var shell = new HostEntry { Id = StableId.From(key), Kind = HostKind.Local, Name = name, Address = commandLine, AutoReconnect = false };
        if (msystem is not null) shell.Environment["MSYSTEM"] = msystem;
        return shell;
    }

    /// <summary>Only the MSYS2 selector travels with the name and command, never the rest of the environment.</summary>
    public static string[] ForBrowser(HostEntry shell) => shell.Environment.TryGetValue("MSYSTEM", out string? system)
        ? [shell.Name, shell.Address, system] : [shell.Name, shell.Address];

    public static HostEntry? FromServer(string[] fields) => fields switch
    {
        [string name, string command] => Shell(name, command),
        [string name, string command, string system] when Msys2Systems.Contains(system) => Shell(name, command, system),
        _ => null,
    };

    private static string Quote(string path) => path.Contains(' ') ? $"\"{path}\"" : path;

    [SupportedOSPlatform("windows")]
    private static void AddWindowsShells(List<HostEntry> found)
    {
        void Add(string name, string command) => found.Add(Shell(name, command));

        string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string programs = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        if (FirstExisting(OnPath("pwsh.exe"), Path.Combine(programs, "PowerShell", "7", "pwsh.exe")) is string pwsh)
            Add("PowerShell", $"{Quote(pwsh)} -NoLogo");

        string windowsPowerShell = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (File.Exists(windowsPowerShell)) Add("Windows PowerShell", $"{Quote(windowsPowerShell)} -NoLogo");

        string cmd = Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } comSpec && File.Exists(comSpec) ? comSpec : Path.Combine(system, "cmd.exe");
        if (File.Exists(cmd)) Add(L.T("Command Prompt"), Quote(cmd));

        string wsl = Path.Combine(system, "wsl.exe");
        if (File.Exists(wsl))
        {
            foreach (string distribution in WslDistributions()) Add($"WSL · {distribution}", $"{Quote(wsl)} -d {Quote(distribution)} --cd ~");
        }

        string? gitRoot = RegistryText(Registry.LocalMachine, @"SOFTWARE\GitForWindows", "InstallPath") ?? RegistryText(Registry.CurrentUser, @"SOFTWARE\GitForWindows", "InstallPath");
        if (FirstExisting(Join(gitRoot, "bin", "bash.exe"), Path.Combine(programs, "Git", "bin", "bash.exe")) is string gitBash)
            Add("Git Bash", $"{Quote(gitBash)} --login -i");

        string? cygwinRoot = RegistryText(Registry.LocalMachine, @"SOFTWARE\Cygwin\setup", "rootdir") ?? RegistryText(Registry.CurrentUser, @"SOFTWARE\Cygwin\setup", "rootdir");
        if (FirstExisting(Join(cygwinRoot, "bin", "bash.exe"), @"C:\cygwin64\bin\bash.exe", @"C:\cygwin\bin\bash.exe") is string cygwin)
            Add("Cygwin", $"{Quote(cygwin)} --login -i");

        if (Msys2Root() is string msys)
            found.AddRange(Msys2Shells(msys, RuntimeInformation.OSArchitecture));

        if (Environment.GetEnvironmentVariable("CMDER_ROOT") is { Length: > 0 } cmder && File.Exists(Path.Combine(cmder, "vendor", "init.bat")))
            Add("Cmder", $"{Quote(cmd)} /k \"{Path.Combine(cmder, "vendor", "init.bat")}\"");
    }

    private static string? Join(string? root, params string[] parts) => root is null ? null : Path.Combine([root, .. parts]);

    private static string? FirstExisting(params string?[] paths) => paths.FirstOrDefault(p => p is not null && File.Exists(p));

    private static string? OnPath(string file)
    {
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(folder, file);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // A PATH entry that isn't a usable path.
            }
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? RegistryText(RegistryKey root, string path, string name)
    {
        try
        {
            using RegistryKey? key = root.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static readonly string[] Msys2Systems = ["UCRT64", "MSYS", "CLANG64", "CLANGARM64", "MINGW64", "MINGW32", "CLANG32"];

    private static string BashIn(string root) => Path.Combine(root, "usr", "bin", "bash.exe");

    internal static IEnumerable<HostEntry> Msys2Shells(string root, Architecture architecture)
    {
        string command = $"{Quote(BashIn(root))} --login -i";
        string definitions = Path.Combine(root, "etc", "msystem.d");
        bool hasDefinitions = Directory.Exists(definitions);
        foreach (string system in Msys2Systems)
        {
            if (system == "CLANGARM64" && architecture != Architecture.Arm64) continue;
            if (system.EndsWith("64", StringComparison.Ordinal) && architecture == Architecture.X86) continue;

            // A fresh installation has the shell definitions even before it has any compiler packages.
            // Older installations only have the launchers beside msys2.exe.
            if (system != "MSYS" && !File.Exists(hasDefinitions
                ? Path.Combine(definitions, system)
                : Path.Combine(root, system.ToLowerInvariant() + ".exe"))) continue;

            yield return Shell($"MSYS2 · {system}", command, system);
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? Msys2Root() =>
        RegisteredMsys2(RegistryHive.CurrentUser, RegistryView.Default)
        ?? RegisteredMsys2(RegistryHive.LocalMachine, RegistryView.Registry64)
        ?? RegisteredMsys2(RegistryHive.LocalMachine, RegistryView.Registry32)
        ?? new[] { @"C:\msys64", @"C:\msys32" }.FirstOrDefault(root => File.Exists(BashIn(root)));

    [SupportedOSPlatform("windows")]
    private static string? RegisteredMsys2(RegistryHive hive, RegistryView view)
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(hive, view);
            using RegistryKey? uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            return uninstall is null ? null : FindMsys2Root(uninstall);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static string? FindMsys2Root(RegistryKey uninstall)
    {
        // The installer gives each installation a GUID. A stale entry can outlive the folder it names.
        foreach (string id in uninstall.GetSubKeyNames())
        {
            if (!string.Equals(RegistryText(uninstall, id, "DisplayName"), "MSYS2", StringComparison.OrdinalIgnoreCase)) continue;
            string? folder = RegistryText(uninstall, id, "InstallLocation");
            if (folder is null || !Path.IsPathFullyQualified(folder) || folder[1] != ':') continue;

            if (File.Exists(BashIn(folder))) return folder;
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static List<string> WslDistributions()
    {
        var names = new List<string>();
        try
        {
            using RegistryKey? lxss = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            if (lxss is null) return names;

            foreach (string id in lxss.GetSubKeyNames())
            {
                using RegistryKey? distribution = lxss.OpenSubKey(id);

                // Docker Desktop keeps its own distributions there, and they have no shell worth opening.
                if (distribution?.GetValue("DistributionName") is string { Length: > 0 } name && !name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase))
                    names.Add(name);
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // Without the list, WSL is simply not offered.
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }

    private static void AddUnixShells(Action<string, string> add)
    {
        var paths = new List<string>();
        if (Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } preferred) paths.Add(preferred);

        try
        {
            paths.AddRange(File.ReadLines("/etc/shells").Select(l => l.Trim()).Where(l => l.StartsWith('/')));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The user's own shell is enough.
        }

        if (paths.Count == 0) paths.Add("/bin/sh");

        // The same shell is often listed under both /bin and /usr/bin.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            string name = Path.GetFileName(path);
            // The list also names things that can be a login shell without being a shell to work in.
            if (name is "nologin" or "false" or "sync" or "tmux" or "screen" or "rbash" or "git-shell" || !File.Exists(path) || !seen.Add(name)) continue;
            add(name, $"{Quote(path)} -l");
        }
    }
}
