using System.Net;

namespace AwesomeImapMcp.ImapServer.Auth;

/// <summary>
/// In-memory failed-login lockout per client address: 5 failures within 10 minutes lock the
/// address out for 15 minutes. IPv4-mapped IPv6 is normalised to IPv4; IPv6 is tracked by /64.
/// Loopback clients are exempt: every local mail app shares that address, so one app retrying a
/// stale password would otherwise lock all of them out. Thread-safe; capped at <see cref="MaxTrackedAddresses"/> (least recently touched dropped).
/// </summary>
public sealed class LoginThrottle(TimeProvider time)
{
    public static readonly TimeSpan FailureDelay = TimeSpan.FromSeconds(1);

    private const int MaxFailures = 5;
    private const int MaxTrackedAddresses = 10_000;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    private sealed class Entry
    {
        public readonly Queue<DateTimeOffset> Failures = new();
        public DateTimeOffset? LockedUntil;
        public DateTimeOffset LastTouched;
        public bool RefusalReported;
    }

    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, Entry> _entries = [];

    public bool IsLockedOut(IPAddress address) => IsLockedOut(address, report: false, out _);

    /// <summary>
    /// Like <see cref="IsLockedOut(IPAddress)"/>; <paramref name="firstRefusal"/> is true only for the
    /// first refusal of each lockout period, so a client hammering away is logged once, not per attempt.
    /// </summary>
    public bool IsLockedOut(IPAddress address, out bool firstRefusal) => IsLockedOut(address, report: true, out firstRefusal);

    private bool IsLockedOut(IPAddress address, bool report, out bool firstRefusal)
    {
        firstRefusal = false;
        if (ClientAddress.IsLoopback(address)) return false;
        var key = ClientAddress.Bucket(address);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e)) return false;
            if (e.LockedUntil is not { } until || until <= time.GetUtcNow()) return false;
            if (report && !e.RefusalReported)
            {
                e.RefusalReported = true;
                firstRefusal = true;
            }
            return true;
        }
    }

    public void RecordFailure(IPAddress address)
    {
        if (ClientAddress.IsLoopback(address)) return;
        var key = ClientAddress.Bucket(address);
        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e))
            {
                if (_entries.Count >= MaxTrackedAddresses) EvictOldest();
                e = _entries[key] = new Entry();
            }
            e.LastTouched = now;
            if (e.LockedUntil is { } until)
            {
                if (until > now) return; // already locked; do not extend
                e.LockedUntil = null;
                e.RefusalReported = false;
                e.Failures.Clear();
            }
            while (e.Failures.Count > 0 && now - e.Failures.Peek() >= FailureWindow) e.Failures.Dequeue();
            e.Failures.Enqueue(now);
            if (e.Failures.Count >= MaxFailures)
            {
                e.LockedUntil = now + LockoutDuration;
                e.RefusalReported = false;
                e.Failures.Clear();
            }
        }
    }

    public void RecordSuccess(IPAddress address)
    {
        var key = ClientAddress.Bucket(address);
        lock (_gate) _entries.Remove(key);
    }

    private void EvictOldest()
    {
        IPAddress? oldest = null;
        var oldestTime = DateTimeOffset.MaxValue;
        foreach (var (k, v) in _entries)
            if (v.LastTouched < oldestTime) { oldest = k; oldestTime = v.LastTouched; }
        if (oldest is not null) _entries.Remove(oldest);
    }
}
