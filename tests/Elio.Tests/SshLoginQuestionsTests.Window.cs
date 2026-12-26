using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Elio.Connections;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

public sealed partial class SshLoginQuestionsTests
{
    /// <summary>
    /// Logins from the window, where the user is the one who answers: what is asked for, and what becomes of the saved
    /// password when a server says no. A login that fails costs nothing that is saved, and what is typed is saved once a
    /// login with it has worked.
    /// </summary>
    /// <remarks>A login over SSH that works opens a terminal, so those tests need its engine. A desktop needs none.</remarks>
    [Collection(WindowCollection.Name)]
    public sealed class FromTheWindow(WindowFixture app)
    {
        // They differ within the first eight characters, which are all that the password of a VNC server has.
        private const string Old = "old-one", New = "new-one", Slip = "a-slip";

        private const string Code = "135790", WrongCode = "135799";

        // What the server was sent in each login, in order.
        private readonly ConcurrentQueue<string> _heard = new();

        private StandingServer Server(Round[] rounds, Func<IReadOnlyList<string>, bool> accepts) => new(new Script
        {
            Offers = "keyboard-interactive",
            Rounds = rounds,
            Accepts = answers =>
            {
                _heard.Enqueue(string.Join(" and ", answers));
                return accepts(answers);
            },
        });

        private static HostEntry Alice(StandingServer server) => new() { Name = "pretend", Address = "127.0.0.1", Port = server.Port, User = "alice" };

        // Has the server in the list, with its key known and its password saved, for as long as the test takes.
        private void With(HostEntry host, HostKeyInfo? key, string? saved, Action<WindowDriver, WorkspaceView> test) => app.Run(window =>
        {
            // Where the system keeps no key, as on a Linux without a keyring, the vault saves nothing that is typed in a
            // window until it has a password of its own.
            bool needsPassword = !AppServices.Vault.IsAvailable;
            if (needsPassword)
            {
                VaultPassword.CostOverride = (64, 1, 1);
                AppServices.Vault.SetPassword("only for these tests");
            }

            AppServices.Library.Hosts.Add(host);
            if (key is not null) AppServices.KnownHosts.Trust(host.Address, host.Port, key.Algorithm, key.Fingerprint);
            if (saved is not null) AppServices.Vault.Set(ServerSecrets.PasswordId(host), saved);
            WorkspaceView workspace = window.View.Workspace;
            try
            {
                test(window, workspace);
            }
            finally
            {
                // A test that failed may have left a question open.
                while (window.Dialogs.Cancel()) window.Settle();
                AppServices.Library.Hosts.Remove(host);
                foreach (Guid id in ServerSecrets.IdsOf(host.Id)) AppServices.Vault.Remove(id);
                for (int open = workspace.Tabs.Count; open > 0; open--)
                {
                    _ = workspace.CloseActivePaneAsync();
                    window.Settle();
                }

                if (needsPassword)
                {
                    AppServices.Vault.Reset();
                    VaultPassword.CostOverride = null;
                }
            }
        });

        // Waits until the window asks for something in a box like this.
        private static TextBox Asked(WindowDriver window, string box)
        {
            window.Until(() => window.All<TextBox>(box, window.Dialogs).Count == 1, $"a question with the box \"{box}\"");
            return window.Find<TextBox>(box, window.Dialogs);
        }

        // Answers it. Nothing typed leaves the box as it is.
        private static void Answer(WindowDriver window, string box, string typed)
        {
            TextBox input = Asked(window, box);
            if (typed.Length > 0) window.Type(input, typed);
            window.Click(window.Find<Button>("primary", window.Dialogs));
        }

        private static void IsSaid(WindowDriver window, string text) => Assert.Contains(text, WindowDriver.Texts(window.Dialogs));

        private static void UntilOpen(WindowDriver window, int connections = 1) =>
            window.Until(() => window.View.Workspace.LiveConnections == connections && window.All<TextBox>("secret", window.Dialogs).Count == 0, "the login to work");

        // The button a desktop's pane has once its login was turned down.
        private static void Reconnect(WindowDriver window)
        {
            window.Until(() => window.All<Button>("pane-action").Any(button => Equals(button.Content, L.T("Reconnect"))), "the refusal");
            window.Click(window.Find<Button>("pane-action"));
        }

