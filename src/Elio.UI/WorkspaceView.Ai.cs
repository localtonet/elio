using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.Terminal;

namespace Elio.UI;

/// <content>The column for AI tools beside the terminals, and what the tool in it can reach of this window.</content>
public sealed partial class WorkspaceView
{
    // What is given to a tool of a terminal in which nothing is selected and no command is marked.
    private const int LinesAskedAbout = 60;

    // A command can print more than a tool takes in at once. The end is where it says what went wrong.
    private const int MostAskedAbout = 20_000;

    // Where the column goes once it has been asked for.
    private readonly Border _aiHolder = new() { IsVisible = false };
    private readonly object _aiQuestions = new();
    private AiPanel? _ai;

    /// <summary>Whether the column for AI tools is open.</summary>
    public bool AiPanelOpen => _aiHolder.IsVisible;

    /// <summary>Whether what is in it can be seen: neither it nor the window nor Elio is put away or locked.</summary>
    internal bool AiPanelInSight => AiPanelOpen && IsShown();

    private bool AiPanelHasKeyboard => _aiHolder.IsKeyboardFocusWithin;

    private bool AiToolRuns => _ai is { ToolRuns: true };

    /// <summary>The column, for tests. Null until it has been opened once.</summary>
    internal AiPanel? Ai => _ai;

    private AiPanel ShowAiColumn()
    {
        if (_ai is null)
        {
            _ai = new AiPanel(this);
            _ai.CloseRequested += HideAiPanel;
            _aiHolder.Child = _ai;
            SizeChanged += (_, _) => FitAiPanel();
        }
        else if (!AiPanelOpen)
        {
            // One of them may have been installed since it was last looked at.
            _ai.LookForTools();
        }

        FitAiPanel();
        _aiHolder.IsVisible = true;
        return _ai;
    }

    private void FitAiPanel()
    {
        if (_ai is not null && Bounds.Width > 0) _ai.Width = AiPanel.WidthIn(Bounds.Width, AppServices.Settings.AiPanelWidth, AppServices.MobileLayout);
    }

    private void HideAiPanel()
    {
        bool hadKeyboard = AiPanelHasKeyboard;
        _aiHolder.IsVisible = false;
        if (hadKeyboard) FocusActive();

        // The tool stands still until it is answered, and with the column gone nothing would say so.
        if (_ai?.Tool?.Question is string question) ShowNotice(question, L.T("Open"), OpenAiTool);
    }

    /// <summary>Opens the column with the list of what AI tools ran and what it printed.</summary>
    public void ShowAiPanel()
    {
        ShowAiColumn().ShowCommands();
        _updateBar.IsVisible = false;
    }

    /// <summary>Opens the column and gives the keyboard to the tool in it, or to the choice of one.</summary>
    public void OpenAiTool() => ShowAiColumn().TakeKeyboard();

    /// <summary>Opens the column, or puts it away. A tool in it goes on.</summary>
    public void ToggleAiPanel()
    {
        if (AiPanelOpen) HideAiPanel();
        else OpenAiTool();
    }

    // The same by the keyboard, which can also be somewhere else while the column is open: then it goes there. What the
    // user is being asked comes first.
    private void GoToAiTool()
    {
        if (AiPanelOpen && (AiPanelHasKeyboard || !AiTools.CanRun) && !_ai!.WaitsForAnswer) HideAiPanel();
        else OpenAiTool();
    }

    /// <summary>
    /// Does what a shortcut stands for while the keyboard is in the column. Those that act on the pane that is typed into would
    /// otherwise act on one the user is not in, and one of them closes it.
    /// </summary>
    /// <returns>False if the shortcut does what it always does.</returns>
    private bool TakeInAiPanel(string action)
    {
        switch (action)
        {
            case "close-pane":
                HideAiPanel();
                return true;
            case "split-right" or "split-down" or "zoom-pane" or "broadcast" or "find" or "clear" or "previous-prompt" or "next-prompt" or "copy-output" or "history" or "picture":
                return true;
            default:
                return false;
        }
    }

