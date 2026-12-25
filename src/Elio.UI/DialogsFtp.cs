using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Elio.Core;

namespace Elio.UI;

/// <content>The part of the server form that is about an FTP server.</content>
public sealed partial class DialogHost
{
    // The name that everybody may log in under where a server lets everybody in.
    private const string AnyoneOverFtp = "anonymous";

    private sealed class FtpFields
    {
        private static readonly FtpEncryption[] Ways = [FtpEncryption.WhenOffered, FtpEncryption.Required, FtpEncryption.FromTheStart, FtpEncryption.None];

        private readonly FtpSettings _before;
        private readonly List<string> _charsets = [.. Charsets.Common];
        private readonly TextBox _port;
        private readonly ComboBox _encryption;
        private readonly TextBox _folder;
        private readonly ComboBox _charset;
        private readonly TextBlock _open = Label(L.T("Everyone on the way to the server can read the password and the files."));

        public StackPanel View { get; }

        /// <summary>Another way of encrypting was chosen.</summary>
        public event Action? Changed;

        /// <param name="port">The box with the port, which follows the encryption while it is still the usual one.</param>
        public FtpFields(HostEntry? existing, TextBox port)
        {
            _before = existing?.Ftp ?? new FtpSettings();
            _port = port;
            _encryption = new ComboBox
            {
                ItemsSource = new[]
                {
                    L.T("With TLS where the server offers it"),
                    L.T("Always with TLS (FTPS)"),
                    L.T("With TLS from the start (implicit FTPS, port {0})", FtpSettings.UsualEncryptedPort),
                    L.T("None"),
                },
                SelectedIndex = Math.Max(0, Array.IndexOf(Ways, _before.Encryption)),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Tag = "ftp-encryption",
            };
            _encryption.SelectionChanged += (_, _) =>
            {
                Show();
                Changed?.Invoke();
            };

            // A box of its own, so that the folder of a shell or one to share is never taken for one on the server.
            _folder = Input(existing?.Kind == HostKind.Ftp ? existing.Directory : null, tag: "ftp-folder");

            // A path reads from left to right in every language.
            _folder.FlowDirection = FlowDirection.LeftToRight;

            // The first one is what a terminal would have as UTF-8. Here it is found out from the names themselves. One that is
            // not on the list, as a server file can name it, is offered as well.
            string? current = existing?.Kind == HostKind.Ftp ? Charsets.NameOf(existing.Charset) : null;
            if (current is not null && !_charsets.Contains(current)) _charsets.Add(current);
            _charset = new ComboBox
            {
                ItemsSource = _charsets.Skip(1).Prepend(L.T("Automatic")).ToList(),
                SelectedIndex = current is null ? 0 : _charsets.IndexOf(current),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Tag = "ftp-charset",
            };
            View = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    Field(L.T("Encryption"), _encryption),
                    _open,
                    Field(L.T("Folder to open first (empty for the one the server chooses)"), _folder),
                    Field(L.T("Character set of the file names"), _charset),
                    Label(L.T("If the server has SSH as well, add it as an SSH server: its files then open over SFTP, which is always encrypted.")),
                },
            };
            Show();
        }

        private FtpEncryption Chosen => Ways[Math.Max(0, _encryption.SelectedIndex)];

        public int UsualPort => FtpSettings.PortFor(Chosen);

        public string? Folder => string.IsNullOrWhiteSpace(_folder.Text) ? null : _folder.Text.Trim();

        public string? Charset => _charset.SelectedIndex > 0 ? _charsets[_charset.SelectedIndex] : null;

        /// <summary>What is chosen about the connection, or null when that is to leave it to Elio.</summary>
        public FtpSettings? Read() => FtpSettings.Stored(new FtpSettings { Encryption = Chosen, Unknown = _before.Unknown });

        /// <summary>Puts the usual port in the place of the other usual one.</summary>
        public void FollowPort()
        {
            if (_port.Text == Text(FtpSettings.UsualPort) || _port.Text == Text(FtpSettings.UsualEncryptedPort)) _port.Text = Text(UsualPort);
        }

        public void SubmitWith(Action submit) => SubmitOnEnter(_folder, submit);

        private void Show() => _open.IsVisible = Chosen == FtpEncryption.None;

        private static string Text(int port) => port.ToString(CultureInfo.InvariantCulture);
    }
}
