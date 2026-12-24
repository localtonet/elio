using Elio.Core;

namespace Elio.UI;

/// <content>The certificate authorities the user trusts to vouch for servers.</content>
public partial class MainView
{
    /// <summary>
    /// Opens the list of certificate authorities and keeps it open until the user closes it, doing what they pick in
    /// between.
    /// </summary>
    public async Task ShowHostAuthoritiesAsync()
    {
        // Only one dialog shows at a time, so the list steps aside for each question and comes back after it. It is
        // read from the file again each time round, so what is shown is what a connection made now would go by.
        while (true)
        {
            IReadOnlyList<HostAuthority> authorities;
            try
            {
                authorities = HostAuthorities.Load();
            }
            catch (Exception ex) when (IsFileProblem(ex))
            {
                await Dialogs.ShowMessageAsync(L.T("Certificate authorities"), L.T("The list of certificate authorities could not be read: {0}", ErrorText.Of(ex)));
                return;
            }

            HostAuthorityChoice choice = await Dialogs.ShowHostAuthoritiesAsync(authorities);
            switch (choice)
            {
                case { Action: HostAuthorityAction.Add }:
                    await AddHostAuthorityAsync();
                    break;
                case { Action: HostAuthorityAction.Remove, Authority: HostAuthority authority }:
                    await RemoveHostAuthorityAsync(authority);
                    break;
                default:
                    return;
            }
        }
    }

    private static bool IsFileProblem(Exception ex) => ex is IOException or UnauthorizedAccessException or NewerFileException;

    private async Task AddHostAuthorityAsync()
    {
        if (await Dialogs.AskHostAuthorityAsync() is not HostAuthority authority) return;

        // Reading the line trusts nothing. The authority only counts once the user has seen what it would be trusted
        // for and said yes to that.
        if (!await Dialogs.ConfirmHostAuthorityAsync(authority)) return;

        try
        {
            if (!HostAuthorities.Add(authority)) await Dialogs.ShowMessageAsync(L.T("Certificate authorities"), L.T("This authority is already trusted for these host patterns."));
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            await Dialogs.ShowMessageAsync(L.T("Certificate authorities"), L.T("The certificate authority could not be saved: {0}", ErrorText.Of(ex)));
        }
    }

    private async Task RemoveHostAuthorityAsync(HostAuthority authority)
    {
        string message = L.T("The authority {0} will no longer be trusted for {1}. Servers it vouched for are asked about again, like any server Elio does not know yet.", authority.Fingerprint, authority.Patterns);
        if (!await Dialogs.ConfirmAsync(L.T("Remove certificate authority"), message, L.T("Remove"), danger: true)) return;

        try
        {
            HostAuthorities.Remove(authority);
        }
        catch (Exception ex) when (IsFileProblem(ex))
        {
            // Said plainly: the user asked for trust to be taken away, and has to know that it was not.
            await Dialogs.ShowMessageAsync(L.T("Certificate authorities"), L.T("The certificate authority could not be removed and is still trusted: {0}", ErrorText.Of(ex)));
        }
    }
}
