using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Elio.Core;

/// <summary>
/// Tells whether a path leads into the folder where Elio keeps its settings, its servers, its vault, the keys it trusts
/// servers by and its plugins, for a caller that moves files for somebody who is not the user.
/// </summary>
public static class OwnFiles
{
    // As many links in a row as Linux itself follows before it calls them a loop.
    private const int MostLinks = 40;

    // Folders that are to be seen in two places without a link between them: a Mac shows the disk the user's folders are on
    // at the root and once more by itself, and Android has two names for where the apps keep their files.
    private static readonly (string Another, string Known)[] SeenTwice =
        OperatingSystem.IsMacOS() ? [("/System/Volumes/Data", "")]
        : OperatingSystem.IsAndroid() ? [("/data/data", "/data/user/0")]
        : [];

    /// <summary>
    /// Whether a complete path is a folder where Elio keeps its own files, or something in it. That is the one it uses now, and
    /// also the usual one and the one beside the program, which it would use at another start: a folder called "data" there
    /// need only be made for Elio to take its settings from it. What is downloaded, the output that is saved and what an AI
    /// tool works on do not count: with the data folder beside the program their folders are in it, but they are the user's.
    /// </summary>
    public static bool Contains(string path)
    {
        // Both ends are followed to where they really are, so that another way of writing the same folder is not a way
        // around: a link to it, ".." on the way, or the short name Windows gives a long one.
        string real = RealPath(path);

        // A Mac's names for a file by its number, and for one with or without following links, are all hidden at the root.
        // Nobody keeps anything of their own there, and what such a name stands for cannot be told from it.
        if (OperatingSystem.IsMacOS() && real.StartsWith("/.", StringComparison.Ordinal)) return true;

        string[] users = [RealPath(ElioPaths.DownloadDirectory), RealPath(ElioPaths.LogDirectory), RealPath(ElioPaths.AiToolDirectory)];
        foreach (string folder in (string[])[ElioPaths.DataDirectory, ElioPaths.UsualDirectory, ElioPaths.PortableDirectory])
        {
            string own = RealPath(folder);
            string there = real.StartsWith(@"\\", StringComparison.Ordinal) ? ByNumber(real, own) : real;
            if (IsWithin(there, own) && !users.Any(theirs => IsWithin(theirs, own) && IsWithin(there, theirs))) return true;
        }

        return false;
    }

    private static bool IsWithin(string path, string folder)
    {
        // Linux tells "elio" from "Elio". Windows and macOS usually do not, and where they do this only refuses too much.
        StringComparison same = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        folder = Path.TrimEndingDirectorySeparator(folder);
        return path.StartsWith(folder, same) && (path.Length == folder.Length || path[folder.Length] == Path.DirectorySeparatorChar);
    }

    /// <summary>
    /// The path with every link on the way followed. The end of it need not be there yet, as for a file about to be saved:
    /// what is there is followed, and the rest is added as it was given.
    /// </summary>
    internal static string RealPath(string path)
    {
        string full = Path.GetFullPath(path);
        return OperatingSystem.IsWindows() ? RealPathOnWindows(full) : RealPathOnUnix(full);
    }

    // Windows says itself where an open file or folder is, with the long names and without the links it went through.
    private static string RealPathOnWindows(string full) =>
        FromWhatIsThere(full, there =>
        {
            using SafeFileHandle handle = Open(there);
            return handle.IsInvalid ? null : FinalPath(handle);
        });

    // Asks about the longest beginning of a path that has an answer, and adds the rest to that as it was given.
    private static string FromWhatIsThere(string path, Func<string, string?> ask)
    {
        string? there = path;
        string below = string.Empty;
        while (there is not null)
        {
            if (ask(there) is string answer) return below.Length == 0 ? answer : Path.Combine(answer, below);

            below = below.Length == 0 ? Path.GetFileName(there) : Path.Combine(Path.GetFileName(there), below);
            there = Path.GetDirectoryName(there);
        }

        return path;
    }

    // A letter can stand for a folder that a computer shares, this one included, and the path then ends on the name of that
    // computer, whatever is really there. The disk's own number for the folder is the same from both sides.
    private static string ByNumber(string real, string own) =>
        Number(own) is { } number ? FromWhatIsThere(real, there => Number(there) == number ? own : null) : real;

    private static (uint Disk, uint High, uint Low)? Number(string path)
    {
        using SafeFileHandle handle = Open(path);
        return !handle.IsInvalid && GetFileInformationByHandle(handle, out FileInformation about) ? (about.Disk, about.NumberHigh, about.NumberLow) : null;
    }

    private static SafeFileHandle Open(string path) =>
        CreateFileW(path, NoAccess, ShareEverything, IntPtr.Zero, OpenExisting, OpenFoldersToo, IntPtr.Zero);

    private static string? FinalPath(SafeFileHandle handle)
    {
        const string Prefix = @"\\?\";
        const string NetworkPrefix = @"\\?\UNC\";

        var buffer = new char[1024];
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length > buffer.Length)
        {
            buffer = new char[length];
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        }

        if (length == 0 || length > buffer.Length) return null;

        string path = new(buffer, 0, (int)length);
        if (path.StartsWith(NetworkPrefix, StringComparison.OrdinalIgnoreCase)) return @"\\" + path[NetworkPrefix.Length..];
        return path.StartsWith(Prefix, StringComparison.Ordinal) ? path[Prefix.Length..] : path;
    }

    private static string RealPathOnUnix(string full)
    {
        var rest = new Stack<string>(full.Split('/').Reverse());
        string real = "/";
        int followed = 0;
        while (rest.TryPop(out string? part))
        {
            if (part is "" or ".") continue;
            if (part == "..")
            {
                real = Path.GetDirectoryName(real) ?? "/";
                continue;
            }

            string next = Path.Combine(real, part);
            if (followed < MostLinks && new FileInfo(next).LinkTarget is string target)
            {
                followed++;
                if (target.StartsWith('/')) real = "/";
                foreach (string piece in target.Split('/').Reverse()) rest.Push(piece);
            }
            else
            {
                real = next;
            }
        }

        real = AsWritten(real);
        foreach ((string another, string known) in SeenTwice)
        {
            if (IsWithin(real, another)) return real.Length > another.Length ? known + real[another.Length..] : known + "/";
        }

        return real;
    }

    // A Mac takes other letters for the ones a name was given, more of them than capital for small. The system knows how the
    // names of what is there are really written.
    private static string AsWritten(string real)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return real;

        try
        {
            var buffer = new byte[LongestPath];
            return FromWhatIsThere(real, there => realpath(Encoding.UTF8.GetBytes(there + "\0"), buffer) == IntPtr.Zero ? null : Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return real;
        }
    }

    private const uint NoAccess = 0;
    private const uint ShareEverything = 7;
    private const uint OpenExisting = 3;
    private const uint OpenFoldersToo = 0x02000000;

    // The project does not allow unsafe code, which the LibraryImport generator needs, so these are classic imports.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint size, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation about);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created;
        public System.Runtime.InteropServices.ComTypes.FILETIME Accessed;
        public System.Runtime.InteropServices.ComTypes.FILETIME Written;
        public uint Disk;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint NumberHigh;
        public uint NumberLow;
    }

    // The most bytes the C library writes for a path, the ending zero included: 4096 on Linux and 1024 on a Mac.
    private const int LongestPath = 4096;

    [DllImport("libc", ExactSpelling = true)]
    private static extern IntPtr realpath(byte[] path, [Out] byte[] resolved);
}