    /// <summary>The tool in the column asks the user something, and waits for the answer.</summary>
    /// <param name="question">What, in one line.</param>
    internal void OnAiToolAsks(string tool, string question)
    {
        ShowAiColumn();
        CallToAiTool(_aiQuestions, tool, question);
    }

    /// <summary>The tool in the column rang, or sent a notification.</summary>
    internal void OnAiToolCalls(string tool, string text)
    {
        if (!AiToolRuns) return;

        CallToAiTool(_aiHolder, tool, text);
        if (!AiPanelOpen && NotificationText.Clean(text, MaxNoteLength) is string said) ShowNotice($"{tool}: {said}", L.T("Open"), OpenAiTool);
    }

    /// <param name="about">What the pause between two notifications is kept for. A question is not to be kept from the user by a bell.</param>
    private void CallToAiTool(object about, string tool, string text)
    {
        if (InFront || TopLevel.GetTopLevel(this) is not Window window) return;

        App.WantAttention(window);
        var notification = new SystemNotification(tool, text, () =>
        {
            (window as MainWindow)?.ComeForward();
            if (All.Contains(this)) OpenAiTool();
        });
        if (notification.Text.Length > 0 && AppServices.ShowNotification is { } show && Notifications.Allows(about, InFront)) show(window, notification);
    }

    /// <summary>Gives the AI tool what the terminal in front shows. See <see cref="AskAiToolAbout"/>.</summary>
    public void AskAiTool()
    {
        if (_current?.ActiveTerminal is TerminalPane pane) AskAiToolAbout(pane);
    }

    /// <summary>
    /// Gives the AI tool what a terminal shows: what is selected, or else what the last command printed, or else the last
    /// lines. It is put where the user writes to the tool and is not sent, since what they want to know is still to be added.
    /// </summary>
    private void AskAiToolAbout(TerminalPane pane)
    {
        if (pane.View.Session is not TerminalSession session) return;

        string text = session.SelectedText() is { Length: > 0 } selected ? selected
            : session.LastCommandOutput() is { Length: > 0 } printed ? printed
            : session.LastLines(LinesAskedAbout, MostAskedAbout);
        text = text.ReplaceLineEndings("\n").Trim('\n');
        if (text.Length > MostAskedAbout) text = text[^MostAskedAbout..];
        if (text.Length > 0 && char.IsLowSurrogate(text[0])) text = text[1..];

        AiPanel column = ShowAiColumn();
        if (string.IsNullOrWhiteSpace(text)) column.TakeKeyboard();

        // The empty line is for the tools that leave out the end of the last one. What the user types is not to end up in it.
        else column.Offer(pane.Host.Name, $"{L.T("From the terminal {0}:", pane.Host.Name)}\n{Fenced(text)}\n\n");
    }

    /// <summary>
    /// Text between two lines of backticks, which AI tools read as something quoted. There are more of them than anywhere in
    /// the text, so that nothing in it can end the quote.
    /// </summary>
    internal static string Fenced(string text)
    {
        int longest = Regex.Matches(text, "`+").Select(m => m.Length).DefaultIfEmpty().Max();
        string fence = new('`', Math.Max(3, longest + 1));
        return $"{fence}\n{text}\n{fence}";
    }

    /// <summary>Where a server is and who logs in there, as it is saved now.</summary>
    internal string AddressFor(HostEntry server) => AddressOf(AsItIsNow(server));

    // What a tool names was looked up in a copy of the servers. The one the window works with may have been changed since.
    private HostEntry AsItIsNow(HostEntry server) =>
        FindHost(server.Id) ?? AppServices.Localtonet.Devices.FirstOrDefault(d => d.Id == server.Id) ?? server;

