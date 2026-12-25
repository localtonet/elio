using System.Globalization;
using System.Text;

namespace Elio.Core;

/// <summary>One setting as it travels between the user's devices.</summary>
public sealed class SyncedSetting
{
    /// <summary>What it is set to, as text. Null where the setting itself can be empty, as the font is while it is the one that comes with Elio.</summary>
    public string? Value { get; set; }

    /// <summary>When it was last changed, on whichever device changed it.</summary>
    public DateTime ChangedUtc { get; set; }
}

/// <summary>
/// The settings that can follow the user to their other devices: how Elio looks, and a few habits of its terminal.
///
/// The list is closed, and it is short on purpose. Whatever is on it can be written on this device by any other
/// device that syncs, so a setting belongs here only when the worst a stolen or broken device could do with it is a
/// look or a habit the user did not choose. What decides who may run commands or move files, what a terminal types
/// by itself, which servers Elio talks to, what is locked and which programs start on this computer is not on it
/// and must never be: <see cref="AppSettings.Triggers"/> can type into a terminal, and
/// <see cref="AppSettings.EditorCommand"/> names a program to run. Sizes and amounts stay behind as well, because a
/// phone and a desk share neither a screen nor a memory, and so do keys, which are not the same from one keyboard
/// to the next.
/// </summary>
public static class SyncedSettings
{
    // Long enough for any name of a theme or a font, short enough that a value cannot grow the settings file.
    private const int LongestName = 200;

    // Far more than anyone writes by hand, and still small beside the servers the same sync carries.
    private const int MostHighlights = 500;
    private const int LongestHighlights = 50_000;

    private sealed record Entry(string Name, Func<AppSettings, string?> Read, Func<AppSettings, string?, bool> Write);

    private static readonly Entry[] Entries =
    [
        Name(nameof(AppSettings.Theme), s => s.Theme, (s, v) => s.Theme = v),
        Flag(nameof(AppSettings.FollowSystemTheme), s => s.FollowSystemTheme, (s, v) => s.FollowSystemTheme = v),
        Name(nameof(AppSettings.LightTheme), s => s.LightTheme, (s, v) => s.LightTheme = v),
        Flag(nameof(AppSettings.LightInterface), s => s.LightInterface, (s, v) => s.LightInterface = v),
        new(nameof(AppSettings.Language), s => s.Language, WriteLanguage),
        new(nameof(AppSettings.FontFamily), s => s.FontFamily is { Length: > 0 } font ? font : null, WriteFont),
        Flag(nameof(AppSettings.Ligatures), s => s.Ligatures, (s, v) => s.Ligatures = v),
        new(nameof(AppSettings.CursorShape), ReadCursor, WriteCursor),
        Flag(nameof(AppSettings.CursorBlink), s => s.CursorBlink, (s, v) => s.CursorBlink = v),
        Flag(nameof(AppSettings.LineTimes), s => s.LineTimes, (s, v) => s.LineTimes = v),
        Flag(nameof(AppSettings.LineNumbers), s => s.LineNumbers, (s, v) => s.LineNumbers = v),
        Flag(nameof(AppSettings.CopyOnSelect), s => s.CopyOnSelect, (s, v) => s.CopyOnSelect = v),
        Flag(nameof(AppSettings.RightClickPaste), s => s.RightClickPaste, (s, v) => s.RightClickPaste = v),
        Flag(nameof(AppSettings.GroupTabsByRepository), s => s.GroupTabsByRepository, (s, v) => s.GroupTabsByRepository = v),
        Flag(nameof(AppSettings.SuggestCommands), s => s.SuggestCommands, (s, v) => s.SuggestCommands = v),
        Flag(nameof(AppSettings.HighlightCommands), s => s.HighlightCommands, (s, v) => s.HighlightCommands = v),
        Flag(nameof(AppSettings.HighlightUnknownCommands), s => s.HighlightUnknownCommands, (s, v) => s.HighlightUnknownCommands = v),
        Flag(nameof(AppSettings.EditorWrap), s => s.EditorWrap, (s, v) => s.EditorWrap = v),
        Flag(nameof(AppSettings.HideHiddenFiles), s => s.HideHiddenFiles, (s, v) => s.HideHiddenFiles = v),
        new(nameof(AppSettings.Highlights), ReadHighlights, WriteHighlights),
    ];

    /// <summary>The names of the settings that follow the user, as they are written in a synced copy.</summary>
    public static IReadOnlyList<string> Names { get; } = [.. Entries.Select(e => e.Name)];

    /// <summary>What each of them is set to here, as text.</summary>
    public static Dictionary<string, string?> Read(AppSettings settings)
    {
        var values = new Dictionary<string, string?>(Entries.Length);
        foreach (Entry entry in Entries) values[entry.Name] = entry.Read(settings);
        return values;
    }

