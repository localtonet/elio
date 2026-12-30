using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Devolutions.IronRdp;
using Elio.Core;

namespace Elio.Rdp;

/// <summary>Connects with IronRDP.</summary>
/// <remarks>
/// The library has a one-call <c>Connection.Connect</c>, which accepts whatever certificate it is shown. The steps
/// are taken one by one here instead, so that the certificate is checked before the password goes anywhere.
/// </remarks>
public sealed class IronRdpConnector : IRdpConnector
{
    public async Task<IRdpSession> ConnectAsync(RdpTarget target, Func<string, Task<bool>> trust, CancellationToken cancellation)
    {
        try
        {
            return await OpenAsync(target, trust, cancellation);
        }
        catch (Exception ex) when (LibraryErrors.InWords(ex) is var said && said != ex)
        {
            throw said;
        }
    }

    private static async Task<IRdpSession> OpenAsync(RdpTarget target, Func<string, Task<bool>> trust, CancellationToken cancellation)
    {
        // Before anything is waited for, while still on the thread the caller came on.
        SharedClipboard? clipboard = target.Clipboard ? SharedClipboard.Create() : null;
        uint keyboard = target.KeyboardLayout ?? ThisKeyboard.Layout();
        var display = new DisplayChannel();
        NativeAudio? audio = null;
        Framed<NetworkStream>? plain = null;
        Framed<SslStream>? framed = null;
        var client = new TcpClient { NoDelay = true };
        string? drop = null;
        try
        {
            if (target.Connect is { } connect) await connect(client, cancellation);
            else await client.ConnectAsync(target.Host, target.Port, cancellation);
            audio = target.Sound == DesktopSound.Here ? Speakers() : null;
            string? shared = OperatingSystem.IsWindows() && Directory.Exists(target.SharedFolder) ? target.SharedFolder : null;
            drop = target.TakesDrops && OperatingSystem.IsWindows() ? DropDrive.Make() : null;
            string name = shared is null ? string.Empty : Path.GetFileName(Path.TrimEndingDirectorySeparator(shared));
            if (shared is not null && name.Length == 0) name = "Elio";
            string? dropName = drop is null ? null : string.Equals(name, "Elio", StringComparison.OrdinalIgnoreCase) ? "Elio files" : "Elio";
            var connector = ClientConnector.New(Configure(target, keyboard, audio is not null, shared is null ? null : (name, shared), dropName is null ? null : (dropName, drop!)), client.Client.LocalEndPoint!.ToString()!);
            display.Attach(connector);
            if (audio is not null) connector.WithNativeAudio(audio);
            clipboard?.Attach(connector);

            plain = new Framed<NetworkStream>(client.GetStream());
            var buffer = WriteBuf.New();
            try
            {
                while (!connector.ShouldPerformSecurityUpgrade()) await Connection.SingleSequenceStep(connector, buffer, plain, cancellation);
            }
            catch (Exception ex) when (ex is not (IronRdpException or OperationCanceledException or OutOfMemoryException))
            {
                // What the server answered and was not liked comes from the library. Anything else is no answer at all.
                throw new RdpNoAnswerException(LibraryErrors.InWords(ex));
            }

            byte[]? certificate = null;
            byte[]? publicKey = null;

            // Every certificate passes the handshake, since a Remote Desktop server usually signs its own. What
            // was shown is judged right after it, and nothing has been sent over the channel by then.
            var secure = new SslStream(client.GetStream(), false, (_, shown, _, _) =>
            {
                certificate = shown?.GetRawCertData();
                publicKey = shown?.GetPublicKey();
                return shown is not null;
            });
            await secure.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { AllowTlsResume = false }, cancellation);

            if (!await trust("SHA256:" + Convert.ToBase64String(SHA256.HashData(certificate!)).TrimEnd('=')))
                throw new RdpCertificateRejectedException();

            connector.MarkSecurityUpgradeAsDone();
            framed = new Framed<SslStream>(secure);

            bool networkLevel = connector.ShouldPerformCredssp();
            Version? windows = networkLevel ? await LogInAsync(connector, target.Host, publicKey!, framed, cancellation) : null;

            // Now it is known what this is. Windows draws everything larger since 8.1. xrdp, which has no Network Level
            // Authentication, does not, and is particular about sizes.
            int step = networkLevel ? 1 : RdpSizes.XrdpStep;
            var scaled = windows >= new Version(6, 3) ? target.Scaled : null;
            (int width, int height) = scaled is { } sharp ? RdpSizes.Fit(sharp.Width, sharp.Height) : RdpSizes.Fit(target.Width, target.Height, step);
            while (!connector.DynState.IsTerminal())
                await StepAsync(connector, buffer, framed, message => FirstWords.AskForDesktop(message, width, height, scaled?.Scale), cancellation);

            ClientConnectorState state = connector.ConsumeAndCastToClientConnectorState();
            if (state.EnumType != ClientConnectorStateType.Connected)
                throw new IOException(L.T("The server sent the connection elsewhere, which Elio cannot follow yet."));

            return new IronRdpSession(client, secure, framed, state.GetConnectedResult(), clipboard, audio, display, shared is not null || drop is not null, scaled?.Scale, step)
            {
                DropFolder = drop,
                DropDrive = dropName,
            };
        }
        catch (IronRdpException ex) when (ex.Inner?.Kind == IronRdpErrorKind.CredsspError)
        {
            Abandon();
            throw new RdpLoginException(L.T("The server did not accept the user name and password."), ex);
        }
        catch
        {
            Abandon();
            throw;
        }

