using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Authentication;
using Elio.Core;

namespace Elio.Connections;

/// <summary>
/// The logins to one FTP server. Each of them does one thing at a time, and many servers let one user in only a few times,
/// some only once. So everything that is wanted of the server at the same time shares these, in the order it was asked for.
/// </summary>
internal sealed class FtpLogins
{
    /// <summary>How many files may be on their way at once.</summary>
    public const int ForFiles = 2;

    /// <summary>One more, to look around with meanwhile.</summary>
    public const int Most = ForFiles + 1;

    // A login that has been quiet for this long is asked whether it is still there before it is given something to do. After
    // the computer has been asleep it is not, and nothing has said so.
    private static readonly TimeSpan QuietFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan QuietAnswer = TimeSpan.FromSeconds(5);

    // Which of the ways to encrypt a server has taken files over, so that the next connection to it begins with that one.
    private static readonly ConcurrentDictionary<string, int> WaysThatWorked = new(StringComparer.OrdinalIgnoreCase);

    private readonly FtpTarget _target;
    private readonly FtpWay[] _ways;
    private readonly CancellationTokenSource _lost = new();
    private readonly object _gate = new();
    private readonly Stack<FtpLine> _idle = [];

    // A turn is worth one login, whether that is there already or has yet to be made. Who waits for one gets it in line.
    private readonly SemaphoreSlim _turns = new(Most);

    private int _way;
    private bool _noWayLeft;
    private int _open;
    private int _users = 1;
    private bool _over;
    private long _doubtedAt = long.MinValue;

    private FtpLogins(FtpTarget target)
    {
        _target = target;
        Text = new FtpText(target.Charset);
        _ways = target.Ways ?? WaysTo(target.Host);
        _way = Math.Min(WaysThatWorked.GetValueOrDefault(Place), _ways.Length - 1);
    }

    // Under the server's name first, or without one where only its address is known, as every program does it. What comes
    // after that is for servers that want the session of the login to be gone on with and did not see it.
    private static FtpWay[] WaysTo(string host)
    {
        // These systems begin a session of its own for each connection, whatever the server is called.
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() || OperatingSystem.IsAndroid()) return [new FtpWay(), new FtpWay(WithoutSystem: true)];

