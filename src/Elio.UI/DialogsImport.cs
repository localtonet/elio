using Avalonia.Controls;
using Elio.Core;

namespace Elio.UI;

/// <summary>One thing a cloud provider wants to be told before it lists an account's servers.</summary>
/// <param name="Secret">Whether it is shown as dots while typed.</param>
/// <param name="Value">What the box starts out holding: what the vault remembered, if anything.</param>
/// <param name="Optional">Whether the form may be sent with this left empty.</param>
/// <param name="Placeholder">An example of what belongs in the box.</param>
public sealed record CredentialField(string Label, bool Secret, string? Value = null, bool Optional = false, string? Placeholder = null);

/// <summary>What was typed into each field, in the order the fields were given, and whether to keep it.</summary>
public sealed record CredentialAnswer(IReadOnlyList<string> Values, bool Remember);

/// <content>Asking for what a cloud import needs to sign in with.</content>
public sealed partial class DialogHost
{
    /// <summary>
    /// Asks for an account's credentials. They are asked for every time unless the user ticks the box that keeps
    /// them in the vault, which starts out unticked.
    /// </summary>
    /// <param name="offerRemember">Whether there is a vault to keep them in.</param>
    /// <param name="remembered">Whether what the boxes hold came from the vault, so the box that keeps them starts ticked.</param>
    /// <param name="more">What else can be chosen there, shown under everything else.</param>
    /// <param name="check">
    /// Tries what was typed while the form stays up. What it returns says what was wrong, in the place of
    /// <paramref name="note"/>, and the user can type again. Null takes it.
    /// </param>
    /// <returns>What was entered, or null if cancelled.</returns>
    public Task<CredentialAnswer?> AskCredentialsAsync(string title, string note, IReadOnlyList<CredentialField> fields, bool offerRemember, bool remembered, string? confirm = null, Control? more = null, Func<IReadOnlyList<string>, Task<string?>>? check = null) => Enqueue<CredentialAnswer?>(null, result =>
    {
        TextBlock said = Paragraph(note);
        var body = new StackPanel { Spacing = 12, Children = { said } };
        var inputs = new List<TextBox>();
        foreach (CredentialField field in fields)
        {
            TextBox input = Input(field.Value, field.Secret, "credential-" + inputs.Count);
            input.PlaceholderText = field.Placeholder;
            inputs.Add(input);
            body.Children.Add(Field(field.Label, input));
        }

        CheckBox remember = Check(L.T("Remember in the vault"), remembered, "remember");
        remember.IsVisible = offerRemember;
        body.Children.Add(remember);
        if (more is not null) body.Children.Add(more);

        // It has its place from the start, or the form would jump when it comes.
        var working = new ProgressBar { Height = 3, MinHeight = 3, CornerRadius = new Avalonia.CornerRadius(1.5), Opacity = 0 };
        if (check is not null) body.Children.Add(working);

        Button ok = MakeButton(confirm ?? L.T("Import"), primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);

        async Task SubmitAsync()
        {
            if (!ok.IsEnabled) return;

            List<string> values = inputs.Select(input => input.Text?.Trim() ?? string.Empty).ToList();

            // Left empty where something is needed, the form stays up with the keyboard in the box that wants filling.
            for (int i = 0; i < values.Count; i++)
            {
                if (fields[i].Optional || values[i].Length > 0) continue;
                inputs[i].Focus();
                return;
            }

            if (check is not null)
            {
                // A button that is held has no use for the keyboard, and with nothing that has it Escape closes no form.
                ok.IsEnabled = false;
                (working.IsIndeterminate, working.Opacity) = (true, 1);
                Focus();
                try
                {
                    if (await check(values) is { } wrong)
                    {
                        (said.Text, said.Foreground) = (wrong, ElioColors.Danger);
                        inputs[0].Focus();
                        inputs[0].SelectAll();
                        return;
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    result.TrySetException(ex);
                    return;
                }
                finally
                {
                    ok.IsEnabled = true;
                    (working.IsIndeterminate, working.Opacity) = (false, 0);
                }
            }

            result.TrySetResult(new CredentialAnswer(values, offerRemember && remember.IsChecked == true));
        }

        ok.Click += (_, _) => _ = SubmitAsync();
        cancel.Click += (_, _) => result.TrySetResult(null);
        foreach (TextBox input in inputs) SubmitOnEnter(input, () => _ = SubmitAsync());
        if (inputs.Count > 0)
        {
            FocusWhenShown(inputs[0]);

            // Typing replaces what the box starts out with. A new password typed in front of the dots of the old one
            // would be neither of them.
            inputs[0].AttachedToVisualTree += (_, _) => inputs[0].SelectAll();
        }

        return Frame(title, body, cancel, ok);
    });

    /// <summary>
    /// Shows the fingerprint of a certificate this computer does not trust, for the user to compare with the one the
    /// server itself shows, and asks whether to accept exactly that certificate. Cancel is the answer the dialog starts
    /// on, and closing it says no.
    /// </summary>
    /// <param name="where">Where the user finds the fingerprint to compare with, on the server's side.</param>
    /// <returns>Whether the user accepted it.</returns>
    public Task<bool> AskTrustCertificateAsync(string title, string host, string fingerprint, string where) => Enqueue(false, result =>
    {
        var shown = new Border
        {
            Background = ElioColors.Surface,
            BorderBrush = ElioColors.Border,
            BorderThickness = new Avalonia.Thickness(1),
            CornerRadius = new Avalonia.CornerRadius(ElioStyle.ControlRadius),
            Padding = new Avalonia.Thickness(10, 8),
            Child = new SelectableTextBlock
            {
                Text = fingerprint,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                FontFamily = new Avalonia.Media.FontFamily("Consolas, Menlo, monospace"),
                FontSize = 12,
                Foreground = ElioColors.Text,
                Tag = "certificate-fingerprint",
            },
        };

        var body = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                Paragraph(L.T("{0} presented a certificate this computer does not trust. A server that signed its own certificate, as Proxmox VE does when it is set up, always looks like this; so does someone in between pretending to be the server.", host)),
                Paragraph(L.T("Its SHA-256 fingerprint is:")),
                shown,
                Paragraph(where),
                Paragraph(L.T("Trust it only if the two are the same. Only this certificate is accepted for {0}, and a different one later is refused.", host)),
            },
        };

        Button trust = MakeButton(L.T("Trust this certificate"), primary: true);
        Button cancel = MakeButton(L.T("Cancel"), primary: false);
        trust.Click += (_, _) => result.TrySetResult(true);
        cancel.Click += (_, _) => result.TrySetResult(false);
        FocusWhenShown(cancel);
        return Frame(title, body, cancel, trust);
    });
}