        void Abandon()
        {
            client.Dispose();
            DropDrive.Remove(drop);
            clipboard?.Dispose();
            audio?.Dispose();
            display.Dispose();
            if (plain is not null) _ = FinishReadingAsync(plain);
            if (framed is not null) _ = FinishReadingAsync(framed);
        }
    }

    // Reads what the library waits for, if it does, and sends what it has to say, with a chance to change that first.
    private static async Task StepAsync(ClientConnector connector, WriteBuf buffer, Framed<SslStream> framed, Action<byte[]> change, CancellationToken cancellation)
    {
        buffer.Clear();
        PduHint? hint = connector.NextPduHint();
        Written written = hint is null
            ? connector.StepNoInput(buffer)
            : connector.Step(await framed.ReadByHint(hint, cancellation), buffer);
        if (written.WrittenType == WrittenType.Nothing) return;

        var message = new byte[(int)written.Size.Get()];
        buffer.ReadIntoBuf(message);
        change(message);
        await framed.Write(message);
    }

    // A read that is cancelled goes on inside the library, which has the next read finish it. Once the connection is closed
    // it ends with an error, and an error nobody has looked at would be written down as one of Elio's own. So one more
    // read is made here, for all there is, which on a closed connection comes to an end by itself.
    private static async Task FinishReadingAsync<T>(Framed<T> closed) where T : Stream
    {
        try
        {
            await closed.ReadExact(int.MaxValue);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    // No library for it on Android, and a computer may have nothing to play through. Either way there is no sound.
    private static NativeAudio? Speakers()
    {
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()) return null;
        if (OperatingSystem.IsLinux() && !LinuxSound.Works()) return null;

        try
        {
            return NativeAudio.New(true, false, string.Empty, string.Empty, 0);
        }
        catch (IronRdpException)
        {
            return null;
        }
    }

    private static Config Configure(RdpTarget target, uint keyboard, bool plays, (string Name, string Folder)? shared, (string Name, string Folder)? drop)
    {
        ConfigBuilder builder = ConfigBuilder.New();

        // DOMAIN\user is how Windows writes it. A name with an @ in it goes through as it is.
        int slash = target.User.IndexOf('\\');
        builder.WithUsernameAndPassword(slash < 0 ? target.User : target.User[(slash + 1)..], target.Password);
        if (slash > 0) builder.Domain = target.User[..slash];

        // A server that may turn out to be xrdp is asked for a size it can show from the start.
        (int width, int height) = RdpSizes.Fit(target.Width, target.Height, target.AllowWithoutNla ? RdpSizes.XrdpStep : 1);
        builder.SetDesktopSize((ushort)height, (ushort)width);
        builder.ClientName = "Elio";
        builder.ClientDir = "C:\\";
        builder.KeyboardType = KeyboardType.IbmEnhanced;
        builder.KeyboardFunctionalKeysCount = 12;
        builder.KeyboardLayout = keyboard;
        builder.PerformanceFlags = Effects(target);
        builder.EnableServerPointer = true;
        builder.PointerSoftwareRendering = false;
        builder.Autologon = true;
        if (target.AllowWithoutNla) builder.EnableTls = true;
        if (!plays) builder.AudioPlaybackMode = target.Sound == DesktopSound.There ? AudioPlaybackMode.Server : AudioPlaybackMode.Disabled;
        if (shared is var (name, folder)) builder.AddRedirectedDrive(name, folder, false);
        if (drop is var (dropName, dropFolder)) builder.AddRedirectedDrive(dropName, dropFolder, false);

        return builder.Build();
    }

    private static PerformanceFlags Effects(RdpTarget target)
    {
        PerformanceFlagsType[] flags = target.Quality switch
        {
            DesktopQuality.Everything => [PerformanceFlagsType.EnableFontSmoothing, PerformanceFlagsType.EnableDesktopComposition],
            DesktopQuality.Plain =>
            [
                PerformanceFlagsType.EnableFontSmoothing, PerformanceFlagsType.DisableWallpaper, PerformanceFlagsType.DisableFullWindowDrag,
                PerformanceFlagsType.DisableMenuAnimations, PerformanceFlagsType.DisableCursorShadow,
            ],
            DesktopQuality.Least =>
            [
                PerformanceFlagsType.DisableWallpaper, PerformanceFlagsType.DisableFullWindowDrag, PerformanceFlagsType.DisableMenuAnimations,
                PerformanceFlagsType.DisableTheming, PerformanceFlagsType.DisableCursorShadow,
            ],

            // A tunnelled desktop often comes through a relay. A wallpaper and shadows are much of what there is to send.
            _ when target.AllowWithoutNla => [.. Usual, PerformanceFlagsType.DisableWallpaper, PerformanceFlagsType.DisableCursorShadow],
            _ => Usual,
        };

        PerformanceFlags effects = PerformanceFlags.NewEmpty();
        foreach (PerformanceFlagsType flag in flags) effects.AddFlag(flag);
        return effects;
    }

    private static PerformanceFlagsType[] Usual => [PerformanceFlagsType.EnableFontSmoothing, PerformanceFlagsType.DisableFullWindowDrag, PerformanceFlagsType.DisableMenuAnimations];

    // Network Level Authentication, with NTLM: it needs no domain controller, so there is nothing to ask elsewhere.
    // Returns the version of Windows the computer says it has.
    private static async Task<Version?> LogInAsync(ClientConnector connector, string host, byte[] publicKey, Framed<SslStream> framed, CancellationToken cancellation)
    {
        CredsspSequenceInitResult start = CredsspSequence.Init(connector, host, publicKey, CredsspPackage.Ntlm, null);
        CredsspSequence sequence = start.GetCredsspSequence();
        TsRequest request = start.GetTsRequest();
        var buffer = WriteBuf.New();
        Version? windows = null;

        while (true)
        {
            ClientState state;
            using (CredsspProcessGenerator generator = sequence.ProcessTsRequest(request))
            {
                GeneratorState step = generator.Start();
                if (!step.IsCompleted()) throw new IOException(L.T("The server asks for a kind of login Elio cannot do yet."));
                state = step.ClientStateIfCompleted;
            }

            buffer.Clear();
            Written written = sequence.HandleProcessResult(state, buffer);
            if (written.Size.IsSome())
            {
                var reply = new byte[(int)written.Size.Get()];
                buffer.ReadIntoBuf(reply);
                await framed.Write(reply);
            }

            PduHint? hint = sequence.NextPduHint();
            if (hint is null) return windows;

            byte[] answer = await framed.ReadByHint(hint, cancellation);
            windows ??= FirstWords.WindowsOf(answer);
            TsRequest? next = sequence.DecodeServerMessage(answer);
            if (next is null) return windows;
            request = next;
        }
    }
}
