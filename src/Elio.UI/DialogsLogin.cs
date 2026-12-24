using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;

namespace Elio.UI;

/// <content>What a login takes besides a password: the answer to a question of the server's, and the key for one-time codes.</content>
public sealed partial class DialogHost
{
    // An answer is a code or a few words. The limit keeps a slip of the hand, such as a whole pasted file, from
    // going to a server.
    private const int LongestLoginAnswer = 256;

    /// <summary>
    /// Puts a question that a server asked during a login to the user. The question is the server's and is shown
    /// as such, in a box of its own under a line that says so: what the dialog says in Elio's name stays apart
    /// from it, so that a server cannot word a question to look like one of Elio's.
    /// </summary>
    /// <param name="server">The name the server has in Elio, which is what the user knows it by.</param>
    /// <param name="account">The user name and address the login is for.</param>
    /// <param name="question">The question, as <see cref="LoginQuestion"/> holds it: cleaned and limited in length already.</param>
    /// <param name="cancellation">Fires when the login ended for another reason. The question then goes away by itself.</param>
    /// <returns>What was typed, or null when the user closed the question or the login ended.</returns>
    public async Task<string?> AskLoginQuestionAsync(string server, string account, LoginQuestion question, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return null;

        CancellationTokenRegistration ended = default;
        try
        {
            return await Enqueue<string?>(null, result =>
            {
                // The login may have ended while this waited its turn behind another dialog, and may end while it
                // is on screen. Either way nobody is left to take the answer.
                if (cancellation.IsCancellationRequested) result.TrySetResult(null);
                else ended = cancellation.Register(() => Dispatcher.UIThread.Post(() => result.TrySetResult(null)));

                // Hidden while typed, as a password is, unless the server said it may be seen.
                TextBox input = Input(secret: !question.Echo, tag: "login-answer");
                input.MaxLength = LongestLoginAnswer;
                Button send = MakeButton(L.T("Send"), primary: true);
                Button cancel = MakeButton(L.T("Cancel"), primary: false);
                void Submit() => result.TrySetResult(input.Text ?? string.Empty);
                send.Click += (_, _) => Submit();
                cancel.Click += (_, _) => result.TrySetResult(null);
                SubmitOnEnter(input, Submit);
                FocusWhenShown(input);

                var said = new StackPanel { Spacing = 4 };
                if (question.Instruction.Length > 0)
                    said.Children.Add(new TextBlock { Text = question.Instruction, Foreground = ElioColors.TextMuted, TextWrapping = TextWrapping.Wrap });
                said.Children.Add(new TextBlock { Text = question.Text, Foreground = ElioColors.Text, TextWrapping = TextWrapping.Wrap, Tag = "login-question" });

                // Clipped, so that nothing a server sends is drawn outside its box, over what Elio says around it.
                var quote = new Border
                {
                    Background = ElioColors.Surface,
                    BorderBrush = ElioColors.Border,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(ElioStyle.ControlRadius),
                    Padding = new Thickness(12, 9),
                    ClipToBounds = true,
                    Child = said,
                };

                return Frame(
                    server,
                    new StackPanel
                    {
                        Spacing = 12,
                        Children =
                        {
                            Paragraph(L.T("The server asks a question to log in as {0}. What you type is sent to the server.", account)),
                            Field(L.T("The server's own words"), quote),
                            Field(L.T("Your answer"), input),
                        },
                    },
                    cancel,
                    send);
            });
        }
        finally
        {
            ended.Dispose();
        }
    }

    /// <summary>
    /// The field of a server or an identity that takes the key its one-time codes are worked out from: the key
    /// itself or the otpauth:// address a QR code holds. Of a key that is saved, only that it is saved is ever
    /// shown. It can be replaced by typing another, and taken away with the box under the field.
    /// </summary>
    private sealed class OneTimeKeyField
    {
        private readonly TextBox _key = Input(secret: true, tag: "one-time-key");
        private readonly CheckBox _remove = Check(L.T("Remove the saved key"), false, "one-time-key-remove");

        // The key that was typed, in the form the vault keeps. Null when nothing was.
        private string? _typed;

        public Control View { get; }

        /// <param name="saved">Whether a key is saved now.</param>
        public OneTimeKeyField(bool saved)
        {
            // The key is kept in the vault and nowhere else, so without a vault there is nowhere to put one.
            bool vault = AppServices.Vault.IsAvailable;
            _key.IsEnabled = vault;
            _key.PlaceholderText = saved ? L.T("Saved. Leave empty to keep it.") : L.T("The key, or the address that starts with otpauth://");
            _remove.IsVisible = saved;

            View = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    Field(L.T("Key for one-time codes (optional)"), _key),
                    _remove,
                    new TextBlock
                    {
                        Text = vault
                            ? L.T("With a key here, Elio answers the server's question for a one-time code by itself. The key is kept in the vault beside the rest of this login, so whoever can open the vault has both.")
                            : L.T("A key for one-time codes is kept in the vault only, and there is nowhere safe to keep one on this device."),
                        FontSize = 12,
                        Foreground = ElioColors.TextMuted,
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
            };
        }

        /// <summary>Lets Enter in the field save the form, as it does in the fields around it.</summary>
        public void OnEnter(Action submit) => SubmitOnEnter(_key, submit);

        /// <summary>Reads what was typed. False with words for the user when it is not a key.</summary>
        public bool TryRead(out string problem)
        {
            (_typed, problem) = (null, string.Empty);
            if (string.IsNullOrWhiteSpace(_key.Text)) return true;
            if (OneTimeKey.Parse(_key.Text, out problem) is not OneTimeKey key) return false;

            _typed = key.Write();
            return true;
        }

        /// <summary>
        /// Files the key of a server or an identity in the vault under the id for it, after <see cref="TryRead"/>, or
        /// takes the saved one away when that was asked for or the server no longer logs in over SSH. A key typed with
        /// the box ticked replaces the old one, which is gone either way.
        /// </summary>
        /// <returns>False, with words for the user, when a key was typed and the vault did not take it.</returns>
        public bool Store(Guid owner, bool ssh, out string problem)
        {
            problem = string.Empty;
            Guid id = OneTimeKey.SecretId(owner);
            Vault vault = AppServices.Vault;

            if (ssh && _typed is string key)
            {
                // A vault that is locked and stays locked takes nothing and says nothing. The user would go on
                // believing the key was saved, so it is looked for again.
                vault.Set(id, key);
                if (vault.Get(id) == key) return true;

                problem = L.T("The key for one-time codes could not be saved, because the vault is locked.");
                return false;
            }

            // As for a proxy's password: tidying up is no reason to raise a Windows Hello prompt on every save.
            if ((!ssh || _remove.IsChecked == true) && !vault.IsLocked) vault.Remove(id);
            return true;
        }
    }
}
