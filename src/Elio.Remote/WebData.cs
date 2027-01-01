namespace Elio.Remote;

/// <summary>
/// What the program keeps that the window in a browser shows and may change. The browser works on a copy that it
/// loads at its start, and hands back what changed. Two kinds of it:
/// <list type="bullet">
/// <item>The servers and what goes with them (<see cref="Shared"/>) are one for the program and its browsers, and
/// are combined as two devices' copies are when they sync.</item>
/// <item>How the window in the browser looks and where it was left (<see cref="Own"/>) are the browser's: a phone
/// and a desk share neither a screen nor its keys. They are kept by the program in a folder of their own.</item>
/// </list>
/// </summary>
public static class WebFiles
{
    /// <summary>Read by the browser at its start; changed only by combining.</summary>
    public static IReadOnlyList<string> Shared { get; } = ["hosts.json", "known-hosts.json", "workspaces.json"];

    /// <summary>Saved as the browser writes them.</summary>
    public static IReadOnlyList<string> Own { get; } = ["settings.json", "session.json", "history.txt", "frequent-folders.json", "server-systems.json"];

    /// <summary>Folders whose files are the browser's own in the same way.</summary>
    public static IReadOnlyList<string> OwnFolders { get; } = ["themes", "highlight-schemes"];

    /// <summary>The most one file may hold. The longest of these, the server list, stays far below it.</summary>
    public const int Largest = 4 * 1024 * 1024;

    /// <summary>Whether a browser may have a file saved under this name.</summary>
    public static bool IsOwn(string name)
    {
        if (Own.Contains(name)) return true;

        int slash = name.IndexOf('/');
        if (slash < 0 || !OwnFolders.Contains(name[..slash])) return false;

        string file = name[(slash + 1)..];
        return file.Length is > 0 and <= 120 && !file.StartsWith('.') && !file.Contains("..")
            && file.All(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '(' or ')');
    }
}

/// <summary>What a browser is given to start with.</summary>
public sealed class DataDto
{
    public Dictionary<string, byte[]> Files { get; set; } = [];

    /// <summary>A sync document that holds the saved secrets, each under a name in place of its value.</summary>
    public byte[] Secrets { get; set; } = [];

    /// <summary>Each shell has a name and a command. MSYS2 shells also carry the MSYSTEM value.</summary>
    public List<string[]> Shells { get; set; } = [];
}

/// <summary>The program's side of the data, which only the program knows how to read and change.</summary>
public interface IWebData
{
    Task<DataDto> LoadAsync(CancellationToken cancellation);

    /// <summary>
    /// Combines the browser's servers with the program's, keeps the result, and returns it as a sync document, with
    /// names in the place of the secrets.
    /// </summary>
    Task<byte[]> MergeAsync(byte[] fromBrowser, CancellationToken cancellation);

    Task SaveFileAsync(string name, byte[] content, CancellationToken cancellation);

    Task SetSecretAsync(Guid id, string value, CancellationToken cancellation);

    Task RemoveSecretAsync(Guid id, CancellationToken cancellation);

    /// <summary>Calls <paramref name="changed"/> when the servers or secrets change, until what it returns is disposed.</summary>
    IDisposable Watch(Action changed);
}
