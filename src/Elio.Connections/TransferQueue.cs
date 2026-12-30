using System.Net.Sockets;
using Elio.Core;
using Renci.SshNet.Common;

namespace Elio.Connections;

public enum TransferKind
{
    Upload,
    Download,

    /// <summary>From one server straight to another, without passing through this computer's disk.</summary>
    Copy,
}

/// <summary>Which of a queue's servers a job is about. A queue made for one server only has the first.</summary>
public enum TransferServer
{
    First,
    Second,
}

public enum TransferState
{
    Queued,
    Preparing,
    Running,
    Reconnecting,
    Paused,
    Completed,
    CompletedWithErrors,
    Failed,
    Canceled,
}

/// <summary>What to do with a file that already exists at the destination.</summary>
public enum ConflictChoice
{
    Overwrite,
    Skip,
}

/// <summary>Asked when a destination file exists. Returns the choice, and whether to use it for the rest of the job.</summary>
public delegate Task<(ConflictChoice Choice, bool ForAll)> ConflictResolver(TransferJob job, string path);

/// <summary>
/// A speed limit, as a bucket of bytes that fills at the speed allowed. Every transfer going the same way takes its bytes
/// from the same bucket, so four files at once share the limit instead of each getting all of it. A transfer that asks for
/// more than is there is told how long until its bytes are paid for and sleeps that long, once: nothing spins, and those
/// that asked first go first.
/// </summary>
public sealed class TransferThrottle
{
    // After a pause, this much of a second may go at once. Enough that a little idling is not lost, too little to be noticed.
    private const double BurstSeconds = 0.25;

    // A transfer that is held back sends in pieces of about this much time, so that it moves steadily rather than in jumps.
    private const double PieceSeconds = 0.1;
    private const int SmallestPiece = 1024;

    private readonly object _gate = new();
    private readonly Func<long> _now;
    private readonly long _ticksPerSecond;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private long _bytesPerSecond;
    private double _tokens;
    private long _last;
    private int _generation;

    // Cancelled when the limit changes, which wakes everyone who is sleeping on the old one. Not disposed when replaced:
    // a sleeper may still be linking to it, and it holds no timer.
    private CancellationTokenSource _changed = new();

    public TransferThrottle() : this(System.Diagnostics.Stopwatch.GetTimestamp, System.Diagnostics.Stopwatch.Frequency, Task.Delay)
    {
    }

    /// <summary>A throttle that goes by another clock, such as one a test moves by hand.</summary>
    /// <param name="now">The time now, in ticks of <paramref name="ticksPerSecond"/>.</param>
    /// <param name="delay">Waits that long, or until cancelled.</param>
    internal TransferThrottle(Func<long> now, long ticksPerSecond, Func<TimeSpan, CancellationToken, Task> delay)
    {
        _now = now;
        _ticksPerSecond = ticksPerSecond;
        _delay = delay;
        _last = now();
    }

    /// <summary>What all downloads share, and copies between two servers too.</summary>
    public static TransferThrottle Downloads { get; } = new();

    /// <summary>What all uploads share, and copies between two servers too.</summary>
    public static TransferThrottle Uploads { get; } = new();

    /// <summary>The limit, in bytes a second. 0 means none, and then nothing ever waits.</summary>
    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _bytesPerSecond);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            CancellationTokenSource old;
            lock (_gate)
            {
                if (value == _bytesPerSecond) return;

                // What was owed under the old limit is forgotten, and the bucket starts empty under the new one.
                Interlocked.Exchange(ref _bytesPerSecond, value);
                _tokens = 0;
                _last = _now();
                _generation++;
                old = _changed;
                _changed = new CancellationTokenSource();
            }

            old.Cancel();
        }
    }

    /// <summary>How much to send at a time, at most <paramref name="largest"/>: less while a limit holds the transfer back.</summary>
    public int PieceFor(int largest)
    {
        long rate = BytesPerSecond;
        if (rate == 0) return largest;

        long piece = (long)(rate * PieceSeconds);
        return (int)Math.Clamp(piece, Math.Min(SmallestPiece, largest), largest);
    }

    /// <summary>Returns once these bytes may go. At once when there is no limit.</summary>
    /// <exception cref="OperationCanceledException">Cancelled while waiting. The bytes are given back to the others.</exception>
    public async ValueTask WaitAsync(int bytes, CancellationToken cancellation)
    {
        while (true)
        {
            if (Interlocked.Read(ref _bytesPerSecond) == 0) return;

            TimeSpan wait;
            CancellationToken changed;
            int generation;
            lock (_gate)
            {
                long rate = _bytesPerSecond;
                if (rate == 0) return;

                long now = _now();
                _tokens = Math.Min(rate * BurstSeconds, _tokens + ((now - _last) * (double)rate / _ticksPerSecond));
                _last = now;

                // Taken now, even into debt: whoever asks next finds the debt and waits behind this one.
                _tokens -= bytes;
                if (_tokens >= 0) return;

                wait = TimeSpan.FromSeconds(-_tokens / rate);
                changed = _changed.Token;
                generation = _generation;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, changed);
            try
            {
                await _delay(wait, linked.Token).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                // The limit changed while this slept. The debt went with it, and the bytes are asked for again under the new one.
            }
            catch (OperationCanceledException)
            {
                // Paused or stopped: these bytes are not going after all, so the others need not wait for them.
                lock (_gate)
                {
                    if (generation == _generation) _tokens += bytes;
                }

                throw;
            }
        }
    }

    /// <summary>The piece size that suits every one of several limits.</summary>
    internal static int PieceFor(IReadOnlyList<TransferThrottle>? throttles, int largest)
    {
        if (throttles is null) return largest;
        foreach (TransferThrottle throttle in throttles) largest = throttle.PieceFor(largest);
        return largest;
    }

    /// <summary>
    /// Waits until the bytes may go under every one of several limits. One after the other is enough: while the first is
    /// waited for, the second fills, so the slower of the two is what sets the pace.
    /// </summary>
    internal static async ValueTask WaitAsync(IReadOnlyList<TransferThrottle>? throttles, int bytes, CancellationToken cancellation)
    {
        if (throttles is null) return;
        foreach (TransferThrottle throttle in throttles) await throttle.WaitAsync(bytes, cancellation).ConfigureAwait(false);
    }
}

