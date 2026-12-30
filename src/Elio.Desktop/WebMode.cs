using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using Elio.Connections;
using Elio.Core;
using Elio.Remote;
using Elio.UI;

namespace Elio.Desktop;

/// <summary>
/// "elio --web": no window, only the web version, for a server or a container. It keeps its servers and passwords
/// where Elio always does.
/// </summary>
internal static class WebMode
{
    public const string Argument = "--web";

    private const string Usage = """
        elio --web [--port 47910] [--listen 127.0.0.1] [--host name.example.com] [--shells] [--reset]
        elio --web --add-api-key <name> [--allow-run]
        elio --web --api-keys
        elio --web --remove-api-key <name>

          --add-api-key     Makes a key for the API and prints it, once. With --allow-run it may run commands too.
          --api-keys        Lists the keys of the API.
          --remove-api-key  Takes a key away.

          --port    The port to serve on.
          --listen  The address to serve on. Anything but this computer only is for a container or a private
                    network behind a proxy that adds HTTPS: what is served here is plain HTTP.
          --host    A name browsers reach this server by, through a tunnel or a proxy. May be given more than once.
          --shells  Lets browsers open shells and run proxy commands on this computer.
          --reset   Forgets the password of the web version and logs every browser out.

        ELIO_VAULT_PASSWORD opens the vault, or gives it that password where the system has nowhere to keep its key.

        """;

    public static int Run(string[] args)
    {
        IPAddress address = IPAddress.Loopback;
        int port = 47910;
        var hosts = new List<string>();
        bool reset = false;
        bool shells = false;
        bool allowRun = false;
        bool listKeys = false;
        string? addKey = null;
        string? removeKey = null;
        for (int at = 0; at < args.Length; at++)
        {
            string? next = at + 1 < args.Length ? args[at + 1] : null;
            switch (args[at])
            {
                case Argument:
                    break;
                case "--add-api-key" when next is not null:
                    (addKey, at) = (next, at + 1);
                    break;
                case "--remove-api-key" when next is not null:
                    (removeKey, at) = (next, at + 1);
                    break;
                case "--api-keys":
                    listKeys = true;
                    break;
                case "--allow-run":
                    allowRun = true;
                    break;
                case "--port" when int.TryParse(next, out int number) && number is >= 0 and <= 65535:
                    (port, at) = (number, at + 1);
                    break;
                case "--listen" when IPAddress.TryParse(next, out IPAddress? typed):
                    (address, at) = (typed, at + 1);
                    break;
                case "--host" when next is not null:
                    hosts.Add(next);
                    at++;
                    break;
                case "--shells":
                    shells = true;
                    break;
                case "--reset":
                    reset = true;
                    break;
                default:
                    Console.Error.Write(Usage);
                    return 2;
            }
        }

        // About the keys only: nothing is served, and a program that is serving sees the change at once.
        if (addKey is not null || removeKey is not null || listKeys) return Keys(addKey, allowRun, removeKey);

        // The window that is not there: what changes the data does so on this thread, as in the window's Elio.
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();

        if (Environment.GetEnvironmentVariable("ELIO_VAULT_PASSWORD") is { Length: > 0 } password && !OpenVault(password)) return 1;

        // There is no window to ask whether a proxy command may run. Whoever lets browsers run programs here has
        // already said more than that.
        ProxyCommand.Approve = (_, _) => Task.FromResult(shells || AppServices.Settings.WebRunsPrograms);

        if (reset) File.Delete(Path.Combine(ElioPaths.DataDirectory, "web-login.json"));

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        using PosixSignalRegistration? terminate = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            stop.Cancel();
        });

        int exit = 0;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await WebHosting.StartAsync(address, port, [.. hosts], a => Dispatcher.UIThread.InvokeAsync(a).GetTask(), stop.Token, shells);
                Console.WriteLine("Elio is served at " + WebHosting.Address);
                Console.WriteLine(WebHosting.Login.HasPassword ? "Log in with the password of the web version." : "To set the password, open it and type this code within ten minutes: " + WebHosting.Login.NewCode());
            }
            catch (Exception ex) when (ex is WebPackageException or SocketException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                Console.Error.WriteLine("elio: " + ex.Message);
                exit = 1;
                stop.Cancel();
            }
        });

        Dispatcher.UIThread.MainLoop(stop.Token);

        // Off this thread: its loop has ended, so what would be resumed on it never would be. And not for ever, since a
        // browser that is in the middle of changing the data waits for that loop too.
        Task.Run(WebHosting.StopAsync).Wait(TimeSpan.FromSeconds(5));
        return exit;
    }

    private static int Keys(string? add, bool allowRun, string? remove)
    {
        try
        {
            if (add is not null)
            {
                Console.WriteLine(WebHosting.ApiKeys.Add(add, allowRun));
                Console.Error.WriteLine("Keep it now: it is not shown again." + (allowRun ? " It can run commands on every saved SSH server." : string.Empty));
            }
            else if (remove is not null)
            {
                if (!WebHosting.ApiKeys.Remove(remove))
                {
                    Console.Error.WriteLine($"elio: there is no key named \"{remove}\".");
                    return 1;
                }
            }
            else
            {
                foreach (ApiKey key in WebHosting.ApiKeys.List)
                    Console.WriteLine($"{key.Name}\t{(key.RunsCommands ? "servers, commands" : "servers")}\t{key.CreatedUtc:yyyy-MM-dd}");
            }

            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("elio: " + ex.Message);
            return 1;
        }
    }

    private static bool OpenVault(string password)
    {
        try
        {
            if (AppServices.Vault.IsLocked) return AppServices.Vault.UnlockWithPassword(password) || Refuse("ELIO_VAULT_PASSWORD is not the vault's password.");
            if (!AppServices.Vault.IsAvailable) AppServices.Vault.SetPassword(password);
            return true;
        }
        catch (Exception ex) when (ex is VaultLockedException or ArgumentException)
        {
            return Refuse(ex.Message);
        }

        static bool Refuse(string why)
        {
            Console.Error.WriteLine("elio: " + why);
            return false;
        }
    }
}
