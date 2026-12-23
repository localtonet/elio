namespace Elio.Connections;

/// <summary>Commands that put files on a Mac's clipboard, run over SSH: what is pasted there is then the files.</summary>
public static class MacPasteboard
{
    // It holds no single quote, so it can be wrapped in them for any login shell.
    private const string Script =
        "function run(argv){ObjC.import(\"AppKit\"); var list=$.NSMutableArray.array; " +
        "argv.forEach(function(a){list.addObject($.NSURL.fileURLWithPath($(a)))}); " +
        "var board=$.NSPasteboard.generalPasteboard; board.clearContents; board.writeObjects(list); " +
        // The names are handed over only when asked for, and this program ends at once: without asking here, all
        // but the first file would be gone from the clipboard by the time it is pasted.
        "var items=board.pasteboardItems; for (var i=0;i<items.count;i++) items.objectAtIndex(i).dataForType(\"public.file-url\");}";

    /// <summary>Makes the clipboard hold these files of the Mac, by their full paths.</summary>
    public static string PutFiles(IEnumerable<string> paths) =>
        // Without a locale the names would be read as something other than UTF-8.
        $"env LC_ALL=en_US.UTF-8 /usr/bin/osascript -l JavaScript -e {Quote(Script)} {string.Join(' ', paths.Select(Quote))}";

    public static string MakeFolder(string path) => $"mkdir -p {Quote(path)}";

    private static string Quote(string word) => "'" + word.Replace("'", "'\\''") + "'";
}