        [EngineFact]
        public void AfterAMistypedCode_TheSavedPasswordGoesWithTheNextOne()
        {
            using StandingServer server = Server([AsksForPassword, AsksForCode], answers => answers is [Password, Code]);
            HostEntry host = Alice(server);
            With(host, server.HostKey, Password, (window, workspace) =>
            {
                _ = workspace.OpenAsync(host);
                Answer(window, "login-answer", WrongCode);

                // Nobody knows which of the two was wrong, so the box says which of them it takes, and that there is one.
                TextBox box = Asked(window, "secret");
                IsSaid(window, L.T("Password or one-time code not accepted, try again"));
                IsSaid(window, L.T("Password"));
                Assert.Equal(L.T("Saved. Leave empty to keep it."), box.PlaceholderText);
                Answer(window, "secret", string.Empty);

                Answer(window, "login-answer", Code);
                UntilOpen(window);
                Assert.Equal([$"{Password} and {WrongCode}", $"{Password} and {Code}"], _heard);
                Assert.Equal(Password, AppServices.Vault.Get(host.Id));
            });
        }

        [EngineFact]
        public void ACodeTypedIntoTheBoxOfThePassword_DoesNotTakeThePlaceOfTheSavedOne()
        {
            using StandingServer server = Server([AsksForPassword, AsksForCode], answers => answers is [Password, Code]);
            HostEntry host = Alice(server);
            With(host, server.HostKey, Password, (window, workspace) =>
            {
                _ = workspace.OpenAsync(host);
                Answer(window, "login-answer", WrongCode);
                Answer(window, "secret", Code);
                Answer(window, "login-answer", Code);

                // An empty box means the saved one again, and not what was typed last.
                Assert.Equal(L.T("Saved. Leave empty to keep it."), Asked(window, "secret").PlaceholderText);
                Assert.Equal(Password, AppServices.Vault.Get(host.Id));
                Answer(window, "secret", string.Empty);
                Answer(window, "login-answer", Code);

                UntilOpen(window);
                Assert.Equal([$"{Password} and {WrongCode}", $"{Code} and {Code}", $"{Password} and {Code}"], _heard);
                Assert.Equal(Password, AppServices.Vault.Get(host.Id));
            });
        }

        [EngineFact]
        public void ANewPassword_IsSavedOnceTheLoginWithItHasWorked()
        {
            using StandingServer server = Server([AsksForPassword, AsksForCode], answers => answers is [New, Code]);
            HostEntry host = Alice(server);
            With(host, server.HostKey, Old, (window, workspace) =>
            {
                _ = workspace.OpenAsync(host);
                Answer(window, "login-answer", Code);
                Answer(window, "secret", New);

                Asked(window, "login-answer");
                Assert.Equal(Old, AppServices.Vault.Get(host.Id));
                Answer(window, "login-answer", Code);

                UntilOpen(window);
                Assert.Equal([$"{Old} and {Code}", $"{New} and {Code}"], _heard);
                Assert.Equal(New, AppServices.Vault.Get(host.Id));
            });
        }

        [EngineFact]
        public void AMistypedCodeWhereNoPasswordIsSaved_CanBeTypedAgain_AndNothingIsSavedForIt()
        {
            // Whoever has a Kerberos ticket is asked for no password, and may still be asked for a code.
            using StandingServer server = Server([AsksForCode], answers => answers is [Code]);
            HostEntry host = Alice(server);
            host.UseKerberos = true;
            With(host, server.HostKey, null, (window, workspace) =>
            {
                _ = workspace.OpenAsync(host);
                Answer(window, "login-answer", WrongCode);

                // What came of the ticket is said along with it.
                TextBox box = Asked(window, "secret");
                Assert.Contains(WindowDriver.Texts(window.Dialogs), text => text.StartsWith(L.T("The sign-in was not accepted. Check the user name, the password and the one-time code."), StringComparison.Ordinal));
                IsSaid(window, L.T("Password"));
                Assert.Null(box.PlaceholderText);
                Answer(window, "secret", string.Empty);

                Answer(window, "login-answer", Code);
                UntilOpen(window);
                Assert.Equal([WrongCode, Code], _heard);
                Assert.Null(AppServices.Vault.Get(host.Id));
            });
        }

