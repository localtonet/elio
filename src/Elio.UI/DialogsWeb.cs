using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Elio.Core;

namespace Elio.UI;

public sealed partial class DialogHost
{
    /// <summary>
    /// What goes with the switch for the web version, shown while it is ticked: the port, the names it is reached by
    /// from outside, the address, a code to set its password with, and the browsers that are logged in.
    /// </summary>
    private Control WebDetails(CheckBox enabled, TextBox port, TextBox names, CheckBox programs)
    {
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Tag = "web-status" };
        var address = new TextBox { IsReadOnly = true, FontSize = 12, Tag = "web-address" };
        Avalonia.Automation.AutomationProperties.SetName(address, L.T("Address of the web version"));
        var addressRow = new StackPanel { Spacing = 8, Children = { address, CopyButton(address) } };

        var code = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = ElioColors.Text, IsVisible = false, Tag = "web-code" };
        Button newCode = MakeButton(L.T("New setup code"), primary: false);
        newCode.HorizontalAlignment = HorizontalAlignment.Left;
        newCode.Tag = "web-new-code";
        var signedIn = new TextBlock { FontSize = 12, Foreground = ElioColors.TextMuted, VerticalAlignment = VerticalAlignment.Center, Tag = "web-signed-in" };
        Button logOut = MakeButton(L.T("Log out all browsers"), primary: false);
        logOut.Tag = "web-log-out";

        void Show()
        {
            // What is served now is what was saved; a box that was only just ticked serves nothing yet.
            bool saved = AppServices.Settings.WebEnabled;
            string? running = saved ? WebHosting.Address : null;
            status.Text = saved && WebHosting.Fetching ? L.T("Downloading the web version...")
                : saved && WebHosting.Problem is { } problem ? problem
                : running is not null ? L.T("Served now. Open the address in a browser on this computer.")
                : L.T("Served once you save. The first time, about 9 MB are downloaded.");
            status.Foreground = saved && WebHosting.Problem is not null && !WebHosting.Fetching ? ElioColors.Danger : ElioColors.TextMuted;
            address.Text = running ?? string.Empty;
            addressRow.IsVisible = running is not null;
            newCode.IsVisible = running is not null;

            int browsers = running is null ? 0 : WebHosting.Login.Sessions.Count;
            signedIn.Text = L.T("Browsers logged in: {0}", browsers);
            signedIn.IsVisible = logOut.IsVisible = browsers > 0;
        }

        newCode.Click += (_, _) =>
        {
            code.Text = L.T("Type this in the browser within ten minutes to set the password: {0}", WebHosting.Login.NewCode());
            code.IsVisible = true;
        };
        logOut.Click += (_, _) =>
        {
            WebHosting.Login.ForgetAll();
            Show();
        };

        var details = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(26, 0, 0, 0),
            Children =
            {
                Field(L.T("Port"), port),
                Field(L.T("Names it is reached by through a tunnel or reverse proxy (empty: only this computer)"), names),
                programs,
                status,
                addressRow,
                newCode,
                code,
                new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8, Children = { signedIn, logOut } },
                new TextBlock
                {
                    Text = L.T("To reach it from outside, publish the port with a tunnel such as Localtonet and add the tunnel's name above. Whoever logs in can use every saved server and password."),
                    Foreground = ElioColors.TextMuted,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                },
            },
        };

        // It starts, stops and is logged in to on its own, also while this is being looked at.
        void Changed() => Dispatcher.UIThread.Post(Show);
        details.AttachedToVisualTree += (_, _) =>
        {
            WebHosting.Changed += Changed;
            WebHosting.Login.Changed += Changed;
        };
        details.DetachedFromVisualTree += (_, _) =>
        {
            WebHosting.Changed -= Changed;
            WebHosting.Login.Changed -= Changed;
        };

        void Toggle()
        {
            details.IsVisible = enabled.IsChecked == true;
            Show();
        }

        enabled.IsCheckedChanged += (_, _) => Toggle();
        Toggle();
        return details;
    }
}
