using System.Net;

namespace AwesomeImapMcp.ImapServer.Auth;

/// <summary>
/// In-memory failed-login lockout per client address: 5 failures within 10 minutes lock the
/// address out for 15 minutes. IPv4-mapped IPv6 is normalised to IPv4; IPv6 is tracked by /64.
/// Thread-safe; capped at <see cref="MaxTrackedAddresses"/> (least recently touched dropped).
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
    }

    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, Entry> _entries = [];

    public bool IsLockedOut(IPAddress address)
    {
        var key = Normalise(address);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var e)) return false;
            return e.LockedUntil is { } until && until > time.GetUtcNow();
        }
    }

    public void RecordFailure(IPAddress address)
    {
        var key = Normalise(address);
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
                e.Failures.Clear();
            }
            while (e.Failures.Count > 0 && now - e.Failures.Peek() >= FailureWindow) e.Failures.Dequeue();
            e.Failures.Enqueue(now);
            if (e.Failures.Count >= MaxFailures)
            {
                e.LockedUntil = now + LockoutDuration;
                e.Failures.Clear();
            }
        }
    }

    public void RecordSuccess(IPAddress address)
    {
        var key = Normalise(address);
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

    private static IPAddress Normalise(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address;
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes);
    }
}
