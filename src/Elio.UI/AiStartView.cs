using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Elio.Core;

namespace Elio.UI;

/// <summary>
/// What the column for AI tools shows while none runs in it: the ones that are installed, to be started from here, where the
/// others are to be had, and what starting one means.
/// </summary>
internal sealed class AiStartView : UserControl
{
    private readonly WorkspaceView _workspace;
    private readonly StackPanel _tools = new() { Spacing = 8 };
    private readonly TextBlock _folder = new() { FontFamily = ElioStyle.CodeFont, FontSize = 12, Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap, FlowDirection = FlowDirection.LeftToRight, Tag = "ai-folder" };
    private readonly Button _usualFolder;
    private CancellationTokenSource? _search;

    /// <summary>The user wants a tool started, or its last conversation gone on with.</summary>
    public event Action<AiToolHere, bool>? Chosen;

    public AiStartView(WorkspaceView workspace)
    {
        _workspace = workspace;
        Tag = "ai-start";
        _usualFolder = AiPanel.SmallButton(L.T("Use Elio's folder"), "ai-folder-usual", () => ChangeFolder(null));

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(14, 2, 14, 14),
                Spacing = 12,
                Children =
                {
                    Small(L.T("Start an AI tool you have on this computer, and it runs here, beside your terminals. It is the program you know from the terminal, with the account you are signed in with there."), ElioColors.TextMuted),
                    _tools,
                    new StackPanel
                    {
                        Spacing = 5,
                        Children =
                        {
                            Small(L.T("It works in this folder:"), ElioColors.TextMuted),
                            _folder,
                            new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { AiPanel.SmallButton(L.T("Change"), "ai-folder-change", () => _ = ChooseFolderAsync()), _usualFolder } },
                        },
                    },
                    Small(L.T("It learns the names and addresses of your servers from Elio, never passwords or keys. Before it does anything on a server or reads a terminal, Elio shows you here exactly what, and asks. On this computer it can do what it can in any terminal, and its own settings say what it asks you about there."), ElioColors.TextMuted),
                },
            },
        };
        ShowFolder();
    }

    private static TextBlock Small(string text, IBrush color, string? tag = null) => new() { Text = text, FontSize = 12, Foreground = color, TextWrapping = TextWrapping.Wrap, Tag = tag };

    /// <summary>The folder a tool is started in: the one the user chose, as long as it is there, or Elio's.</summary>
    public static string Folder =>
        AppServices.Settings.AiToolFolder is { Length: > 0 } chosen && Directory.Exists(chosen) ? chosen : ElioPaths.AiToolDirectory;

    private void ShowFolder()
    {
        // A long one is to go on in the next line after a separator, and not wherever the line happens to be full.
        _folder.Text = Folder.Replace(Path.DirectorySeparatorChar.ToString(), Path.DirectorySeparatorChar + "\u200B", StringComparison.Ordinal);
        _usualFolder.IsVisible = Folder != ElioPaths.AiToolDirectory;
    }

    /// <summary>Asks for a folder. Replaced in tests, where a system dialog cannot be answered.</summary>
    internal static Func<TopLevel, Task<string?>> PickFolder { get; set; } = async top =>
    {
        if (!top.StorageProvider.CanPickFolder) return null;
        var picked = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = L.T("Folder for AI tools") });
        return picked.Count == 0 ? null : Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(picked[0]);
    };

    private async Task ChooseFolderAsync()
    {
        if (TopLevel.GetTopLevel(this) is { } top && await PickFolder(top) is string chosen) ChangeFolder(chosen);
    }

    private void ChangeFolder(string? folder)
    {
        string before = Folder;
        AppServices.Settings.AiToolFolder = folder;

        // The tools keep their conversations by folder, so in another one there is none to go on with.
        if (Folder != before) AppServices.Settings.AiToolsUsed = [];
        AppServices.SaveSettings();
        ShowFolder();
        _ = SearchAsync();
    }

    /// <summary>Looks for the tools anew, which may have been installed since.</summary>
    public async Task SearchAsync()
    {
        _search?.Cancel();
        CancellationTokenSource search = _search = new CancellationTokenSource();
        ShowFolder();
        if (_tools.Children.Count == 0) _tools.Children.Add(Small(L.T("Looking for AI tools on this computer…"), ElioColors.TextMuted, "ai-searching"));

        IReadOnlyList<AiToolHere> found;
        try
        {
            found = await AiTools.Search(search.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_search == search) Show(found);
    }

    private void Show(IReadOnlyList<AiToolHere> tools)
    {
        List<string> used = AppServices.Settings.AiToolsUsed;
        int Rank(AiToolHere here) => used.IndexOf(here.Tool.Id) is >= 0 and int place ? place : used.Count;
        List<AiToolHere> installed = tools.Where(t => t.Path is not null).OrderBy(Rank).ToList();

        // What is there is made anew. A button that has the keyboard hands it to the one that takes its place.
        bool hadKeyboard = _tools.IsKeyboardFocusWithin;
        object? pressed = (Focused as Control)?.Tag;
        _tools.Children.Clear();
        if (installed.Count == 0) _tools.Children.Add(Small(L.T("None of the tools that can run here was found on this computer."), ElioColors.Text, "ai-none"));
        foreach (AiToolHere here in installed) _tools.Children.Add(Card(here, first: here == installed[0], used: used.Contains(here.Tool.Id)));

        var others = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (AiToolHere here in tools.Where(t => t.Path is null))
        {
            Button page = AiPanel.SmallButton(L.T("How to install {0}", here.Tool.Name), "ai-install-" + here.Tool.Id, () => _ = AppServices.OpenUrlAsync(_workspace, here.Tool.Page));
            ToolTip.SetTip(page, here.Tool.Page.Host + here.Tool.Page.AbsolutePath);
            others.Children.Add(page);
        }

        if (others.Children.Count > 0) others.Children.Add(AiPanel.SmallButton(L.T("Look again"), "ai-search", () => _ = SearchAsync()));
        others.Children.Add(AiPanel.SmallButton(L.T("Connect an AI tool"), "ai-connect", () => _ = _workspace.Dialogs.ShowConnectAiToolAsync()));
        _tools.Children.Add(others);

        // It was asked for before there was a button to give it to. Meanwhile the user may have gone on elsewhere.
        if (hadKeyboard && Buttons.FirstOrDefault(b => Equals(b.Tag, pressed)) is { } same) same.Focus();
        else if (hadKeyboard || (_awaitedFrom is { } awaited && ReferenceEquals(awaited.Before, Focused))) TakeKeyboard();
        _awaitedFrom = null;
    }

    private IInputElement? Focused => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();

    private IEnumerable<Button> Buttons => _tools.GetLogicalDescendants().OfType<Button>();

    private Border Card(AiToolHere here, bool first, bool used)
    {
        Button start = AiPanel.SmallButton(L.T("Start"), "ai-start-" + here.Tool.Id, () => Chosen?.Invoke(here, false));
        if (first)
        {
            start.Background = ElioColors.Accent;
            start.Foreground = ElioColors.AccentText;
            start.Classes.Add("primary");
        }

        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { start } };
        if (used) buttons.Children.Add(AiPanel.SmallButton(L.T("Go on with the last conversation"), "ai-go-on-" + here.Tool.Id, () => Chosen?.Invoke(here, true)));

        return new Border
        {
            Background = ElioColors.Surface,
            BorderBrush = ElioColors.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(ElioStyle.ControlRadius),
            Padding = new Thickness(12, 10),
            Child = new StackPanel
            {
                Spacing = 7,
                Children =
                {
                    new TextBlock { Text = here.Tool.Name, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = ElioColors.Text },
                    new TextBlock { Text = here.Path, FontFamily = ElioStyle.CodeFont, FontSize = 11, Foreground = ElioColors.TextFaint, TextTrimming = TextTrimming.CharacterEllipsis, FlowDirection = FlowDirection.LeftToRight },
                    buttons,
                },
            },
        };
    }

    private sealed record Awaited(IInputElement? Before);

    private Awaited? _awaitedFrom;

    /// <summary>Gives the keyboard to the button that starts the first tool, or else to the first one there is, once they are there.</summary>
    public void TakeKeyboard()
    {
        Button? first = Buttons.FirstOrDefault();
        if (first is null) _awaitedFrom = new Awaited(Focused);
        else first.Focus();
    }
}
