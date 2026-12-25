using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Elio.Core;
using Elio.Rdp;

namespace Elio.Tests;

/// <summary>
/// Closing a Remote Desktop connection must leave no failed read behind: an error nobody has looked at is written down
/// as one of Elio's own. These run the native library for real, against a stand-in for the server.
/// </summary>
public sealed class RdpClosingTests
{
    [Fact]
    public async Task ClosingAnOpenDesktop_LeavesNoErrorBehind()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IReadOnlyList<Exception> left = await LeftBehindAsync(async () =>
        {
            using var server = new RdpServer(limit.Token);
            Task serving = server.OpenDesktopAsync();
            IRdpSession session = await new IronRdpConnector().ConnectAsync(server.Target, _ => Task.FromResult(true), limit.Token);
            session.Start();

            // Long enough to be waiting for the next picture, as an open desktop is nearly all the time.
            await Task.Delay(300, limit.Token);
            Assert.False(session.Completion.IsCompleted);

            await session.DisposeAsync();
            await session.Completion;
            await serving;
        });

        Assert.Empty(left);
    }

    [Fact]
    public async Task GivingUpDuringTheLogin_LeavesNoErrorBehind()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IReadOnlyList<Exception> left = await LeftBehindAsync(async () =>
        {
            using var server = new RdpServer(limit.Token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            Task serving = server.NeverAnswerTheLoginAsync(cancel);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new IronRdpConnector().ConnectAsync(server.Target, _ => Task.FromResult(true), cancel.Token));
            await serving;
        });

        Assert.Empty(left);
    }

    [Fact]
    public async Task GivingUpBeforeTheServerHasAnswered_LeavesNoErrorBehind()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IReadOnlyList<Exception> left = await LeftBehindAsync(async () =>
        {
            using var server = new RdpServer(limit.Token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            Task serving = server.NeverAnswerAsync(cancel);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new IronRdpConnector().ConnectAsync(server.Target, _ => Task.FromResult(true), cancel.Token));
            await serving;
        });

        Assert.Empty(left);
    }

    // The errors of tasks that failed during the work and that nobody looked at. They show when the tasks are collected.
    private static async Task<IReadOnlyList<Exception>> LeftBehindAsync(Func<Task> work)
    {
        // What earlier tests left is not what is asked about here.
        Collect();

        var left = new ConcurrentQueue<Exception>();
        void Note(object? sender, UnobservedTaskExceptionEventArgs e) => left.Enqueue(e.Exception);
        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            await RunAsync(work);
            for (int round = 0; round < 10 && left.IsEmpty; round++)
            {
                await Task.Delay(50);
                Collect();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }

        return [.. left];
    }

    // In a method of its own, so that nothing of the work is still held on to when it is time to collect.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RunAsync(Func<Task> work) => await work();

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }
}
