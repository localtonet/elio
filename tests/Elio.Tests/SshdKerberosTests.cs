using Elio.Connections;
using Elio.Core;

namespace Elio.Tests;

/// <summary>
/// A real sshd that takes a Kerberos ticket and nothing else, named by ELIO_TEST_KERBEROS as host:port:user. The host has
/// to be the name the domain knows the server by, and whoever runs the tests has to have a ticket for that user.
/// </summary>
internal static class KerberosTarget
{
    public const string Variable = "ELIO_TEST_KERBEROS";

    public static SshEndpoint? FromEnvironment()
    {
        string[] parts = (Environment.GetEnvironmentVariable(Variable) ?? string.Empty).Split(':');
        return parts.Length == 3 && int.TryParse(parts[1], out int port) && parts[0].Length > 0 && parts[2].Length > 0
            ? new SshEndpoint(parts[0], port, parts[2], UseKerberos: true)
            : null;
    }
}

/// <summary>Runs only when ELIO_TEST_KERBEROS names a server; skipped, and saying why, everywhere else.</summary>
internal sealed class KerberosFactAttribute : FactAttribute
{
    public KerberosFactAttribute()
    {
        if (KerberosTarget.FromEnvironment() is null) Skip = $"Set {KerberosTarget.Variable}=host:port:user, and have a ticket, to run this against a real sshd.";
    }
}

/// <summary>Logging in to a real OpenSSH server with the Kerberos ticket of whoever runs the tests.</summary>
public sealed class SshdKerberosTests : TempDataDirectoryTest
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static SshEndpoint Target => KerberosTarget.FromEnvironment()!;

    private static Task<CommandResult> RunAsync(SshEndpoint endpoint, string command) =>
        SshCommandRunner.RunAsync([endpoint], command, (_, _) => true, CancellationToken.None).WaitAsync(Patience);

    [KerberosFact]
    public async Task ATicketIsEnoughToLogIn()
    {
        CommandResult result = await RunAsync(Target, "whoami");

        Assert.True(result.Succeeded, result.Failure);
        Assert.Equal(Target.User, result.Output.Trim());
    }

    [KerberosFact]
    public async Task FilesAreReachedWithATicketAsWell()
    {
        using SftpConnection connection = await SftpConnection.ConnectAsync([Target], (_, _) => true, CancellationToken.None).WaitAsync(Patience);

        Assert.Contains(Target.User, connection.HomeDirectory, StringComparison.Ordinal);
    }

    [KerberosFact]
    public async Task AServerThatIsReachedByANameTheDomainDoesNotKnow_IsNotLoggedInTo_AndTheReasonIsSaid()
    {
        CommandResult result = await RunAsync(Target with { Host = "127.0.0.1" }, "whoami");

        Assert.False(result.Succeeded);
        Assert.Contains("127.0.0.1", result.Failure, StringComparison.Ordinal);
        Assert.Contains("Kerberos", result.Failure, StringComparison.Ordinal);
    }

    [KerberosFact]
    public async Task AnAccountTheTicketIsNotFor_IsRefusedByTheServer_AndItIsNamed()
    {
        var refused = await Assert.ThrowsAsync<LoginRefusedException>(() => SftpConnection.ConnectAsync([Target with { User = "root" }], (_, _) => true, CancellationToken.None).WaitAsync(Patience));

        Assert.Equal(L.T("The server did not accept the Kerberos login as {0}.", "root"), refused.Message);
        Assert.Equal(refused.Message, refused.KerberosProblem);
    }
}