        [EngineFact]
        public void ARefusedPassword_StaysSaved_IsNotSentAgainByItself_AndGivesWayToOneThatWorks()
        {
            using StandingServer server = Server([AsksForPassword], answers => answers is [New]);
            HostEntry host = Alice(server);
            With(host, server.HostKey, Old, (window, workspace) =>
            {
                _ = workspace.OpenAsync(host);
                Asked(window, "secret");
                IsSaid(window, L.T("Password not accepted, try again"));
                window.Press(PhysicalKey.Escape);
                window.Settle();
                Assert.Equal(Old, AppServices.Vault.Get(host.Id));
                Assert.DoesNotContain(host.Id, AppServices.Vault.Deleted.Keys);

                // Servers count wrong logins, so the next one starts with the question.
                _ = workspace.OpenAsync(host);
                Asked(window, "secret");
                Assert.Equal([Old], _heard);

                Answer(window, "secret", Slip);
                window.Until(() => _heard.Count == 2, "the login with what was typed");
                Asked(window, "secret");
                Assert.Equal(Old, AppServices.Vault.Get(host.Id));

                Answer(window, "secret", New);
                UntilOpen(window);
                Assert.Equal([Old, Slip, New], _heard);
                Assert.Equal(New, AppServices.Vault.Get(host.Id));
            });
        }

        [EngineFact]
        public void ASavedPasswordThatWasTurnedDown_CanBeSentOnceMore()
        {
            // As when the account was locked for a while.
            int logins = 0;
            using StandingServer server = Server([AsksForPassword], answers => Interlocked.Increment(ref logins) > 1 && answers is [Old]);
            HostEntry host = Alice(server);
            With(host, server.HostKey, Old, (window, workspace) =>
            {
                _ = workspace.OpenAsync(host);
                Asked(window, "secret");
                window.Press(PhysicalKey.Escape);

                _ = workspace.OpenAsync(host);
                Assert.Equal(L.T("Saved. Leave empty to keep it."), Asked(window, "secret").PlaceholderText);
                Answer(window, "secret", string.Empty);
                UntilOpen(window);

                // It is as good as before from here on, and nothing is asked any more.
                _ = workspace.OpenAsync(host);
                UntilOpen(window, connections: 2);
                Assert.Equal([Old, Old, Old], _heard);
                Assert.Equal(Old, AppServices.Vault.Get(host.Id));
            });
        }

        /// <summary>A VNC server that asks everyone for its password, one after the other.</summary>
        private sealed class VncServer : IDisposable
        {
            private static readonly byte[] Challenge = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
            private readonly VncStandIn _server = new();

            public VncServer(string password, ConcurrentQueue<string> heard)
            {
                _ = Task.Run(async () =>
                {
                    while (true)
                    {
                        try
                        {
                            await _server.ServeAsync(AnswerAsync);
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException)
                        {
                            // A viewer that has no password leaves to ask for it, or nobody has come for a while.
                        }
                        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
                        {
                            // The test is over.
                            return;
                        }
                    }
                });

                async Task AnswerAsync(VncStandIn.Visitor visitor)
                {
                    await visitor.GreetAsync("003.008");
                    await visitor.SendAsync(new Rfb().U8(1, 2));
                    await visitor.ReadAsync(1);
                    await visitor.SendAsync(new Rfb().Raw(Challenge));
                    byte[] answer = await visitor.ReadAsync(16);
                    string sent = new[] { Old, New, Slip, Password }.Single(known => VncAuth.Answer(Challenge, known).AsSpan().SequenceEqual(answer));
                    heard.Enqueue(sent);
                    if (sent != password)
                    {
                        await visitor.SendAsync(new Rfb().U32(1).Text("Authentication failed"));
                        return;
                    }

                    await visitor.SendAsync(new Rfb().U32(0));
                    await visitor.OpenAsync(40, 30);
                    await visitor.Stream.CopyToAsync(Stream.Null);
                }
            }

            public int Port => _server.Port;

            public void Dispose() => _server.Dispose();
        }

