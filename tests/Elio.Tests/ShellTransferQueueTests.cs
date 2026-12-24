using Elio.Connections;

namespace Elio.Tests;

/// <summary>
/// The transfer queue of a server that is worked on through its shell, without a server: what becomes of a job when there
/// is no connection for it. Moving real files is in <see cref="ShellPaneSshdIntegrationTests"/>.
/// </summary>
public sealed class ShellTransferQueueTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly RemoteEntry Entry = new("file", "/srv/file", 5, DateTime.UtcNow, false, false, "rw-r--r--");

    internal static async Task UntilAsync(TransferJob job, Func<TransferJob, bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition(job))
        {
            Assert.True(clock.Elapsed < Patience, $"The job stayed {job.State}.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task AFailureToConnect_EndsTheJob_AndRetryingConnectsAgain()
    {
        int tries = 0;
        await using TransferQueue queue = TransferQueue.ThroughShell(_ => throw new IOException($"No way in {++tries}."));
        TransferJob job = queue.Download([Entry], Path.GetTempPath());

        await UntilAsync(job, j => j.IsFinished);
        Assert.Equal(TransferState.Failed, job.State);
        Assert.Equal(["No way in 1."], job.Errors);

        // It is not tried again by itself: a wrong password would be another failed login every time.
        await Task.Delay(300);
        Assert.Equal(1, tries);

        queue.Retry(job);
        await UntilAsync(job, j => j.IsFinished);
        Assert.Equal(["No way in 2."], job.Errors);
    }

    [Fact]
    public async Task CancelledWhileConnecting_ItStaysCancelled_AndTheNextJobHasItsTurn()
    {
        int tries = 0;
        await using TransferQueue queue = TransferQueue.ThroughShell(async cancellation =>
        {
            if (++tries == 1) await Task.Delay(Timeout.Infinite, cancellation);
            throw new IOException("No way in.");
        });

        TransferJob first = queue.Upload([Path.GetTempPath()], "/srv");
        TransferJob second = queue.Download([Entry], Path.GetTempPath());
        await UntilAsync(first, j => j.State == TransferState.Preparing);
        Assert.Equal(TransferState.Queued, second.State);

        queue.Cancel(first);
        await UntilAsync(second, j => j.IsFinished);
        Assert.Equal(TransferState.Canceled, first.State);
        Assert.Empty(first.Errors);
        Assert.Equal(TransferState.Failed, second.State);
    }

    [Fact]
    public async Task AJobCannotBePaused_SinceItCouldNotBeCarriedOnWith()
    {
        await using TransferQueue queue = TransferQueue.ThroughShell(async cancellation =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            throw new InvalidOperationException("Unreachable.");
        });

        Assert.False(queue.CanPause);
        TransferJob job = queue.Download([Entry], Path.GetTempPath());
        await UntilAsync(job, j => j.State == TransferState.Preparing);
        queue.Pause(job);
        Assert.Equal(TransferState.Preparing, job.State);

        await using var overSftp = new TransferQueue(async cancellation =>
        {
            await Task.Delay(Timeout.Infinite, cancellation);
            throw new InvalidOperationException("Unreachable.");
        });
        Assert.True(overSftp.CanPause);
    }
}
