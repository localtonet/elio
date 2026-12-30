using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Elio.Core;
using Elio.Terminal;
using Elio.UI.Terminal;

namespace Elio.UI;

public sealed partial class DialogHost
{
    private sealed class OutputHighlightFields
    {
        private readonly ComboBox _style = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Tag = "highlight-style" };
        private readonly TextBlock _problem = new() { Foreground = ElioColors.Danger, TextWrapping = TextWrapping.Wrap, Tag = "highlight-error" };
        private string[] _files = [];
        private bool _listing;
        private readonly TextBlock _hint = Label(string.Empty);
        private readonly TextBlock _preview = new()
        {
            Tag = "highlight-preview", FontFamily = new FontFamily("Consolas, Menlo, monospace"), FontSize = 13,
            Padding = new Thickness(8), TextWrapping = TextWrapping.Wrap, FlowDirection = FlowDirection.LeftToRight,
        };
        private HighlightScheme? _selected;
        private readonly TextBox _rules;
        private readonly StackPanel _rulesField;
        private readonly Func<TerminalTheme> _theme;

        public StackPanel View { get; }

        public OutputHighlightFields(AppSettings settings, TextBox rules, ComboBox theme, ComboBox light, CheckBox follow)
        {
            _rules = rules;
            _rulesField = Field(L.T("Text to highlight (one per line: #ff5555 error)"), rules);
            _theme = () => TerminalTheme.Named((follow.IsChecked == true && !AppServices.SystemIsDark ? light : theme).SelectedItem as string ?? settings.Theme);
            _hint.Tag = "highlight-hint";
            View = Field(L.T("Output highlighting"), _style);
            View.Spacing = 5;
            var reload = new Button { Content = L.T("Reload") };
            reload.Click += (_, _) => Reload(FileName, _style.SelectedIndex == 1);
            var open = new Button { Content = L.T("Open folder"), IsVisible = !AppServices.MobileLayout && !OperatingSystem.IsBrowser() };
            open.Click += async (_, _) =>
            {
                try
                {
                    PrivateFiles.CreateDirectory(HighlightSchemes.Folder);
                    if (TopLevel.GetTopLevel(open) is { } top)
                        await top.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(HighlightSchemes.Folder));
                }
                catch (Exception ex) when (HighlightSchemes.FileProblem(ex)) { ShowError(ex.Message); }
            };
            View.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { reload, open } });
            View.Children.Add(_hint);
            View.Children.Add(_problem);
            View.Children.Add(_rulesField);
            View.Children.Add(_preview);
            _rules.TextChanged += (_, _) => Preview();
            theme.SelectionChanged += (_, _) => Preview();
            light.SelectionChanged += (_, _) => Preview();
            follow.IsCheckedChanged += (_, _) => Preview();
            Reload(settings.HighlightSchemeFile, settings.HighlightText);
            _style.DropDownOpened += (_, _) => Reload(FileName, _style.SelectedIndex == 1);
            _style.SelectionChanged += (_, _) =>
            {
                if (!_listing) Refresh();
            };
        }

        private string? FileName => _style.SelectedIndex >= 2 ? _files[_style.SelectedIndex - 2] : null;

        private void Reload(string? file, bool text)
        {
            _listing = true;
            try
            {
                string? warning = null;
                try { _files = HighlightSchemes.Files(HighlightSchemes.Folder); }
                catch (Exception ex) when (HighlightSchemes.FileProblem(ex)) { _files = []; warning = ex.Message; }
                // Keep a missing choice visible so saving other settings cannot silently switch schemes.
                if (file is not null && !_files.Contains(file)) _files = [.. _files, file];

                var names = new List<string> { L.T("Background"), L.T("Text color") };
                foreach (string name in _files)
                {
                    string title;
                    try { title = HighlightSchemes.Read(HighlightSchemes.Folder, name, nameOnly: true).Name; }
                    catch (Exception ex) when (HighlightSchemes.FileProblem(ex)) { title = name; }
                    names.Add(names.Contains(title) ? $"{title} ({name})" : title);
                }
                _style.ItemsSource = names;
                _style.SelectedIndex = file is null ? (text ? 1 : 0) : Array.IndexOf(_files, file) + 2;
                Refresh();
                if (warning is not null) ShowError(warning);
            }
            finally { _listing = false; }
        }

        private void ShowError(string message)
        {
            _preview.IsVisible = _hint.IsVisible = false;
            _rulesField.IsVisible = FileName is null;
            _problem.Text = message;
            _problem.IsVisible = true;
        }

        private bool TryRead(out HighlightScheme? selected)
        {
            selected = null;
            _problem.IsVisible = false;
            if (FileName is not string file) return _style.SelectedIndex >= 0;
            try
            {
                selected = HighlightSchemes.Read(HighlightSchemes.Folder, file);
                return true;
            }
            catch (Exception ex) when (HighlightSchemes.FileProblem(ex))
            {
                ShowError(L.T("Could not load {0}: {1}", file, ex.Message));
                return false;
            }
        }

        private void Refresh()
        {
            if (TryRead(out _selected)) Preview();
        }

        private static SolidColorBrush Brush(uint rgb, byte alpha = 255) =>
            new(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

        private void Preview()
        {
            if (_problem.IsVisible) return;
            TerminalTheme theme = _theme();
            var rules = _selected?.Resolve(theme) ?? AppServices.CompileHighlights(ReadHighlights(_rules));
            _rulesField.IsVisible = _selected?.Rules is null;
            _hint.IsVisible = true;
            _hint.Text = _selected is null
                ? L.T("Uses the rules in Text to highlight. Add JSON files to highlight-schemes in Elio's data folder.")
                : _selected.Rules is null
                    ? L.T("{0} · Uses the rules in Text to highlight.", _selected.FileName)
                    : L.T("{0} · Rules: {1}\nUsing the rules in this file.", _selected.FileName, rules.Count);
            _preview.IsVisible = rules.Count > 0;
            if (!_preview.IsVisible) return;

            _preview.Foreground = Brush(theme.Foreground);
            _preview.Background = Brush(theme.Background);
            var runs = new InlineCollection();
            void Line(string line)
            {
                Span<uint?> ink = stackalloc uint?[line.Length];
                OutputHighlightRow.Match(line, rules, ink);
                for (int start = 0, end; start < line.Length; start = end)
                {
                    end = start + 1;
                    while (end < line.Length && ink[end] == ink[start]) end++;
                    var run = new Run(line[start..end]);
                    if (ink[start] is uint color)
                    {
                        if (_style.SelectedIndex == 0) run.Background = Brush(color, 0x70);
                        else run.Foreground = Brush(color);
                    }
                    runs.Add(run);
                }
            }
            Line("10:20:31 INFO  GET /api HTTP 201");
            runs.Add(new LineBreak());
            Line("10:20:32 WARN  GET /api HTTP 429");
            runs.Add(new LineBreak());
            Line("10:20:33 ERROR GET /api HTTP 503");
            _preview.Inlines = runs;
        }

        public string? StoreIfValid(AppSettings settings)
        {
            // An editor may have changed the file while Settings was open.
            // A broken scheme must not prevent saving unrelated settings.
            if (!TryRead(out var selected)) return _problem.Text;
            settings.HighlightText = _style.SelectedIndex == 1;
            settings.HighlightSchemeFile = selected?.FileName;
            AppServices.OutputScheme = selected;
            return null;
        }
    }
}
