using Avalonia.Controls;
using Avalonia.Layout;
using Elio.Core;
using Elio.UI.Terminal;

namespace Elio.UI;

/// <content>The parts of the server form and of Settings that are about the terminal itself.</content>
public sealed partial class DialogHost
{
    /// <summary>
    /// The fields of the server form that say how the terminal and one server understand each other: what the
    /// terminal calls itself, and the character set the server speaks. They are for the servers that are not like
    /// most: nearly every server is content with what Elio does when both are left alone.
    /// </summary>
    private sealed class TerminalFields
    {
        private readonly TextBox _type;
        private readonly Control _typeField;
        private readonly ComboBox _charset;
        private readonly Control _charsetField;
        private readonly List<string> _charsets = [.. Charsets.Common];
        private readonly CheckBox _mosh;
        private HostKind _kind;

        /// <summary>What goes into the form.</summary>
        public StackPanel View { get; }

        /// <param name="mosh">The box that says whether the shell runs over Mosh, which has no character set to choose.</param>
        public TerminalFields(HostEntry? existing, CheckBox mosh)
        {
            _type = Input(existing?.TerminalType, tag: "terminal-type");
            _type.PlaceholderText = TerminalTypes.Default;
            _typeField = Field(L.T("Terminal type (what the server puts in TERM; empty for {0})", TerminalTypes.Default), _type);

            // A set that is not on the list, as a server file can name one, is offered as well: saving the form
            // must not turn it into another. It is shown under the set's own name, not in the file's words.
            string current = Charsets.NameOf(existing?.Charset) ?? Charsets.Utf8;
            if (!_charsets.Contains(current)) _charsets.Add(current);
            _charset = new ComboBox { ItemsSource = _charsets, SelectedIndex = _charsets.IndexOf(current), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "charset" };
            _charsetField = Field(L.T("Character set of the server (UTF-8 unless it is an old system)"), _charset);

            View = new StackPanel { Spacing = 12, Children = { _typeField, _charsetField } };
            _mosh = mosh;
            _mosh.IsCheckedChanged += (_, _) => ShowFor(_kind);
        }

        /// <summary>Whether a server has any of these set, which is when the form shows them without being asked.</summary>
        public static bool AreSet(HostEntry host) => host.TerminalType is not null || host.Charset is not null;

        /// <summary>Shows the fields that mean something for a kind of connection.</summary>
        public void ShowFor(HostKind kind)
        {
            _kind = kind;
            _typeField.IsVisible = TerminalTypes.AppliesTo(kind);
            _charsetField.IsVisible = Charsets.AppliesTo(kind, overMosh: kind == HostKind.Ssh && _mosh.IsChecked == true);
            View.IsVisible = _typeField.IsVisible || _charsetField.IsVisible;
        }

        /// <summary>Reads the fields for a server of this kind.</summary>
        /// <returns>False, with what to tell the user in <paramref name="problem"/>, when something in them cannot be used.</returns>
        public bool TryRead(HostKind kind, out string? terminalType, out string? charset, out string problem)
        {
            terminalType = null;
            problem = string.Empty;

            // The set is kept for a server that runs over Mosh too, where it is not used: it is still what the
            // server speaks, and Mosh may be switched off again.
            charset = Charsets.AppliesTo(kind, overMosh: false) && _charset.SelectedIndex > 0 ? Charsets.NameOf(_charsets[_charset.SelectedIndex]) : null;

            string typed = _type.Text?.Trim() ?? string.Empty;
            if (!TerminalTypes.AppliesTo(kind) || typed.Length == 0) return true;

            // Said here, where it can be put right, rather than quietly replaced by the usual name when connecting.
            if (!TerminalTypes.IsValid(typed))
            {
                problem = L.T("A terminal type holds only letters, digits and . _ + - and is at most {0} characters long.", TerminalTypes.MaxLength);
                return false;
            }

            terminalType = TerminalTypes.Stored(typed);
            return true;
        }
    }

    /// <summary>
    /// The settings that say how the terminal itself looks, beyond its font and its colors: the cursor it shows
    /// while a program has not asked for one of its own, how much of its background it paints, and what stands beside
    /// its lines.
    /// </summary>
    private sealed class TerminalLookFields
    {
        // In the order they are offered. The first is what every terminal had before there was a choice.
        private static readonly TerminalCursor[] Cursors = [TerminalCursor.Block, TerminalCursor.Bar, TerminalCursor.Underline];

        private readonly ComboBox _cursor;
        private readonly CheckBox _blink;
        private readonly TextBox _opacity;
        private readonly CheckBox _times;
        private readonly CheckBox _numbers;

        /// <summary>What goes into Settings.</summary>
        public StackPanel View { get; }

        public TerminalLookFields(AppSettings settings)
        {
            // A shape this version does not know, from a settings file a later one wrote, shows as the block it is drawn as.
            _cursor = new ComboBox { ItemsSource = new[] { L.T("Block"), L.T("Bar"), L.T("Underline") }, SelectedIndex = Math.Max(0, Array.IndexOf(Cursors, settings.CursorShape)), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "cursor" };
            _blink = Check(L.T("Blink the cursor"), settings.CursorBlink, "cursor-blink");
            _opacity = Input(SeeThrough.Percent(settings.BackgroundOpacity).ToString(System.Globalization.CultureInfo.InvariantCulture), tag: "background-opacity");

            // An app on a phone fills the screen, with nothing behind it to show.
            StackPanel opacity = Field(L.T("Opacity of the terminal's background in percent ({0} to {1}; below {1}, what is behind the window shows through)", AppSettings.MinBackgroundOpacity, AppSettings.OpaqueBackground), _opacity);
            opacity.IsVisible = !AppServices.MobileLayout;

            _times = Check(L.T("Show the time each line was written beside it"), settings.LineTimes, "line-times");
            _numbers = Check(L.T("Show the number of each line beside it"), settings.LineNumbers, "line-numbers");

            View = new StackPanel { Spacing = 12, Children = { Field(L.T("Cursor shape (a program can still ask for its own)"), _cursor), _blink, opacity, _times, _numbers } };
        }

        /// <summary>Writes what was chosen into the settings.</summary>
        public void Store(AppSettings settings)
        {
            settings.CursorShape = Cursors[Math.Clamp(_cursor.SelectedIndex, 0, Cursors.Length - 1)];
            settings.CursorBlink = _blink.IsChecked == true;
            settings.BackgroundOpacity = SeeThrough.Typed(_opacity.Text, settings.BackgroundOpacity);
            settings.LineTimes = _times.IsChecked == true;
            settings.LineNumbers = _numbers.IsChecked == true;
        }
    }
}
