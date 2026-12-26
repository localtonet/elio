using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Elio.Core;

namespace Elio.UI;

/// <summary>What was chosen for a desktop, and whether to connect to it again, so that all of it counts at once.</summary>
public sealed record DesktopChoice(DesktopSettings? Settings, bool Reconnect);

/// <content>How a remote desktop is shown, and what it shares with this computer.</content>
public sealed partial class DialogHost
{
    /// <summary>Lets the user choose how a desktop is shown, and what it shares with this computer.</summary>
    /// <param name="open">Whether it is open, and can be connected again with what is chosen.</param>
    /// <returns>Null if cancelled.</returns>
    public Task<DesktopChoice?> EditDesktopAsync(string server, DesktopSettings? settings, bool open) => Enqueue<DesktopChoice?>(null, result =>
    {
        var fields = new DesktopFields(settings, open);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);
        Button save = MakeButton(L.T("Save"), primary: !open);
        Button again = MakeButton(L.T("Save and reconnect"), primary: true);
        again.Tag = "save-reconnect";
        cancel.Click += (_, _) => result.TrySetResult(null);
        save.Click += (_, _) => result.TrySetResult(new DesktopChoice(fields.Read(), Reconnect: false));
        again.Click += (_, _) => result.TrySetResult(new DesktopChoice(fields.Read(), Reconnect: true));
        FocusWhenShown(open ? again : save);
        return Frame(server, fields.View, open ? [cancel, save, again] : [cancel, save]);
    });

    /// <summary>
    /// Asks for the login of a desktop that is reached through another server, and lets the user choose how it is shown
    /// on the way.
    /// </summary>
    /// <returns>What was entered and chosen, or null if cancelled.</returns>
    internal async Task<(CredentialAnswer Login, DesktopSettings? Settings)?> AskDesktopLoginAsync(string server, IReadOnlyList<CredentialField> fields, DesktopSettings? settings)
    {
        var desktop = new DesktopFields(settings, open: false);
        CredentialAnswer? answer = await AskCredentialsAsync(
            server,
            L.T("The user name and password of that computer."),
            fields,
            AppServices.Vault.IsAvailable,
            remembered: true,
            confirm: L.T("Connect"),
            more: desktop.Folded(shown: false));
        return answer is null ? null : (answer, desktop.Read());
    }

    private sealed class DesktopFields
    {
        private static readonly DesktopQuality[] Qualities = [DesktopQuality.Automatic, DesktopQuality.Everything, DesktopQuality.Plain, DesktopQuality.Least];
        private static readonly DesktopSound[] Sounds = [DesktopSound.Here, DesktopSound.There, DesktopSound.Nowhere];

        private readonly DesktopSettings _before;
        private readonly ComboBox _quality;
        private readonly ComboBox _size;
        private readonly ComboBox _scale;
        private readonly ComboBox _sound;
        private readonly ComboBox _keyboard;
        private readonly CheckBox _clipboard;

        // What stands behind the first choice of each list, which is to leave it to Elio, comes as null.
        private readonly List<(int Width, int Height)?> _sizes =
        [
            null, (1024, 768), (1280, 720), (1280, 1024), (1366, 768), (1440, 900), (1600, 900), (1920, 1080), (1920, 1200), (2560, 1440), (2560, 1600), (3440, 1440), (3840, 2160),
        ];

        private readonly List<int?> _scales = [null, 100, 125, 150, 175, 200, 225, 250, 300];
        private readonly List<uint?> _keyboards = [null, .. KeyboardLayouts.All.Select(layout => (uint?)layout.Number)];

        public StackPanel View { get; }

        /// <param name="open">Whether the desktop may be open while this is chosen.</param>
        public DesktopFields(DesktopSettings? settings, bool open)
        {
            _before = settings ?? new DesktopSettings();
            _quality = List(
                [L.T("Automatic"), L.T("Everything, as on the computer itself"), L.T("Without the wallpaper and animations"), L.T("As little as possible, for a slow connection")],
                Math.Max(0, Array.IndexOf(Qualities, _before.Quality)),
                "desktop-quality");
            _size = List(_sizes, _before.FixedSize, size => size is { } sides ? $"{sides.Width} × {sides.Height}" : L.T("Fits its pane"), "desktop-size");
            _scale = List(_scales, _before.Scale, scale => scale is { } percent ? percent.ToString(CultureInfo.InvariantCulture) + "%" : L.T("As on this device"), "desktop-scale");
            _sound = List([L.T("Play it here"), L.T("Play it on that computer"), L.T("None")], Math.Max(0, Array.IndexOf(Sounds, _before.Sound)), "desktop-sound");
            _keyboard = List(_keyboards, _before.KeyboardLayout, layout => layout is { } number ? KeyboardLayouts.NameOf(number) : L.T("As on this device"), "desktop-keyboard");
            _clipboard = Check(L.T("Copy and paste between this computer and the desktop"), !_before.OwnClipboard, "desktop-clipboard");
            TextBlock later = Label(L.T("An open desktop takes its new size at once. The rest applies when it is connected again."));

            // An app on a phone has no way yet to play a desktop's sound, or to share its clipboard.
            StackPanel sound = Field(L.T("Sound"), _sound);
            sound.IsVisible = _clipboard.IsVisible = !AppServices.MobileLayout;

            // Nobody would find out why the keys stay as they were.
            StackPanel keyboard = Field(L.T("Keyboard layout"), _keyboard);
            keyboard.Children.Add(Label(L.T("Windows takes a new layout when you sign in. Programs you left open there keep the old one until you sign out.")));
            later.IsVisible = open;

            View = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    Field(L.T("Quality of the picture"), _quality),
                    Field(L.T("Size of the desktop"), _size),
                    Field(L.T("Size of letters and windows"), _scale),
                    sound,
                    keyboard,
                    _clipboard,
                    later,
                },
            };
        }

        /// <summary>The same behind a button, for a form that is about something else first.</summary>
        public Control Folded(bool shown)
        {
            View.IsVisible = shown;
            var toggle = new Button { Content = L.T("Picture, sound and keyboard"), Padding = new Thickness(12, 4), HorizontalAlignment = HorizontalAlignment.Left, Tag = "desktop-more" };
            toggle.Click += (_, _) => View.IsVisible = !View.IsVisible;
            return new StackPanel { Spacing = 12, Children = { toggle, View } };
        }

        /// <summary>What is chosen, or null when that is to leave it all to Elio.</summary>
        public DesktopSettings? Read()
        {
            (int Width, int Height)? size = _sizes[Math.Max(0, _size.SelectedIndex)];
            return DesktopSettings.Stored(new DesktopSettings
            {
                Quality = Qualities[Math.Max(0, _quality.SelectedIndex)],
                Width = size?.Width,
                Height = size?.Height,
                Scale = _scales[Math.Max(0, _scale.SelectedIndex)],
                Sound = Sounds[Math.Max(0, _sound.SelectedIndex)],
                KeyboardLayout = _keyboards[Math.Max(0, _keyboard.SelectedIndex)],
                OwnClipboard = _clipboard.IsChecked != true,
                Unknown = _before.Unknown,
            });
        }

        // What is chosen now and is not on the list, as an imported file or another version can have it, is offered as
        // well: saving the form must not turn it into something else.
        private static ComboBox List<T>(List<T> choices, T chosen, Func<T, string> name, string tag)
        {
            if (!choices.Contains(chosen)) choices.Add(chosen);
            return List(choices.Select(name).ToList(), choices.IndexOf(chosen), tag);
        }

        private static ComboBox List(IReadOnlyList<string> names, int selected, string tag) =>
            new() { ItemsSource = names, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = tag };
    }
}