        [Fact]
        public void AVncServerThatSaysNo_LeavesTheSavedPassword_WhichGivesWayToOneThatWorks()
        {
            using var server = new VncServer(New, _heard);
            var host = new HostEntry { Name = "desk", Kind = HostKind.Vnc, Address = "127.0.0.1", Port = server.Port };
            Guid id = ServerSecrets.PasswordId(host);
            With(host, null, Old, (window, workspace) =>
            {
                _ = workspace.OpenAsync(host);
                Reconnect(window);
                TextBox box = Asked(window, "secret");
                Assert.Equal([Old], _heard);
                Assert.Equal(L.T("Saved. Leave empty to keep it."), box.PlaceholderText);
                Assert.Equal(Old, AppServices.Vault.Get(id));
                Assert.DoesNotContain(id, AppServices.Vault.Deleted.Keys);

                // Whoever sits at that computer may have said no, and says yes now: it is sent again when the user wants it.
                Answer(window, "secret", string.Empty);
                Reconnect(window);
                Answer(window, "secret", Slip);
                Reconnect(window);
                Asked(window, "secret");
                Assert.Equal([Old, Old, Slip], _heard);
                Assert.Equal(Old, AppServices.Vault.Get(id));

                Answer(window, "secret", New);
                UntilOpen(window);
                Assert.Equal([Old, Old, Slip, New], _heard);
                Assert.Equal(New, AppServices.Vault.Get(id));
            });
        }

        [Fact]
        public void AServerThatIsAVncServerFromNowOn_IsNotSentThePasswordItHadForSsh()
        {
            using var server = new VncServer(New, _heard);
            var host = new HostEntry { Name = "desk", Address = "127.0.0.1", Port = server.Port, User = "alice" };
            With(host, null, Password, (window, workspace) =>
            {
                host.Kind = HostKind.Vnc;
                _ = workspace.OpenAsync(host);
                Assert.Null(Asked(window, "secret").PlaceholderText);
                Assert.Empty(_heard);

                Answer(window, "secret", New);
                UntilOpen(window);
                Assert.Equal([New], _heard);

                // Each is there under its own id, for the day the server is changed back.
                Assert.Equal(New, AppServices.Vault.Get(ServerSecrets.PasswordId(host)));
                Assert.Equal(Password, AppServices.Vault.Get(host.Id));
            });
        }

        [Fact]
        public void AVncServerBehindSsh_ThatSaysNo_LeavesWhatIsSaved_AndTheFormShowsIt()
        {
            using var server = new StandingServer(TakesThePassword);
            using var behind = new VncServer(New, _heard);
            HostEntry host = Alice(server);
            Guid id = DesktopLogin.VncSecretId(host.Id);
            string Saved(string password) => new DesktopLogin("somebody", password, behind.Port).Write();
            With(host, server.HostKey, Password, (window, workspace) =>
            {
                AppServices.Vault.Set(id, Saved(Old));
                _ = workspace.OpenVncAsync(host);
                Answer(window, "credential-0", string.Empty);
                Reconnect(window);

                Assert.Equal(Old, Asked(window, "credential-0").Text);
                Assert.Equal("somebody", window.Find<TextBox>("credential-1", window.Dialogs).Text);
                Assert.Equal(behind.Port.ToString(CultureInfo.InvariantCulture), window.Find<TextBox>("credential-2", window.Dialogs).Text);
                Assert.Equal([Old], _heard);
                Assert.Equal(Saved(Old), AppServices.Vault.Get(id));

                // Typed as soon as the form is there, it takes the place of what the box holds.
                window.Window.KeyTextInput(New);
                window.Click(window.Find<Button>("primary", window.Dialogs));
                UntilOpen(window);
                Assert.Equal([Old, New], _heard);
                Assert.Equal(Saved(New), AppServices.Vault.Get(id));
                Assert.Equal(Password, AppServices.Vault.Get(host.Id));
            });
        }

        [Fact]
        public void HowADesktopBehindAServerIsShown_IsChosenWithItsLogin_AndKeptForTheServer()
        {
            using var server = new StandingServer(TakesThePassword);
            var computer = new RdpStandIn();
            HostEntry host = Alice(server);

            IRdpConnector? before = RdpSupport.Connector;
            RdpSupport.Connector = computer;
            try
            {
                With(host, server.HostKey, Password, (window, workspace) =>
                {
                    AppServices.Vault.Set(DesktopLogin.SecretId(host.Id), new DesktopLogin("bob", New, 3390).Write());
                    _ = workspace.OpenDesktopAsync(host, askLogin: true);
                    Asked(window, "credential-1");
                    window.Click(window.Find<Button>("desktop-more", window.Dialogs));
                    window.Settle();
                    window.Find<ComboBox>("desktop-quality", window.Dialogs).SelectedIndex = (int)DesktopQuality.Least;

                    // A port that is none brings the form back, with everything as it was.
                    Answer(window, "credential-2", "no port");
                    Asked(window, "credential-2");
                    window.Click(window.Find<Button>("desktop-more", window.Dialogs));
                    window.Settle();
                    Assert.Equal((int)DesktopQuality.Least, window.Find<ComboBox>("desktop-quality", window.Dialogs).SelectedIndex);
                    Answer(window, "credential-2", "3390");
                    UntilOpen(window);

                    Assert.Equal([$"bob / {New}"], computer.Tried);
                    Assert.Equal(DesktopQuality.Least, computer.Asked!.Quality);
                    Assert.Equal(DesktopQuality.Least, AppServices.Library.Hosts.Single(h => h.Id == host.Id).Desktop?.Quality);
                });
            }
            finally
            {
                RdpSupport.Connector = before;
            }
        }

