using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>A saved serial server, from the server list through the terminal to a socket on this computer.</summary>
[Collection(WindowCollection.Name)]
public sealed class RawTcpWindowTests(WindowFixture app)
{
    [EngineFact]
    public void ARefusedConnectionCanBeRetriedOnTheMappedPort() => app.Run(window =>
    {
        // Reserve the port without listening until the first attempt has failed.
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var host = new HostEntry
        {
            Name = "serial", Kind = HostKind.RawTcp, Address = "127.0.0.1", Port = ((IPEndPoint)server.LocalEndPoint!).Port,
        };
        _ = window.View.Workspace.OpenAsync(host);
        window.Until(() => window.All<Button>("pane-action").Any(b => Equals(b.Content, L.T("Try again"))), "the retry button");
        server.Listen(1);
        window.Click(window.Find<Button>("pane-action"));
        window.Until(() => server.Poll(0, SelectMode.SelectRead) && window.View.Workspace.LiveConnections == 1, "the retry");
        using Socket peer = server.Accept();
        peer.Send("ready\r\n"u8);
        var pane = (TerminalPane)Assert.Single(Assert.Single(window.View.Workspace.Tabs).AllPanes);
        window.Until(() => pane.View.Session?.LastLines(1, 100) == "ready", "a reply after retrying");
    });

    [EngineTheory]
    [InlineData(false, null)]
    [InlineData(true, "GBK")]
    public void TheSamePane_CanTalkToTheDeviceAgainAfterADrop(bool automatic, string? charset) => app.Run(window =>
    {
        using var server = new GreetingServer();
        server.Entry.Charset = charset;
        WorkspaceView workspace = window.View.Workspace;
        try
        {
            window.Click(window.Find<Border>("welcome-add-server"));
            window.Find<ComboBox>("kind", window.Dialogs).SelectedIndex = (int)HostKind.RawTcp;
            window.Settle();
            window.Type(window.Find<TextBox>("name", window.Dialogs), server.Entry.Name);
            window.Type(window.Find<TextBox>("address", window.Dialogs), server.Entry.Address);
            window.Type(window.Find<TextBox>("port", window.Dialogs), server.Entry.Port.ToString());
            window.Click(window.Find<Button>("advanced", window.Dialogs));
            window.Find<CheckBox>("reconnect", window.Dialogs).IsChecked = automatic;
            if (charset is not null) window.Find<ComboBox>("charset", window.Dialogs).SelectedItem = charset;
            window.Click(window.Find<Button>("primary", window.Dialogs));
            HostEntry host = Assert.Single(AppServices.Library.Hosts, h => h.Name == server.Entry.Name);
            HostEntry saved = WindowDriver.Saved<HostLibrary>("HostStore").Hosts.Single(h => h.Id == host.Id);
            Assert.Equal((HostKind.RawTcp, server.Entry.Address, server.Entry.Port, automatic, charset),
                (saved.Kind, saved.Address, saved.Port, saved.AutoReconnect, saved.Charset));

            Border row = window.Find<Border>(host.Id, window.View.HostList);
            Assert.Contains(WindowDriver.Texts(row), line => line.Contains($"{host.Address}:{host.Port}", StringComparison.Ordinal));
            window.Choose(row, L.T("Connect"));
            window.Until(() => workspace.LiveConnections == 1 && server.Connections == 1, "the serial server connection");
            var pane = (TerminalPane)Assert.Single(Assert.Single(workspace.Tabs).AllPanes);
            var first = pane.View.Session;
            Exchange("status");

            server.Break();
            if (!automatic)
            {
                window.Until(() => window.All<Button>("pane-action").Any(b => Equals(b.Content, L.T("Reconnect"))), "the reconnect button");
                window.Click(window.Find<Button>("pane-action"));
            }

            window.Until(() => server.Connections == 1 && workspace.LiveConnections == 1, "a new connection");
            Assert.Same(pane, Assert.Single(Assert.Single(workspace.Tabs).AllPanes));
            Assert.NotSame(first, pane.View.Session);
            Exchange("version");

            window.Choose(pane.View, L.T("Send hex"));
            window.Type(window.Find<TextBox>("text", window.Dialogs), "41 00 0d 0a");
            window.Click(window.Find<Button>("primary", window.Dialogs));
            string bytes = string.Empty;
            window.Until(() => (bytes += server.Heard()).Length >= 4, "the hex message");
            Assert.Equal("A\0\r\n", bytes);

            void Exchange(string command)
            {
                window.Until(() => pane.View.Session!.LastLines(1, 100) == GreetingServer.Greeting, "the greeting");
                server.Say("串口>", end: string.Empty);
                window.Until(() => pane.View.Session!.LineBeforeCursor() == "串口>", "the device prompt");

                // Neither connecting nor clearing the terminal may send the device anything.
                workspace.ClearActive();
                pane.View.Focus();
                window.Window.KeyTextInput(command);
                window.Press(PhysicalKey.Enter);
                string heard = string.Empty;
                window.Until(() => (heard += server.Heard()).Contains('\r'), "the command and Enter");
                Assert.Equal(command + "\r", heard);
            }
        }
        finally
        {
            AppServices.Library.Hosts.RemoveAll(h => h.Name == server.Entry.Name);
            AppServices.SaveLibrary();
        }
    });
}
