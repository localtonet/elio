using Avalonia.Threading;
using Elio.Core;
using Elio.Sync;

namespace Elio.UI;

/// <summary>A kept state the user can go back to, and what going back to it would change.</summary>
internal sealed record EarlierStateChoice(KeptState State, GoingBackSummary Changes);

/// <summary>
/// Keeps the state of the servers and what goes with them as it changes, so that a mistake can be undone: when Elio
/// starts, and then a moment after each burst of changes, whether they were made here or came with a sync.
/// </summary>
/// <remarks>
/// Called on the thread the window lives on, where the library changes. Only the copy of it is made there. Comparing,
/// packing, sealing and writing are done elsewhere, one after the other in the order they were asked for, and that
/// order is what makes forgetting complete: a state that was copied before the user had the states forgotten is
/// written before they are removed and goes with them. It cannot turn up afterwards.
/// <para>None of this is for AI tools. Nothing in <see cref="McpServer"/> may lead here.</para>
/// </remarks>
/// <param name="store">Where the states are.</param>
/// <param name="vault">Holds the key they are sealed with. While it is shut nothing is kept and nothing opened.</param>
/// <param name="isOn">Whether the user wants states kept.</param>
/// <param name="snapshot">A copy of what this device holds, the vault included.</param>
/// <param name="now">The time, in UTC.</param>
internal sealed class EarlierStateKeeper(EarlierStateStore store, Vault vault, Func<bool> isOn, Func<SyncDocument> snapshot, Func<DateTime> now)
{
    // Long enough for a few changes made in one go to count as one, short enough to be there before the next mistake.
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);

    // The vault does not say when it is opened, so while something waits for that it is looked at now and then. So is a
    // folder that could not be written to.
    private static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(15);

    private DispatcherTimer? _timer;
    private Task _work = Task.CompletedTask;

    /// <summary>What a state is made from, taken in one go: the key, what this device holds, and when.</summary>
    private sealed record Copy(byte[] Key, SyncDocument Document, DateTime TakenUtc);

    /// <summary>Whether something has changed since a state was last kept.</summary>
    internal bool IsWaiting { get; private set; }

    /// <summary>Done when everything is that has been asked for so far.</summary>
    internal Task Finished => _work;

    /// <summary>
    /// Starts listening for changes, and has what is here now kept first of all. Called once at startup, before sync
    /// starts: what the other devices changed meanwhile then comes on top of a state that is kept.
    /// </summary>
    public void Start()
    {
        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) => Settled();
        AppServices.LibraryChanged += Changed;
        AppServices.WorkspacesChanged += Changed;

        // A password can also be remembered or forgotten while a connection is being made, on whatever thread that is.
        vault.Changed += () =>
        {
            if (Dispatcher.UIThread.CheckAccess()) Changed();
            else Dispatcher.UIThread.Post(Changed);
        };

        // Turned off, there is nothing to be kept, and nothing should be there. A file that could not be removed when
        // it was turned off can be by now.
        if (isOn()) Changed();
        else _ = ForgetQuietlyAsync();
    }

    /// <summary>Something changed. What it comes to is kept once the changes have come to rest.</summary>
    public void Changed()
    {
        if (!isOn()) return;

        IsWaiting = true;
        Wait(Settle);
    }

    /// <summary>
    /// What this device holds is about to be replaced as a whole, by a sync, a backup or an earlier state. A change made
    /// here a moment ago that is still waiting is kept now, or it would only ever be kept together with what replaces it.
    /// </summary>
    public void KeepWhatWaits() => Settled();

    /// <summary>The changes have come to rest: keeps what they came to.</summary>
    internal void Settled()
    {
        _timer?.Stop();
        if (!IsWaiting || !isOn()) return;

        if (TakeCopy() is { } copy) _ = KeepQuietlyAsync(copy);
        else Wait(LookAgain);
    }

    /// <summary>Keeps what is here now, unless it is what was kept last, and comes back when it is safely on the disk.</summary>
    /// <returns>False when it is not kept: the vault is shut, states are not wanted, or there is more here than a state may hold.</returns>
    /// <exception cref="IOException">It could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It could not be written.</exception>
    public async Task<bool> KeepNowAsync() => isOn() && TakeCopy() is { } copy && await KeepAsync(copy);

    /// <summary>The kept states that differ from what is here now, the newest first. Null while the vault is shut.</summary>
    /// <exception cref="IOException">The folder could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder could not be read.</exception>
    public async Task<IReadOnlyList<EarlierStateChoice>?> ChoicesAsync()
    {
        if (TakeCopy() is not { } copy) return null;

        return await InOrder(() =>
        {
            var choices = new List<EarlierStateChoice>();
            foreach (KeptState state in store.All(copy.Key))
            {
                if (store.Open(copy.Key, state) is not { } earlier) continue;

                GoingBackSummary changes = EarlierState.WhatChanges(copy.Document, earlier);
                if (!changes.IsNothing) choices.Add(new EarlierStateChoice(state, changes));
            }

            return choices;
        });
    }

    /// <summary>What a kept state holds, and what going back to it would change by now. Null when either cannot be told any more.</summary>
    public async Task<(SyncDocument Earlier, GoingBackSummary Changes)?> OpenAsync(KeptState state)
    {
        if (TakeCopy() is not { } copy) return null;

        return await InOrder<(SyncDocument, GoingBackSummary)?>(() =>
            store.Open(copy.Key, state) is { } earlier ? (earlier, EarlierState.WhatChanges(copy.Document, earlier)) : null);
    }

    /// <summary>
    /// Goes back to an earlier state. What is here now is kept first, so that going back can be undone the same way.
    /// Where that cannot be done, nothing is.
    /// </summary>
    /// <param name="put">Makes this device hold what it is given.</param>
    /// <returns>Whether it was done.</returns>
    /// <exception cref="IOException">What is here now could not be kept, and nothing was done.</exception>
    /// <exception cref="UnauthorizedAccessException">What is here now could not be kept, and nothing was done.</exception>
    public async Task<bool> GoBackAsync(SyncDocument earlier, Action<SyncDocument> put)
    {
        if (!await KeepNowAsync()) return false;

        // Copied once more: a sync may have changed something while the state was being written, and what was copied
        // before would undo that unseen. Such a change is waiting to be kept, and is, before anything is replaced.
        if (TakeCopy() is not { } current) return false;

        put(EarlierState.GoBack(current.Document, earlier, current.TakenUtc));
        return true;
    }

    /// <summary>
    /// Removes every kept state, and the key they were sealed with. While states are wanted, what is here now is then
    /// kept as the first of the next ones, so that there is a way back from the next mistake too.
    /// </summary>
    /// <exception cref="IOException">Some files are still there. Without the key they cannot be opened any more, if the vault was open.</exception>
    public async Task ForgetAsync()
    {
        try
        {
            // While the vault is shut the key stays in it, with nothing left for it to open.
            EarlierStateStore.ForgetKey(vault);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The vault could not be saved. The files are what matters, and they go all the same.
        }

        try
        {
            await InOrder(() =>
            {
                store.Forget();
                return true;
            });
        }
        finally
        {
            Changed();
        }
    }

    private void Wait(TimeSpan time)
    {
        if (_timer is null) return;

        _timer.Stop();
        _timer.Interval = time;
        _timer.Start();
    }

    /// <summary>
    /// Takes the key and a copy of what this device holds. Null while the vault is shut, which is asked before and after:
    /// before, since looking into a vault that is shut brings up a prompt, and nobody is there to answer one because a
    /// state is due; and after, since a vault that was shut in between, by the computer being locked, gives no passwords.
    /// Going back to a state without them would take them all away.
    /// </summary>
    private Copy? TakeCopy()
    {
        try
        {
            if (EarlierStateStore.KeyFrom(vault, create: true) is not { } key) return null;

            SyncDocument document = snapshot();
            return vault.IsLocked ? null : new Copy(key, document, now());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // There is no key yet, and the vault could not be saved with a new one in it.
            return null;
        }
    }

    private async Task<bool> KeepAsync(Copy copy)
    {
        IsWaiting = false;
        try
        {
            return await InOrder(() => store.Keep(copy.Key, copy.Document, copy.TakenUtc));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still to be done, with whatever has changed by then.
            IsWaiting = true;
            throw;
        }
    }

    // Nobody asked for this state just now, so nobody is told that the disk is full. It is tried again in a while.
    private async Task KeepQuietlyAsync(Copy copy)
    {
        try
        {
            await KeepAsync(copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Wait(LookAgain);
        }
    }

    private async Task ForgetQuietlyAsync()
    {
        try
        {
            await ForgetAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private Task<T> InOrder<T>(Func<T> work)
    {
        Task<T> next = _work.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        _work = next;
        return next;
    }
}