    /// <summary>The connections of terminals, in this window or another, that lead where a server is now.</summary>
    /// <exception cref="InvalidOperationException">A jump host was deleted, or jump hosts point at each other.</exception>
    private List<SshTransport> TerminalsOn(HostEntry host)
    {
        List<SshEndpoint>? path = host.Localtonet ? null : EndpointsFor(PathOf(host));
        return All.SelectMany(w => w._tabs).SelectMany(t => t.Panes)
            .Where(p => p.Host.Id == host.Id)
            .Select(p => p.Ssh).OfType<SshTransport>()
            .Where(s => !s.ConnectionLost && (path is null || s.IsAlong(path)))
            .ToList();
    }

    /// <summary>
    /// This window, as the AI tool in it can use it. It asks through the questions in the column and reaches the servers the
    /// way the window's terminals do, so that a login the window can manage, the tool can too. It ends with the tool.
    /// </summary>
    /// <param name="show">Says something about a login under way in the column, or takes it away again. The first is what it goes by.</param>
    internal sealed class AiReach(WorkspaceView view, AiQuestions questions, Action<object, AiErrand?> show) : IMcpWindow, IDisposable
    {
        // A login is worth keeping: it can take a one-time code or an approval in the browser. But not all day.
        private static readonly TimeSpan IdleFor = TimeSpan.FromMinutes(10);

        private readonly Dictionary<Guid, Server> _servers = [];
        private readonly CancellationTokenSource _over = new();

        /// <summary>A server that no terminal is open on, and the connection there that is used for one command after the other.</summary>
        private sealed class Server
        {
            /// <summary>Held by whoever logs in, so that the next command finds the connection instead of asking for the login again.</summary>
            public SemaphoreSlim Turn { get; } = new(1, 1);

            public Line? Line { get; set; }
        }

        /// <summary>One such connection. Commands that run on it when it is let go of are not cut off.</summary>
        private sealed class Line(SshCommandConnection connection)
        {
            private int _running;
            private bool _dropped;
            private IDisposable? _idle;

            /// <summary>Whether another command can be run on it, as far as can be told from here.</summary>
            public bool CanTakeMore => !_dropped && connection.IsConnected;

            public SshCommandConnection Connection => connection;

            public async Task<CommandResult?> RunAsync(string command, CancellationToken cancellation)
            {
                _running++;
                _idle?.Dispose();
                try
                {
                    return await connection.RunAsync(command, McpServer.MaxOutputCharacters, cancellation);
                }
                finally
                {
                    _running--;
                    if (_running == 0 && _dropped) Close();
                    else if (_running == 0) _idle = DispatcherTimer.RunOnce(Drop, IdleFor);
                }
            }

            public void Drop()
            {
                _dropped = true;
                _idle?.Dispose();
                if (_running == 0) Close();
            }

            // Saying goodbye to a server can take a moment.
            public void Close() => _ = Task.Run(connection.Dispose);
        }

        /// <summary>
        /// A login the tool waits for. What it takes of the user is said in the column, where they can also give it up. Can be
        /// used from any thread.
        /// </summary>
        private sealed class Login : IDisposable
        {
            private readonly Action<object, AiErrand?> _show;
            private readonly CancellationTokenSource _cancel;
            private volatile bool _over;

            public Login(AiReach reach, CancellationToken cancellation)
            {
                _show = reach.Show;
                _cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellation, reach._over.Token);
                Token = _cancel.Token;
            }

            public CancellationToken Token { get; }

            public void Say(string text, Uri? page) => Dispatcher.UIThread.Post(() =>
            {
                if (!_over) _show(this, new AiErrand(text, page, _cancel.Cancel));
            });

