using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Elio.Core;

namespace Elio.UI.Rdp;

/// <summary>
/// The keys a phone's keyboard does not have, in a row under the desktop, with the button that brings the keyboard up.
/// Ctrl and Alt are pressed first and apply to the next key, as in the terminal's row.
/// </summary>
public sealed class RdpKeyRow : UserControl
{
    private const double KeyHeight = 34;
    private const double KeyMinWidth = 42;

    private readonly RdpView _view;
    private readonly Button _control;
    private readonly Button _alt;
    private readonly Button? _option;

    /// <param name="touchpad">Opens or closes the touchpad, and says which it now is.</param>
    /// <param name="mac">The desktop is a Mac's: the key where the others have Alt is Command, and the one with their logo is Option.</param>
    public RdpKeyRow(RdpView view, Func<bool> touchpad, bool mac = false)
    {
        _view = view;
        var keys = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(4, 3) };

        Button keyboard = Make(string.Empty, "key-keyboard");
        keyboard.Content = ElioStyle.Icon(ElioStyle.IconKeyboard, ElioColors.Text);
        keyboard.Click += (_, _) => _view.ToggleKeyboard();
        keys.Children.Add(keyboard);

        Button mouse = Make(string.Empty, "key-touchpad");
        mouse.Content = ElioStyle.Icon("M8 1.5 C5.5 1.5 4 3.2 4 5.5 L4 10.5 C4 12.8 5.5 14.5 8 14.5 C10.5 14.5 12 12.8 12 10.5 L12 5.5 C12 3.2 10.5 1.5 8 1.5 Z M8 1.5 L8 6", ElioColors.Text);
        mouse.Click += (_, _) => mouse.Background = touchpad() ? ElioColors.Accent : ElioColors.Control;
        keys.Children.Add(mouse);

        // A phone's clipboard cannot be shared with the desktop, so what is on it is typed there instead.
        Button paste = Make(L.T("Paste"), "key-paste");
        paste.Click += async (_, _) => await _view.PasteAsync();
        keys.Children.Add(paste);

        _control = Toggle("Ctrl", () => _view.HoldControl = !_view.HoldControl);
        _alt = Toggle(mac ? "Cmd" : "Alt", () => _view.HoldAlt = !_view.HoldAlt);

        keys.Children.Add(Key("Esc", 0x01));
        keys.Children.Add(Key("Tab", 0x0F));
        if (mac)
        {
            _option = Toggle("Option", () => _view.HoldOption = !_view.HoldOption);
            keys.Children.Add(_alt);
            keys.Children.Add(_option);
            keys.Children.Add(_control);
        }
        else
        {
            keys.Children.Add(_control);
            keys.Children.Add(_alt);
            keys.Children.Add(Key("Win", 0xE05B));
        }

        keys.Children.Add(Key("←", 0xE04B));
        keys.Children.Add(Key("↓", 0xE050));
        keys.Children.Add(Key("↑", 0xE048));
        keys.Children.Add(Key("→", 0xE04D));
        keys.Children.Add(Key("Del", 0xE053));
        keys.Children.Add(Key("Home", 0xE047));
        keys.Children.Add(Key("End", 0xE04F));
        keys.Children.Add(Key("PgUp", 0xE049));
        keys.Children.Add(Key("PgDn", 0xE051));

        if (!mac)
        {
            Button secure = Make("Ctrl+Alt+Del", "key-secure");
            secure.Click += (_, _) => _view.PressSecureAttention();
            keys.Children.Add(secure);
        }

        Content = new Border
        {
            Background = ElioColors.Chrome,
            BorderBrush = ElioColors.Border,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = keys,
            },
        };

        view.StickyChanged += ShowSticky;
    }

    private static Button Make(string label, string tag) => new()
    {
        Content = label,
        MinWidth = KeyMinWidth,
        Height = KeyHeight,
        Padding = new Thickness(8, 0),
        Focusable = false,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        CornerRadius = new CornerRadius(ElioStyle.RowRadius),
        Background = ElioColors.Control,
        Foreground = ElioColors.Text,
        FontSize = ElioStyle.BaseFontSize,
        Tag = tag,
    };

    private Button Key(string label, int scancode)
    {
        Button button = Make(label, "key-" + label);
        button.Click += (_, _) => _view.PressKey(scancode);
        return button;
    }

    private static Button Toggle(string label, Action hold)
    {
        Button button = Make(label, "key-" + label);
        button.Click += (_, _) => hold();
        return button;
    }

    private void ShowSticky()
    {
        Paint(_control, _view.HoldControl);
        Paint(_alt, _view.HoldAlt);
        if (_option is not null) Paint(_option, _view.HoldOption);
    }

    private static void Paint(Button button, bool held)
    {
        button.Background = held ? ElioColors.Accent : ElioColors.Control;
        button.Foreground = held ? ElioColors.AccentText : ElioColors.Text;
    }
}
