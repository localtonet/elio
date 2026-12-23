using Devolutions.IronRdp;

namespace Elio.Rdp;

/// <summary>This computer's clipboard, shared with a Remote Desktop session in both directions.</summary>
/// <remarks>
/// The library speaks to the clipboard of Windows, macOS and Linux, and of nothing else. Copying files works on the
/// first two. Make one on the UI thread and start it from there.
/// </remarks>
internal sealed class SharedClipboard : IDisposable
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan Expiry = TimeSpan.FromSeconds(5);

    private readonly WinCliprdr? _windows;
    private readonly MacCliprdr? _mac;
    private readonly LinuxCliprdr? _linux;

    private SharedClipboard(WinCliprdr? windows, MacCliprdr? mac, LinuxCliprdr? linux)
    {
        _windows = windows;
        _mac = mac;
        _linux = linux;
    }

    /// <summary>Null where there is no clipboard to share, such as on a phone or a Linux computer with no display.</summary>
    public static SharedClipboard? Create()
    {
        try
        {
            // Pasting files on Windows goes through OLE, which only works on a thread of this kind.
            if (OperatingSystem.IsWindows() && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                return new SharedClipboard(WinCliprdr.NewWithFileTransfer(true), null, null);
            if (OperatingSystem.IsMacOS()) return new SharedClipboard(null, MacCliprdr.New(), null);
            if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid()) return new SharedClipboard(null, null, LinuxCliprdr.New());
        }
        catch (IronRdpException)
        {
            // The session is worth having without it.
        }

        return null;
    }

    public void Attach(ClientConnector connector)
    {
        CliprdrBackendFactory factory = _windows?.BackendFactory() ?? _mac?.BackendFactory() ?? _linux!.BackendFactory();
        connector.AttachStaticCliprdr(factory.BuildCliprdr());
    }

    /// <summary>Passes on what the clipboard has to say until told to stop, and then lets the clipboard go.</summary>
    /// <param name="submit">Sends one message to the server.</param>
    /// <param name="expire">Gives up on transfers the server never finished.</param>
    public void Start(Action<ClipboardMessage> submit, System.Action expire, CancellationToken closed)
    {
        // macOS wants everything done on the main thread. Windows wants the opposite of its messages: while a paste
        // here waits for the server, the main thread is the one waiting, so someone else has to carry them.
        if (_mac is not null) _ = RunAsync(submit, expire, closed);
        else _ = Task.Run(() => RunAsync(submit, expire, closed));
    }

    private async Task RunAsync(Action<ClipboardMessage> submit, System.Action expire, CancellationToken closed)
    {
        long expired = Environment.TickCount64;
        try
        {
            while (!closed.IsCancellationRequested)
            {
                _mac?.Poll();
                while ((_windows?.NextClipboardMessage() ?? _mac?.NextClipboardMessage() ?? _linux?.NextClipboardMessage()) is { } message)
                {
                    using (message) submit(message);
                }

                if (Environment.TickCount64 - expired >= Expiry.TotalMilliseconds)
                {
                    expired = Environment.TickCount64;
                    expire();
                }

                await Task.Delay(Pause, closed);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IronRdpException)
        {
            // A clipboard that stopped working does not end the session.
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        _windows?.Dispose();
        _mac?.Dispose();
        _linux?.Dispose();
    }
}
