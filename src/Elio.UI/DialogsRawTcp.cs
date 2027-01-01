using Avalonia.Controls;
using Elio.Core;

namespace Elio.UI;

/// <content>The part of the server form for a serial line mapped to a TCP port.</content>
public sealed partial class DialogHost
{
    private sealed class RawTcpFields
    {
        private readonly TextBox _port, _script;
        private readonly Control[] _unused;
        private Control[] _hidden = [];
        private string? _otherPort, _otherScript;
        private HostKind _otherKind;

        public TextBlock View { get; } = Label(L.T("Use the TCP port mapped to the serial port. Set transparent TCP Server mode and the baud rate on the device. Raw TCP is unencrypted."));

        public RawTcpFields(HostKind kind, TextBox port, TextBox script, params Control[] unused)
        {
            _port = port;
            _script = script;
            _unused = unused;
            _otherKind = kind;
            Show(kind == HostKind.RawTcp);
        }

        // When returning to the previous kind, keep even an unusual choice such as SSH on port 23.
        public bool SwitchTo(HostKind kind)
        {
            bool raw = kind == HostKind.RawTcp;
            bool returning = kind == _otherKind;
            if (!raw) _otherKind = kind;
            if (raw == View.IsVisible) return false;

            // Never send a login script intended for another server to the serial line.
            (_port.Text, _otherPort) = (_otherPort, _port.Text);
            (_script.Text, _otherScript) = (_otherScript, _script.Text);
            Show(raw);
            return raw || returning;
        }

        private void Show(bool raw)
        {
            View.IsVisible = raw;
            // Some hints are already hidden according to their own checkboxes.
            // Restore only the controls that this form hid.
            if (raw) _hidden = _unused.Where(control => control.IsVisible).ToArray();
            foreach (Control control in _hidden) control.IsVisible = !raw;
            if (!raw) _hidden = [];
        }
    }
}