internal sealed class TransferFile(TransferJob job, string source, string destination, long size, DateTime modifiedUtc)
{
    private long _counted;

    public TransferJob Job { get; } = job;

    /// <summary>Where the file is read from: a path here for an upload, on a server otherwise.</summary>
    public string Source { get; } = source;

    /// <summary>Where the file ends up: a path here for a download, on a server otherwise.</summary>
    public string Destination { get; } = destination;

    /// <summary>Where the file is kept until it is whole.</summary>
    public string Part => Job.PartOf(Destination);

    public long Size { get; } = size;
    public DateTime ModifiedUtc { get; } = modifiedUtc;

    public void SetPosition(long offset) => Job.AddBytes(offset - Interlocked.Exchange(ref _counted, offset));

    public void Add(long bytes)
    {
        Interlocked.Add(ref _counted, bytes);
        Job.AddBytes(bytes);
    }

    /// <summary>Takes this file's bytes back out of the job, when it failed or is being sent from scratch.</summary>
    public void Forget() => SetPosition(0);
}

/// <summary>One thing the user asked for: a file, several, or whole folders.</summary>
public sealed class TransferJob
{
    private readonly object _gate = new();
    private readonly List<string> _errors = [];
    private readonly List<string> _destinations = [];
    private readonly HashSet<string> _leftovers = [];
    private readonly List<(string Source, long Size, DateTime ModifiedUtc)> _copied = [];
    private readonly HashSet<string> _replaced = [];
    private long _doneBytes;
    private long _totalBytes;
    private int _doneFiles;
    private int _totalFiles;
    private TransferState _state = TransferState.Queued;

    internal TransferJob(TransferKind kind, string title, IReadOnlyList<string> localSources, IReadOnlyList<RemoteEntry> remoteSources, string target, TransferServer server = TransferServer.First)
    {
        Kind = kind;
        Title = title;
        LocalSources = localSources;
        RemoteSources = remoteSources;
        Target = target;
        Server = server;
    }

    public TransferKind Kind { get; }

    /// <summary>The server an upload goes to or a download comes from. A copy reads from it and writes to the other one.</summary>
    public TransferServer Server { get; }

    /// <summary>The server whose files this job changes, for the kinds that write to one.</summary>
    public TransferServer TargetServer => Kind != TransferKind.Copy ? Server : Server == TransferServer.First ? TransferServer.Second : TransferServer.First;

    public string Title { get; }

    public string Target { get; }

    /// <summary>What an upload reads on this computer.</summary>
    public IReadOnlyList<string> LocalSources { get; }

    internal IReadOnlyList<RemoteEntry> RemoteSources { get; }

    internal LinkedList<TransferFile> Pending { get; } = new();

    internal List<TransferFile> Active { get; } = [];

    internal Dictionary<string, ConflictChoice> Decisions { get; } = [];

    internal ConflictChoice? DecisionForAll { get; set; }

    /// <summary>The names the job has given in each folder it fills, by the folder and what <see cref="GivenName.Folded"/> makes of the name.</summary>
    internal Dictionary<(string Folder, string Folded), GivenName> Names { get; } = [];

    /// <summary>The files that did not get their own name, by the folder they go into and the path they are read from.</summary>
    internal Dictionary<(string Folder, string Source), string> Renamed { get; } = [];

    internal CancellationTokenSource Control { get; set; } = new();

    internal bool CancelRequested { get; set; }

    public TransferState State
    {
        get => _state;
        internal set => _state = value;
    }

    public long DoneBytes => Interlocked.Read(ref _doneBytes);

    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    public int DoneFiles => Volatile.Read(ref _doneFiles);

    public int TotalFiles => Volatile.Read(ref _totalFiles);

    /// <summary>Why the job is waiting, if it is.</summary>
    public string? Note { get; internal set; }

    public string? CurrentFile { get; internal set; }

    public IReadOnlyList<string> Errors
    {
        get
        {
            lock (_gate) return _errors.ToArray();
        }
    }

    /// <summary>
    /// Where the files and folders go that the job was given, without what is in them. Not always under their own names:
    /// see <see cref="GivenName"/>. Known once the job has been planned.
    /// </summary>
    public IReadOnlyList<string> Destinations
    {
        get
        {
            lock (_gate) return _destinations.ToArray();
        }
    }

