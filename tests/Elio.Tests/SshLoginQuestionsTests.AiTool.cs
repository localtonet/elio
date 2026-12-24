using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Elio.Connections;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

public sealed partial class SshLoginQuestionsTests
{
    /// <summary>
    /// Logins for an AI tool. There is nobody to ask, and a tool tries again as often as it likes, while servers count wrong
    /// passwords and lock the account.
    /// </summary>
    public sealed class FromAnAiTool : TempDataDirectoryTest, IDisposable
    {
        private readonly TestVaultKeys _keys = new();

        public new void Dispose()
        {
            _keys.Dispose();
            base.Dispose();
        }

        private static async Task<string> CallAsync(string tool, object arguments)
        {
            byte[] call = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments } });
            using var answer = new MemoryStream();
            await McpServer.RunAsync(new MemoryStream(call), answer).WaitAsync(Patience);
            using JsonDocument said = JsonDocument.Parse(answer.ToArray());
            JsonElement result = said.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("isError").GetBoolean());
            return result.GetProperty("content")[0].GetProperty("text").GetString()!;
        }

        [Fact]
        public async Task APasswordTheServerTurnedDown_IsNotSentAgainAtOnce_ButAnotherOneIs()
        {
            var heard = new ConcurrentQueue<string>();
            using var server = new StandingServer(new Script
            {
                Offers = "keyboard-interactive",
                Rounds = [AsksForPassword],
                Accepts = answers =>
                {
                    heard.Enqueue(string.Join(" and ", answers));
                    return false;
                },
            });
            AppSettings settings = Stores.Settings().Load();
            settings.McpRunCommands = settings.McpTransferFiles = true;
            Stores.Settings().Save(settings);
            var host = new HostEntry { Name = "pretend", Address = "127.0.0.1", Port = server.Port, User = "alice", AllowMcpCommands = true, AllowMcpFiles = true };
            Stores.Hosts().Save(new HostLibrary { Hosts = { host } });
            new KnownHosts().Trust(host.Address, host.Port, server.HostKey.Algorithm, server.HostKey.Fingerprint);
            new Vault().Set(host.Id, "the first");

            object command = new { server = host.Name, command = "uptime" };
            string refusal = await CallAsync("run_command", command);
            Assert.Equal(["the first"], heard);

            // Not for another command, nor for a file. It is said why, with the words of the refusal, and for how long.
            string heldBack = await CallAsync("run_command", command);
            Assert.Contains(refusal, heldBack, StringComparison.Ordinal);
            Assert.Contains("not sent again for another 15 min", heldBack, StringComparison.Ordinal);
            string file = Path.Combine(LocalFiles, Guid.NewGuid().ToString("N"));
            Assert.Contains("not sent again", await CallAsync("download_file", new { server = host.Name, remote_path = "/etc/hosts", local_path = file }), StringComparison.Ordinal);
            Assert.Equal(["the first"], heard);

            // What the user has saved in the window meanwhile is another password, and gets its own try.
            new Vault().Set(host.Id, "the second");
            Assert.DoesNotContain("not sent again", await CallAsync("download_file", new { server = host.Name, remote_path = "/etc/hosts", local_path = file }), StringComparison.Ordinal);
            Assert.Contains("not sent again", await CallAsync("run_command", command), StringComparison.Ordinal);
            Assert.Equal(["the first", "the second"], heard);
        }
    }
}