            public void Dispose()
            {
                _over = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _show(this, null);
                    _cancel.Dispose();
                });
            }
        }

        private Action<object, AiErrand?> Show => show;

        public Task<IReadOnlyList<McpTerminal>> TerminalsAsync() => OnUi(() =>
        {
            // With a list of files in front, the terminal beside it is what the user would call theirs.
            TerminalPane? front = view._current is { } tab ? tab.ActiveTerminal ?? tab.Panes.FirstOrDefault() : null;
            IReadOnlyList<McpTerminal> open =
            [
                .. view._tabs.SelectMany(t => t.Panes).Where(p => p.View.Session is not null)
                    .Select(p => new McpTerminal(p.Host, p == front, (lines, most) => p.View.Session?.LastLines(lines, most) ?? string.Empty)),
            ];
            return Task.FromResult(open);
        });

        public Task<bool> AskAsync(McpRequest request, CancellationToken cancellation) => OnUi(() => questions.AskAsync(request, cancellation));

        public Task<CommandResult> RunAsync(HostEntry server, string command, CancellationToken cancellation) => OnUi(async () =>
        {
            HostEntry host = view.AsItIsNow(server);

            // A terminal that is open on the server has a connection already, and the command can run beside its shell.
            foreach (SshTransport terminal in view.TerminalsOn(host))
                if (await terminal.RunCommandAsync(command, McpServer.MaxOutputCharacters, cancellation) is { } result) return result;

            if (!_servers.TryGetValue(host.Id, out Server? known)) _servers[host.Id] = known = new Server();
            for (bool again = false; ; again = true)
            {
                Line line = await LineToAsync(host, known, cancellation);
                if (await line.RunAsync(command, cancellation) is { } result) return result;

                // It takes no more commands: it was lost without anyone noticing, or as many run on it as the server allows.
                Drop(known, line);
                if (again) throw new IOException(L.T("{0} did not let the command be started.", host.Name));
            }
        });

        private async Task<Line> LineToAsync(HostEntry host, Server known, CancellationToken cancellation)
        {
            await known.Turn.WaitAsync(cancellation);
            try
            {
                if (known.Line is { } line)
                {
                    if (line.CanTakeMore && (host.Localtonet || line.Connection.IsAlong(view.EndpointsFor(view.PathOf(host))))) return line;
                    Drop(known, line);
                }

                using var login = new Login(this, cancellation);
                if (!await view.EnsureSecretsAsync(host)) throw new OperationCanceledException(L.T("Login cancelled."));
                SshCommandConnection made = await view.WithLoginChecksAsync(host, static () => { }, login.Say, (path, policy) => SshCommandConnection.ConnectAsync(path, policy, login.Token), login.Token);
                line = new Line(made);
                if (_over.IsCancellationRequested)
                {
                    line.Close();
                    throw new OperationCanceledException(L.T("Login cancelled."));
                }

                return known.Line = line;
            }
            finally
            {
                known.Turn.Release();
            }
        }

        private static void Drop(Server known, Line line)
        {
            if (known.Line == line) known.Line = null;
            line.Drop();
        }

        public Task<FileTransferResult> MoveAsync(HostEntry server, bool upload, string localPath, string remotePath, bool overwrite, CancellationToken cancellation) => OnUi(async () =>
        {
            HostEntry host = view.AsItIsNow(server);
            if (!await view.EnsureSecretsAsync(host)) throw new OperationCanceledException(L.T("Login cancelled."));

            async Task<SftpConnection> ConnectAsync()
            {
                using var login = new Login(this, cancellation);
                // The AI tools run beside the window that made its connections itself, which is never the one in a browser.
                return (SftpConnection)await view.ConnectFilesAsync(host, login.Say, login.Token);
            }

            return await Task.Run(() => upload
                ? SftpFileTransfer.UploadAsync(ConnectAsync, localPath, remotePath, overwrite, cancellation)
                : SftpFileTransfer.DownloadAsync(ConnectAsync, remotePath, localPath, overwrite, cancellation));
        });

        private static Task<T> OnUi<T>(Func<Task<T>> work) => Dispatcher.UIThread.InvokeAsync(work);

        public void Dispose()
        {
            // What still runs for the tool has nobody left to answer to.
            _over.Cancel();
            foreach (Line line in _servers.Values.Select(s => s.Line).OfType<Line>()) line.Close();
            _servers.Clear();
        }
    }
}
