using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Elio.Core;
using Elio.Sync;

namespace Elio.UI;

/// <content>Choosing the earlier state to go back to, and the setting that has such states kept.</content>
public sealed partial class DialogHost
{
    /// <summary>Offers the kept states, the newest first, each with what going back to it would change.</summary>
    /// <returns>The one that was picked, or null if cancelled.</returns>
    internal Task<EarlierStateChoice?> ChooseEarlierStateAsync(string title, IReadOnlyList<EarlierStateChoice> choices) => Enqueue<EarlierStateChoice?>(null, result =>
    {
        Button back = MakeButton(L.T("Go back"), primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);

        // Each dialog's own group, so that two of them never share their choice.
        string group = "earlier-state-" + Guid.NewGuid().ToString("N");
        List<RadioButton> rows = [.. choices.Select(Row)];
        RadioButton Row(EarlierStateChoice choice)
        {
            var row = new RadioButton
            {
                GroupName = group,
                Tag = "earlier-state",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        new TextBlock { Text = TimeOf(choice.State), FontWeight = FontWeight.SemiBold, Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = Describe(choice.Changes, "  ·  "), FontSize = 12, Foreground = ElioColors.TextMuted, TextWrapping = TextWrapping.Wrap, LineHeight = 17 },
                    },
                },
            };

            // A screen reader finds no words in a button that holds more than a text, so it is given both.
            Avalonia.Automation.AutomationProperties.SetName(row, TimeOf(choice.State) + ", " + Describe(choice.Changes, ", "));
            return row;
        }

        back.Click += (_, _) =>
        {
            int picked = rows.FindIndex(row => row.IsChecked == true);
            if (picked >= 0) result.TrySetResult(choices[picked]);
        };
        cancel.Click += (_, _) => result.TrySetResult(null);

        // The newest is most often the one that is wanted: what was there before the last change.
        rows[0].IsChecked = true;
        FocusWhenShown(rows[0]);

        var list = new StackPanel { Spacing = 8 };
        list.Children.Add(Paragraph(L.T("Elio kept these states on this device when your servers, groups, snippets, identities, workspaces or saved passwords and keys changed. Under each one is what going back to it would do now.")));
        list.Children.AddRange(rows);
        Control frame = Frame(title, new ScrollViewer { MaxHeight = 420, Content = list, Padding = ScrollInset, Margin = ScrollOutset }, cancel, back);
        if (frame is Border card) card.Width = 520;
        return frame;
    });

    /// <summary>When a state was kept, the way the user writes a date and a time.</summary>
    internal static string TimeOf(KeptState state) => $"{state.KeptUtc.ToLocalTime():g}";

    /// <summary>What going back would do, kind by kind and in numbers.</summary>
    /// <param name="between">What stands between one kind and the next.</param>
    internal static string Describe(GoingBackSummary changes, string between)
    {
        // The numbers stand on their own, since one server and five servers are not the same word in every language.
        static string Numbers(ChangeCount count)
        {
            var parts = new List<string>();
            if (count.Back > 0) parts.Add(L.T("{0} back", count.Back));
            if (count.Gone > 0) parts.Add(L.T("{0} gone", count.Gone));
            if (count.Changed > 0) parts.Add(L.T("{0} changed", count.Changed));
            return string.Join(", ", parts);
        }

        var kinds = new List<string>();
        if (changes.Servers.Any) kinds.Add(L.T("Servers: {0}", Numbers(changes.Servers)));
        if (changes.Groups.Any) kinds.Add(L.T("Groups: {0}", Numbers(changes.Groups)));
        if (changes.Snippets.Any) kinds.Add(L.T("Snippets: {0}", Numbers(changes.Snippets)));
        if (changes.Identities.Any) kinds.Add(L.T("Identities: {0}", Numbers(changes.Identities)));
        if (changes.Workspaces.Any) kinds.Add(L.T("Workspaces: {0}", Numbers(changes.Workspaces)));
        if (changes.Secrets.Any) kinds.Add(L.T("Passwords and keys: {0}", Numbers(changes.Secrets)));
        return string.Join(between, kinds);
    }

    // Turning it off removes what was kept, and turning it on again does not bring that back. So it is asked about once
    // the settings are out of the way, and until the answer is yes the setting stays as it was.
    private async Task ChangeEarlierStatesAsync(bool keep)
    {
        if (keep)
        {
            Save();
            AppServices.EarlierStates.Changed();
        }
        else
        {
            await ForgetEarlierStatesAsync(L.T("Settings"), L.T("Turn off"), Save);
        }

        void Save()
        {
            AppServices.Settings.KeepEarlierStates = keep;
            AppServices.SaveSettings();
        }
    }

    /// <summary>Asks, removes the kept states, and says so where not all of them would go.</summary>
    /// <param name="confirm">What the button that agrees says.</param>
    /// <param name="agreed">Done once the user has agreed, before anything is removed.</param>
    /// <returns>Whether they are gone.</returns>
    internal async Task<bool> ForgetEarlierStatesAsync(string title, string confirm, Action? agreed = null)
    {
        if (!await ConfirmAsync(title, L.T("Every earlier state kept on this device will be removed, with the passwords and keys in it, and nothing brings it back. What is there now stays as it is."), confirm, danger: true)) return false;

        agreed?.Invoke();
        try
        {
            await AppServices.EarlierStates.ForgetAsync();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await ShowMessageAsync(title, L.T("Not all of the earlier states could be removed: {0}", ErrorText.Of(ex)));
            return false;
        }
    }
}
