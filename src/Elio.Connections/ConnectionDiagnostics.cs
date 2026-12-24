using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Elio.Core;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace Elio.Connections;

public sealed record DiagnosticStep(string Name, bool Passed, string Detail);

/// <summary>Works out how far a connection gets, so a failure can name the step that broke.</summary>
public static class ConnectionDiagnostics
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(10);
    private const int MaxBannerShown = 120;

    // The library wants a user name before it connects. This one is never sent: the connection ends at the server's
    // key, and a login would only begin after it.
    private const string NoUser = "nobody";

    /// <summary>
    /// Tries name lookup, then TCP, then reading the SSH banner, then reading the server's key. Stops at the first
    /// step that fails.
    /// </summary>
    /// <param name="expectSsh">False for a server that speaks something else, where the check ends once the port answers.</param>
    public static async Task<List<DiagnosticStep>> RunAsync(string host, int port, CancellationToken cancellation, bool expectSsh = true)
    {
        var steps = new List<DiagnosticStep>();
        var clock = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(StepTimeout);

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            steps.Add(new DiagnosticStep(L.T("Name lookup"), false, ErrorText.Of(ex)));
            return steps;
        }

        steps.Add(new DiagnosticStep(L.T("Name lookup"), true, $"{string.Join(", ", addresses.Take(3))} ({clock.ElapsedMilliseconds} ms)"));

        clock.Restart();
        timeout.CancelAfter(StepTimeout);
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(addresses, port, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            steps.Add(new DiagnosticStep(L.T("TCP connection"), false, L.T("Port {0}: no reply in {1:0} seconds. A firewall may be blocking it.", port, StepTimeout.TotalSeconds)));
            return steps;
        }
        catch (SocketException ex)
        {
            steps.Add(new DiagnosticStep(L.T("TCP connection"), false, L.T("Port {0}: {1}", port, ErrorText.Of(ex))));
            return steps;
        }

        steps.Add(new DiagnosticStep(L.T("TCP connection"), true, L.T("Port {0} is open ({1} ms)", port, clock.ElapsedMilliseconds)));
        if (!expectSsh) return steps;

        clock.Restart();
        timeout.CancelAfter(StepTimeout);
        byte[] buffer = new byte[256];
        bool isSsh = false;
        try
        {
            int read = await tcp.GetStream().ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            string banner = Encoding.ASCII.GetString(buffer, 0, read).Trim();
            if (banner.Length > MaxBannerShown) banner = banner[..MaxBannerShown];

            isSsh = banner.StartsWith("SSH-", StringComparison.Ordinal);
            steps.Add(new DiagnosticStep(L.T("SSH banner"), isSsh, isSsh ? $"{banner} ({clock.ElapsedMilliseconds} ms)" : L.T("This port does not answer like SSH: {0}", banner)));
        }
        catch (OperationCanceledException)
        {
            steps.Add(new DiagnosticStep(L.T("SSH banner"), false, L.T("The server did not answer in {0:0} seconds. This port may not be SSH.", StepTimeout.TotalSeconds)));
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            steps.Add(new DiagnosticStep(L.T("SSH banner"), false, ErrorText.Of(ex)));
        }

        if (isSsh) steps.Add(await HostKeyStepAsync(host, port, cancellation).ConfigureAwait(false));
        return steps;
    }

    /// <summary>
    /// Reads the key the server shows and, if it shows a certificate, says what the certificate comes to with the
    /// authorities trusted on this device. That is the one place to see why a certificate does not count for a server
    /// whose key is known already, since such a server is never asked about.
    /// </summary>
    /// <remarks>
    /// Nothing is decided here. Whatever the server shows, its key is turned down, which ends the connection before
    /// a login begins: no user name and no password ever leave this computer.
    /// </remarks>
    private static async Task<DiagnosticStep> HostKeyStepAsync(string host, int port, CancellationToken cancellation)
    {
        string? seen = null;
        using var client = new SshClient(new ConnectionInfo(host, port, NoUser, new NoneAuthenticationMethod(NoUser)) { Timeout = StepTimeout });
        client.HostKeyReceived += (_, shown) =>
        {
            seen = Describe(host, port, shown);
            shown.CanTrust = false;
        };

        try
        {
            Task connecting = Task.Run(client.Connect, CancellationToken.None);
            _ = connecting.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            await connecting.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Turning the key down ends in an error of the library's, so an error after the key was seen is the
            // expected end. One before it says why no key was shown. It can be of any kind: what a server sends in
            // place of a key makes the library stumble wherever it happens to be, and whoever asked for this check
            // would otherwise see nothing at all.
            if (seen is null) return new DiagnosticStep(L.T("Host key"), false, ErrorText.Of(ex));
        }

        return new DiagnosticStep(L.T("Host key"), seen is not null, seen ?? L.T("The server did not show a key."));
    }

    // Everything in this text is worked out here: the name of the key's type is one of the names this app offered,
    // the fingerprints are hashes, and the words about a certificate hold nothing the server wrote.
    private static string Describe(string host, int port, HostKeyEventArgs shown)
    {
        string key = $"{HostKeyGate.PlainName(shown.HostKeyName)} {HostCertificateCheck.FingerprintOf(shown.HostKey)}";
        if (shown.Certificate is not Certificate certificate) return key;

        CertificateFinding finding = HostKeyGate.Look(host, port, certificate, HostAuthorities.Load, DateTimeOffset.UtcNow);
        string? about = finding switch
        {
            { Trusted: true } => L.T("The server shows a certificate signed by an authority that is trusted on this device ({0}), so it is trusted without a question.", finding.Authority?.Fingerprint),
            { Outcome: HostCertificateOutcome.NoAuthorities } => L.T("The server shows a certificate. No certificate authority is trusted on this device."),
            _ => finding.Note,
        };

        return about is null ? key : key + "\n" + about;
    }
}