        [Theory]
        [InlineData("Linux")]
        [InlineData("Darwin")]
        public void WhereNoRemoteDesktopAnswers_AMacHasItsScreenShownInstead(string system)
        {
            using var server = new StandingServer(new Script { Rounds = [AsksForPassword], Accepts = answers => answers is [Password], Runs = _ => system + "\n" });
            HostEntry host = Alice(server);

            IRdpConnector? before = RdpSupport.Connector;
            RdpSupport.Connector = new RdpStandIn { Absent = true };
            try
            {
                With(host, server.HostKey, Password, (window, workspace) =>
                {
                    AppServices.Vault.Set(DesktopLogin.SecretId(host.Id), new DesktopLogin("bob", New, 3390).Write());
                    _ = workspace.OpenDesktopAsync(host);
                    string Said() => string.Join('\n', WindowDriver.Texts(window.Window));
                    if (system == "Linux")
                    {
                        Reconnect(window);
                        Assert.DoesNotContain("is a Mac", Said());
                        return;
                    }

                    window.Until(() => Said().Contains("pretend is a Mac", StringComparison.Ordinal), "word that it is a Mac");
                    if (!WorkspaceView.MacScreenAvailable)
                    {
                        Assert.DoesNotContain(window.All<Button>("pane-action"), button => button.IsEffectivelyVisible);
                        return;
                    }

                    // The pane that has nothing to show gives its place to the one that has.
                    Button instead = window.Find<Button>("pane-action");
                    Assert.Equal(L.T("Open Mac screen"), instead.Content);
                    window.Click(instead);
                    window.Until(() => workspace.Tabs.Count == 1 && workspace.Tabs[0].AllPanes.Single() is RdpPane { MacScreen: true }, "the Mac's screen in its place");
                });
            }
            finally
            {
                RdpSupport.Connector = before;
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ARemoteDesktopThatSaysNo_LeavesTheSavedLogin_WhichGivesWayToOneThatWorks(bool behindSsh)
        {
            using var server = new StandingServer(TakesThePassword);
            var computer = new RdpStandIn(target => target.Password == New);
            HostEntry host = Alice(server);
            if (!behindSsh) host.Kind = HostKind.Rdp;
            string user = behindSsh ? "bob" : "alice", box = behindSsh ? "credential-1" : "secret";
            Guid id = behindSsh ? DesktopLogin.SecretId(host.Id) : host.Id;
            string Saved(string password) => behindSsh ? new DesktopLogin(user, password, 3390).Write() : password;

            IRdpConnector? before = RdpSupport.Connector;
            RdpSupport.Connector = computer;
            try
            {
                With(host, server.HostKey, Password, (window, workspace) =>
                {
                    AppServices.Vault.Set(id, Saved(Old));
                    _ = behindSsh ? workspace.OpenDesktopAsync(host) : workspace.OpenAsync(host);
                    Reconnect(window);
                    Asked(window, box);
                    Assert.Equal([$"{user} / {Old}"], computer.Tried);
                    Assert.Equal(Saved(Old), AppServices.Vault.Get(id));

                    Answer(window, box, Slip);
                    Reconnect(window);
                    Asked(window, box);
                    Assert.Equal(Saved(Old), AppServices.Vault.Get(id));

                    // The user and the port of the desktop are there again, as they were.
                    Answer(window, box, New);
                    UntilOpen(window);
                    Assert.Equal([$"{user} / {Old}", $"{user} / {Slip}", $"{user} / {New}"], computer.Tried);
                    Assert.Equal(Saved(New), AppServices.Vault.Get(id));
                });
            }
            finally
            {
                RdpSupport.Connector = before;
            }
        }
    }
}