        return IPAddress.TryParse(host, out _)
            ? [new FtpWay(), new FtpWay(OwnName: true), new FtpWay(OwnName: true, Older: true), new FtpWay(WithoutSystem: true)]
            : [new FtpWay(), new FtpWay(Older: true), new FtpWay(WithoutSystem: true)];
    }

    private string Place => $"{_target.Host}:{_target.Port.ToString(CultureInfo.InvariantCulture)}";

    public FtpText Text { get; }

    public FtpFacts Facts { get; private set; } = new([]);

    /// <summary>The certificate the server showed, or null if nothing is encrypted.</summary>
    public HostKeyInfo? Certificate { get; private set; }

    /// <summary>Signalled when the server is out of reach, and all of this has to be begun again.</summary>
    public CancellationToken Lost => _lost.Token;

    /// <summary>Logs in for the first time and finds out what the server can do.</summary>
    public static async Task<FtpLogins> OpenAsync(FtpTarget target, CancellationToken cancellation)
    {
        var logins = new FtpLogins(target);
        FtpLine line;
        try
        {
            line = await FtpLine.OpenAsync(target, logins.Text, logins._ways[logins._way], null, cancellation).ConfigureAwait(false);
        }
        catch (AuthenticationException)
        {
            // It may have been set up anew. The next attempt begins with the first way again.
            WaysThatWorked.TryRemove(logins.Place, out _);
            throw;
        }

        try
        {
            line.Facts.Home = await line.FindHomeAsync(cancellation).ConfigureAwait(false);
        }
        catch
        {
            line.Dispose();
            throw;
        }

        logins.Facts = line.Facts;
        logins.Certificate = line.Certificate;
        logins._open = 1;
        line.Rest();
        logins._idle.Push(line);
        return logins;
    }

    /// <summary>One more who uses these.</summary>
    /// <returns>False if they are gone.</returns>
    public bool Join()
    {
        lock (_gate)
        {
            if (_over || _lost.IsCancellationRequested) return false;
            _users++;
            return true;
        }
    }

    /// <summary>One less who uses these. The last one closes them.</summary>
    public void Leave()
    {
        FtpLine[] idle;
        lock (_gate)
        {
            if (--_users > 0) return;
            _over = true;
            idle = [.. _idle];
            _idle.Clear();
        }

        foreach (FtpLine line in idle) line.Leave();
    }

    /// <summary>The server did not see that a connection for a file goes on with the session of the login. There is more than one way to have it do so.</summary>
    /// <exception cref="FtpException">None of them is left.</exception>
    public void TryAnotherWay(FtpWay tried)
    {
        lock (_gate)
        {
            // Another file has been turned away in the same way, and that was seen to.
            if (_ways[_way] != tried) return;

            if (_noWayLeft || _way + 1 == _ways.Length) throw NoWayLeft();
            WaysThatWorked[Place] = ++_way;
        }
    }

    // What needs no connection of its own works all the same, so the logins are made as the first one was from now on.
    private FtpException NoWayLeft()
    {
        (_way, _noWayLeft) = (0, true);
        WaysThatWorked.TryRemove(Place, out _);
        return new FtpException(L.T("The server demands that the connection for the files goes on with the encrypted session of the login, and this device cannot do that. The demand can be turned off on the server: in vsftpd with require_ssl_reuse=NO, in ProFTPD with TLSOptions NoSessionReuseRequired."));
    }

    /// <summary>Waits for a login that has nothing else to do. It has to be given back.</summary>
    public async Task<FtpLine> TakeAsync(CancellationToken cancellation)
    {
        while (true)
        {
            await _turns.WaitAsync(cancellation).ConfigureAwait(false);
            FtpWay way = default;
            try
            {
                if (await FindIdleAsync(cancellation).ConfigureAwait(false) is { } idle) return idle;

                lock (_gate) way = _ways[_way];
                FtpLine line = await FtpLine.OpenAsync(_target, Text, way, Facts, cancellation).ConfigureAwait(false);
                lock (_gate) _open++;
                return line;
            }
            catch (AuthenticationException) when (way.WithoutSystem)
            {
                // It knows nothing but TLS 1.3, and the last way that was left does not know that.
                _turns.Release();
                lock (_gate) throw NoWayLeft();
            }
            catch (Exception) when (MakesDoWithLess(cancellation))
            {
                // The server lets nobody else in, so there is one turn less from now on, and what there is has to do.
            }
            catch
            {
                _turns.Release();
                throw;
            }
        }
    }

    private async Task<FtpLine?> FindIdleAsync(CancellationToken cancellation)
    {
        while (true)
        {
            FtpLine? line;
            FtpWay way;
            long doubted;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_over, this);
                if (!_idle.TryPop(out line)) return null;
                (way, doubted) = (_ways[_way], _doubtedAt);
            }

            // A server hangs up on whoever is quiet for some minutes. That is no reason to say so to anybody.
            bool goesOn = false;
            try
            {
                bool quiet = Environment.TickCount64 - line.UsedAt > QuietFor.TotalMilliseconds || line.UsedAt <= doubted;
                goesOn = line.Way == way && line.IsReady && (!quiet || await line.AnswersAsync(QuietAnswer, cancellation).ConfigureAwait(false));
                if (goesOn) return line;
            }
            finally
            {
                if (!goesOn) Drop(line);
            }
        }
    }

    // Without any login there is no connection, and whoever wants something has to hear why.
    private bool MakesDoWithLess(CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return false;

        lock (_gate)
        {
            if (_over) return false;
            if (_open > 0) return true;
        }

        _ = _lost.CancelAsync();
        return false;
    }

    /// <summary>Takes a login back that somebody had, however that ended.</summary>
    public void GiveBack(FtpLine line)
    {
        bool over;
        lock (_gate) over = _over;
        if (over || line.IsReady || line.IsBroken)
        {
            // In the middle of something. The others will not have fared better, and whoever waits for them has to know.
            if (line.IsBroken && !over) _ = _lost.CancelAsync();
            PutBack(line);
            return;
        }

        // Given up halfway. The server still has something to say about it, and then it can go on.
        _ = Task.Run(async () =>
        {
            if (!await line.SettleAsync().ConfigureAwait(false))
            {
                // It may have been the server, or the whole network.
                line.Dispose();
                lock (_gate) _doubtedAt = Environment.TickCount64;
            }

            PutBack(line);
        });
    }

    private void PutBack(FtpLine line)
    {
        if (line.IsReady)
        {
            line.Rest();
            lock (_gate)
            {
                if (!_over && line.Way == _ways[_way])
                {
                    _idle.Push(line);
                    line = null!;
                }
            }
        }

        if (line is not null) Drop(line);
        _turns.Release();
    }

    private void Drop(FtpLine line)
    {
        line.Leave();
        lock (_gate) _open--;
    }
}
