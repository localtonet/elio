using Avalonia.Controls;
using Avalonia.VisualTree;
using Elio.Core;
using Elio.Remote;
using Elio.UI;

namespace Elio.Tests;

/// <summary>
/// The password a server has saved, in the form that edits it and in the keychain: kept out of sight until the eye is
/// pressed, and never taken along to where it must not go.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class SavedPasswordTests(WindowFixture app)
{
    private static HostEntry Server(HostKind kind = HostKind.Ssh, string? keyPath = null, Guid? identity = null) => new()
    {
        Name = "saved-" + Guid.NewGuid().ToString("N")[..8],
        Kind = kind,
        Address = "host.example.invalid",
        User = "deploy",
        KeyPath = keyPath,
        IdentityId = identity,
    };

    // Runs a test with a vault that takes what is put into it, and leaves nothing of it behind.
    private void WithVault(Action<WindowDriver> test, params Guid[] owners) => app.Run(window =>
    {
        bool needsPassword = !AppServices.Vault.IsAvailable;
        if (needsPassword)
        {
            VaultPassword.CostOverride = (64, 1, 1);
            AppServices.Vault.SetPassword("only for these tests");
        }

        try
        {
            test(window);
        }
        finally
        {
            while (window.Dialogs.Cancel()) window.Settle();
            foreach (Guid owner in owners)
                foreach (Guid id in ServerSecrets.IdsOf(owner)) AppServices.Vault.Remove(id);
            if (needsPassword)
            {
                AppServices.Vault.Reset();
                VaultPassword.CostOverride = null;
            }
        }
    });

    private static Task<HostEntry?> Edit(WindowDriver window, HostEntry host)
    {
        Task<HostEntry?> edited = window.Dialogs.EditHostAsync(host, [(null, "none")], [host]);
        window.Settle();
        return edited;
    }

    private static TextBox Password(WindowDriver window) => window.Find<TextBox>("password", window.Dialogs);

    // Finding one by its tag fails for one that is not on show, which is what some tests are about.
    private static bool PasswordShown(WindowDriver window) =>
        window.Dialogs.GetVisualDescendants().OfType<TextBox>().Any(box => "password".Equals(box.Tag) && box.IsEffectivelyVisible);

    private static void PressEye(WindowDriver window, TextBox box)
    {
        window.Click(Assert.IsType<Button>(box.InnerRightContent));
        window.Settle();
    }

    private static void Save(WindowDriver window)
    {
        window.Click(window.Find<Button>("primary", window.Dialogs));
        window.Settle();
    }

    private static void Choose(WindowDriver window, HostKind kind)
    {
        window.Find<ComboBox>("kind", window.Dialogs).SelectedIndex = (int)kind;
        window.Settle();
    }

    [Fact]
    public void ItIsShownOnlyWhenTheEyeIsPressed_AndStaysWhenNothingIsTyped()
    {
        HostEntry host = Server();
        WithVault(window =>
        {
            AppServices.Vault.Set(host.Id, "kept");
            _ = Edit(window, host);
            TextBox box = Password(window);
            Assert.Equal((true, null, L.T("Saved. Leave empty to keep it."), '•'), (box.IsEffectivelyVisible, box.Text, box.PlaceholderText, box.PasswordChar));

            PressEye(window, box);
            Assert.Equal(("kept", '\0'), (box.Text, box.PasswordChar));
            PressEye(window, box);
            Assert.Equal('•', box.PasswordChar);

            box.Text = string.Empty;
            Save(window);
            Assert.Equal("kept", AppServices.Vault.Get(host.Id));

            _ = Edit(window, host);
            window.Type(Password(window), "another");
            Save(window);
            Assert.Equal("another", AppServices.Vault.Get(host.Id));
        }, host.Id);
    }

    [Fact]
    public void WithAKeyFile_TheBoxHoldsItsPassphrase_AndSaysSo()
    {
        HostEntry host = Server(keyPath: "id_ed25519");
        WithVault(window =>
        {
            AppServices.Vault.Set(host.Id, "of the key");
            _ = Edit(window, host);
            Assert.Contains(L.T("Passphrase of the key (optional)"), WindowDriver.Texts(window.Dialogs));
            Assert.DoesNotContain(L.T("Password (saved for this server)"), WindowDriver.Texts(window.Dialogs));
            PressEye(window, Password(window));
            Assert.Equal("of the key", Password(window).Text);

            // Without the key file the box is for a password, and the passphrase is not one.
            window.Find<TextBox>("key", window.Dialogs).Text = string.Empty;
            window.Settle();
            Assert.Contains(L.T("Password (saved for this server)"), WindowDriver.Texts(window.Dialogs));
            Assert.Equal((null, null), (Password(window).Text, Password(window).PlaceholderText));
        }, host.Id);
    }

    [Fact]
    public void AChangeOfType_DoesNotTakeThePasswordAlong()
    {
        HostEntry host = Server();
        WithVault(window =>
        {
            AppServices.Vault.Set(host.Id, "of the shell");
            _ = Edit(window, host);
            PressEye(window, Password(window));
            Assert.Equal("of the shell", Password(window).Text);

            Choose(window, HostKind.Vnc);
            Assert.Equal((null, null), (Password(window).Text, Password(window).PlaceholderText));
            PressEye(window, Password(window));
            PressEye(window, Password(window));
            Assert.Null(Password(window).Text);

            Choose(window, HostKind.Ssh);
            Assert.Equal(L.T("Saved. Leave empty to keep it."), Password(window).PlaceholderText);

            Choose(window, HostKind.Vnc);
            Save(window);
            Assert.Null(AppServices.Vault.Get(ServerSecrets.PasswordId(new HostEntry { Id = host.Id, Kind = HostKind.Vnc })));
            Assert.Equal("of the shell", AppServices.Vault.Get(host.Id));
        }, host.Id);
    }

    [Theory]
    [InlineData(HostKind.Telnet)]
    [InlineData(HostKind.Serial)]
    [InlineData(HostKind.Local)]
    public void WhereThereIsNoPassword_ThereIsNoBox(HostKind kind)
    {
        HostEntry host = Server();
        WithVault(window =>
        {
            _ = Edit(window, host);
            Choose(window, kind);
            Assert.False(PasswordShown(window));
        }, host.Id);
    }

    [Fact]
    public void AnIdentityThatBringsThePassword_LeavesNoBoxForTheServersOwn()
    {
        var named = new Identity { Id = Guid.NewGuid(), Name = "names only", User = "ops" };
        var full = new Identity { Id = Guid.NewGuid(), Name = "with password", User = "ops" };
        HostEntry host = Server(identity: full.Id);
        WithVault(window =>
        {
            AppServices.Library.Identities.AddRange([named, full]);
            try
            {
                AppServices.Vault.Set(full.Id, new IdentitySecret { Password = "of the identity" }.Write());
                _ = Edit(window, host);
                Assert.False(PasswordShown(window));
                window.Dialogs.Cancel();
                window.Settle();

                host.IdentityId = named.Id;
                _ = Edit(window, host);
                Assert.True(PasswordShown(window));
            }
            finally
            {
                AppServices.Library.Identities.Remove(named);
                AppServices.Library.Identities.Remove(full);
            }
        }, host.Id, named.Id, full.Id);
    }

    [Fact]
    public void InABrowser_WhatStandsForASavedPasswordStaysOutOfTheBox()
    {
        HostEntry host = Server();
        WithVault(window =>
        {
            AppServices.Vault.Set(host.Id, SecretHandles.Cover(host.Id, "stays on the other computer"));
            _ = Edit(window, host);
            PressEye(window, Password(window));
            Assert.Null(Password(window).Text);
        }, host.Id);
    }

    [Fact]
    public void TheKeychainsEyeShowsWhatIsSaved_AndAnOldPassphraseDoesNotGoWithANewKey()
    {
        var identity = new Identity { Id = Guid.NewGuid(), Name = "deploy", Kind = IdentityKind.Key };
        WithVault(window =>
        {
            _ = window.Dialogs.EditIdentityAsync(identity, new IdentitySecret { PrivateKey = "a key", Passphrase = "of the old key" });
            window.Settle();
            TextBox passphrase = window.Find<TextBox>("identity-passphrase", window.Dialogs);
            Assert.Null(passphrase.Text);
            PressEye(window, passphrase);
            Assert.Equal("of the old key", passphrase.Text);

            window.Find<TextBox>("identity-key", window.Dialogs).Text = "another key";
            window.Settle();
            Assert.Null(passphrase.Text);
        }, identity.Id);
    }
}
