using System.Runtime.CompilerServices;

namespace Elio.UI;

/// <summary>
/// Decides whether something that asks for attention in a tab also goes out as a notification of the operating
/// system. Only the deciding is here; showing the notification is done by whoever is told to.
/// </summary>
/// <remarks>
/// A notification is for someone who is looking elsewhere: while the window is in front, the mark on the tab says
/// the same. What asks for attention is whatever runs on a server, so how often it may is limited here: a program
/// that rings its bell without end gets one notification every few seconds for its tab, and no more. The clock is
/// handed in, so each of these rules can be tried without waiting.
/// </remarks>
public sealed class NotificationGate
{
    /// <summary>How long a tab waits after a notification before it gets another.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(5);

    private sealed class Moment
    {
        public long At;
    }

    private readonly Func<bool> _isOn;
    private readonly Func<long> _now;

    // Told apart by the tab without keeping it: a tab that was closed takes its entry along.
    private readonly ConditionalWeakTable<object, Moment> _last = new();

    /// <param name="isOn">Whether the user wants notifications at all.</param>
    /// <param name="now">A clock in milliseconds that only goes forward, such as the time since the computer started.</param>
    public NotificationGate(Func<bool> isOn, Func<long> now)
    {
        _isOn = isOn;
        _now = now;
    }

    /// <summary>
    /// Whether a notification goes out for this tab now. A yes counts: the same tab then waits out the
    /// <see cref="Pause"/> before it gets another.
    /// </summary>
    /// <param name="tab">What the limit is kept for. Any object will do: it is only told apart from the others.</param>
    /// <param name="windowInFront">Whether the user is looking at the window the tab is in.</param>
    public bool Allows(object tab, bool windowInFront)
    {
        if (windowInFront || !_isOn()) return false;

        long now = _now();
        if (!_last.TryGetValue(tab, out Moment? last))
        {
            _last.Add(tab, new Moment { At = now });
            return true;
        }

        // A clock that went backwards says nothing about how long it has been, and must not silence the tab for good.
        long since = now - last.At;
        if (since >= 0 && since < Pause.TotalMilliseconds) return false;

        last.At = now;
        return true;
    }
}
