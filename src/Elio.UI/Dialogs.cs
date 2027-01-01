using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.Remote;
using Elio.Terminal;

namespace Elio.UI;

public sealed record SecretAnswer(string Secret, bool Remember);

public sealed record PaletteItem(string Title, string? Detail, Action Run);

/// <summary>
/// Shows one dialog at a time inside the window, and over it at most a question that cannot wait until it is done with.
/// Real windows don't exist on phones, so this is the only dialog mechanism the app has.
/// </summary>
public sealed partial class DialogHost : Panel
{
    // Room for the halo a text box gets when it has the keyboard, which a scrolling area would otherwise cut
    // off at its edges. The scroller is pulled out by as much as its content is pushed in, so nothing moves.
    private static readonly Thickness ScrollInset = new(4, 4, 16, 4);
    private static readonly Thickness ScrollOutset = new(-4, -4, 0, -4);

    private readonly Queue<Func<Task>> _waiting = new();
    private bool _showing;

    // The dialogs on screen, the lowest first. Only the last one can be used.
    private readonly List<Layer> _layers = [];

    /// <summary>A dialog on screen: what is shown for it, how it is cancelled, and how large it was made to be at most.</summary>
    private sealed record Layer(Control Dialog, Border Scrim, Control Holder, Action Cancel, Size OwnMaxSize);

    public Control? CurrentDialog => _layers.LastOrDefault()?.Dialog;

    /// <summary>
    /// Takes the keyboard after a dialog when what had it before is gone, as a menu's entry is once the menu closes.
    /// </summary>
    public Action? KeyboardHome { get; set; }

    /// <summary>Finds the fonts of this computer that the settings offer.</summary>
    internal Func<Task<IReadOnlyList<string>>> InstalledFonts { get; set; } = Elio.UI.Terminal.TerminalFonts.FixedPitchFamiliesAsync;