    /// <summary>
    /// Sets one of them from text that came from another device. A name that is not on the list changes nothing, and
    /// neither does a value this device cannot use: one from a newer Elio, or one that is not what it should be.
    /// </summary>
    /// <returns>Whether the setting now holds the value.</returns>
    public static bool Write(AppSettings settings, string name, string? value)
    {
        foreach (Entry entry in Entries)
            if (entry.Name == name) return entry.Write(settings, value);
        return false;
    }

    private static Entry Flag(string name, Func<AppSettings, bool> read, Action<AppSettings, bool> write) => new(
        name,
        s => read(s) ? "true" : "false",
        (s, text) =>
        {
            if (text is not ("true" or "false")) return false;
            write(s, text == "true");
            return true;
        });

    private static Entry Name(string name, Func<AppSettings, string?> read, Action<AppSettings, string> write) => new(
        name,
        read,
        (s, text) =>
        {
            if (!IsName(text)) return false;
            write(s, text!);
            return true;
        });

    /// <summary>A name as a theme or a font has one: something to show, on one line, and not without end.</summary>
    private static bool IsName(string? text) =>
        text is { Length: > 0 and <= LongestName } && !text.Any(char.IsControl) && text.Trim().Length == text.Length;

    private static bool WriteLanguage(AppSettings settings, string? code)
    {
        // A language a newer Elio has and this one does not would leave this device with English under a name it
        // cannot show in its own settings, so it keeps the language it has.
        if (code is not null && !L.Languages.Any(language => language.Code == code)) return false;
        settings.Language = code;
        return true;
    }

    // The shape goes by its name, which stays the same whatever number a later version files it under. A number
    // that is no shape, as a settings file from elsewhere may hold, is the block it is drawn as.
    private static string ReadCursor(AppSettings settings) =>
        Enum.IsDefined(settings.CursorShape) ? settings.CursorShape.ToString() : nameof(TerminalCursor.Block);

    private static bool WriteCursor(AppSettings settings, string? shape)
    {
        // A shape a newer Elio has and this one does not is left alone: this device keeps the cursor it can draw.
        TerminalCursor? known = shape switch
        {
            nameof(TerminalCursor.Block) => TerminalCursor.Block,
            nameof(TerminalCursor.Bar) => TerminalCursor.Bar,
            nameof(TerminalCursor.Underline) => TerminalCursor.Underline,
            _ => null,
        };

        if (known is not TerminalCursor cursor) return false;
        settings.CursorShape = cursor;
        return true;
    }

    private static bool WriteFont(AppSettings settings, string? family)
    {
        // No name is the font that comes with Elio. A font this device does not have is kept by name all the same:
        // the terminal falls back to Elio's own until it is installed here.
        if (family is not null && !IsName(family)) return false;
        settings.FontFamily = family;
        return true;
    }

    // One rule a line: the color as eight hexadecimal digits, a space, and the pattern. A pattern is one line where
    // it is typed in, so a rule that holds a line break was not made by Elio and is left out rather than sent as two.
    private static string ReadHighlights(AppSettings settings)
    {
        var text = new StringBuilder();
        foreach (HighlightRule rule in settings.Highlights ?? [])
        {
            if (rule?.Pattern is not { Length: > 0 } pattern || pattern.Any(char.IsControl)) continue;
            if (text.Length > 0) text.Append('\n');
            text.Append(rule.Color.ToString("x8", CultureInfo.InvariantCulture)).Append(' ').Append(pattern);
        }

        return text.ToString();
    }

    // All of it or none: half a list of rules is a list the user never wrote.
    private static bool WriteHighlights(AppSettings settings, string? text)
    {
        if (text is null || text.Length > LongestHighlights) return false;

        var rules = new List<HighlightRule>();
        foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rules.Count == MostHighlights) return false;
            if (line.Length < 10 || line[8] != ' ' || line.Any(char.IsControl)) return false;
            if (!uint.TryParse(line.AsSpan(0, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint color)) return false;
            rules.Add(new HighlightRule { Color = color, Pattern = line[9..] });
        }

        settings.Highlights = rules;
        return true;
    }
}

/// <summary>
/// This device's side of the settings that follow the user. It notes when each one was changed here, says what this
/// device holds when a sync asks, and takes over what another device changed later.
///
/// A device that begins to share its settings takes the ones that are shared already and gives up its own, so that
/// turning this on for a second computer does not undo what was set up on the first. Only where nobody shares any
/// yet do the settings of this device become the shared ones. After that the newest change of each setting wins,
/// wherever it was made.
/// </summary>
public sealed class SettingsFollower
{
    private readonly AppSettings _settings;

    // The settings are saved from more than one thread: the window's, and that of a check that ran in the background.
    private readonly Lock _gate = new();

    // What the settings held when they were last looked at, to tell which of them a save changed.
    private Dictionary<string, string?> _seen;

    public SettingsFollower(AppSettings settings)
    {
        _settings = settings;
        _seen = SyncedSettings.Read(settings);
    }

