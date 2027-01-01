using Avalonia.Controls;
using Elio.Core;

namespace Elio.Tests;

[Collection(WindowCollection.Name)]
public sealed class RawTcpEditorTests(WindowFixture app)
{
    [Fact]
    public void MappedPortIsRequired_AndTheTerminalSettingsReopen() => app.Run(window =>
    {
        Task<HostEntry?> answer = window.Dialogs.EditHostAsync(null, [(null, "None")], []);
        window.Settle();
        ComboBox kind = window.Find<ComboBox>("kind", window.Dialogs);
        Assert.Equal(L.T("Raw TCP"), kind.Items[(int)HostKind.RawTcp]);
        kind.SelectedIndex = (int)HostKind.RawTcp;
        window.Settle();

        TextBox address = window.Find<TextBox>("address", window.Dialogs);
        TextBox port = window.Find<TextBox>("port", window.Dialogs);
        Assert.True(string.IsNullOrEmpty(port.PlaceholderText));
        Button save = window.Find<Button>("primary", window.Dialogs);
        void Rejected(string host, string number)
        {
            address.Text = host;
            port.Text = number;
            window.Click(save);
            window.Settle();
            Assert.False(answer.IsCompleted);
            Assert.Contains(L.T("An address and a valid port are required."), WindowDriver.Texts(window.Dialogs));
        }

        Rejected(" ", "4001");
        Rejected("127.0.0.1:4001", "4001");
        Rejected("tcp://127.0.0.1", "4001");
        foreach (string invalid in new[] { "", " ", "0", "-1", "65536", "COM1" }) Rejected("127.0.0.1", invalid);

        window.Type(port, "65535");
        window.Click(window.Find<Button>("advanced", window.Dialogs));
        window.Settle();
        foreach (string hidden in new[] { "user", "identity", "key", "baud", "flow", "terminal-type", "share-connection", "keep-alive", "ssh-environment" })
            Assert.Empty(window.All<Control>(hidden, window.Dialogs));
        window.Find<ComboBox>("charset", window.Dialogs).SelectedItem = "GBK";
        window.Find<CheckBox>("reconnect", window.Dialogs).IsChecked = false;
        window.Click(save);
        HostEntry saved = Assert.IsType<HostEntry>(WindowDriver.Answer(answer));
        Assert.Equal((HostKind.RawTcp, "127.0.0.1", 65535, "127.0.0.1:65535"), (saved.Kind, saved.Address, saved.Port, saved.Name));
        Assert.Equal("GBK", saved.Charset);
        Assert.False(saved.AutoReconnect);
        Assert.Null(saved.Serial);

        _ = window.Dialogs.EditHostAsync(saved, [(null, "None")], [saved]);
        window.Settle();
        Assert.Equal((int)HostKind.RawTcp, window.Find<ComboBox>("kind", window.Dialogs).SelectedIndex);
        Assert.Equal("65535", window.Find<TextBox>("port", window.Dialogs).Text);
        Assert.Equal("GBK", window.Find<ComboBox>("charset", window.Dialogs).SelectedItem);
        Assert.False(window.Find<CheckBox>("reconnect", window.Dialogs).IsChecked);
    });

    [Theory]
    [InlineData(HostKind.Ssh, 23)]
    [InlineData(HostKind.Telnet, 22)]
    public void ReturningToTheOriginalKindRestoresItsFields(HostKind original, int number) => app.Run(window =>
    {
        var entry = new HostEntry
        {
            Kind = original, Name = "lab", Address = "127.0.0.1", Port = number,
            User = original == HostKind.Ssh ? "alice" : "", LoginScript = "original",
        };
        Task<HostEntry?> answer = window.Dialogs.EditHostAsync(entry, [(null, "None")], [entry]);
        window.Settle();
        ComboBox kind = window.Find<ComboBox>("kind", window.Dialogs);
        TextBox port = window.Find<TextBox>("port", window.Dialogs);
        TextBox script = window.Find<TextBox>("script", window.Dialogs);
        string[] controls = ["user", "share-connection", "keep-alive", "ssh-environment", "mcp-commands", "mcp-files"];
        string[] Visible() => controls.Where(tag => window.All<Control>(tag, window.Dialogs).Any()).ToArray();
        string[] before = Visible();
        kind.SelectedIndex = (int)HostKind.RawTcp;
        window.Settle();
        Assert.Empty(Visible());
        Assert.True(string.IsNullOrEmpty(script.Text));
        port.Text = "4001";
        script.Text = "device";
        kind.SelectedIndex = (int)original;
        window.Settle();
        Assert.Equal(before, Visible());
        Assert.Equal((number.ToString(), "original"), (port.Text, script.Text));
        window.Click(window.Find<Button>("primary", window.Dialogs));
        HostEntry saved = Assert.IsType<HostEntry>(WindowDriver.Answer(answer));
        Assert.Equal((original, number, "original", entry.User), (saved.Kind, saved.Port, saved.LoginScript, saved.User));
    });

    [Fact]
    public void SwitchingTypesKeepsTheMappedPortAndLoginScriptSeparate() => app.Run(window =>
    {
        var ssh = new HostEntry { Name = "console", Address = "127.0.0.1", Port = 2222, User = "admin", KeyPath = "key", LoginScript = "ssh-only" };
        Task<HostEntry?> answer = window.Dialogs.EditHostAsync(ssh, [(null, "None")], [ssh]);
        window.Settle();
        ComboBox kind = window.Find<ComboBox>("kind", window.Dialogs);
        TextBox port = window.Find<TextBox>("port", window.Dialogs);
        TextBox script = window.Find<TextBox>("script", window.Dialogs);
        kind.SelectedIndex = (int)HostKind.RawTcp;
        Assert.True(string.IsNullOrEmpty(port.Text));
        Assert.True(string.IsNullOrEmpty(script.Text));
        port.Text = "23";
        kind.SelectedIndex = (int)HostKind.Ssh;
        Assert.Equal(("2222", "ssh-only"), (port.Text, script.Text));
        kind.SelectedIndex = (int)HostKind.RawTcp;
        window.Click(window.Find<Button>("primary", window.Dialogs));
        HostEntry saved = Assert.IsType<HostEntry>(WindowDriver.Answer(answer));
        Assert.Equal((HostKind.RawTcp, 23, "console"), (saved.Kind, saved.Port, saved.Name));
        Assert.True(saved.AutoReconnect);
        Assert.Empty(saved.User);
        Assert.Null(saved.KeyPath);
        Assert.Null(saved.LoginScript);
    });
}