    public bool IsFinished => State is TransferState.Completed or TransferState.CompletedWithErrors or TransferState.Failed or TransferState.Canceled;

    internal void AddBytes(long bytes) => Interlocked.Add(ref _doneBytes, bytes);

    internal void FileDone(TransferFile file)
    {
        Interlocked.Increment(ref _doneFiles);
        if (!KeepsCopied) return;
        lock (_gate) _copied.Add((file.Source, file.Size, file.ModifiedUtc));
    }

    /// <summary>Whether the job is to remember what it has copied, because the originals are to go afterwards.</summary>
    public bool KeepsCopied { get; init; }

    /// <summary>The files that arrived, as they were when the job was planned.</summary>
    public IReadOnlyList<(string Source, long Size, DateTime ModifiedUtc)> Copied
    {
        get
        {
            lock (_gate) return _copied.ToArray();
        }
    }

    /// <summary>The files that took the place of one that was there.</summary>
    public IReadOnlyList<string> Replaced
    {
        get
        {
            lock (_gate) return _replaced.ToArray();
        }
    }

    internal void AddReplaced(string path)
    {
        lock (_gate) _replaced.Add(path);
    }

    internal void AddError(string message)
    {
        lock (_gate) _errors.Add(message);
    }

    internal void ClearErrors()
    {
        lock (_gate) _errors.Clear();
    }

    internal void AddDestination(string path)
    {
        lock (_gate) _destinations.Add(path);
    }

    /// <summary>
    /// Says that one of the job's own files goes to this path, which is one that unfinished files are kept under. That is
    /// what a broken transfer left in a folder, and it is copied like everything else there.
    /// </summary>
    internal void AddLeftover(string destination)
    {
        lock (_gate) _leftovers.Add(GivenName.Folded(destination));
    }

    /// <summary>Where a file is kept until it is whole: under a name that no other file of the job goes to.</summary>
    internal string PartOf(string destination)
    {
        string part = destination + SftpCopy.PartSuffix;
        lock (_gate)
        {
            while (_leftovers.Contains(GivenName.Folded(part))) part += "~";
        }

        return part;
    }

    internal void AddPlanned(long bytes, int files)
    {
        Interlocked.Add(ref _totalBytes, bytes);
        Interlocked.Add(ref _totalFiles, files);
    }

    internal void ResetProgress()
    {
        Interlocked.Exchange(ref _doneBytes, 0);
        Interlocked.Exchange(ref _totalBytes, 0);
        Volatile.Write(ref _doneFiles, 0);
        Volatile.Write(ref _totalFiles, 0);
        lock (_gate) _destinations.Clear();
    }
}

/// <summary>
/// Runs transfers on their own connection. If it breaks, the queue reconnects and every unfinished
/// file carries on from where it stopped. A queue given two servers can also copy from one to the other,
/// with a connection to each.
/// </summary>
public sealed partial class TransferQueue : IAsyncDisposable
{
    private const int MaxRetrySeconds = 30;
    private static readonly TimeSpan IdleConnectionLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(25);

    /// <summary>One of the queue's servers: how to reach it, and the connection to it while there is one.</summary>
    private sealed class Link(Func<CancellationToken, Task<FileConnection>> connect)
    {
        public Func<CancellationToken, Task<FileConnection>> Connect { get; } = connect;

        public FileConnection? Connection { get; set; }
    }

    /// <summary>The connections one stretch of work runs on: one to each server its jobs need.</summary>
    private sealed class Session : IDisposable
    {
        private readonly FileConnection?[] _connections;
        private readonly CancellationTokenSource _restart = new();
        private readonly CancellationTokenSource _ended;

        /// <param name="stop">The queue is being closed.</param>
        public Session(FileConnection?[] connections, CancellationToken stop)
        {
            _connections = connections;
            _ended = CancellationTokenSource.CreateLinkedTokenSource([_restart.Token, stop, .. Connections.Select(c => c.Lost)]);
        }

        public IEnumerable<FileConnection> Connections => _connections.OfType<FileConnection>();

        public FileConnection Get(TransferServer server) => _connections[(int)server]!;

        /// <summary>Whether this session has a connection to every server the job needs.</summary>
        public bool Covers(TransferJob job) => _connections[(int)job.Server] is not null && _connections[(int)job.TargetServer] is not null;

        public bool AllConnected => Connections.All(c => c.IsConnected);

        /// <summary>A job turned up for a server this session has no connection to.</summary>
        public bool NeedsMore { get; private set; }

        /// <summary>Nothing more can be done on these connections as they are.</summary>
        public bool IsOver => NeedsMore || !AllConnected;

        /// <summary>Signalled when a connection breaks, when the session has to be set up again, and when nothing more is to be done.</summary>
        public CancellationToken Ended => _ended.Token;

        /// <summary>Stops the work in hand so that it can carry on with the missing connection added.</summary>
        public void AskForMore()
        {
            if (NeedsMore) return;
            NeedsMore = true;
            _ = _restart.CancelAsync();
        }

        public void Dispose()
        {
            _ended.Dispose();
            _restart.Dispose();
        }
    }