    /// <summary>
    /// Called each time the settings are saved. Notes which of the settings that follow the user were changed since
    /// the last time, and when.
    /// </summary>
    /// <returns>Whether any was, so that the change can be sent on its way.</returns>
    public bool NoteChanges(DateTime nowUtc)
    {
        using Lock.Scope held = _gate.EnterScope();
        Dictionary<string, string?> current = SyncedSettings.Read(_settings);
        bool any = false;

        // Before this device has joined there is nothing to note: what is shared wins over all of it at joining.
        if (_settings is { SyncSettings: true, SyncedSettingTimes: { } times })
        {
            foreach (var (name, value) in current)
            {
                if (_seen.TryGetValue(name, out string? before) && before == value) continue;

                // A change made here has to win over what this device has seen, even where that carries a time
                // still to come because another device's clock runs ahead.
                DateTime known = times.GetValueOrDefault(name);
                times[name] = nowUtc > known || known == DateTime.MaxValue ? nowUtc : known.AddTicks(1);
                any = true;
            }
        }

        _seen = current;
        return any;
    }

    /// <summary>What this device has to say about its settings, or null while it does not share them or has not joined yet.</summary>
    public Dictionary<string, SyncedSetting>? Capture()
    {
        using Lock.Scope held = _gate.EnterScope();
        if (_settings is not { SyncSettings: true, SyncedSettingTimes: { } times }) return null;

        var captured = new Dictionary<string, SyncedSetting>();
        foreach (var (name, value) in SyncedSettings.Read(_settings))
            captured[name] = new SyncedSetting { Value = value, ChangedUtc = times.GetValueOrDefault(name) };
        return captured;
    }

    /// <summary>Takes over what a sync came to: the settings as the newest change on any device left them.</summary>
    /// <param name="merged">The settings of the merged copy, or null when no device shares any.</param>
    /// <returns>
    /// Whether anything here changed and has to be saved, and whether this device holds something the merged copy
    /// lacks, which another round of sync then sends.
    /// </returns>
    public (bool Changed, bool HasNews) Apply(IReadOnlyDictionary<string, SyncedSetting>? merged, DateTime nowUtc)
    {
        using Lock.Scope held = _gate.EnterScope();
        if (!_settings.SyncSettings) return (false, false);

        bool changed = false;
        bool news = false;
        if (_settings.SyncedSettingTimes is not { } times)
        {
            // Joining is itself something to save: from here on this device notes its own changes.
            times = [];
            _settings.SyncedSettingTimes = times;
            changed = true;
            if (merged is null)
            {
                // Nobody shares settings yet, so the ones here become the shared ones.
                foreach (string name in SyncedSettings.Names) times[name] = OfJoining(nowUtc);
                return (true, true);
            }
        }
        foreach (var (name, here) in SyncedSettings.Read(_settings))
        {
            if (merged is null || !merged.TryGetValue(name, out SyncedSetting? theirs) || theirs is null)
            {
                news = true;
                continue;
            }

            DateTime known = times.GetValueOrDefault(name);
            if (here == theirs.Value)
            {
                // The same on both sides: only the time is taken, so that every device ends up saying the same.
                if (known == theirs.ChangedUtc) continue;
                if (known > theirs.ChangedUtc) news = true;
                else
                {
                    times[name] = theirs.ChangedUtc;
                    changed = true;
                }

                continue;
            }

            // Changed here after the merge was made: it stays, and the next round tells the others.
            if (known > theirs.ChangedUtc)
            {
                news = true;
                continue;
            }

            // A value this device cannot use leaves the setting and its time as they were. The others keep theirs,
            // and this device takes it once it can, or sends its own the next time it is changed here.
            if (!SyncedSettings.Write(_settings, name, theirs.Value)) continue;
            times[name] = theirs.ChangedUtc;
            changed = true;
        }

        // What was taken over is not a change made here, and must not be noted as one at the next save.
        if (changed) _seen = SyncedSettings.Read(_settings);
        return (changed, news);
    }

    /// <summary>
    /// The time a setting gets that was not changed by anyone, but only brought along by the device that joined first.
    /// That there are none shared yet is only what it looks like: a device with 0.3.0 passes on a copy without them, and
    /// the device that shares them may be off just now. So this lies before every time at which something was really
    /// changed, and the later a device joins the earlier it is. Whoever joined first has its way.
    /// </summary>
    private static DateTime OfJoining(DateTime nowUtc) => nowUtc < CountedBackFrom ? DateTime.MinValue + (CountedBackFrom - nowUtc) : DateTime.MinValue;

    private static readonly DateTime CountedBackFrom = new(2200, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Stops sharing: this device keeps its settings as they are and forgets what it knew of the others'.</summary>
    public void Leave()
    {
        using Lock.Scope held = _gate.EnterScope();
        _settings.SyncSettings = false;
        _settings.SyncedSettingTimes = null;
    }
}
