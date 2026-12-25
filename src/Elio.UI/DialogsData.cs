using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Elio.Core;

namespace Elio.UI;

/// <content>Where Elio keeps everything, and what it takes to have it on another computer.</content>
public sealed partial class DialogHost
{
    /// <summary>
    /// Asks for a new password for the vault and, where there is a choice, whether it opens the vault on other computers
    /// as well.
    /// </summary>
    /// <param name="elsewhere">What that starts out as. Null where there is nothing to choose.</param>
    /// <returns>What was typed and chosen, or null if cancelled.</returns>
    internal async Task<(IReadOnlyList<string> Typed, bool? Elsewhere)?> AskVaultPasswordAsync(string title, string note, IReadOnlyList<CredentialField> fields, bool? elsewhere)
    {
        CheckBox everywhere = Check(L.T("Open the vault with this password on other computers too"), elsewhere == true, "vault-elsewhere");
        var choice = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                everywhere,
                Label(L.T("This is for an Elio that is taken along, or for a copy of its folder. Whoever gets hold of the files can then try passwords on them, so choose a long one. Without it, the vault opens only for your Windows account on this computer.")),
            },
        };

        CredentialAnswer? answer = await AskCredentialsAsync(title, note, fields, offerRemember: false, remembered: false, confirm: L.T("Set the password"), more: elsewhere is null ? null : choice);
        return answer is null ? null : (answer.Values, elsewhere is null ? null : everywhere.IsChecked == true);
    }

    /// <summary>
    /// The part of the settings that says where Elio keeps everything, how that is taken to another computer, and where
    /// the saved passwords open.
    /// </summary>
    /// <param name="password">Closes the settings to ask for a password for the vault.</param>
    private StackPanel DataFolder(Vault vault, Action password)
    {
        TextBox path = Input(ElioPaths.DataDirectory, tag: "data-folder");
        (path.IsReadOnly, path.TextWrapping, path.FontSize) = (true, TextWrapping.Wrap, 12);

        // A path reads from left to right in every language.
        path.FlowDirection = FlowDirection.LeftToRight;
        AutomationProperties.SetName(path, L.T("Folder with your servers, saved passwords and settings"));
        Button open = MakeButton(L.T("Open folder"), primary: false);
        open.Click += (_, _) => _ = OpenDataFolderAsync(this);

        var part = new StackPanel { Spacing = 8, Children = { Field(L.T("Folder with your servers, saved passwords and settings"), path) } };
        void Say(string text) => part.Children.Add(Label(text));

        // Beside the program means inside of it on a Mac, where an update would take the folder away.
        if (ElioPaths.IsPortable) Say(L.T("Portable mode: this folder is beside the program. Take the two of them to another computer, and everything is there."));
        else if (ElioPaths.CustomDirectory is not null) Say(L.T("It was chosen with the variable {0}.", "ELIO_DATA_DIR"));
        else if (!OperatingSystem.IsMacOS()) Say(L.T("To take Elio along, for example on a USB drive, copy the program there and this folder beside it, under the name \"{0}\".", "data"));

        var buttons = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { open } };
        if (vault.IsAvailable)
        {
            bool elsewhere = vault.OpensElsewhere;
            Say(elsewhere
                ? L.T("The saved passwords in it open on any computer, with the vault's password.")
                : L.T("The saved passwords in it open only for you on this computer. With a password of its own, the vault can open on other computers too."));
            if (!elsewhere)
            {
                Button set = MakeButton(vault.PasswordEnabled ? L.T("Save and change the vault's password…") : L.T("Save and set a password for the vault…"), primary: false);
                set.Tag = "vault-password";
                set.Click += (_, _) => password();
                buttons.Children.Add(set);
            }
        }

        part.Children.Add(buttons);
        return part;
    }

    /// <summary>Shows the folder Elio keeps everything in, in the system's own file manager.</summary>
    internal static async Task OpenDataFolderAsync(Visual from)
    {
        if (TopLevel.GetTopLevel(from) is { } window) await window.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(ElioPaths.DataDirectory));
    }
}
