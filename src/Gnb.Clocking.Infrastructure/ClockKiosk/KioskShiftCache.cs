using Gnb.Clocking.Domain.Clocking;

namespace Gnb.Clocking.Infrastructure.ClockKiosk;

/// <summary>
/// Last known server state for the synchronous parts of <c>IClockingService</c>
/// (<c>OpenCount</c>, <c>GetOpenClockIn</c>, <c>GetEvents</c>). Filled by badge lookups,
/// punches and <c>GET api/clock-kiosk/sessions</c>.
/// </summary>
/// <remarks>
/// Each open shift carries the instant its window closes (badge <c>window_closes_at</c>). Once the device
/// clock passes it the shift no longer counts as open, so an outage cannot keep yesterday's shift "on" and
/// turn the next tap into a clock-out. A shift with no known window (older server) never expires here.
/// </remarks>
public sealed class KioskShiftCache
{
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<int, OpenShiftEntry> _open = new();
    // Window of the last shift heard about per user. Kept after a local clock-out so an offline tap can
    // still tell "extra time inside the window" from "a new day's clock-in".
    private readonly Dictionary<int, DateTimeOffset> _lastWindow = new();
    private IReadOnlyList<ClockEvent> _events = Array.Empty<ClockEvent>();

    public KioskShiftCache()
        : this(TimeProvider.System)
    {
    }

    public KioskShiftCache(TimeProvider time)
    {
        _time = time;
    }

    private readonly record struct OpenShiftEntry(DateTimeOffset OpenAt, DateTimeOffset? WindowClosesAt);

    public int OpenCount
    {
        get
        {
            lock (_gate)
                return _open.Values.Count(entry => !IsExpired(entry));
        }
    }

    public DateTimeOffset? GetOpenClockIn(int userId)
    {
        lock (_gate)
        {
            if (!_open.TryGetValue(userId, out OpenShiftEntry entry) || IsExpired(entry))
                return null;

            return entry.OpenAt;
        }
    }

    /// <summary>
    /// Window end of the last shift known for this user (open, or closed on this device). Null when the
    /// server never sent one.
    /// </summary>
    public DateTimeOffset? GetWindowClosesAt(int userId)
    {
        lock (_gate)
            return _lastWindow.TryGetValue(userId, out DateTimeOffset closes) ? closes : null;
    }

    /// <summary>True when the last known window for this user has already closed on the device clock.</summary>
    public bool IsWindowClosed(int userId)
    {
        lock (_gate)
            return _lastWindow.TryGetValue(userId, out DateTimeOffset closes) && IsPastWindow(closes);
    }

    public IReadOnlyList<ClockEvent> GetEvents()
    {
        lock (_gate)
            return _events;
    }

    public void SetShift(int userId, DateTimeOffset? openClockIn, DateTimeOffset? windowClosesAt = null)
    {
        lock (_gate)
        {
            if (windowClosesAt is DateTimeOffset closes)
                _lastWindow[userId] = closes;
            else if (openClockIn.HasValue)
                // A new open shift with no window: the old window belonged to a different shift.
                _lastWindow.Remove(userId);

            if (openClockIn is DateTimeOffset at)
                _open[userId] = new OpenShiftEntry(at, windowClosesAt);
            else
                _open.Remove(userId);
        }
    }

    public void Replace(IEnumerable<KeyValuePair<int, DateTimeOffset>> openShifts, IReadOnlyList<ClockEvent> events)
    {
        lock (_gate)
        {
            Dictionary<int, OpenShiftEntry> previous = new(_open);
            _open.Clear();
            foreach ((int userId, DateTimeOffset at) in openShifts)
            {
                // The sessions list has no window. Keep the one a badge lookup gave us for the same shift.
                DateTimeOffset? window = previous.TryGetValue(userId, out OpenShiftEntry before) && before.OpenAt == at
                    ? before.WindowClosesAt
                    : null;
                _open[userId] = new OpenShiftEntry(at, window);
            }

            _events = events;
        }
    }

    private bool IsExpired(OpenShiftEntry entry) =>
        entry.WindowClosesAt is DateTimeOffset closes && IsPastWindow(closes);

    /// <summary>Same rule as the server: both sides cut to the minute, and a tap at the window minute is still inside it.</summary>
    private bool IsPastWindow(DateTimeOffset closes) =>
        TruncateToMinute(_time.GetUtcNow()) > TruncateToMinute(closes);

    private static DateTimeOffset TruncateToMinute(DateTimeOffset value) =>
        new(value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);
}
