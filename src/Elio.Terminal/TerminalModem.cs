namespace Elio.Terminal;

/// <content>Handing the connection to an Xmodem or Ymodem transfer, and taking it back.</content>
public sealed partial class TerminalSession
{
    /// <summary>A transfer that has the connection, and the moment at which the terminal has it back.</summary>
    private sealed class ModemRun(ModemTransfer transfer)
    {
        private volatile bool _over;

        public ModemTransfer Transfer => transfer;

        /// <summary>
        /// The transfer needs the line no more, and what it did not use is on its way to the terminal. A program that
        /// asks the terminal something in there, as some shells do with every prompt, has to get its answer.
        /// </summary>
        public bool Over
        {
            get => _over;
            set => _over = value;
        }

        /// <summary>Done once everything the transfer did not use has gone to the terminal.</summary>
        public TaskCompletionSource HandedBack { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Lock _modemGate = new();
    private volatile ModemRun? _modem;

    /// <summary>How long these transfers wait for the other side. The tests shorten it.</summary>
    internal ModemLimits ModemLimits { get; set; } = ModemLimits.Default;

    /// <summary>An Xmodem or Ymodem transfer is using the connection, so nothing typed reaches it.</summary>
    public bool ModemActive => _modem is not null;

    // Xmodem and Ymodem take every byte for an answer, so nothing else may be written while one of them has the line.
    private bool ModemHasLine => _modem is { Over: false };

    /// <summary>Stops a running Xmodem or Ymodem transfer.</summary>
    public void CancelModem() => _modem?.Transfer.Cancel();

    /// <summary>
    /// Sends files with Xmodem or Ymodem. Nothing in the output announces these protocols, so it is the user who starts
    /// them, after starting the receiving side by hand. Returns false when the connection is not free for it: it has
    /// ended, or another transfer has it.
    /// </summary>
    public bool SendWithModem(ModemProtocol protocol, IReadOnlyList<ModemFile> files, IModemHost host) =>
        StartModem(ModemTransfer.Sending(protocol, files, WriteForModemAsync, host, ModemLimits));

    /// <summary>Takes what the other side sends with Xmodem or Ymodem. Returns false when the connection is not free for it.</summary>
    public bool ReceiveWithModem(ModemProtocol protocol, IModemHost host) =>
        StartModem(ModemTransfer.Receiving(protocol, WriteForModemAsync, host, ModemLimits));

    private ValueTask WriteForModemAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation) => _transport.WriteAsync(data, cancellation);

    private bool StartModem(ModemTransfer transfer)
    {
        var run = new ModemRun(transfer);
        lock (_modemGate)
        {
            if (_modem is not null || _zmodem is not null || HasEnded || Volatile.Read(ref _disposed) != 0) return false;
            _modem = run;
        }

        // Not on the thread that asked for it, which is the one that draws the window: a file may be slow to open, and
        // the driver of a serial port may take its time.
        _ = Task.Run(() => RunModemAsync(run));
        return true;
    }

    /// <summary>The connection has ended, so whatever has it has to stop.</summary>
    /// <remarks>
    /// Called once <see cref="HasEnded"/> is set, and under the lock that a start takes. So a transfer either started
    /// before this and hears of it here, or it sees that there is no connection and does not start.
    /// </remarks>
    private void EndModem()
    {
        ModemRun? running;
        lock (_modemGate) running = _modem;
        running?.Transfer.ConnectionEnded();
    }

    private async Task RunModemAsync(ModemRun run)
    {
        try
        {
            // From here on the bytes are a file's and not text, so whatever the connection does for the terminal's sake
            // has to stop: a serial line set to send CR LF for Enter would put a byte into every block that holds a CR.
            _transport.SetBinary(true);
            await run.Transfer.RunAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                _transport.SetBinary(false);
                run.Over = true;
                foreach (byte[] leftover in run.Transfer.TakeLeftovers()) Feed(leftover);
            }
            finally
            {
                // In this order: output that arrives now is held until it is told that what came before it is shown.
                _modem = null;
                run.HandedBack.TrySetResult();
            }
        }
    }

    /// <summary>Gives output to the transfer that has the connection. False when there is none, and the output is the terminal's.</summary>
    private async ValueTask<bool> DeliverToModemAsync(byte[] buffer, int count)
    {
        if (_modem is not ModemRun running) return false;
        if (await running.Transfer.ReceiveAsync(buffer[..count], _stop.Token).ConfigureAwait(false)) return true;

        // The transfer is over and is giving back what it did not use. This arrived after that, so it is the terminal's
        // again, and it waits its turn behind what is given back: a prompt must not come out ahead of its first half.
        await running.HandedBack.Task.ConfigureAwait(false);
        Feed(buffer.AsSpan(0, count));
        return true;
    }
}
