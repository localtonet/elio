using Elio.Core;
using Elio.Sync;

namespace Elio.UI;

/// <content>
/// Going back to an earlier state of the servers and what goes with them, and having the kept states forgotten. Only
/// ever started by the user from the command palette: <see cref="McpServer"/> must have no way to either.
/// </content>
public partial class MainView
{
    // As many names as are read before the number says more than the next name would.
    private const int ServersNamed = 5;

    private IEnumerable<PaletteItem> EarlierStateItems()
    {
        string about = L.T("Servers and saved passwords");
        yield return new(L.T("Go back to an earlier state…"), about, () => _ = GoBackAsync());
        yield return new(L.T("Forget the earlier states"), about, () => _ = ForgetEarlierStatesAsync());
    }

    /// <summary>Shows the kept states, and once one is picked and what it would change is agreed to, goes back to it.</summary>
    public async Task GoBackAsync()
    {
        string title = L.T("Go back to an earlier state…");
        if (!AppServices.Settings.KeepEarlierStates)
        {
            await Dialogs.ShowMessageAsync(title, L.T("There is nothing to go back to: keeping earlier states is turned off in Settings."));
            return;
        }

        Vault vault = AppServices.Vault;
        if (!vault.IsAvailable)
        {
            string note = L.T("An earlier state has your saved passwords and keys in it, and there is nowhere safe to keep those on this device. So none are kept.");
            await Dialogs.ShowMessageAsync(title, vault.KeyStoreHelp is string help ? note + " " + help : note);
            return;
        }

        // The key the states are locked with is in the vault.
        if (!await VaultIsOpenAsync(title)) return;

        EarlierStateKeeper keeper = AppServices.EarlierStates;
        try
        {
            if (await keeper.ChoicesAsync() is not { } choices)
            {
                await Dialogs.ShowMessageAsync(title, L.T("The saved passwords are locked, so nothing was done. Unlock them and try again."));
                return;
            }

            if (choices.Count == 0)
            {
                await Dialogs.ShowMessageAsync(title, L.T("There is no earlier state to go back to yet. Elio keeps one each time something changes."));
                return;
            }

            if (await Dialogs.ChooseEarlierStateAsync(title, choices) is not { } picked) return;

            // Compared once more with what is there now, since the list may have been open for a while.
            string when = DialogHost.TimeOf(picked.State);
            if (await keeper.OpenAsync(picked.State) is { } opened)
            {
                if (!await Dialogs.ConfirmAsync(title, WhatGoingBackDoes(when, opened.Changes), L.T("Go back"))) return;

                if (await keeper.GoBackAsync(opened.Earlier, document => AppServices.Sync.Put(document, withSecrets: true)))
                {
                    // Told to the other devices too, where sync is on.
                    AppServices.Sync.Schedule();
                    await Dialogs.ShowMessageAsync(title, L.T("Elio went back to the state of {0}. What was there before is kept as well, so you can undo this the same way.", when));
                    return;
                }
            }

            // The vault was shut meanwhile, or the file is gone.
            await Dialogs.ShowMessageAsync(title, L.T("That state could not be opened, or what is there now could not be kept first. Nothing was changed."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Dialogs.ShowMessageAsync(title, ErrorText.Of(ex));
        }
    }

    /// <summary>What the user is told before it is done: which servers come back and which go, the rest in numbers, and that there is a way back from this too.</summary>
    private static string WhatGoingBackDoes(string when, GoingBackSummary changes)
    {
        static string Named(IReadOnlyList<string> servers)
        {
            string named = string.Join(", ", servers.Take(ServersNamed));
            return servers.Count > ServersNamed ? named + " " + L.T("... and {0} more", servers.Count - ServersNamed) : named;
        }

        var lines = new List<string> { L.T("Your servers, groups, snippets, identities, workspaces and saved passwords and keys will be as they were on {0}.", when), string.Empty };
        if (changes.ServersBack.Count > 0) lines.Add(L.T("Servers that come back: {0}", Named(changes.ServersBack)));
        if (changes.ServersGone.Count > 0) lines.Add(L.T("Servers that go: {0}", Named(changes.ServersGone)));
        if (changes.ServersBack.Count + changes.ServersGone.Count > 0) lines.Add(string.Empty);
        lines.Add(DialogHost.Describe(changes, "\n"));
        lines.Add(string.Empty);

        string note = L.T("What is there now is kept as well, so you can undo this the same way. Open terminals and connections are left alone.");
        lines.Add(AppServices.Sync.IsOn ? note + " " + L.T("Your other devices follow with the next sync.") : note);
        return string.Join("\n", lines);
    }

    /// <summary>Asks, and removes every kept state from this device.</summary>
    public async Task ForgetEarlierStatesAsync()
    {
        string title = L.T("Forget the earlier states");
        if (await Dialogs.ForgetEarlierStatesAsync(title, title))
            await Dialogs.ShowMessageAsync(title, L.T("The earlier states were removed from this device. If keeping them is turned on in Settings, Elio starts again with what is there now."));
    }
}
