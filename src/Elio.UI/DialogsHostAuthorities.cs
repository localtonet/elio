using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Elio.Core;

namespace Elio.UI;

/// <summary>What the user asked for in the list of certificate authorities.</summary>
public enum HostAuthorityAction
{
    Close,
    Add,
    Remove,
}

/// <summary>What was chosen in the list of certificate authorities, and for which one when it is about one.</summary>
public sealed record HostAuthorityChoice(HostAuthorityAction Action, HostAuthority? Authority = null);

/// <content>The certificate authorities the user trusts to vouch for servers.</content>
public sealed partial class DialogHost
{
    private static readonly FontFamily KeyFont = new("Consolas, Menlo, monospace");

    /// <summary>
    /// Lists the trusted authorities and says what the user wants done. The work itself is the caller's, since only
    /// one dialog shows at a time.
    /// </summary>
    public Task<HostAuthorityChoice> ShowHostAuthoritiesAsync(IReadOnlyList<HostAuthority> authorities) => Enqueue(new HostAuthorityChoice(HostAuthorityAction.Close), result =>
    {
        var rows = new StackPanel { Spacing = 14 };
        foreach (HostAuthority authority in authorities)
        {
            Button remove = SmallButton(L.T("Remove"), "authority-remove");
            remove.HorizontalAlignment = HorizontalAlignment.Left;
            remove.Margin = new Thickness(0, 5, 0, 0);
            remove.Click += (_, _) => result.TrySetResult(new HostAuthorityChoice(HostAuthorityAction.Remove, authority));

            string added = L.T("Added {0}", $"{authority.AddedAt.ToLocalTime():g}");
            rows.Children.Add(new StackPanel
            {
                Tag = "authority",
                Children =
                {
                    // Nothing here is cut short with dots: the patterns say which servers are trusted, and a
                    // fingerprint that cannot be read to its end cannot be compared.
                    new TextBlock { Text = authority.Patterns, Foreground = ElioColors.Text, FontSize = ElioStyle.BaseFontSize, FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap, Tag = "authority-patterns" },
                    new SelectableTextBlock { Text = $"{authority.KeyType} {authority.Fingerprint}", Foreground = ElioColors.TextMuted, FontFamily = KeyFont, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0), Tag = "authority-fingerprint" },
                    new TextBlock { Text = authority.Comment.Length > 0 ? $"{authority.Comment}  ·  {added}" : added, Foreground = ElioColors.TextMuted, FontSize = ElioStyle.SmallFontSize, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) },
                    remove,
                },
            });
        }

        TextBlock intro = Paragraph(L.T("A certificate authority vouches for servers. A server that matches the host patterns of an authority listed here, and shows a certificate signed by it, is trusted without a question. The list stays on this device."));
        intro.Foreground = ElioColors.TextMuted;

        Button close = MakeButton(L.T("Close"), primary: false);
        Button add = MakeButton(L.T("Add authority"), primary: true);
        add.Tag = "authority-add";
        close.Click += (_, _) => result.TrySetResult(new HostAuthorityChoice(HostAuthorityAction.Close));
        add.Click += (_, _) => result.TrySetResult(new HostAuthorityChoice(HostAuthorityAction.Add));

        // Everything but the title and the buttons scrolls. On a phone held sideways there is room for little else, and
        // an authority that cannot be scrolled to could not be removed there.
        var body = new StackPanel { Spacing = 14, Children = { intro } };
        body.Children.Add(authorities.Count == 0 ? Paragraph(L.T("No certificate authority is trusted on this device.")) : rows);
        Control frame = Frame(
            L.T("Certificate authorities"),
            new ScrollViewer { MaxHeight = 440, Margin = ScrollOutset, Content = new Border { Padding = ScrollInset, Child = body } },
            close,
            add);
        if (frame is Border card) card.Width = 560;
        return frame;
    });

    /// <summary>Asks for the line that names an authority, and reads it. What is wrong with a line is said under the box.</summary>
    /// <returns>The authority the line names, or null if cancelled. Nothing is trusted yet.</returns>
    public Task<HostAuthority?> AskHostAuthorityAsync() => Enqueue<HostAuthority?>(null, result =>
    {
        TextBox line = MultiLine(null, "authority-line");
        line.FontFamily = KeyFont;
        line.FontSize = 12;

        // A key is one long word. Wrapped, the whole line can be looked over before it is added.
        line.TextWrapping = TextWrapping.Wrap;
        line.PlaceholderText = "@cert-authority *.example.com ssh-ed25519 AAAA…";

        var error = new TextBlock { Foreground = ElioColors.Danger, IsVisible = false, TextWrapping = TextWrapping.Wrap, Tag = "authority-error" };
        Button next = MakeButton(L.T("Continue"), primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);
        next.Tag = "authority-continue";

        next.Click += (_, _) =>
        {
            try
            {
                result.TrySetResult(HostAuthority.Parse(line.Text ?? string.Empty));
            }
            catch (FormatException ex)
            {
                error.Text = ex.Message;
                error.IsVisible = true;
            }
        };
        cancel.Click += (_, _) => result.TrySetResult(null);
        FocusWhenShown(line);

        TextBlock hint = Paragraph(L.T("A pattern without a port is for port 22 only. For another port write it as [host]:port, for example [*.example.com]:2222."));
        hint.Foreground = ElioColors.TextMuted;

        return Frame(
            L.T("Add certificate authority"),
            new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    Paragraph(L.T("Paste the line for the authority as OpenSSH's known_hosts file has it: @cert-authority, then the host patterns, then the authority's public key.")),
                    line,
                    hint,
                    error,
                },
            },
            cancel,
            next);
    });

    /// <summary>
    /// Shows what an authority would be trusted for and asks whether to trust it. This is the one question between a
    /// pasted line and servers that are no longer asked about, so it says what follows from it in plain words.
    /// </summary>
    public Task<bool> ConfirmHostAuthorityAsync(HostAuthority authority) => Enqueue(false, result =>
    {
        Button trust = MakeButton(L.T("Trust this authority"), primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);
        trust.Tag = "authority-trust";
        trust.Click += (_, _) => result.TrySetResult(true);
        cancel.Click += (_, _) => result.TrySetResult(false);

        TextBlock Shown(string text, string tag) => new SelectableTextBlock { Text = text, Foreground = ElioColors.Text, FontFamily = KeyFont, FontSize = 12, TextWrapping = TextWrapping.Wrap, Tag = tag };

        var body = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Paragraph(L.T("Every server that matches these host patterns and shows a certificate signed by this key will be trusted without a question.")),
                new StackPanel { Children = { Label(L.T("Host patterns")), Shown(authority.Patterns, "authority-patterns") } },
                new StackPanel { Children = { Label(L.T("Key of the authority")), Shown($"{authority.KeyType} {authority.Fingerprint}", "authority-fingerprint") } },
            },
        };
        if (authority.Comment.Length > 0) body.Children.Add(new StackPanel { Children = { Label(L.T("Comment")), Shown(authority.Comment, "authority-comment") } });

        TextBlock warning = Paragraph(L.T("Whoever holds the private key of this authority can pass for any of these servers. Add it only if the line comes from the people who run the authority, and compare the fingerprint with theirs."));
        warning.Foreground = ElioColors.TextMuted;
        body.Children.Add(warning);

        return Frame(L.T("Trust this certificate authority?"), body, cancel, trust);
    });
}
