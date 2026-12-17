using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Elio.Core;

namespace Elio.UI;

public sealed partial class DialogHost
{
    /// <summary>
    /// Shows how to connect an AI tool: the user picks the tool and where it runs, and copies a command or a setting that is
    /// ready as it is. What else is needed, such as letting tools in from elsewhere or allowing a server, is said here too,
    /// since a tool that connects and then can do nothing looks broken.
    /// </summary>
    public Task ShowConnectAiToolAsync() => Enqueue(false, result =>
    {
        string? program = McpSetup.ProgramPath;
        List<McpTool> tools = McpSetup.Tools.Where(tool => tool.Elsewhere is not null || program is not null).ToList();
        var tool = new ComboBox { ItemsSource = tools.Select(t => t.Name).ToList(), SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "ai-tool" };
        var place = new ComboBox { ItemsSource = new[] { L.T("On this computer"), L.T("On another computer or on the web") }, SelectedIndex = program is null ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "ai-tool-place" };
        Control placeField = Field(L.T("Where the tool runs"), place);
        var body = new StackPanel { Spacing = 12 };
        Button close = MakeButton(L.T("Close"), primary: false);
        close.Click += (_, _) => result.TrySetResult(true);

        void Show()
        {
            McpTool chosen = tools[Math.Max(0, tool.SelectedIndex)];
            bool here = program is not null && chosen.Here is not null;
            placeField.IsVisible = here && chosen.Elsewhere is not null;
            bool elsewhere = !here || place.SelectedIndex == 1;

            body.Children.Clear();
            McpSetupGuide? guide = null;
            if (!elsewhere)
            {
                guide = chosen.Here!(program!);
            }
            else if (!AppServices.Settings.McpRelayEnabled)
            {
                body.Children.Add(Paragraph(L.T("The tool reaches Elio through a server that Elio connects to. That is off until you turn it on.")));
                body.Children.Add(Paragraph(McpRelayNotice));
                Button turnOn = MakeButton(L.T("Turn on"), primary: true);
                turnOn.HorizontalAlignment = HorizontalAlignment.Left;
                turnOn.Tag = "ai-tool-turn-on";
                turnOn.Click += (_, _) =>
                {
                    AppServices.Settings.McpRelayEnabled = true;
                    AppServices.SaveSettings();
                    Show();
                };
                body.Children.Add(turnOn);
            }
            else if (McpRelayHost.AddressAndSecret(create: true) is var (address, secret))
            {
                guide = chosen.Elsewhere!(address, secret);
            }

            if (guide is not null)
            {
                body.Children.Add(Paragraph(guide.Steps));
                foreach (McpSetupText text in guide.Texts) body.Children.Add(CopyField(text));
            }

            if (elsewhere && AppServices.Settings.McpRelayEnabled) body.Children.Add(Note(RelayState(), "ai-tool-state", McpRelayHost.Problem is not null));
            (string reach, bool ready) = Reach(elsewhere);
            body.Children.Add(Note(reach, "ai-tool-reach", !ready));
        }

        tool.SelectionChanged += (_, _) => Show();
        place.SelectionChanged += (_, _) => Show();
        Show();

        Control frame = Frame(
            L.T("Connect an AI tool"),
            new ScrollViewer { MaxHeight = 560, Margin = ScrollOutset, Content = new StackPanel { Margin = ScrollInset, Spacing = 12, Children = { Field(L.T("AI tool"), tool), placeField, body } } },
            close);
        if (frame is Border card) card.Width = 560;

        // Only the one line changes with the connection. Building it all again would take away what is being copied.
        void Changed() => Dispatcher.UIThread.Post(() =>
        {
            if (body.Children.OfType<TextBlock>().FirstOrDefault(line => line.Tag as string == "ai-tool-state") is not { } line) return;
            line.Text = RelayState();
            line.Foreground = McpRelayHost.Problem is not null ? ElioColors.Danger : ElioColors.TextMuted;
        });
        frame.AttachedToVisualTree += (_, _) => McpRelayHost.Changed += Changed;
        frame.DetachedFromVisualTree += (_, _) => McpRelayHost.Changed -= Changed;
        return frame;
    });

    private static string McpRelayNotice => L.T("That server can read what passes: the commands, what they print and the files. Elio's server keeps none of it, and you can use one of your own instead. Only servers where you tick \"Also for AI tools that connect from elsewhere\" can be reached, and the switches for commands and files in Settings count for these tools too.");

    private static string RelayState() =>
        McpRelayHost.Problem ?? (McpRelayHost.Connected ? L.T("Connected. AI tools can reach Elio at this address.") : L.T("Connecting..."));

    /// <summary>Says which servers a tool could work on as things are, or what is missing for it to work on any.</summary>
    private static (string Text, bool Ready) Reach(bool elsewhere)
    {
        if (!AppServices.Settings.McpRunCommands && !AppServices.Settings.McpTransferFiles)
            return (L.T("The tool can only list your servers so far. To let it work on them, turn on commands or files for AI tools in Settings, then tick the boxes for AI tools on each server, under Advanced."), false);

        IReadOnlyList<string> open = McpServer.OpenTo(elsewhere);
        if (open.Count > 0) return (L.T("It can work on: {0}", string.Join(", ", open)), true);

        return (elsewhere
            ? L.T("No server is open to it yet. Edit a server, open Advanced, tick what AI tools may do there, and below that the box for tools that connect from elsewhere.")
            : L.T("No server is open to it yet. Edit a server, open Advanced and tick what AI tools may do there."), false);
    }

    private static TextBlock Note(string text, string tag, bool warn) => new()
    {
        Text = text,
        Foreground = warn ? ElioColors.Accent : ElioColors.TextMuted,
        TextWrapping = TextWrapping.Wrap,
        FontSize = 12,
        Tag = tag,
    };

    private Control CopyField(McpSetupText text)
    {
        var box = new TextBox
        {
            Text = text.Text.TrimEnd('\n'),
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas, Menlo, monospace"),
            FontSize = 12,
            Tag = "ai-tool-text",
        };
        Avalonia.Automation.AutomationProperties.SetName(box, text.Label);
        Button copy = CopyButton(box);
        copy.VerticalAlignment = VerticalAlignment.Top;
        Avalonia.Automation.AutomationProperties.SetName(copy, L.T("Copy") + ": " + text.Label);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { box, copy } };
        Grid.SetColumn(copy, 1);
        return Field(text.Label, row);
    }
}