    private readonly Link[] _links;
    private readonly object _gate = new();
    private readonly List<TransferJob> _jobs = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private TaskCompletionSource _pulse = NewPulse();

    public TransferQueue(Func<CancellationToken, Task<FileConnection>> connect)
    {
        _links = [new Link(connect)];
        _loop = Task.Run(RunAsync);
    }

    /// <summary>A queue for two servers, which can copy between them as well as to and from this computer.</summary>
    public TransferQueue(Func<CancellationToken, Task<FileConnection>> connectFirst, Func<CancellationToken, Task<FileConnection>> connectSecond)
    {
        _links = [new Link(connectFirst), new Link(connectSecond)];
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Raised when a job starts, stops or changes state, not for every byte.</summary>
    public event Action? Changed;

    public ConflictResolver? ResolveConflict { get; set; }

    /// <summary>
    /// Both servers are the same machine, reached twice. A folder copied into itself there would never end,
    /// so that is refused.
    /// </summary>
    public bool SameServer { get; init; }

    /// <summary>The limit downloads go by. Shared with every other queue unless a test gives one of its own.</summary>
    public TransferThrottle DownloadLimit { get; init; } = TransferThrottle.Downloads;

    /// <summary>The limit uploads go by. Shared with every other queue unless a test gives one of its own.</summary>
    public TransferThrottle UploadLimit { get; init; } = TransferThrottle.Uploads;

    public IReadOnlyList<TransferJob> Jobs
    {
        get
        {
            lock (_gate) return _jobs.ToArray();
        }
    }

    private static TaskCompletionSource NewPulse() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Pulse()
    {
        Interlocked.Exchange(ref _pulse, NewPulse()).TrySetResult();
        Changed?.Invoke();
    }

    private static string TitleFor(IReadOnlyList<string> names) => names.Count == 1 ? names[0] : L.T("{0} and {1} more items", names[0], names.Count - 1);

    /// <param name="whenExists">What to do with a file that is already there, decided beforehand, such as by a synchronisation the user has looked over. Null asks.</param>
    /// <param name="toMove">Whether the job is to remember what it has copied, because the originals are to go afterwards.</param>
    public TransferJob Upload(IReadOnlyList<string> localPaths, string remoteFolder, TransferServer server = TransferServer.First, ConflictChoice? whenExists = null, bool toMove = false)
    {
        // A search of what files say finds the same file once for each place in it, and all of them can be dragged at once.
        localPaths = localPaths.Distinct().ToList();
        string title = TitleFor(localPaths.Select(p => Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))).ToList());
        return Add(new TransferJob(TransferKind.Upload, title, localPaths, [], remoteFolder, server) { KeepsCopied = toMove }, whenExists);
    }

    /// <param name="whenExists">What to do with a file that is already there, decided beforehand. Null asks.</param>
    public TransferJob Download(IReadOnlyList<RemoteEntry> entries, string localFolder, TransferServer server = TransferServer.First, ConflictChoice? whenExists = null, bool toMove = false) =>
        Add(new TransferJob(TransferKind.Download, TitleFor(entries.Select(e => e.Name).ToList()), [], entries, localFolder, server) { KeepsCopied = toMove }, whenExists);

    /// <summary>Copies files and folders from one of the queue's two servers into a folder on the other.</summary>
    /// <param name="whenExists">What to do with a file that is already there, decided beforehand. Null asks.</param>
    public TransferJob Copy(IReadOnlyList<RemoteEntry> entries, string targetFolder, TransferServer from = TransferServer.First, ConflictChoice? whenExists = null, bool toMove = false) =>
        Add(new TransferJob(TransferKind.Copy, TitleFor(entries.Select(e => e.Name).ToList()), [], entries, targetFolder, from) { KeepsCopied = toMove }, whenExists);

    private TransferJob Add(TransferJob job, ConflictChoice? whenExists)
    {
        if ((int)job.Server >= _links.Length || (int)job.TargetServer >= _links.Length) throw new InvalidOperationException("This queue was made for one server.");

        job.DecisionForAll = whenExists;
        lock (_gate) _jobs.Add(job);
        Pulse();
        return job;
    }

    /// <summary>Stops a job but keeps what it has done so far.</summary>
    public void Pause(TransferJob job)
    {
        lock (_gate)
        {
            if (!CanPause || job.IsFinished || job.State == TransferState.Paused) return;
            job.State = TransferState.Paused;
            job.Note = null;
        }

        job.Control.Cancel();
        Pulse();
    }

    public void Resume(TransferJob job)
    {
        lock (_gate)
        {
            if (job.State != TransferState.Paused) return;
            job.Control = new CancellationTokenSource();
            job.State = job.TotalFiles == 0 ? TransferState.Queued : TransferState.Running;
        }

        Pulse();
    }

    /// <summary>Stops a job and removes its unfinished files.</summary>
    public void Cancel(TransferJob job)
    {
        List<TransferFile> pending;
        lock (_gate)
        {
            if (job.IsFinished) return;
            job.CancelRequested = true;
            job.State = TransferState.Canceled;
            pending = [.. job.Pending, .. job.Active];
            job.Pending.Clear();
        }

        job.Control.Cancel();
        _ = RemovePartsAsync(pending);
        Pulse();
    }

    private async Task RemovePartsAsync(List<TransferFile> files)
    {
        foreach (TransferFile file in files)
        {
            if (file.Job.Kind == TransferKind.Download) SftpCopy.DeleteLocalPart(file.Destination, file.Part);
            else if (_links[(int)file.Job.TargetServer].Connection is { IsConnected: true } connection)
                await connection.DeletePartAsync(file.Part, _stop.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Tries a finished job again, from the top. Files already there are skipped or resumed as usual.</summary>
    public void Retry(TransferJob job)
    {
        lock (_gate)
        {
            if (job.State is not (TransferState.Failed or TransferState.CompletedWithErrors or TransferState.Canceled)) return;
            job.CancelRequested = false;
            job.Control = new CancellationTokenSource();
            job.ClearErrors();
            job.Note = null;
            job.State = TransferState.Queued;
        }

        Pulse();
    }

    /// <summary>Drops jobs that have nothing left to do from the list.</summary>
    public void RemoveFinished()
    {
        lock (_gate) _jobs.RemoveAll(j => j.IsFinished);
        Changed?.Invoke();
    }

    private static bool IsWaitingOrRunning(TransferJob job) => job.State is TransferState.Queued or TransferState.Preparing or TransferState.Running or TransferState.Reconnecting;

    private bool HasWork()
    {
        lock (_gate) return _jobs.Any(IsWaitingOrRunning);
    }

    /// <summary>Connects to every server the waiting jobs need, keeping a connection that is still good.</summary>
    private async Task<Session> OpenSessionAsync()
    {
        bool[] needed = new bool[_links.Length];
        lock (_gate)
        {
            foreach (TransferJob job in _jobs.Where(IsWaitingOrRunning)) needed[(int)job.Server] = needed[(int)job.TargetServer] = true;
        }

        var connections = new FileConnection?[_links.Length];
        for (int i = 0; i < _links.Length; i++)
        {
            if (!needed[i]) continue;

            Link link = _links[i];
            if (link.Connection is { IsConnected: false } broken)
            {
                link.Connection = null;
                broken.Dispose();
            }

            link.Connection ??= await link.Connect(_stop.Token).ConfigureAwait(false);
            connections[i] = link.Connection;
        }

        return new Session(connections, _stop.Token);
    }

    private void CloseConnections(bool onlyBroken)
    {
        foreach (Link link in _links)
        {
            if (link.Connection is not FileConnection connection || (onlyBroken && connection.IsConnected)) continue;

            link.Connection = null;
            connection.Dispose();
        }
    }

    private void SetWaiting(string? note)
    {
        lock (_gate)
        {
            foreach (TransferJob job in _jobs.Where(j => j.State is TransferState.Running or TransferState.Preparing or TransferState.Reconnecting or TransferState.Queued))
            {
                job.Note = note;
                if (note is not null && job.TotalFiles > 0) job.State = TransferState.Reconnecting;
            }
        }

        Changed?.Invoke();
    }

    private async Task RunAsync()
    {
        try
        {
            await RunUntilStoppedAsync().ConfigureAwait(false);
        }
        finally
        {
            CloseConnections(onlyBroken: false);
        }
    }

    private async Task RunUntilStoppedAsync()
    {
        int failures = 0;

        // Why the last attempt failed, which says more than that the connection dropped: it may never have been made.
        string? reason = null;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                Task wake = Volatile.Read(ref _pulse).Task;
                if (!HasWork())
                {
                    CloseConnections(onlyBroken: false);
                    await wake.WaitAsync(_stop.Token).ConfigureAwait(false);
                    continue;
                }

                if (failures > 0)
                {
                    int seconds = Math.Min(1 << Math.Min(failures - 1, 16), MaxRetrySeconds);
                    SetWaiting(reason is null ? L.T("The connection dropped. Trying again in {0} s.", seconds) : $"{reason} ↻ {seconds} s");
                    await Task.Delay(TimeSpan.FromSeconds(seconds), _stop.Token).ConfigureAwait(false);
                }

                using Session session = await OpenSessionAsync().ConfigureAwait(false);
                failures = 0;
                reason = null;
                SetWaiting(null);

                using var finished = new CancellationTokenSource();
                Task watch = WatchAsync(session, finished.Token);
                try
                {
                    int parallel = session.Connections.Select(c => c.ParallelFiles).DefaultIfEmpty(1).Min();
                    await Task.WhenAll(Enumerable.Range(0, parallel).Select(_ => WorkerAsync(session))).ConfigureAwait(false);
                    if (!session.AllConnected) failures = 1;
                }
                finally
                {
                    await finished.CancelAsync().ConfigureAwait(false);
                    await watch.ConfigureAwait(false);

                    // With two servers, the connection that did not break is kept for the next attempt.
                    CloseConnections(onlyBroken: failures > 0 || session.NeedsMore);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (IsLoginProblem(ex))
            {
                FailAll(ErrorText.Of(ex));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures++;
                reason = ErrorText.Of(ex);
                lock (_gate)
                {
                    foreach (TransferJob job in _jobs.Where(j => !j.IsFinished && j.State != TransferState.Paused)) job.Note = reason;
                }
            }
        }
    }

    // A stalled link reports nothing: no error arrives, replies just stop. The same goes for a file service
    // that died while its SSH connection stayed up. Progress is the only thing that shows either has happened.
    private async Task WatchAsync(Session session, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(WatchInterval);
        long lastBytes = -1;
        DateTime lastMoved = DateTime.UtcNow;

        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                if (session.Connections.FirstOrDefault(c => !c.IsConnected) is FileConnection broken)
                {
                    broken.Abandon();
                    return;
                }

                long bytes;
                bool copying;
                lock (_gate)
                {
                    bytes = _jobs.Sum(j => j.DoneBytes);
                    copying = _jobs.Any(j => j.Active.Count > 0);
                }

                if (!copying || bytes != lastBytes)
                {
                    lastBytes = bytes;
                    lastMoved = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - lastMoved > StallLimit)
                {
                    // Between two servers there is no telling which one went quiet.
                    foreach (FileConnection connection in session.Connections) connection.Abandon();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Nothing is using the connection any more.
        }
    }

    // These need the user, so retrying on a timer would only repeat the refusal. An FTP server that refused something itself
    // has a number for it, and may be less busy the next time. Without one it is Elio that cannot do anything with the server.
    internal static bool IsLoginProblem(Exception ex) =>
        ex is HostKeyRejectedException or LoginRefusedException or KeyPassphraseNeededException or FtpUnencryptedException or FtpException { Code: 0 } or OperationCanceledException;

    private void FailAll(string message)
    {
        lock (_gate)
        {
            foreach (TransferJob job in _jobs.Where(j => !j.IsFinished && j.State != TransferState.Paused))
            {
                job.AddError(message);
                job.Pending.Clear();
                job.State = TransferState.Failed;
            }
        }

        Changed?.Invoke();
    }

    private (TransferJob? Prepare, TransferFile? File) TakeNext(Session session)
    {
        lock (_gate)
        {
            foreach (TransferJob job in _jobs)
            {
                if (!session.Covers(job))
                {
                    // Only a queue for two servers gets here: the session was opened before this job needed the other one.
                    if (job.State == TransferState.Queued || (job.State is TransferState.Running or TransferState.Reconnecting && job.Pending.Count > 0)) session.AskForMore();
                    continue;
                }

                if (job.State == TransferState.Queued)
                {
                    job.State = TransferState.Preparing;
                    return (job, null);
                }

                // A copy holds a login of each server, and has the one while it waits for the other. Where few are let in, two
                // that go opposite ways could wait for each other without end.
                if (job.Kind == TransferKind.Copy && _jobs.Any(j => j.Kind == TransferKind.Copy && j.Server != job.Server && j.Active.Count > 0)) continue;

                if (job.State is TransferState.Running or TransferState.Reconnecting && job.Pending.First is { } node)
                {
                    job.Pending.RemoveFirst();
                    job.Active.Add(node.Value);
                    job.State = TransferState.Running;
                    job.CurrentFile = node.Value.Source;
                    return (null, node.Value);
                }
            }

            return (null, null);
        }
    }

    private async Task WorkerAsync(Session session)
    {
        while (!session.IsOver && !_stop.IsCancellationRequested)
        {
            Task wake = Volatile.Read(ref _pulse).Task;
            var (prepare, file) = TakeNext(session);

            if (prepare is not null)
            {
                await PrepareAsync(prepare, session).ConfigureAwait(false);
            }
            else if (file is not null)
            {
                await CopyAsync(file, session).ConfigureAwait(false);
            }
            else
            {
                FinishEmptyJobs();
                try
                {
                    await wake.WaitAsync(IdleConnectionLifetime, session.Ended).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void FinishEmptyJobs()
    {
        bool changed = false;
        lock (_gate)
        {
            foreach (TransferJob job in _jobs.Where(j => j.State is TransferState.Running or TransferState.Reconnecting && j.Pending.Count == 0 && j.Active.Count == 0))
            {
                job.CurrentFile = null;
                job.State = job.Errors.Count > 0 ? TransferState.CompletedWithErrors : TransferState.Completed;
                changed = true;
            }
        }

        if (changed) Pulse();
    }

    private async Task CopyAsync(TransferFile file, Session session)
    {
        TransferJob job = file.Job;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.Control.Token, session.Ended, _stop.Token);
        FileConnection server = session.Get(job.Server);

        try
        {
            if (job.Kind == TransferKind.Download)
            {
                await server.DownloadAsync(file.Source, file.Destination, file.ModifiedUtc, file.SetPosition, file.Add, linked.Token, LimitsFor(job.Kind), file.Part).ConfigureAwait(false);
            }
            else
            {
                // What comes from another server passes through as it arrives, and is not kept on this computer.
                await using CopySource source = job.Kind == TransferKind.Upload ? new LocalFile(file.Source) : await server.OpenAsync(file.Source, linked.Token).ConfigureAwait(false);
                await session.Get(job.TargetServer).ReceiveAsync(source, file.Destination, file.SetPosition, file.Add, linked.Token, LimitsFor(job.Kind), file.Part).ConfigureAwait(false);
            }

            job.FileDone(file);
            Done(file);
        }
        catch (Exception ex) when (job.Control.IsCancellationRequested || session.IsOver || IsLinkProblem(ex))
        {
            // Paused, cancelled or cut off. Unless cancelled, the file goes back in line and carries on later.
            Requeue(file);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            file.Forget();
            job.AddError($"{file.Source}: {ErrorText.Of(ex)}");
            Done(file);
        }

        Pulse();
    }

    // A copy between two servers brings the data in and sends it out again, so it counts as both, and the lower of the
    // two limits is the one it ends up going by.
    internal TransferThrottle[] LimitsFor(TransferKind kind) => kind switch
    {
        TransferKind.Upload => [UploadLimit],
        TransferKind.Download => [DownloadLimit],
        _ => [DownloadLimit, UploadLimit],
    };

    private static bool IsLinkProblem(Exception ex) =>
        ex is SshConnectionException or SocketException or SshOperationTimeoutException or ObjectDisposedException or FtpLostException
        || (ex is OperationCanceledException)
        || (ex is IOException && ex.InnerException is SocketException);

    private void Done(TransferFile file)
    {
        lock (_gate) file.Job.Active.Remove(file);
    }

    private void Requeue(TransferFile file)
    {
        lock (_gate)
        {
            file.Job.Active.Remove(file);
            if (!file.Job.CancelRequested) file.Job.Pending.AddFirst(file);
        }
    }

    private async Task PrepareAsync(TransferJob job, Session session)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(job.Control.Token, session.Ended, _stop.Token);
        FileConnection connection = session.Get(job.Server);
        job.ResetProgress();
        Changed?.Invoke();

        try
        {
            await (job.Kind switch
            {
                TransferKind.Upload => PlanUploadAsync(job, connection, linked.Token),
                TransferKind.Download => PlanDownloadAsync(job, connection, linked.Token),
                _ => PlanCopyAsync(job, connection, session.Get(job.TargetServer), linked.Token),
            }).ConfigureAwait(false);

            lock (_gate)
            {
                if (job.State == TransferState.Preparing) job.State = TransferState.Running;
            }
        }
        catch (Exception ex) when (job.Control.IsCancellationRequested || session.IsOver)
        {
            // Planned again from the top once it can continue. Earlier answers to conflict questions are kept. The files that
            // were counted are not, since a job with files counts as planned: it would end with none of them transferred.
            _ = ex;
            lock (_gate)
            {
                job.Pending.Clear();
                job.ResetProgress();
                if (job.State == TransferState.Preparing) job.State = TransferState.Queued;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (_gate)
            {
                job.Pending.Clear();
                job.AddError(ErrorText.Of(ex));
                job.State = TransferState.Failed;
            }
        }

        Pulse();
    }

    private async Task<bool> ShouldCopyAsync(TransferJob job, string destination, CancellationToken cancellation)
    {
        if (job.DecisionForAll is ConflictChoice all) return all == ConflictChoice.Overwrite;
        if (job.Decisions.TryGetValue(destination, out ConflictChoice known)) return known == ConflictChoice.Overwrite;
        if (ResolveConflict is not ConflictResolver resolve) return true;

        var (choice, forAll) = await resolve(job, destination).WaitAsync(cancellation).ConfigureAwait(false);
        job.Decisions[destination] = choice;
        if (forAll) job.DecisionForAll = choice;
        return choice == ConflictChoice.Overwrite;
    }

    private void Plan(TransferJob job, TransferFile file)
    {
        job.AddPlanned(file.Size, 1);
        if (file.Destination.TrimEnd('~').EndsWith(SftpCopy.PartSuffix, StringComparison.OrdinalIgnoreCase)) job.AddLeftover(file.Destination);
        lock (_gate) job.Pending.AddLast(file);
    }

    private async Task PlanUploadAsync(TransferJob job, FileConnection connection, CancellationToken cancellation)
    {
        var names = new Naming(this, job, On(connection, cancellation), cancellation);

        async Task PlanFolderAsync(string local, string remote)
        {
            cancellation.ThrowIfCancellationRequested();
            if (await connection.StatAsync(remote, cancellation).ConfigureAwait(false) is null)
                await connection.CreateDirectoryAsync(remote, cancellation).ConfigureAwait(false);

            Dictionary<string, string> existing = Listed(await connection.ListAsync(remote, cancellation).ConfigureAwait(false));

            foreach (string entry in Directory.EnumerateFileSystemEntries(local))
            {
                string name = Path.GetFileName(entry);

                if (Directory.Exists(entry))
                {
                    // A link could lead back up the tree and never end.
                    if (new DirectoryInfo(entry).LinkTarget is null) await PlanFolderAsync(entry, await names.FolderAsync(remote, name).ConfigureAwait(false)).ConfigureAwait(false);
                    continue;
                }

                await PlanFileAsync(entry, remote, name, existing).ConfigureAwait(false);
            }
        }

        async Task PlanFileAsync(string local, string folder, string name, Dictionary<string, string>? existing)
        {
            if (await names.FileAsync(folder, name, local, existing).ConfigureAwait(false) is not string target) return;
            var info = new FileInfo(local);
            Plan(job, new TransferFile(job, local, target, info.Length, info.LastWriteTimeUtc));
        }

        foreach (string source in job.LocalSources)
        {
            string trimmed = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);

            if (Directory.Exists(trimmed)) await PlanFolderAsync(trimmed, await names.FolderAsync(job.Target, name).ConfigureAwait(false)).ConfigureAwait(false);
            else await PlanFileAsync(trimmed, job.Target, name, null).ConfigureAwait(false);
        }
    }

    private async Task PlanDownloadAsync(TransferJob job, FileConnection connection, CancellationToken cancellation)
    {
        var names = new Naming(this, job, Here, cancellation);

        async Task PlanEntryAsync(RemoteEntry entry, string folder)
        {
            cancellation.ThrowIfCancellationRequested();
            string name = LocalNames.Safe(entry.Name);

            if (entry.IsDirectory)
            {
                // Same reason as for uploads: a link can point back at a parent.
                if (entry.IsSymbolicLink) return;

                string inside = await names.FolderAsync(folder, name).ConfigureAwait(false);
                Directory.CreateDirectory(inside);
                foreach (RemoteEntry child in await connection.ListAsync(entry.FullPath, cancellation).ConfigureAwait(false))
                    await PlanEntryAsync(child, inside).ConfigureAwait(false);
                return;
            }

            if (await names.FileAsync(folder, name, entry.FullPath).ConfigureAwait(false) is not string target) return;
            Plan(job, new TransferFile(job, entry.FullPath, target, entry.Size, entry.ModifiedUtc));
        }

        Directory.CreateDirectory(job.Target);
        foreach (RemoteEntry entry in job.RemoteSources) await PlanEntryAsync(entry, job.Target).ConfigureAwait(false);
    }

    private async Task PlanCopyAsync(TransferJob job, FileConnection source, FileConnection target, CancellationToken cancellation)
    {
        var names = new Naming(this, job, On(target, cancellation), cancellation);

        // What is already in the folder being filled, or null to ask about one name at a time.
        async Task PlanEntryAsync(RemoteEntry entry, string folder, Dictionary<string, string>? existing)
        {
            cancellation.ThrowIfCancellationRequested();

            // A server chooses the names it reports, and none of them may lead out of the folder being filled.
            string name = entry.Name.Replace('/', '_');
            if (name is "" or "." or "..") name = "_";

            if (entry.IsDirectory)
            {
                // Same reason as for uploads: a link can point back at a parent.
                if (entry.IsSymbolicLink) return;

                string inside = await names.FolderAsync(folder, name).ConfigureAwait(false);
                if (SameServer && (inside == entry.FullPath || inside.StartsWith(entry.FullPath.TrimEnd('/') + "/", StringComparison.Ordinal)))
                    throw new IOException(L.T("A folder cannot be copied into itself."));

                // Read first, so that a folder that cannot be read leaves nothing behind on the other server.
                List<RemoteEntry> children = await source.ListAsync(entry.FullPath, cancellation).ConfigureAwait(false);

                if (await target.StatAsync(inside, cancellation).ConfigureAwait(false) is null)
                    await target.CreateDirectoryAsync(inside, cancellation).ConfigureAwait(false);

                Dictionary<string, string> there = Listed(await target.ListAsync(inside, cancellation).ConfigureAwait(false));
                foreach (RemoteEntry child in children) await PlanEntryAsync(child, inside, there).ConfigureAwait(false);
                return;
            }

            if (await names.FileAsync(folder, name, entry.FullPath, existing).ConfigureAwait(false) is not string destination) return;
            Plan(job, new TransferFile(job, entry.FullPath, destination, entry.Size, entry.ModifiedUtc));
        }

        foreach (RemoteEntry entry in job.RemoteSources) await PlanEntryAsync(entry, job.Target, null).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (TransferJob job in Jobs) await job.Control.CancelAsync().ConfigureAwait(false);

        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // Nothing else can be done for a connection that won't close.
        }
    }
}

/// <summary>Turns names chosen by a server into names that are safe to create here.</summary>
public static class LocalNames
{
    private static readonly HashSet<string> ReservedOnWindows = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "CONIN$", "CONOUT$", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    /// <summary>
    /// Removes anything that could reach outside the chosen folder, that the file system would refuse, or that makes a name
    /// look like another one.
    /// </summary>
    public static string Safe(string name)
    {
        string cleaned = string.Concat(name.Select(c => c is '/' or '\\' || char.IsControl(c) || TurnsAround(c) || (OperatingSystem.IsWindows() && "<>:\"|?*".Contains(c)) ? '_' : c));
        if (OperatingSystem.IsWindows()) cleaned = cleaned.TrimEnd('.', ' ');
        if (cleaned.Length == 0 || cleaned is "." or "..") return "_";

        // Windows looks at what stands before the first dot, and overlooks spaces there: "COM1 .txt" is the serial port too.
        if (OperatingSystem.IsWindows() && ReservedOnWindows.Contains(cleaned.Split('.')[0].TrimEnd(' '))) return "_" + cleaned;
        return cleaned;
    }

    /// <summary>
    /// The characters that turn the reading direction around for what follows them. With one of them "invoice", "fdp.exe"
    /// is shown as "invoiceexe.pdf", and the user says yes to a document and gets a program.
    /// </summary>
    /// <remarks>
    /// The three marks that only belong to one direction (U+200E, U+200F, U+061C) are left alone. They cannot turn Latin
    /// letters around, and in Hebrew and Arabic they are part of ordinary names.
    /// </remarks>
    private static bool TurnsAround(char c) => c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');
}
