using Avalonia.Controls;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

[Collection(WindowCollection.Name)]
public sealed class WebSettingsTests(WindowFixture app)
{
    [Fact]
    public void TickingTheWebVersionShowsWhatGoesWithItAndSavingKeepsIt() => app.Run(window =>
    {
        AppSettings settings = AppServices.Settings;
        var (enabled, port, names, programs) = (settings.WebEnabled, settings.WebPort, settings.WebPublicHosts, settings.WebRunsPrograms);
        try
        {
            settings.WebEnabled = false;
            _ = window.View.ShowSettingsAsync();
            window.Settle();

            var box = window.Find<CheckBox>("web", window.Dialogs);
            Assert.DoesNotContain(L.T("Served once you save. The first time, about 9 MB are downloaded."), WindowDriver.Texts(window.Dialogs));
            box.IsChecked = true;
            window.Settle();
            var status = window.Find<TextBlock>("web-status", window.Dialogs);
            Assert.Equal(L.T("Served once you save. The first time, about 9 MB are downloaded."), status.Text);

            window.Find<TextBox>("web-port", window.Dialogs).Text = "48000";
            window.Find<TextBox>("web-names", window.Dialogs).Text = " elio.example.com ";
            window.Click(window.Find<Button>("primary", window.Dialogs));
            window.Settle();

            Assert.True(settings.WebEnabled);
            Assert.Equal(48000, settings.WebPort);
            Assert.Equal("elio.example.com", settings.WebPublicHosts);
            Assert.False(settings.WebRunsPrograms);
        }
        finally
        {
            (settings.WebEnabled, settings.WebPort, settings.WebPublicHosts, settings.WebRunsPrograms) = (enabled, port, names, programs);
            AppServices.SaveSettings();
        }
    });
}