    public DialogHost()
    {
        IsVisible = false;

        // Takes the keyboard for a dialog that has no box to give it to.
        Focusable = true;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && Cancel()) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        SizeChanged += (_, _) => Fit();
    }

    /// <summary>Closes the dialog on screen the way Escape does. False if there was none.</summary>
    public bool Cancel()
    {
        if (_layers.LastOrDefault() is not { } top) return false;
        top.Cancel();
        return true;
    }

    private const double EdgeGap = 8;

    // A dialog is as wide as it was made to be, unless the screen is narrower: a phone held upright has less
    // room than most dialogs ask for, and one that sticks out past both edges cannot be read or cancelled.
    private void Fit()
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;

        foreach (Layer layer in _layers)
        {
            layer.Dialog.MaxWidth = Math.Min(layer.OwnMaxSize.Width, Math.Max(1, Bounds.Width - 2 * EdgeGap));
            layer.Dialog.MaxHeight = Math.Min(layer.OwnMaxSize.Height, Math.Max(1, Bounds.Height - 2 * EdgeGap));
        }
    }

    /// <param name="onTop">Whether it is shown over the dialog that is on screen, if one is, instead of after it.</param>
    private Task<T> Enqueue<T>(T cancelled, Func<TaskCompletionSource<T>, Control> build, bool onTop = false)
    {
        var result = new TaskCompletionSource<T>();
        if (onTop && _showing)
        {
            _ = ShowAsync(result, cancelled, build);
            return result.Task;
        }

        _waiting.Enqueue(() => ShowAsync(result, cancelled, build));

        // A list that is up for as long as the user likes makes room for what was just asked for.
        _stepAside?.Invoke();
        _ = Pump();
        return result.Task;
    }

    private async Task ShowAsync<T>(TaskCompletionSource<T> result, T cancelled, Func<TaskCompletionSource<T>, Control> build)
    {
        Control dialog = build(result);
        void GiveUp() => result.TrySetResult(cancelled);
        var ownMaxSize = new Size(dialog.MaxWidth, dialog.MaxHeight);
        var layer = new Layer(dialog, new Border { Background = ElioColors.Scrim }, WithCloseButton(dialog, GiveUp), GiveUp, ownMaxSize);

        // Shown before anything goes into it: nothing in a hidden panel can take the keyboard, and what was typed
        // for the dialog then went to the terminal behind it.
        IInputElement? before = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        IsVisible = true;
        _layers.Add(layer);
        LetTheTopOneBeUsed();
        Children.Add(layer.Scrim);
        Children.Add(layer.Holder);
        if (!layer.Holder.IsKeyboardFocusWithin) Focus();
        Fit();

        // Whatever way the dialog ends, it comes down. One whose work failed used to stay up for good, over
        // everything, with no dialog able to follow it; the failure itself reaches whoever asked for the dialog.
        await ((Task)result.Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        bool covered = _layers[^1] != layer;
        _layers.Remove(layer);
        Children.Remove(layer.Scrim);
        Children.Remove(layer.Holder);
        LetTheTopOneBeUsed();
        IsVisible = _layers.Count > 0;

        // A question that lies over this dialog has the keyboard, and keeps it.
        if (covered) return;

        // The keyboard goes back where it was, unless whoever asked has already put it somewhere.
        IInputElement? now = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (now is null || ReferenceEquals(now, this) || now is Visual gone && TopLevel.GetTopLevel(gone) is null)
        {
            if (before is Control { IsEffectivelyVisible: true } back and not MenuItem && TopLevel.GetTopLevel(back) == TopLevel.GetTopLevel(this)) back.Focus();
            else if (IsVisible) Focus();
            else KeyboardHome?.Invoke();
        }
    }

    // What lies under a question keeps everything that was put into it, and takes neither the pointer nor the keyboard
    // until the question is answered: Tab would otherwise lead into it, and Enter then press a button nobody looks at.
    private void LetTheTopOneBeUsed()
    {
        foreach (Layer layer in _layers) layer.Holder.IsEnabled = layer == _layers[^1];
    }

    /// <summary>
    /// Puts a small close button on the dialog's top corner. Closing that way is the same as cancelling, so every
    /// dialog has a way out that does not depend on finding the right button.
    /// </summary>
    private static Grid WithCloseButton(Control dialog, Action close)
    {
        // Drawn plainly, on a fill of its own: a faint mark in the corner was easy to miss.
        Button button = ElioStyle.IconButton(ElioStyle.Icon(ElioStyle.IconClose, ElioColors.Text, 16, 1.8), L.T("Close"), 30);
        button.Background = ElioColors.Control;
        button.HorizontalAlignment = HorizontalAlignment.Right;
        button.VerticalAlignment = VerticalAlignment.Top;
        button.Margin = new Thickness(0, 12, 12, 0);
        button.Tag = "dialog-close";
        button.Click += (_, _) => close();

        // The holder stands where the dialog stood, so the button follows the dialog's corner wherever that is.
        var holder = new Grid { HorizontalAlignment = dialog.HorizontalAlignment, VerticalAlignment = dialog.VerticalAlignment, Margin = dialog.Margin };
        dialog.Margin = default;
        holder.Children.Add(dialog);
        holder.Children.Add(button);
        return holder;
    }

    private async Task Pump()
    {
        if (_showing) return;
        _showing = true;
        while (_waiting.TryDequeue(out Func<Task>? next)) await next();
        _showing = false;
    }

    private static Button MakeButton(string text, bool primary, bool danger = false)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(16, 6),
            MinWidth = 76,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            CornerRadius = new CornerRadius(ElioStyle.ControlRadius),
            Tag = primary || danger ? "primary" : "secondary",
        };

        // The class is what keeps the color while the pointer is over the button. Without it the theme's grey takes over.
        if (danger || primary)
        {
            button.Background = danger ? ElioColors.Danger : ElioColors.Accent;
            button.Foreground = ElioColors.AccentText;
            button.Classes.Add(danger ? "danger" : "primary");
        }

        return button;
    }

    private static Border Card(Control child, double width = 440) => new()
    {
        Background = ElioColors.Elevated,
        BorderBrush = ElioColors.Border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(ElioStyle.DialogRadius),
        BoxShadow = ElioStyle.DialogShadow,
        Padding = new Thickness(24, 22, 24, 20),
        Width = width,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Child = child,
    };

    private static Control Frame(string title, Control body, params Button[] buttons)
    {
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 16 };
        Control middle = body as ScrollViewer ?? Scrolling(body); // one that scrolls itself shrinks to the row without a second bar
        WrapPanel actions = Actions(buttons);
        Grid.SetRow(middle, 1);
        Grid.SetRow(actions, 2);
        layout.Children.Add(Title(title));
        layout.Children.Add(middle);
        layout.Children.Add(actions);
        return Card(layout);
    }

    // In a window too short for the whole dialog this part scrolls, so that the buttons under it stay in reach. The
    // room around it is for the focus rings, which a scroller would otherwise cut.
    private static ScrollViewer Scrolling(Control content) => new() { Margin = new Thickness(-4), Content = new Border { Padding = new Thickness(4), Child = content } };

    // The buttons at the foot of a dialog, against its right edge. On a screen too narrow for them in one
    // row they go on to a second one rather than off the side.
    private static WrapPanel Actions(params Button[] buttons)
    {
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        foreach (Button button in buttons) actions.Children.Add(button);
        return actions;
    }

    // Leaves room at the right for the close button every dialog carries in that corner.
    private static TextBlock Title(string text) => new() { Text = text, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 36, 0) };

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 12, Foreground = ElioColors.TextMuted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(1, 0, 0, 5) };

    private static TextBlock Paragraph(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = ElioColors.Text, LineHeight = 19 };

    private static TextBox Input(string? value = null, bool secret = false, string? tag = null, Func<string?>? reveal = null)
    {
        var box = new TextBox { Text = value, Tag = tag };
        if (secret)
        {
            box.PasswordChar = '•';

            // The dots are only what this window shows. A phone's keyboard shows the word above its keys, and learns it.
            TextInputOptions.SetContentType(box, TextInputContentType.Password);
            TextInputOptions.SetIsSensitive(box, true);
            AddReveal(box, reveal);
        }

        return box;
    }

    /// <summary>
    /// Puts a small eye inside a secret box that shows what it holds and hides it again. A box that starts empty
    /// because its secret is kept out of sight is filled from <paramref name="saved"/> the first time the eye is
    /// used, so a password already saved can be read back without being typed in again. In a browser the vault holds
    /// a name in place of each saved secret, which stays out of the box: the secret never leaves the computer that runs Elio.
    /// </summary>
    private static void AddReveal(TextBox box, Func<string?>? saved = null)
    {
        bool shown = false;
        Button eye = ElioStyle.IconButton(ElioStyle.Icon(ElioStyle.IconEye, ElioColors.TextFaint, 14), L.T("Show the password"), 26);
        eye.Margin = new Thickness(0, 0, 2, 0);

        // Tab goes from this box to the next one, as it did before there was an eye in it.
        eye.IsTabStop = false;
        eye.Click += (_, _) =>
        {
            shown = !shown;
            if (shown && string.IsNullOrEmpty(box.Text) && saved?.Invoke() is { Length: > 0 } kept && !SecretHandles.IsHandle(kept)) box.Text = kept;

            // Clearing the mask character is what shows the text; RevealPassword alone did not on every theme.
            box.PasswordChar = shown ? '\0' : '•';
            box.RevealPassword = shown;
            ToolTip.SetTip(eye, shown ? L.T("Hide the password") : L.T("Show the password"));
            box.Focus();
        };
        box.InnerRightContent = eye;
    }

    private static TextBox MultiLine(string? value, string tag) => new()
    {
        Text = value,
        AcceptsReturn = true,
        MinHeight = 64,
        MaxHeight = 140,
        TextWrapping = TextWrapping.NoWrap,
        Tag = tag,
    };

    private static CheckBox Check(string text, bool value, string tag) => new() { Content = text, IsChecked = value, Foreground = ElioColors.Text, Tag = tag };

    private static StackPanel Field(string label, Control input)
    {
        // A screen reader reads the box by the label written above it, which it cannot tell belongs to it.
        if (Avalonia.Automation.AutomationProperties.GetName(input) is null) Avalonia.Automation.AutomationProperties.SetName(input, label);
        return new() { Children = { Label(label), input } };
    }

    /// <summary>
    /// The box that lets AI tools run commands on one server is one of two switches, and the other one is in Settings.
    /// Ticked with that one off it would look allowed and do nothing, so the form says so and offers to turn the
    /// other on from here.
    /// </summary>
    /// <returns>The note to put under the box, and the box that asks for Settings to be switched on too.</returns>
    private static (Control Note, CheckBox Everywhere) McpSettingsNote(CheckBox mcpCommands) => SettingsNote(
        mcpCommands,
        L.T("This does nothing yet: running commands is switched off for all AI tools in Settings."),
        "mcp-everywhere",
        () => AppServices.Settings.McpRunCommands);

    /// <summary>The same for the box that lets AI tools send files to one server and save files from it.</summary>
    private static (Control Note, CheckBox Everywhere) McpFilesSettingsNote(CheckBox mcpFiles) => SettingsNote(
        mcpFiles,
        L.T("This does nothing yet: sending and receiving files is switched off for all AI tools in Settings."),
        "mcp-files-everywhere",
        () => AppServices.Settings.McpTransferFiles);

    private static (Control Note, CheckBox Everywhere) SettingsNote(CheckBox box, string message, string tag, Func<bool> switchedOn)
    {
        CheckBox everywhere = Check(L.T("Switch it on in Settings too"), false, tag);
        var note = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(26, 0, 0, 0),
            Children =
            {
                new TextBlock { Text = message, Foreground = ElioColors.Accent, TextWrapping = TextWrapping.Wrap, FontSize = 12 },
                everywhere,
            },
        };
        void Show() => note.IsVisible = box.IsChecked == true && !switchedOn();
        box.IsCheckedChanged += (_, _) => Show();
        Show();
        return (note, everywhere);
    }

    /// <summary>
    /// The box that makes the two above it count for AI tools that connect from elsewhere too. It is only there once one
    /// of them is ticked, since by itself it allows nothing. Nothing can come from elsewhere until that is turned on in
    /// Settings, which is also where the address for the tool is, so the note sends the user there.
    /// </summary>
    private static (Control Part, CheckBox Box) McpRemoteBox(CheckBox mcpCommands, CheckBox mcpFiles, bool ticked)
    {
        CheckBox box = Check(L.T("Also for AI tools that connect from elsewhere, such as Claude on the web"), ticked, "mcp-remote");
        var note = new TextBlock
        {
            Text = L.T("This does nothing yet: AI tools cannot connect from elsewhere until you turn that on in Settings. The address to give the tool is there too."),
            Foreground = ElioColors.Accent,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(26, 0, 0, 0),
            Tag = "mcp-remote-note",
        };
        var part = new StackPanel { Spacing = 4, Margin = new Thickness(26, 0, 0, 0), Children = { box, note } };
        void Show()
        {
            part.IsVisible = mcpCommands.IsChecked == true || mcpFiles.IsChecked == true;
            note.IsVisible = box.IsChecked == true && !AppServices.Settings.McpRelayEnabled && !AppServices.Settings.McpHttpEnabled;
        }

        foreach (CheckBox each in (CheckBox[])[mcpCommands, mcpFiles, box]) each.IsCheckedChanged += (_, _) => Show();
        Show();
        return (part, box);
    }

    private static bool IsWidened(CheckBox mcpRemote, CheckBox mcpCommands, CheckBox mcpFiles) =>
        mcpRemote.IsChecked == true && (mcpCommands.IsChecked == true || mcpFiles.IsChecked == true);

    /// <summary>Asked for on the very form, with the reason in front of the user: the other half of the permission.</summary>
    private static void SwitchOnMcpInSettings(CheckBox mcpCommands, CheckBox everywhere)
    {
        if (mcpCommands.IsChecked != true || everywhere.IsChecked != true || AppServices.Settings.McpRunCommands) return;

        AppServices.Settings.McpRunCommands = true;
        AppServices.SaveSettings();
    }

    private static void SwitchOnMcpFilesInSettings(CheckBox mcpFiles, CheckBox everywhere)
    {
        if (mcpFiles.IsChecked != true || everywhere.IsChecked != true || AppServices.Settings.McpTransferFiles) return;

        AppServices.Settings.McpTransferFiles = true;
        AppServices.SaveSettings();
    }

    private static void SubmitOnEnter(Control input, Action submit) => input.KeyDown += (_, e) =>
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        submit();
    };

    private static void FocusWhenShown(Control input) => input.AttachedToVisualTree += (_, _) => input.Focus();

    /// <param name="label">What the box takes, where the message does not say it.</param>
    /// <param name="saved">There is one already, which an empty box leaves as it is.</param>
    /// <returns>What was entered, or null if cancelled.</returns>
    public Task<SecretAnswer?> AskSecretAsync(string title, string message, bool offerRemember, string? label = null, bool saved = false) => Enqueue<SecretAnswer?>(null, result =>
    {
        TextBox input = Input(secret: true, tag: "secret");
        if (saved) input.PlaceholderText = L.T("Saved. Leave empty to keep it.");
        var remember = new CheckBox { Content = L.T("Store in the encrypted vault"), IsChecked = true, IsVisible = offerRemember, Foreground = ElioColors.Text, Tag = "remember" };
        Button ok = MakeButton(L.T("Connect"), primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);
        void Submit() => result.TrySetResult(new SecretAnswer(input.Text ?? string.Empty, remember.IsChecked == true));
        ok.Click += (_, _) => Submit();
        cancel.Click += (_, _) => result.TrySetResult(null);
        SubmitOnEnter(input, Submit);
        FocusWhenShown(input);
        return Frame(title, new StackPanel { Spacing = 10, Children = { Paragraph(message), label is null ? input : Field(label, input), remember } }, cancel, ok);
    });

    /// <returns>The text entered, or null if cancelled.</returns>
    public Task<string?> AskTextAsync(string title, string label, string? initial, string confirmText) => Enqueue<string?>(null, result =>
    {
        TextBox input = Input(initial, tag: "text");
        Button ok = MakeButton(confirmText, primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);
        void Submit()
        {
            if (!string.IsNullOrWhiteSpace(input.Text)) result.TrySetResult(input.Text.Trim());
        }

        ok.Click += (_, _) => Submit();
        cancel.Click += (_, _) => result.TrySetResult(null);
        SubmitOnEnter(input, Submit);
        FocusWhenShown(input);

        // What is there already is chosen, so typing replaces it.
        input.AttachedToVisualTree += (_, _) => input.SelectAll();
        return Frame(title, Field(label, input), cancel, ok);
    });

    /// <summary>
    /// Shows a picture that was just taken, with what one usually wants next: copy it again, open it, or see where it went.
    /// </summary>
    /// <param name="copy">Puts the picture on the clipboard.</param>
    /// <param name="open">Opens the saved file, or the folder it is in when asked for that.</param>
    public Task ShowPictureAsync(string title, Avalonia.Media.Imaging.Bitmap picture, string path, Func<Task> copy, Action<bool> open) => Enqueue(false, result =>
    {
        const double MaxWidth = 720, MaxHeight = 400, MinCardWidth = 440, Padding = 48;

        Button folder = MakeButton(L.T("Show in folder"), primary: false);
        Button file = MakeButton(L.T("Open"), primary: false);
        Button again = MakeButton(L.T("Copy"), primary: true);
        folder.Click += (_, _) => open(true);
        file.Click += (_, _) => open(false);
        again.Click += async (_, _) =>
        {
            await copy();
            result.TrySetResult(true);
        };

        // The picture is shown whole and never enlarged, and the window is made to fit it: a tall narrow terminal
        // gets a narrow window rather than a wide one with empty bands beside the picture.
        double scale = Math.Min(1, Math.Min(MaxWidth / Math.Max(1, picture.Size.Width), MaxHeight / Math.Max(1, picture.Size.Height)));
        double width = Math.Max(1, picture.Size.Width * scale);
        double height = Math.Max(1, picture.Size.Height * scale);

        var body = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new Border
                {
                    Width = width,
                    Height = height,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    CornerRadius = new CornerRadius(ElioStyle.ControlRadius),
                    BoxShadow = ElioStyle.PopoverShadow,
                    ClipToBounds = true,
                    Child = new Image { Source = picture, Stretch = Stretch.Uniform, Tag = "picture" },
                },
                new TextBlock
                {
                    Text = L.T("Copied. Saved as {0}", System.IO.Path.GetFileName(path)),
                    FontSize = 12,
                    Foreground = ElioColors.TextMuted,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
            },
        };

        Control frame = Frame(title, body, folder, file, again);
        if (frame is Border card) card.Width = Math.Max(MinCardWidth, width + Padding);
        return frame;
    });

    /// <param name="onTop">
    /// Asks over the dialog that is on screen, if one is, for a question that cannot wait until the user is done with
    /// that: whether the window may close. The dialog is there again afterwards, as it was.
    /// </param>
    /// <param name="enterAgrees">Gives the keyboard to the button that agrees, for a question about what was just asked for with a key.</param>
    public Task<bool> ConfirmAsync(string title, string message, string confirmText, bool danger = false, string? cancelText = null, bool onTop = false, bool enterAgrees = false) => Enqueue(false, result =>
    {
        Button ok = MakeButton(confirmText, primary: !danger, danger: danger);
        Button cancel = MakeButton(cancelText ?? L.T("Cancel"), primary: false);
        ok.Click += (_, _) => result.TrySetResult(true);
        cancel.Click += (_, _) => result.TrySetResult(false);
        if (enterAgrees && !AppServices.MobileLayout) ok.AttachedToVisualTree += (_, _) => ok.Focus(NavigationMethod.Tab);
        return Frame(title, Paragraph(message), cancel, ok);
    }, onTop);

    /// <summary>Asks which of a few ways to go on. The first is offered as the usual one.</summary>
    /// <returns>The place of the chosen one in the list, or -1 if cancelled.</returns>
    public Task<int> AskChoiceAsync(string title, string message, params string[] choices) => Enqueue(-1, result =>
    {
        // One under the other, since two long labels and Cancel do not fit side by side in every language.
        var body = new StackPanel { Spacing = 8, Children = { Paragraph(message) } };
        for (int i = 0; i < choices.Length; i++)
        {
            int choice = i;
            Button button = MakeButton(choices[i], primary: i == 0);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Click += (_, _) => result.TrySetResult(choice);
            body.Children.Add(button);
        }

        Button cancel = MakeButton(L.T("Cancel"), primary: false);
        cancel.Click += (_, _) => result.TrySetResult(-1);
        return Frame(title, body, cancel);
    });

    /// <param name="newKind">What kind a new one is, until the user says otherwise.</param>
    /// <returns>The host as edited, or null if cancelled.</returns>
    public Task<HostEntry?> EditHostAsync(HostEntry? existing, IReadOnlyList<(Guid? Id, string Name)> groups, IReadOnlyList<HostEntry> allHosts, HostKind newKind = HostKind.Ssh) => Enqueue<HostEntry?>(null, result =>
    {
        TextBox name = Input(existing?.Name, tag: "name");
        TextBox address = Input(existing?.Address, tag: "address");
        // An empty port is "the usual one": 22, or what the server's group says. A server that had its own keeps it.
        TextBox port = Input(existing is { Port: > 0 } ? existing.Port.ToString() : null, tag: "port");
        TextBox user = Input(existing?.User, tag: "user");
        TextBox key = Input(existing?.KeyPath, tag: "key");

        // The server's own saved password, or the passphrase of its key file, which the vault keeps in the same place. It is
        // kept out of sight like the keychain's, and read back only by the eye.
        Vault vault = AppServices.Vault;
        bool vaultReady = vault.IsAvailable && !vault.IsLocked;
        string? savedPassword = existing is not null && vaultReady ? vault.Get(ServerSecrets.PasswordId(existing)) : null;

        // What is saved belongs in this box only while the box stands for the same thing: after a change of type it could
        // be shown, or saved again, where a password must not go, such as to a VNC server.
        bool samePlace = true;
        TextBox password = Input(secret: true, tag: "password", reveal: () => samePlace ? savedPassword : null);

        // The keychain's identities, led by "none", which is also where an identity the group supplies is shown.
        HostLibrary library = AppServices.Library;
        List<Identity> identities = library.Identities.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var identity = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "identity" };
        int identityIndex = 1 + identities.FindIndex(i => i.Id == existing?.IdentityId);
        var proxy = new ProxyFields(existing?.Proxy, forServer: true, existing is not null && !AppServices.Vault.IsLocked && AppServices.Vault.Get(ProxySettings.SecretId(existing.Id)) is not null);
        var oneTimeKey = new OneTimeKeyField(existing is not null && !AppServices.Vault.IsLocked && AppServices.Vault.Get(OneTimeKey.SecretId(existing.Id)) is not null);
        TextBox tags = Input(existing is null ? null : string.Join(", ", existing.Tags), tag: "tags");
        TextBox notes = MultiLine(existing?.Notes, "notes");

        // Sentences, where the other boxes of this kind hold one setting to a line.
        notes.TextWrapping = TextWrapping.Wrap;
        var group = new ComboBox { ItemsSource = groups.Select(g => g.Name).ToList(), SelectedIndex = Math.Max(0, groups.ToList().FindIndex(g => g.Id == existing?.GroupId)), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "group" };
        var error = new TextBlock { Foreground = ElioColors.Danger, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        Button save = MakeButton(L.T("Save"), primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);

        var kind = new ComboBox { ItemsSource = new[] { "SSH", "Telnet", L.T("Serial port"), L.T("Local shell"), "RDP", "VNC", "FTP", L.T("Raw TCP") }, SelectedIndex = (int)(existing?.Kind ?? HostKind.Ssh), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "kind" };

        SerialSettings line = existing?.Serial ?? new SerialSettings();
        int[] dataBitChoices = [5, 6, 7, 8];
        ComboBox Choice(string[] items, int selected, string tag) => new() { ItemsSource = items, SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = tag };
        TextBox baud = Input(line.BaudRate.ToString(), tag: "baud");
        TextBox folder = Input(existing?.Kind is HostKind.Rdp or HostKind.Ftp ? null : existing?.Directory, tag: "folder");

        // A box of its own, so that the starting folder of a shell is never taken for a folder to share.
        TextBox shared = Input(existing?.Kind == HostKind.Rdp ? existing.Directory : null, tag: "shared-folder");
        Control sharedField = Field(L.T("Folder the remote desktop can see (empty for none)"), shared);
        var desktop = new DesktopFields(existing?.Desktop, open: existing?.Kind == HostKind.Rdp);
        Control desktopPart = desktop.Folded(shown: existing is { Kind: HostKind.Rdp, Desktop: not null });
        TextBlock vncNote = Label(L.T("VNC is not encrypted. Someone on the network in between can see the desktop and read what you type. If the computer has SSH, add it as an SSH server and open its VNC desktop from the menu of that server."));
        var ftpFields = new FtpFields(existing, port);
        TextBox variables = MultiLine(existing is null ? null : string.Join('\n', existing.Environment.Select(v => $"{v.Key}={v.Value}")), "environment");

        // A path reads from left to right in every language. In a window that is turned around, its first slash would stand at
        // its end.
        foreach (TextBox path in new[] { key, folder, shared }) path.FlowDirection = FlowDirection.LeftToRight;

        // The menu of the button for local shells has them all. Whoever adds one as a server wants it among those too, and
        // where there is no such button the list is the only place for it.
        CheckBox listed = Check(L.T("Show it in the server list too"), existing is null ? newKind != HostKind.Local : !existing.OnlyInMenu, "shell-in-list");
        listed.IsVisible = AppServices.LocalShells.Count > 0;
        var local = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Field(L.T("Starting folder (empty for your home folder)"), folder),
                Field(L.T("Environment variables (one per line: NAME=value)"), variables),
                listed,
            },
        };
        ComboBox dataBits = Choice(["5", "6", "7", "8"], Math.Max(0, Array.IndexOf(dataBitChoices, line.DataBits)), "data-bits");
        ComboBox parity = Choice([L.T("None"), L.T("Odd"), L.T("Even")],(int)line.Parity, "parity");
        ComboBox stopBits = Choice(["1", "2"], line.StopBits == 2 ? 1 : 0, "stop-bits");
        ComboBox flow = Choice([L.T("None"), L.T("Hardware (RTS/CTS)"), L.T("Software (XON/XOFF)")],(int)line.Flow, "flow");
        ComboBox enter = Choice(["CR", "LF", "CR+LF"], (int)line.Enter, "enter");
        CheckBox lineFeeds = Check(L.T("Show incoming LF as CR+LF"),line.LfToCrLf, "lf-crlf");
        CheckBox hexDump = Check(L.T("Show incoming data as a hex dump"),line.HexDump, "hex-dump");

        var frameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*,8,*") };
        Control[] frameFields = [Field(L.T("Data bits"), dataBits), Field(L.T("Parity"), parity), Field(L.T("Stop bits"), stopBits)];
        for (int i = 0; i < frameFields.Length; i++)
        {
            Grid.SetColumn(frameFields[i], i * 2);
            frameRow.Children.Add(frameFields[i]);
        }

        var serial = new StackPanel
        {
            Spacing = 12,
            Children = { Field(L.T("Baud rate"), baud), frameRow, Field(L.T("Flow control"), flow), Field(L.T("Enter key sends"), enter), lineFeeds, hexDump },
        };

        var agent = new InheritableCheck(L.T("Use the keys in the SSH agent"), existing?.UseAgent == true, "agent");

        // Not shown where there can be no ticket, but kept as it is: what was set on a computer comes back to it.
        var kerberos = new InheritableCheck(L.T("Log in with Kerberos (the ticket of your domain sign-in, or of kinit)"), existing?.UseKerberos == true, "kerberos");
        CheckBox forwardAgent = Check(L.T("Let the server use my SSH agent (agent forwarding)"), existing?.ForwardAgent == true, "forward-agent");
        CheckBox mcpCommands = Check(L.T("AI tools may run commands on this server"), existing?.AllowMcpCommands == true, "mcp-commands");

        (Control mcpNote, CheckBox mcpEverywhere) = McpSettingsNote(mcpCommands);
        CheckBox mcpFiles = Check(L.T("AI tools may send and receive files on this server"), existing?.AllowMcpFiles == true, "mcp-files");
        (Control mcpFilesNote, CheckBox mcpFilesEverywhere) = McpFilesSettingsNote(mcpFiles);
        (Control mcpRemotePart, CheckBox mcpRemote) = McpRemoteBox(mcpCommands, mcpFiles, existing?.AllowMcpRemote == true);
        CheckBox forwardX11 = Check(L.T("Show the server's graphical programs here (X11 forwarding)"), existing?.ForwardX11 == true, "forward-x11");
        var mosh = new InheritableCheck(L.T("Use Mosh, which survives sleep and changing networks (the server needs mosh-server)"), existing?.UseMosh == true, "mosh");
        CheckBox reconnect = Check(L.T("Reconnect automatically if the connection drops"),existing?.AutoReconnect ?? true, "reconnect");
        CheckBox logOutput = Check(L.T("Save the output of every session with this server to a file"), existing?.LogOutput == true, "log-output");
        CheckBox recordSessions = Check(L.T("Record every session with this server (asciinema)"), existing?.RecordSessions == true, "record-sessions");
        CheckBox shareConnection = Check(L.T("Open more terminals to this server over the connection already open (no second login; not with X11 forwarding)"), existing?.ShareConnection == true, "share-connection");
        TextBox keepAlive = Input(existing is { KeepAliveSeconds: > 0 } ? existing.KeepAliveSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, tag: "keep-alive");
        keepAlive.PlaceholderText = "20";
        string jumpNames = existing is null ? string.Empty : string.Join(", ", existing.JumpHosts.Select(id => allHosts.FirstOrDefault(h => h.Id == id)?.Name).OfType<string>());
        TextBox jumps = Input(jumpNames, tag: "jumps");
        TextBox forwards = MultiLine(existing is null ? null : string.Join('\n', existing.Forwards), "forwards");
        TextBox script = MultiLine(existing?.LoginScript, "script");
        TextBox remote = Input(existing?.RemoteCommand, tag: "remote");
        var terminal = new TerminalFields(existing, mosh.Box);

        // The same variables as a local profile's, asked of the server instead. They are kept in one place on the server entry.
        TextBox sshVariables = MultiLine(existing is null || existing.Kind != HostKind.Ssh ? null : string.Join('\n', existing.Environment.Select(v => $"{v.Key}={v.Value}")), "ssh-environment");

        Control jumpsField = Field(L.T("Jump hosts (in order, by saved name, separated by commas)"), jumps);
        Control forwardsField = Field(L.T("Port forwards (one per line: L 8080:localhost:80, R 9000:localhost:3000, D 1080)"), forwards);
        Control remoteField = Field(L.T("Remote command (runs instead of the shell)"), remote);
        Control keepAliveField = Field(L.T("Seconds between keep-alives on a quiet connection (empty for 20)"), keepAlive);
        Control sshVariablesField = Field(L.T("Environment variables to send (one per line: NAME=value; the server's AcceptEnv decides which it takes)"), sshVariables);
        var advanced = new StackPanel
        {
            Spacing = 12,
            IsVisible = existing is not null && (existing.UseAgent || (existing.UseKerberos && Kerberos.IsSupported) || existing.ForwardAgent || existing.AllowMcpCommands || existing.AllowMcpFiles || existing.ForwardX11 || existing.UseMosh || !existing.AutoReconnect || existing.JumpHosts.Count > 0 || existing.Forwards.Count > 0 || existing.LoginScript is not null || existing.RemoteCommand is not null || existing.Proxy is not null || (existing.Kind == HostKind.Ssh && existing.Environment.Count > 0) || existing.LogOutput || existing.RecordSessions || existing.KeepAliveSeconds > 0 || existing.ShareConnection || TerminalFields.AreSet(existing)),
            Children =
            {
                agent.Box,
                kerberos.Box,
                forwardAgent,
                forwardX11,
                mosh.Box,
                reconnect,
                logOutput,
                recordSessions,
                shareConnection,
                keepAliveField,
                terminal.View,
                mcpCommands,
                mcpNote,
                mcpFiles,
                mcpFilesNote,
                mcpRemotePart,
                jumpsField,
                proxy.View,
                forwardsField,
                Field(L.T("Login script (typed line by line after connecting)"), script),
                remoteField,
                sshVariablesField,
            },
        };
        var toggleAdvanced = new Button { Content = L.T("Advanced"), Padding = new Thickness(12, 4), HorizontalAlignment = HorizontalAlignment.Left, Tag = "advanced" };
        toggleAdvanced.Click += (_, _) => advanced.IsVisible = !advanced.IsVisible;

        void Fail(string message, bool inAdvanced)
        {
            error.Text = message;
            error.IsVisible = true;

            // It is at the foot of a form that scrolls, so it is brought into view once it has been laid out.
            Avalonia.Threading.Dispatcher.UIThread.Post(() => error.BringIntoView(), Avalonia.Threading.DispatcherPriority.Background);
            if (inAdvanced) advanced.IsVisible = true;
        }

        void Submit()
        {
            var chosen = (HostKind)kind.SelectedIndex;
            bool ssh = chosen == HostKind.Ssh;
            bool rdp = chosen == HostKind.Rdp;
            bool vnc = chosen == HostKind.Vnc;
            bool ftp = chosen == HostKind.Ftp;
            bool network = chosen is HostKind.Ssh or HostKind.Telnet or HostKind.Rdp or HostKind.Vnc or HostKind.Ftp;
            string host = address.Text?.Trim() ?? string.Empty;
            string account = user.Text?.Trim() ?? string.Empty;
            int number = 0;

            // Who logs in under this name is asked for no password, the same as with no name at all.
            if (ftp && account.Equals(AnyoneOverFtp, StringComparison.OrdinalIgnoreCase)) account = string.Empty;

            // A user name or a port left empty is fine where the identity or the group supplies one.
            ResolvedHost inherited = Inherited(withIdentity: true);
            bool portGiven = !string.IsNullOrWhiteSpace(port.Text);
            if (host.Length == 0 || (ssh && account.Length == 0 && inherited.User.Length == 0) || (rdp && account.Length == 0) || (network && portGiven && (!int.TryParse(port.Text, out number) || number is < 1 or > 65535)))
            {
                Fail(chosen switch
                {
                    HostKind.Ssh => L.T("An address, a user name and a valid port are required."),
                    HostKind.Rdp => L.T("An address, a user name and a valid port are required."),
                    HostKind.Telnet or HostKind.Vnc or HostKind.Ftp or HostKind.RawTcp => L.T("An address and a valid port are required."),
                    HostKind.Serial => L.T("A port name is required."),
                    _ => L.T("A command to run is required."),
                }, inAdvanced: false);
                return;
            }

            // Zero is "the group's port", and is only saved where a group really has one to give. Everywhere
            // else the usual port is written out, as it always was.
            if (network && !portGiven) number = rdp ? 3389 : vnc ? DesktopLogin.UsualVncPort : ftp ? ftpFields.UsualPort : !ssh ? 23 : inherited.PortFrom is null ? ConnectionResolver.DefaultSshPort : 0;

            ProxySettings? through = null;
            if (ssh && !proxy.TryRead(out through, out string proxyProblem))
            {
                Fail(proxyProblem, inAdvanced: true);
                return;
            }

            if (ssh && !oneTimeKey.TryRead(out string keyProblem))
            {
                Fail(keyProblem, inAdvanced: false);
                return;
            }

            SerialSettings? serialSettings = null;
            if (chosen == HostKind.Serial)
            {
                if (!int.TryParse(baud.Text, out int speed) || speed < 1)
                {
                    Fail(L.T("The baud rate must be a positive number."),inAdvanced: false);
                    return;
                }

                serialSettings = new SerialSettings
                {
                    BaudRate = speed,
                    DataBits = dataBitChoices[Math.Max(0, dataBits.SelectedIndex)],
                    Parity = (SerialParity)Math.Max(0, parity.SelectedIndex),
                    StopBits = stopBits.SelectedIndex == 1 ? 2 : 1,
                    Flow = (SerialFlow)Math.Max(0, flow.SelectedIndex),
                    Enter = (SerialEnter)Math.Max(0, enter.SelectedIndex),
                    LfToCrLf = lineFeeds.IsChecked == true,
                    HexDump = hexDump.IsChecked == true,
                    Unknown = existing?.Serial?.Unknown,
                };
            }

            string sharing = rdp ? shared.Text?.Trim() ?? string.Empty : string.Empty;
            if (OperatingSystem.IsWindows() && sharing.Length > 0 && !System.IO.Directory.Exists(sharing))
            {
                Fail(L.T("That folder does not exist."), inAdvanced: false);
                return;
            }

            var environment = new Dictionary<string, string>();
            string variableText = chosen switch
            {
                HostKind.Local => variables.Text ?? string.Empty,
                HostKind.Ssh => sshVariables.Text ?? string.Empty,
                _ => string.Empty,
            };
            foreach (string variable in variableText.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = variable.IndexOf('=');
                if (equals < 1)
                {
                    Fail(L.T("This is not a variable: {0}", variable), inAdvanced: chosen == HostKind.Ssh);
                    return;
                }

                environment[variable[..equals].Trim()] = variable[(equals + 1)..];
            }

            var jumpIds = new List<Guid>();
            foreach (string jumpName in ssh ? (jumps.Text ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [])
            {
                HostEntry? hop = allHosts.FirstOrDefault(h => h.Id != existing?.Id && h.Name.Equals(jumpName, StringComparison.CurrentCultureIgnoreCase));
                if (hop is null)
                {
                    Fail(L.T("Jump host not found: {0}", jumpName),inAdvanced: true);
                    return;
                }

                jumpIds.Add(hop.Id);
            }

            var parsedForwards = new List<PortForward>();
            foreach (string forwardLine in ssh ? (forwards.Text ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [])
            {
                if (PortForward.TryParse(forwardLine) is not PortForward forward)
                {
                    Fail(L.T("Could not read the port forward: {0}", forwardLine),inAdvanced: true);
                    return;
                }

                forward.Unknown = existing?.Forwards.Find(before => before.ToString() == forward.ToString())?.Unknown;
                parsedForwards.Add(forward);
            }

            if (!terminal.TryRead(chosen, out string? terminalType, out string? charset, out string terminalProblem))
            {
                Fail(terminalProblem, inAdvanced: true);
                return;
            }

            if (ssh) SwitchOnMcpInSettings(mcpCommands, mcpEverywhere);
            if (ssh) SwitchOnMcpFilesInSettings(mcpFiles, mcpFilesEverywhere);

            var entry = new HostEntry
            {
                Id = existing?.Id ?? Guid.NewGuid(),
                Kind = chosen,
                Name = string.IsNullOrWhiteSpace(name.Text) ? host : name.Text.Trim(),
                Address = host,
                Port = network ? number : 0,
                User = ssh || rdp || vnc || ftp ? account : string.Empty,
                KeyPath = !ssh || string.IsNullOrWhiteSpace(key.Text) ? null : key.Text.Trim(),
                IdentityId = ssh && identity.SelectedIndex > 0 ? identities[identity.SelectedIndex - 1].Id : null,
                GroupId = group.SelectedIndex >= 0 ? groups[group.SelectedIndex].Id : null,
                Tags = (tags.Text ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList(),
                Notes = string.IsNullOrWhiteSpace(notes.Text) ? null : notes.Text.Trim(),
                UseAgent = ssh && agent.Own,
                UseKerberos = ssh && kerberos.Own,
                ForwardAgent = ssh && forwardAgent.IsChecked == true,
                AllowMcpCommands = ssh && mcpCommands.IsChecked == true,
                AllowMcpFiles = ssh && mcpFiles.IsChecked == true,
                AllowMcpRemote = ssh && IsWidened(mcpRemote, mcpCommands, mcpFiles),
                ForwardX11 = ssh && forwardX11.IsChecked == true,
                UseMosh = ssh && mosh.Own,
                Proxy = through,

                // A shell that was closed has nothing to come back to, and a file pane connects again when it is next used.
                AutoReconnect = chosen is not (HostKind.Local or HostKind.Rdp or HostKind.Vnc or HostKind.Ftp) && reconnect.IsChecked == true,
                JumpHosts = jumpIds,
                Forwards = parsedForwards,
                LoginScript = string.IsNullOrWhiteSpace(script.Text) ? null : script.Text.Trim(),
                RemoteCommand = !ssh || string.IsNullOrWhiteSpace(remote.Text) ? null : remote.Text.Trim(),
                Serial = serialSettings,
                Directory = rdp ? (sharing.Length == 0 ? null : sharing) : ftp ? ftpFields.Folder : chosen != HostKind.Local || string.IsNullOrWhiteSpace(folder.Text) ? null : folder.Text.Trim(),
                Environment = environment,
                OnlyInMenu = chosen == HostKind.Local && listed.IsChecked != true,
                LogOutput = logOutput.IsChecked == true,
                RecordSessions = recordSessions.IsChecked == true,
                ShareConnection = ssh && shareConnection.IsChecked == true,
                KeepAliveSeconds = ssh && int.TryParse(keepAlive.Text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int seconds) ? Math.Clamp(seconds, 0, 3600) : 0,
                TerminalType = terminalType,
                Charset = ftp ? ftpFields.Charset : charset,
                Ftp = ftp ? ftpFields.Read() : null,

                // A server has a desktop too, which is reached through it. What was chosen for that is not in this form.
                Desktop = rdp ? desktop.Read() : ssh ? existing?.Desktop : null,

                // Nothing the form could show, and nothing it should lose.
                Unknown = existing?.Unknown,
            };

            if (chosen == HostKind.RawTcp && !RawTcpEndpoint.TryApply(entry, port.Text, name.Text))
            {
                Fail(L.T("An address and a valid port are required."), inAdvanced: false);
                return;
            }

            // First of those that go into the vault, because these can fail: the form then stays open with nothing
            // half saved.
            if (!oneTimeKey.Store(entry.Id, ssh, out string vaultProblem))
            {
                Fail(vaultProblem, inAdvanced: false);
                return;
            }

            // An empty box keeps whatever is there already, as in the keychain.
            if (TakesPassword() && password.Text is { Length: > 0 } typed)
            {
                Guid place = ServerSecrets.PasswordId(entry);
                if (vault.Get(place) != typed) vault.Set(place, typed);

                // A vault that has been locked in the meantime takes nothing and says nothing.
                if (vault.Get(place) != typed)
                {
                    Fail(L.T("The password could not be saved, because the vault is locked."), inAdvanced: false);
                    return;
                }
            }

            proxy.Store(entry.Id, through);
            result.TrySetResult(entry);
        }

        save.Click += (_, _) => Submit();
        cancel.Click += (_, _) => result.TrySetResult(null);
        foreach (TextBox box in new[] { name, address, port, user, key, password, tags, jumps, remote, baud }) SubmitOnEnter(box, Submit);
        oneTimeKey.OnEnter(Submit);
        ftpFields.SubmitWith(Submit);
        FocusWhenShown(name);

        var addressRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,90") };
        StackPanel addressField = Field(L.T("Address"), address);
        Control portField = Field(L.T("Port"), port);
        Grid.SetColumn(portField, 2);
        addressRow.Children.Add(addressField);
        addressRow.Children.Add(portField);
        Control identityField = Field(L.T("Identity"), identity);
        Control userField = Field(L.T("User name"), user);
        Control keyField = Field(L.T("Private key file (optional)"), key);
        StackPanel passwordField = Field(L.T("Password (saved for this server)"), password);
        Control groupField = Field(L.T("Group"), group);
        Control tagsField = Field(L.T("Tags (separated by commas)"), tags);
        Control notesField = Field(L.T("Notes (for you to read; nothing in them is sent to the server)"), notes);

        // What an SSH server with these choices would connect with if it said nothing itself: with the identity
        // picked here, or without it, which is what the first entry of the identity list has to show.
        ResolvedHost Inherited(bool withIdentity) => ConnectionResolver.Resolve(
            new HostEntry
            {
                Id = existing?.Id ?? Guid.Empty,
                Kind = HostKind.Ssh,
                Port = 0,
                GroupId = group.SelectedIndex >= 0 ? groups[group.SelectedIndex].Id : null,
                IdentityId = withIdentity && identity.SelectedIndex > 0 ? identities[identity.SelectedIndex - 1].Id : null,

                // A key file of the server's own keeps the group's identity out, and with it that identity's user name.
                KeyPath = withIdentity && !string.IsNullOrWhiteSpace(key.Text) ? key.Text.Trim() : null,
            },
            library);

        bool HasKeyFile() => (HostKind)kind.SelectedIndex == HostKind.Ssh && !string.IsNullOrWhiteSpace(key.Text);

        // Whether the server logs in with something of its own that the box can hold. Not where an identity brings the
        // password or the key, and not for a Localtonet device, where the same place keeps its access key.
        bool TakesPassword()
        {
            var chosen = (HostKind)kind.SelectedIndex;
            if (!vaultReady || existing?.Localtonet == true || chosen is not (HostKind.Ssh or HostKind.Rdp or HostKind.Vnc or HostKind.Ftp)) return false;
            return chosen != HostKind.Ssh || Inherited(withIdentity: true).Identity is not { } used || IdentitySecret.Read(vault.Get(used.Id)) is not { IsEmpty: false };
        }

        void ShowPassword()
        {
            var chosen = (HostKind)kind.SelectedIndex;
            bool keyFile = HasKeyFile();
            bool same = existing is null
                || (ServerSecrets.PasswordId(new HostEntry { Id = existing.Id, Kind = chosen }) == ServerSecrets.PasswordId(existing)
                    && keyFile == (existing.Kind == HostKind.Ssh && existing.KeyPath is not null));

            // One that the eye has put into the box goes with what it was saved for. What was typed stays.
            if (samePlace && !same && password.Text == savedPassword) password.Text = null;
            samePlace = same;

            password.PlaceholderText = same && !string.IsNullOrEmpty(savedPassword) ? L.T("Saved. Leave empty to keep it.") : null;
            ((TextBlock)passwordField.Children[0]).Text = keyFile ? L.T("Passphrase of the key (optional)") : L.T("Password (saved for this server)");
            passwordField.IsVisible = TakesPassword();
        }

        key.TextChanged += (_, _) => ShowPassword();

        // Shows, in the fields a server may leave empty, what then applies and which group it comes from.
        bool showingInherited = false;
        void ShowInherited()
        {
            if (showingInherited) return;
            showingInherited = true;

            ResolvedHost fromGroup = Inherited(withIdentity: false);
            int chosenIdentity = identity.ItemsSource is null ? identityIndex : Math.Max(0, identity.SelectedIndex);
            identity.ItemsSource = identities.Select(i => i.Name)
                .Prepend(fromGroup.Identity is null ? L.T("None (enter below)") : FromGroup(fromGroup.Identity.Name, fromGroup.IdentityFrom))
                .ToList();
            identity.SelectedIndex = chosenIdentity;

            ResolvedHost applies = Inherited(withIdentity: true);
            bool ssh = (HostKind)kind.SelectedIndex == HostKind.Ssh;
            bool own = identity.SelectedIndex > 0;

            // An identity stands in for the key file and the password, and for the user name when it has one.
            bool rdp = (HostKind)kind.SelectedIndex == HostKind.Rdp;
            bool vnc = (HostKind)kind.SelectedIndex == HostKind.Vnc;
            bool ftp = (HostKind)kind.SelectedIndex == HostKind.Ftp;
            userField.IsVisible = rdp || vnc || ftp || (ssh && !(own && identities[identity.SelectedIndex - 1].User.Length > 0));
            keyField.IsVisible = ssh && !own;
            user.PlaceholderText = rdp ? "DOMAIN\\user" : vnc ? L.T("Only for a Mac") : ftp ? AnyoneOverFtp : applies.User.Length == 0 ? null : FromGroup(applies.User, applies.UserFrom);
            port.PlaceholderText = rdp ? "3389" : vnc ? "5900" : ftp ? ftpFields.UsualPort.ToString(System.Globalization.CultureInfo.InvariantCulture) : ssh ? FromGroup(applies.Port.ToString(), applies.PortFrom) : "23";
            if ((HostKind)kind.SelectedIndex == HostKind.RawTcp) port.PlaceholderText = null;
            jumps.PlaceholderText = applies.JumpHosts.Count == 0 ? null : FromGroup(JumpHostNames(applies.JumpHosts, allHosts), applies.JumpHostsFrom);
            agent.ShowInherited(fromGroup.AgentFrom);
            kerberos.ShowInherited(fromGroup.KerberosFrom);
            mosh.ShowInherited(fromGroup.MoshFrom);
            proxy.SetInherited(fromGroup.Proxy is { } inheritedProxy
                ? FromGroup(inheritedProxy.Kind switch
                {
                    ProxyKind.Command => inheritedProxy.Command ?? string.Empty,
                    ProxyKind.Http => $"HTTP CONNECT {inheritedProxy.Host}:{inheritedProxy.Port}",
                    _ => $"SOCKS5 {inheritedProxy.Host}:{inheritedProxy.Port}",
                }, fromGroup.ProxyFrom)
                : null);

            ShowPassword();
            showingInherited = false;
        }

        group.SelectionChanged += (_, _) => ShowInherited();
        identity.SelectionChanged += (_, _) => ShowInherited();
        agent.Box.IsCheckedChanged += (_, _) => ShowInherited();
        kerberos.Box.IsCheckedChanged += (_, _) => ShowInherited();
        mosh.Box.IsCheckedChanged += (_, _) => ShowInherited();

        // Where it stands in the list and how it is found there, for what is in the list.
        void ShowPlace() => groupField.IsVisible = tagsField.IsVisible = notesField.IsVisible = (HostKind)kind.SelectedIndex != HostKind.Local || listed.IsChecked == true;
        listed.IsCheckedChanged += (_, _) => ShowPlace();

        // Shows the fields that mean something for the chosen kind of connection.
        void ShowKind()
        {
            var chosen = (HostKind)kind.SelectedIndex;
            bool ssh = chosen == HostKind.Ssh;
            bool rdp = chosen == HostKind.Rdp;
            bool vnc = chosen == HostKind.Vnc;
            bool ftp = chosen == HostKind.Ftp;
            bool network = chosen is HostKind.Ssh or HostKind.Telnet or HostKind.Rdp or HostKind.Vnc or HostKind.Ftp or HostKind.RawTcp;

            // Nothing under Advanced means anything to a desktop, or where there are only files.
            toggleAdvanced.IsVisible = !rdp && !vnc && !ftp;
            if (rdp || vnc || ftp) advanced.IsVisible = false;

            IReadOnlyList<string> ports = chosen == HostKind.Serial ? SerialTransport.PortNames() : [];
            ((TextBlock)addressField.Children[0]).Text = chosen switch
            {
                HostKind.Serial => ports.Count == 0 ? L.T("Port (for example COM3 or /dev/ttyUSB0)") : L.T("Port (on this computer: {0})", string.Join(", ", ports)),
                HostKind.Local => L.T("Command (for example C:\\msys64\\usr\\bin\\bash.exe --login -i)"),
                _ => L.T("Address"),
            };
            Grid.SetColumnSpan(addressField, network ? 1 : 3);
            portField.IsVisible = network;
            identityField.IsVisible = ssh;
            oneTimeKey.View.IsVisible = ssh;
            serial.IsVisible = chosen == HostKind.Serial;
            desktopPart.IsVisible = rdp;
            sharedField.IsVisible = rdp && OperatingSystem.IsWindows();
            vncNote.IsVisible = vnc;
            ftpFields.View.IsVisible = ftp;
            local.IsVisible = chosen == HostKind.Local;
            agent.Box.IsVisible = forwardAgent.IsVisible = mcpCommands.IsVisible = mcpFiles.IsVisible = forwardX11.IsVisible = mosh.Box.IsVisible = jumpsField.IsVisible = forwardsField.IsVisible = remoteField.IsVisible = proxy.View.IsVisible = ssh;
            kerberos.Box.IsVisible = ssh && Kerberos.IsSupported;
            reconnect.IsVisible = chosen != HostKind.Local;
            terminal.ShowFor(chosen);
            ShowPlace();

            // The user name and key fields are shown or hidden there, by the kind and by the identity together.
            ShowInherited();
        }

        if (existing is null) kind.SelectedIndex = (int)newKind;
        var rawTcp = new RawTcpFields((HostKind)kind.SelectedIndex, port, script,
            shareConnection, keepAliveField, sshVariablesField, mcpNote, mcpFilesNote, mcpRemotePart);
        kind.SelectionChanged += (_, _) =>
        {
            bool restored = rawTcp.SwitchTo((HostKind)kind.SelectedIndex);
            // The port follows the kind only while it is still another kind's usual one.
            if (!restored && port.Text is ("22" or "23" or "3389" or "5900" or "21" or "990"))
                port.Text = (HostKind)kind.SelectedIndex switch { HostKind.Ssh => "22", HostKind.Telnet => "23", HostKind.Rdp => "3389", HostKind.Vnc => "5900", HostKind.Ftp => ftpFields.UsualPort.ToString(System.Globalization.CultureInfo.InvariantCulture), _ => port.Text };
            ShowKind();
        };
        ftpFields.Changed += () =>
        {
            ftpFields.FollowPort();
            ShowInherited();
        };
        ShowKind();

        return Frame(
            existing is { Kind: HostKind.Local } ? L.T("Edit") : existing is not null ? L.T("Edit server") : newKind == HostKind.Local ? L.T("Add a shell of your own") : L.T("Add server"),
            new ScrollViewer
            {
                MaxHeight = 500,
                Margin = ScrollOutset,
                Content = new StackPanel
                {
                    Margin = ScrollInset,
                    Spacing = 12,
                    Children =
                    {
                        Field(L.T("Type"), kind),
                        Field(L.T("Name"), name),
                        addressRow,
                        rawTcp.View,
                        identityField,
                        userField,
                        keyField,
                        passwordField,
                        oneTimeKey.View,
                        serial,
                        local,
                        sharedField,
                        vncNote,
                        ftpFields.View,
                        groupField,
                        tagsField,
                        notesField,
                        toggleAdvanced,
                        advanced,
                        desktopPart,
                        error,
                    },
                },
            },
            cancel,
            save);
    });

    /// <summary>Lets the user change the settings in place. Returns true if they were saved.</summary>
    /// <param name="settings">The settings to change.</param>
    /// <param name="connectAiTool">Told when the user wants to go on to connecting an AI tool, which saves as well.</param>
    /// <param name="vaultPassword">Told when the user wants to go on to the vault's password, which saves as well.</param>
    public Task<bool> EditSettingsAsync(AppSettings settings, Action? connectAiTool = null, Action? vaultPassword = null, IReadOnlyList<HostEntry>? ownShells = null) => Enqueue(false, result =>
    {
        var themes = TerminalTheme.All.Select(t => t.Name).ToList();

        // A theme chosen on another device and not on this one, as an imported one is until it is imported here too,
        // stays in the list, so that saving the settings here does not put another in its place for every device.
        foreach (string chosen in new[] { settings.Theme, settings.LightTheme })
            if (chosen is { Length: > 0 } && !themes.Contains(chosen)) themes.Add(chosen);
        var theme = new ComboBox { ItemsSource = themes, SelectedIndex = Math.Max(0, themes.IndexOf(settings.Theme)), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "theme" };

        // The first choice follows the operating system. Each language is listed under its own name.
        var languageNames = new List<string> { L.T("Same as the system") };
        languageNames.AddRange(L.Languages.Select(l => l.Name));
        int currentLanguage = settings.Language is null ? 0 : 1 + Math.Max(0, L.Languages.ToList().FindIndex(l => l.Code == settings.Language));
        var language = new ComboBox { ItemsSource = languageNames, SelectedIndex = currentLanguage, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "language" };
        TextBox size = Input(settings.FontSize.ToString(System.Globalization.CultureInfo.InvariantCulture), tag: "size");

        // The font that comes with Elio leads the list and stands for no choice at all. A font chosen on another
        // computer and missing on this one stays in the list, so that saving the settings here does not lose it.
        List<string> fonts = [];
        var font = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "font" };
        void ListFonts(IReadOnlyList<string> installed, string? chosen)
        {
            fonts = [L.T("{0} (comes with Elio)", "JetBrains Mono"), .. installed];
            if (chosen is { Length: > 0 } && !fonts.Contains(chosen, StringComparer.OrdinalIgnoreCase)) fonts.Add(chosen);
            font.ItemsSource = fonts;
            font.SelectedIndex = chosen is { Length: > 0 } ? Math.Max(0, fonts.FindIndex(1, f => f.Equals(chosen, StringComparison.OrdinalIgnoreCase))) : 0;
        }

        // The installed ones may take a while to be found the first time. The settings do not wait for them. They are
        // added when they are there, or when the list is opened, which then waits, so that nobody sees half of it.
        Task<IReadOnlyList<string>> installedFonts = InstalledFonts();
        bool allFonts = installedFonts.IsCompleted;
        ListFonts(allFonts ? installedFonts.Result : [], settings.FontFamily);
        if (!allFonts)
        {
            font.DropDownOpened += (_, _) => AddInstalledFonts();
            installedFonts.ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(AddInstalledFonts), TaskScheduler.Default);
        }

        void AddInstalledFonts()
        {
            if (allFonts) return;
            allFonts = true;
            ListFonts(installedFonts.Result, font.SelectedIndex > 0 ? fonts[font.SelectedIndex] : null);
        }

        TextBox scrollback = Input(settings.ScrollbackLines.ToString(System.Globalization.CultureInfo.InvariantCulture), tag: "scrollback");
        CheckBox ligatures = Check(L.T("Use font ligatures"), settings.Ligatures, "ligatures");
        var look = new TerminalLookFields(settings);
        CheckBox restore = Check(L.T("Restore tabs at startup"), settings.RestoreSessions, "restore");
        CheckBox closeEnded = Check(L.T("Close a terminal when its shell ends, for example with exit or Ctrl+D"), settings.CloseWhenShellEnds, "close-ended");

        // A phone has no window to close, and its system decides when the app goes.
        CheckBox confirmClose = Check(L.T("Ask before closing a window that has connections open or programs running"), settings.ConfirmClose, "confirm-close");
        confirmClose.IsVisible = !AppServices.MobileLayout;

        // Only Android ends an app that is out of sight and offers a way to ask it not to.
        CheckBox keepConnections = Check(L.T("Keep connections open while another app is in front (a notification shows for as long as they are)"), settings.KeepConnectionsInBackground, "keep-connections");
        keepConnections.IsVisible = OperatingSystem.IsAndroid();

        // Offered where there is a way to show one. A phone has none, and is sent none.
        CheckBox systemNotifications = Check(L.T("Show a system notification for a bell, a finished task or a watched word while Elio is not in front"), settings.SystemNotifications, "system-notifications");
        systemNotifications.IsVisible = AppServices.ShowNotification is not null;
        CheckBox showLocaltonet = Check(L.T("Show Localtonet in the server list"), settings.ShowLocaltonet, "show-localtonet");
        CheckBox copyWithF5 = Check(L.T("F5 copies files to the other side, as in Norton Commander (Ctrl+R refreshes)"), settings.CopyFilesWithF5, "copy-f5");
        copyWithF5.IsVisible = !AppServices.MobileLayout;
        CheckBox copy = Check(L.T("Copy on select"), settings.CopyOnSelect, "copy");
        var rightClick = new ComboBox { ItemsSource = new List<string> { L.T("Show the menu"), L.T("Paste"), L.T("Copy the selection, or paste when nothing is selected") }, SelectedIndex = (int)RightClickRules.Of(settings), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "right-click" };
        CheckBox programsCopy = Check(L.T("Let programs in a terminal, such as vim or tmux on a server, copy to this device's clipboard"), settings.ProgramsMayCopy, "programs-copy");
        CheckBox light = Check(L.T("Light interface (applies after a restart)"), settings.LightInterface, "light");
        CheckBox followSystem = Check(L.T("Switch theme when the system goes light or dark"), settings.FollowSystemTheme, "follow-system");
        var lightTheme = new ComboBox { ItemsSource = themes, SelectedIndex = Math.Max(0, themes.IndexOf(settings.LightTheme)), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "light-theme" };
        CheckBox groupTabs = Check(L.T("Keep tabs of the same repository together"), settings.GroupTabsByRepository, "group-tabs");
        TextBox shareServer = Input(settings.ShareServer, tag: "share-server");
        shareServer.PlaceholderText = AppServices.Sync.RelayServer.ToString();
        // The first one found stands for no choice at all. One chosen on another computer and missing on this one is
        // shown as that too, and stays chosen unless another is picked here.
        List<HostEntry> shells = [.. AppServices.LocalShells, .. ownShells ?? []];
        int shownShell = Math.Max(0, shells.FindIndex(shell => shell.Id == settings.DefaultShell));
        var defaultShell = new ComboBox { ItemsSource = shells.Select(shell => shell.Name).ToList(), SelectedIndex = shownShell, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "default-shell" };
        Control defaultShellField = Field(L.T("Default local shell"), defaultShell);
        defaultShellField.IsVisible = AppServices.LocalShells.Count > 0;
        CheckBox keepShells = Check(L.T("Keep local shells running when Elio closes, and pick them up again"), settings.KeepShellsRunning, "keep-shells");
        CheckBox suggestions = Check(L.T("Suggest commands typed before while typing (Right arrow accepts, Alt with Up or Down chooses)"), settings.SuggestCommands, "suggestions");
        CheckBox seedSuggestions = Check(L.T("Start suggestions from the shell's own history file"), settings.SeedSuggestionsFromShellHistory, "seed-suggestions");
        CheckBox highlightCommands = Check(L.T("Color the command while it is typed"), settings.HighlightCommands, "highlight-commands");
        CheckBox highlightUnknown = Check(L.T("Show commands that cannot be found in red (aliases and functions are not known, and show red too)"), settings.HighlightUnknownCommands, "highlight-unknown");
        // Opening with the system's program is only offered where programs can be started.
        List<string> fileActions = [L.T("Download"), L.T("Edit")];
        if (!AppServices.MobileLayout && !OperatingSystem.IsBrowser()) fileActions.Add(L.T("Open (programs and unknown files are downloaded instead)"));
        var doubleClick = new ComboBox { ItemsSource = fileActions, SelectedIndex = Math.Min((int)settings.FileDoubleClick, fileActions.Count - 1), HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "file-double-click" };
        CheckBox filesBeside = Check(L.T("Open the file panel beside a new SSH terminal"), settings.OpenFilesWithTerminal, "files-beside");
        filesBeside.IsVisible = !AppServices.MobileLayout;
        TextBox editor = Input(settings.EditorCommand, tag: "editor");
        editor.PlaceholderText = L.T("A program's path or name, such as {0} or {1}", "code", @"C:\Program Files\Notepad++\notepad++.exe");

        // A phone gets its versions from the store, so nothing is asked there and there is nothing to turn off.
        CheckBox updates = Check(L.T("Check for new versions when Elio starts"), settings.CheckForUpdates, "updates");
        updates.IsVisible = !AppServices.MobileLayout;
        Vault vault = AppServices.Vault;
        // A vault with a password of its own is not put behind Windows Hello as well: one lock at a time.
        bool helloOffered = OperatingSystem.IsWindows() && vault.HelloSupported && !vault.PasswordEnabled && (vault.HelloEnabled || WindowsHelloProtector.IsAvailable());
        CheckBox hello = Check(L.T("Ask for Windows Hello before saved passwords are used"), helloOffered && vault.HelloEnabled, "hello");
        hello.IsVisible = helloOffered;

        // Only where the device can check who is holding it. The setting is not written here: it changes only
        // after that check has succeeded, which happens once the dialog is out of its way.
        CheckBox lockApp = Check(L.T("Lock Elio with this device's fingerprint, face or passcode"), settings.LockApp, "lock-app");
        lockApp.IsVisible = AppServices.Authenticate is not null;
        CheckBox earlierStates = Check(L.T("Keep earlier states of servers and saved passwords on this device, to go back to after a mistake"), settings.KeepEarlierStates, "earlier-states");
        CheckBox mcp = Check(L.T("Let AI tools connected with \"elio --mcp\" run commands on your servers"), settings.McpRunCommands, "mcp");
        CheckBox mcpFiles = Check(L.T("Let AI tools connected with \"elio --mcp\" send files from this computer to your servers and save files from them here"), settings.McpTransferFiles, "mcp-files");
        CheckBox mcpRelay = Check(L.T("Let AI tools that run elsewhere, such as Claude on the web, reach Elio through a server while it is open"), settings.McpRelayEnabled, "mcp-relay");
        TextBox mcpRelayServer = Input(settings.McpRelayServer, tag: "mcp-relay-server");
        Control mcpRelayDetails = McpRelayDetails(mcpRelay, mcpRelayServer);
        CheckBox mcpHttp = Check(L.T("Let AI tools reach Elio over HTTP at an address on this device, for a tunnel of your own"), settings.McpHttpEnabled, "mcp-http");
        TextBox mcpPort = Input(settings.McpHttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture), tag: "mcp-http-port");
        CheckBox mcpNetwork = Check(L.T("Take connections from other devices on the network too, not only from this one"), settings.McpHttpAllInterfaces, "mcp-http-network");
        Control mcpHttpDetails = McpHttpDetails(mcpHttp, mcpPort, mcpNetwork);

        // A page in a browser is the web version itself, and serves nothing.
        CheckBox web = Check(L.T("Use Elio in a web browser (downloads the web version the first time)"), settings.WebEnabled, "web");
        TextBox webPort = Input(settings.WebPort.ToString(System.Globalization.CultureInfo.InvariantCulture), tag: "web-port");
        TextBox webNames = Input(settings.WebPublicHosts, tag: "web-names");
        CheckBox webPrograms = Check(L.T("Let browsers open shells and run proxy commands on this computer"), settings.WebRunsPrograms, "web-programs");
        Control webDetails = WebDetails(web, webPort, webNames, webPrograms);
        web.IsVisible = !OperatingSystem.IsBrowser();
        if (OperatingSystem.IsBrowser()) webDetails.IsVisible = false;

        // Asked of the operating system each time, since another program may have taken the links over since.
        ILinkRegistration? links = AppServices.Links;
        bool linksWereOurs = links?.IsRegistered == true;
        CheckBox openLinks = Check(L.T("Open ssh:// and elio:// links with Elio"), linksWereOurs, "open-links");
        openLinks.IsVisible = links is not null;
        TextBox summon = Input(settings.SummonKey, tag: "summon");
        CheckBox fromTop = Check(L.T("Drop the window down from the top of the screen"), settings.SummonFromTop, "summon-top");
        string originalHighlights = string.Join('\n', settings.Highlights.Select(FormatHighlight));
        TextBox highlights = MultiLine(originalHighlights, "highlights");
        var output = new OutputHighlightFields(settings, highlights, theme, lightTheme, followSystem);
        TextBox triggers = MultiLine(string.Join('\n', settings.Triggers), "triggers");
        Button save = MakeButton(L.T("Save"), primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);

        void Submit(Action? next = null)
        {
            string? highlightProblem = output.StoreIfValid(settings);
            next?.Invoke();
            settings.Theme = themes[Math.Max(0, theme.SelectedIndex)];
            settings.Language = language.SelectedIndex <= 0 ? null : L.Languages[language.SelectedIndex - 1].Code;
            // A comma is how many languages write 14.5, and read as it stands it would make that 145.
            if (double.TryParse(size.Text?.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed)) settings.FontSize = Math.Clamp(parsed, 8, 32);
            settings.FontFamily = font.SelectedIndex > 0 ? fonts[font.SelectedIndex] : null;

            // Only the digits count, so that 10,000 and 10.000 and 10 000 all mean the same number of lines.
            if (int.TryParse(new string((scrollback.Text ?? string.Empty).Where(char.IsAsciiDigit).Take(9).ToArray()), out int lines)) settings.ScrollbackLines = Math.Clamp(lines, AppSettings.MinScrollbackLines, AppSettings.MaxScrollbackLines);
            settings.Ligatures = ligatures.IsChecked == true;
            look.Store(settings);
            settings.RestoreSessions = restore.IsChecked == true;
            settings.CloseWhenShellEnds = closeEnded.IsChecked == true;
            settings.ConfirmClose = confirmClose.IsChecked == true;
            settings.KeepConnectionsInBackground = keepConnections.IsChecked == true;
            settings.SystemNotifications = systemNotifications.IsChecked == true;
            settings.ShowLocaltonet = showLocaltonet.IsChecked == true;
            settings.CopyFilesWithF5 = copyWithF5.IsChecked == true;
            settings.CopyOnSelect = copy.IsChecked == true;
            RightClickRules.Set(settings, (RightClickAction)Math.Max(0, rightClick.SelectedIndex));
            settings.ProgramsMayCopy = programsCopy.IsChecked == true;
            settings.LightInterface = light.IsChecked == true;
            settings.FollowSystemTheme = followSystem.IsChecked == true;
            settings.LightTheme = themes[Math.Max(0, lightTheme.SelectedIndex)];
            settings.SummonKey = string.IsNullOrWhiteSpace(summon.Text) ? null : summon.Text.Trim();
            settings.SummonFromTop = fromTop.IsChecked == true;
            settings.McpRunCommands = mcp.IsChecked == true;
            settings.McpTransferFiles = mcpFiles.IsChecked == true;
            settings.McpRelayEnabled = mcpRelay.IsChecked == true;
            settings.McpRelayServer = string.IsNullOrWhiteSpace(mcpRelayServer.Text) ? null : mcpRelayServer.Text.Trim();
            settings.McpHttpEnabled = mcpHttp.IsChecked == true;
            settings.McpHttpPort = McpHttpHost.ParsePort(mcpPort.Text) ?? settings.McpHttpPort;
            settings.McpHttpAllInterfaces = mcpNetwork.IsChecked == true;
            settings.WebEnabled = web.IsChecked == true;
            settings.WebPort = McpHttpHost.ParsePort(webPort.Text) ?? settings.WebPort;
            settings.WebPublicHosts = string.IsNullOrWhiteSpace(webNames.Text) ? null : webNames.Text.Trim();
            settings.WebRunsPrograms = webPrograms.IsChecked == true;
            settings.GroupTabsByRepository = groupTabs.IsChecked == true;
            settings.ShareServer = string.IsNullOrWhiteSpace(shareServer.Text) ? null : shareServer.Text.Trim();
            if (defaultShell.SelectedIndex >= 0 && defaultShell.SelectedIndex != shownShell) settings.DefaultShell = defaultShell.SelectedIndex == 0 ? null : shells[defaultShell.SelectedIndex].Id;
            settings.KeepShellsRunning = keepShells.IsChecked == true;
            settings.SuggestCommands = suggestions.IsChecked == true;
            settings.SeedSuggestionsFromShellHistory = seedSuggestions.IsChecked == true;
            settings.HighlightCommands = highlightCommands.IsChecked == true;
            settings.HighlightUnknownCommands = highlightUnknown.IsChecked == true;
            settings.EditorCommand = (editor.Text ?? string.Empty).Trim();
            settings.FileDoubleClick = (FileDoubleClickAction)Math.Max(0, doubleClick.SelectedIndex);
            settings.OpenFilesWithTerminal = filesBeside.IsChecked == true;
            settings.CheckForUpdates = updates.IsChecked == true;
            if (helloOffered && (hello.IsChecked == true) != vault.HelloEnabled) _ = ChangeHelloAsync(vault, hello.IsChecked == true);
            if (lockApp.IsVisible && (lockApp.IsChecked == true) != settings.LockApp) _ = ChangeLockAsync(lockApp.IsChecked == true);
            if ((earlierStates.IsChecked == true) != settings.KeepEarlierStates) _ = ChangeEarlierStatesAsync(earlierStates.IsChecked == true);
            if (links is not null && (openLinks.IsChecked == true) != linksWereOurs) _ = ChangeLinksAsync(links, openLinks.IsChecked == true);
            if (highlights.Text != originalHighlights) settings.Highlights = ReadHighlights(highlights);
            settings.Triggers = (triggers.Text ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
            result.TrySetResult(true);
            if (highlightProblem is not null) _ = ShowMessageAsync(L.T("Output highlighting"), highlightProblem);
        }

        save.Click += (_, _) => Submit();
        Button connectAi = MakeButton(L.T("Save and connect an AI tool…"), primary: false);
        connectAi.HorizontalAlignment = HorizontalAlignment.Left;
        connectAi.IsVisible = connectAiTool is not null;
        connectAi.Tag = "connect-ai";
        connectAi.Click += (_, _) => Submit(connectAiTool);
        cancel.Click += (_, _) => result.TrySetResult(false);

        // A phone keeps an app's files to itself.
        StackPanel data = DataFolder(vault, () => Submit(vaultPassword));
        data.IsVisible = !AppServices.MobileLayout;

        var rows = new StackPanel { Margin = ScrollInset, Spacing = 12, Children = { new TextBlock { Text = L.T("Elio {0}", UpdateCheck.RunningText), FontSize = 12, Foreground = ElioColors.TextMuted, Tag = "version" }, Field(L.T("Language (applies after a restart)"), language), Field(L.T("Theme"), theme), followSystem, Field(L.T("Theme while the system is light"), lightTheme), Field(L.T("Font"), font), Field(L.T("Font size"), size), light, ligatures, look.View, Field(L.T("Lines of output a terminal keeps to scroll back through (for terminals opened from now on)"), scrollback), restore, closeEnded, confirmClose, keepConnections, systemNotifications, updates, copy, Field(L.T("Right click"), rightClick), programsCopy, groupTabs, showLocaltonet, defaultShellField, keepShells, suggestions, seedSuggestions, highlightCommands, highlightUnknown, data, hello, lockApp, earlierStates, openLinks, filesBeside, copyWithF5, Field(L.T("Double-click on a server's file"), doubleClick), Field(L.T("Editor for remote files (empty for the system's)"), editor), Field(L.T("Server that passes shared terminals along (empty uses the sync server)"), shareServer), Field(L.T("Key that shows or hides the window from anywhere (for example Ctrl+Oem3, applies after a restart)"), summon), fromTop, mcp, mcpFiles, connectAi, mcpRelay, mcpRelayDetails, mcpHttp, mcpHttpDetails, web, webDetails, output.View, Field(L.T("Tell me when the output shows (one word or regular expression per line, for new terminals; \"pattern => text\" types the text and Enter instead)"), triggers) } };

        // In a browser these are the serving program's to set, or are about a device and its system.
        if (OperatingSystem.IsBrowser())
        {
            Control?[] elsewhere =
            [
                systemNotifications, updates, keepShells, showLocaltonet, data, hello, lockApp, earlierStates, openLinks, summon.Parent as Control, fromTop, editor.Parent as Control, seedSuggestions,
                shareServer.Parent as Control, mcp, mcpFiles, connectAi, mcpRelay, mcpRelayDetails, mcpHttp, mcpHttpDetails, web, webDetails, keepConnections,
            ];
            foreach (Control row in elsewhere.OfType<Control>()) rows.Children.Remove(row);
        }

        return Frame(L.T("Settings"), new ScrollViewer { MaxHeight = 520, Margin = ScrollOutset, Content = rows }, cancel, save);
    });

    /// <summary>
    /// What goes with the switch for AI tools that come through a server, shown while it is ticked: the address to give the
    /// tool, whether Elio is connected, which server it is, and what that server gets to see.
    /// </summary>
    private Control McpRelayDetails(CheckBox enabled, TextBox server)
    {
        var address = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 12, Tag = "mcp-relay-address" };
        Avalonia.Automation.AutomationProperties.SetName(address, L.T("Address for the AI tool"));
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Tag = "mcp-relay-status" };
        Button renew = MakeButton(L.T("New secret"), primary: false);
        ToolTip.SetTip(renew, L.T("Makes a new secret. The old address stops working at once."));

        void ShowStatus()
        {
            Uri? written = McpRelayHost.ServerFor(server.Text);

            // What is connected now says nothing about a server that was only just written here.
            bool saved = AppServices.Settings.McpRelayEnabled && written == McpRelayHost.ServerFor(AppServices.Settings.McpRelayServer);
            string? problem = written is null ? McpRelayHost.NotAServer : saved ? McpRelayHost.Problem : null;
            status.Text = problem
                ?? (!saved ? L.T("Elio connects once you save.")
                    : McpRelayHost.Connected ? L.T("Connected. AI tools can reach Elio at this address.")
                    : L.T("Connecting..."));
            status.Foreground = problem is not null ? ElioColors.Danger : ElioColors.TextMuted;
        }

        void Show()
        {
            // Made as soon as the box is ticked, so the address can be copied before Settings is saved.
            address.Text = McpRelayHost.Address(server.Text, create: enabled.IsChecked == true) ?? string.Empty;
            ShowStatus();
        }

        renew.Click += (_, _) =>
        {
            McpRelayHost.RenewSecret();
            Show();
        };

        var details = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(26, 0, 0, 0),
            Children =
            {
                Paragraph(McpRelayNotice),
                Field(L.T("Address for the AI tool (keep it secret: whoever has it can do what the two switches above allow)"), address),
                new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8, Children = { CopyButton(address), renew } },
                status,
                Field(L.T("Server that passes AI tools along (empty uses your own sync server, or else Elio's)"), server),
            },
        };
        if (OperatingSystem.IsAndroid())
            details.Children.Add(Paragraph(L.T("While this is on, Android shows a notification and keeps Elio running when you leave it.")));
        else if (OperatingSystem.IsIOS())
            details.Children.Add(Paragraph(L.T("iOS stops Elio soon after you leave it, so AI tools can reach it only while it is open in front of you.")));

        // It connects and is cut off on its own, also while this is being looked at.
        void Changed() => Avalonia.Threading.Dispatcher.UIThread.Post(ShowStatus);
        details.AttachedToVisualTree += (_, _) => McpRelayHost.Changed += Changed;
        details.DetachedFromVisualTree += (_, _) => McpRelayHost.Changed -= Changed;

        void Toggle()
        {
            details.IsVisible = enabled.IsChecked == true;
            Show();
        }

        enabled.IsCheckedChanged += (_, _) => Toggle();
        server.TextChanged += (_, _) => Show();
        Toggle();
        return details;
    }

    /// <summary>A button that copies what a box holds, and says so for a moment.</summary>
    private Button CopyButton(TextBox from)
    {
        Button copy = MakeButton(L.T("Copy"), primary: false);
        copy.Click += async (_, _) =>
        {
            if (string.IsNullOrEmpty(from.Text) || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            await clipboard.SetTextAsync(from.Text);
            copy.Content = "✓";
            await Task.Delay(1200);
            copy.Content = L.T("Copy");
        };
        return copy;
    }

    /// <summary>
    /// What goes with the switch for AI tools over HTTP, shown while it is ticked: the port, whether other devices may
    /// connect, and the address to give the tool, with its secret, a way to copy it and a way to replace the secret.
    /// </summary>
    private Control McpHttpDetails(CheckBox enabled, TextBox port, CheckBox network)
    {
        var address = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 12, Tag = "mcp-http-address" };
        Avalonia.Automation.AutomationProperties.SetName(address, L.T("Address for the AI tool"));
        var problem = new TextBlock { Foreground = ElioColors.Danger, TextWrapping = TextWrapping.Wrap, FontSize = 12, Tag = "mcp-http-problem" };
        Button renew = MakeButton(L.T("New secret"), primary: false);
        ToolTip.SetTip(renew, L.T("Makes a new secret. The old address stops working at once."));

        void Show()
        {
            // The secret is made as soon as the box is ticked, so the address can be copied before Settings is saved.
            string? secret = McpHttpHost.Secret(create: enabled.IsChecked == true);
            int chosen = McpHttpHost.ParsePort(port.Text) ?? AppServices.Settings.McpHttpPort;
            address.Text = secret is null ? string.Empty : McpHttpHost.Address(chosen, secret);
            problem.Text = McpHttpHost.Problem ?? string.Empty;
            problem.IsVisible = McpHttpHost.Problem is not null;
        }

        renew.Click += (_, _) =>
        {
            McpHttpHost.RenewSecret();
            Show();
        };

        var details = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(26, 0, 0, 0),
            Children =
            {
                Field(L.T("Port"), port),
                network,
                Field(L.T("Address for the AI tool (keep it secret: whoever has it can do what the two switches above allow)"), address),
                new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8, Children = { CopyButton(address), renew } },
                problem,
                new TextBlock
                {
                    Text = L.T("To reach it from outside this device, publish the port with a tunnel such as Localtonet, and give the AI tool the tunnel's https address followed by {0}/ and the secret.", McpHttpServer.Path),
                    Foreground = ElioColors.TextMuted,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                },
            },
        };

        void Toggle()
        {
            details.IsVisible = enabled.IsChecked == true;
            Show();
        }

        enabled.IsCheckedChanged += (_, _) => Toggle();
        port.TextChanged += (_, _) => Show();
        Toggle();
        return details;
    }

    // Windows shows its own prompt, and waits for it, so this stays off the thread the window lives on.
    private async Task ChangeHelloAsync(Vault vault, bool enable)
    {
        try
        {
            await Task.Run(() =>
            {
                if (enable) vault.EnableHello();
                else vault.DisableHello();
            });
        }
        catch (VaultLockedException ex) when (ex.Reason == VaultLockReason.Cancelled)
        {
            // The user changed their mind, and the vault is as it was.
        }
        catch (VaultLockedException ex)
        {
            await ConfirmAsync("Windows Hello", ErrorText.Of(ex), L.T("Close"));
        }
    }

    private async Task ChangeLinksAsync(ILinkRegistration links, bool on)
    {
        try
        {
            if (on) links.Register();
            else links.Unregister();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            await ConfirmAsync(L.T("Settings"), ErrorText.Of(ex), L.T("Close"));
        }
    }

    // The device shows its own prompt. Refused or cancelled, the lock stays as it was, and the user is told so:
    // the box they ticked would otherwise seem to have been saved.
    private async Task ChangeLockAsync(bool on)
    {
        if (!await AppServices.Lock.SetOnAsync(on))
            await ConfirmAsync(L.T("Settings"), L.T("The device could not confirm that it is you, so the lock was left as it was."), L.T("Close"));
    }

    /// <summary>Lets the user change which keys run which command. Returns true if they were saved.</summary>
    /// <param name="actions">Each command's internal name and the name to show for it.</param>
    public Task<bool> EditShortcutsAsync(AppSettings settings, IReadOnlyList<(string Action, string Name)> actions) => Enqueue(false, result =>
    {
        var current = new ShortcutMap(settings.Shortcuts);
        var boxes = new Dictionary<string, TextBox>();
        var rows = new StackPanel { Spacing = 8 };
        foreach (var (action, name) in actions)
        {
            if (!ShortcutMap.Defaults.ContainsKey(action)) continue;

            TextBox box = Input(current.KeysFor(action), tag: "shortcut-" + action);
            boxes[action] = box;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,190") };
            Grid.SetColumn(box, 2);
            row.Children.Add(new TextBlock { Text = name, Foreground = ElioColors.Text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(box);
            rows.Children.Add(row);
        }

        var error = new TextBlock { Foreground = ElioColors.Danger, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        Button save = MakeButton(L.T("Save"), primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);
        Button reset = MakeButton(L.T("Restore defaults"), primary: false);
        reset.Tag = "shortcuts-reset";
        reset.Click += (_, _) =>
        {
            foreach (var (action, box) in boxes) box.Text = ShortcutMap.Defaults[action];
        };

        save.Click += (_, _) =>
        {
            var changed = new Dictionary<string, string>();
            foreach (var (action, name) in actions)
            {
                if (!boxes.TryGetValue(action, out TextBox? box)) continue;

                string keys = string.Join(' ', (box.Text ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries));
                if (!ShortcutMap.IsValid(keys))
                {
                    error.Text = L.T("The keys for \"{0}\" could not be read: {1}", name, keys);
                    error.IsVisible = true;
                    return;
                }

                // Only what differs from the usual keys is kept, so later changes to the usual ones still arrive.
                if (new ShortcutMap(new Dictionary<string, string> { [action] = keys }).KeysFor(action) != new ShortcutMap(new Dictionary<string, string>()).KeysFor(action))
                    changed[action] = keys;
            }

            settings.Shortcuts = changed;
            result.TrySetResult(true);
        };
        cancel.Click += (_, _) => result.TrySetResult(false);

        return Frame(
            L.T("Keyboard shortcuts"),
            new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    Paragraph(L.T("Write keys like Ctrl+Shift+P. For a sequence of presses, put a space between them: Ctrl+K Ctrl+S.")),
                    new ScrollViewer { MaxHeight = 380, Margin = ScrollOutset, Content = new StackPanel { Margin = ScrollInset, Children = { rows } } },
                    error,
                },
            },
            reset,
            cancel,
            save);
    });

    private const uint DefaultHighlightColor = 0xE0AF68;

    private static string FormatHighlight(HighlightRule rule) => $"#{rule.Color:x6} {rule.Pattern}";

    private static List<HighlightRule> ReadHighlights(TextBox input) =>
        (input.Text ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(ParseHighlight).ToList();

    private static HighlightRule ParseHighlight(string line)
    {
        int space = line.IndexOf(' ');
        if (line.StartsWith('#') && space == 7 && uint.TryParse(line.AsSpan(1, 6), System.Globalization.NumberStyles.HexNumber, null, out uint color))
            return new HighlightRule { Color = color, Pattern = line[8..].Trim() };

        return new HighlightRule { Color = DefaultHighlightColor, Pattern = line };
    }

    /// <summary>A searchable list of commands. Returns the chosen one, or null if dismissed.</summary>
    /// <param name="all">Whether every match is listed, to be scrolled through, rather than only the first few. For a list that is read more than it is searched.</param>
    public Task<PaletteItem?> ChooseAsync(IReadOnlyList<PaletteItem> items, string placeholder, bool all = false) => Enqueue<PaletteItem?>(null, result =>
    {
        const int MaxVisible = 12;
        const double RowHeight = 32;

        TextBox search = ElioStyle.SearchBox(placeholder);
        search.Tag = "search";
        search.MinHeight = 34;
        var list = new StackPanel { Spacing = 1 };
        List<PaletteItem> shown = [];
        int selected = 0;

        void Render()
        {
            list.Children.Clear();
            for (int i = 0; i < shown.Count; i++)
            {
                PaletteItem item = shown[i];
                var row = new Border
                {
                    Background = i == selected ? ElioColors.Selection : ElioColors.Transparent,
                    CornerRadius = new CornerRadius(ElioStyle.RowRadius),
                    Padding = new Thickness(10, 0),
                    Height = RowHeight,
                    Child = new DockPanel
                    {
                        Children =
                        {
                            DockRight(new TextBlock { Text = item.Detail, Foreground = ElioColors.TextMuted, FontSize = ElioStyle.SmallFontSize, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis }),
                            new TextBlock { Text = item.Title, Foreground = ElioColors.Text, FontSize = ElioStyle.BaseFontSize, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                        },
                    },
                };
                row.PointerPressed += (_, _) => result.TrySetResult(item);
                list.Children.Add(row);

                // The keys move the mark past what is on show, and the list goes after it.
                if (all && i == selected) Avalonia.Threading.Dispatcher.UIThread.Post(row.BringIntoView, DispatcherPriority.Loaded);
            }
        }

        void Filter()
        {
            string text = search.Text?.Trim() ?? string.Empty;
            shown = items.Where(i => text.Length == 0 || HostListView.Mentions(i.Title, text) || (i.Detail is not null && HostListView.Mentions(i.Detail, text))).Take(all ? items.Count : MaxVisible).ToList();
            selected = 0;
            Render();
        }

        search.TextChanged += (_, _) => Filter();
        search.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Down) selected = Math.Min(selected + 1, shown.Count - 1);
            else if (e.Key == Key.Up) selected = Math.Max(selected - 1, 0);
            else if (e.Key == Key.Enter)
            {
                if (shown.Count > 0) result.TrySetResult(shown[selected]);
                e.Handled = true;
                return;
            }
            else return;

            Render();
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        Filter();
        FocusWhenShown(search);

        Control rows = all ? new ScrollViewer { Content = list, MaxHeight = MaxVisible * (RowHeight + 1) } : list;
        Border card = Card(new StackPanel { Spacing = 8, Children = { search, rows } }, 580);
        card.VerticalAlignment = VerticalAlignment.Top;
        card.Margin = new Thickness(0, 84, 0, 0);
        card.Padding = new Thickness(10);
        return card;
    });

    private static Control DockRight(Control control)
    {
        DockPanel.SetDock(control, Dock.Right);
        return control;
    }
}
