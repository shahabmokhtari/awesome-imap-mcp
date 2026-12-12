using System.Net;
using AwesomeImapMcp.ImapServer.Auth;
using AwesomeImapMcp.ImapServer.Session;

namespace AwesomeImapMcp.ImapServer.Hosting;

/// <summary>
/// Connection counting for <see cref="ImapServerHost"/>: a cap per client address (any state,
/// IPv6 grouped by /64, loopback exempt), a cap on connections in the TLS handshake, and the
/// total session slots. Thread-safe.
/// </summary>
internal sealed class ConnectionAdmission
{
    private readonly object _gate = new();
    private readonly Dictionary<IPAddress, int> _perAddress = [];
    private int _activeSessions;
    private int _pendingHandshakes;

    public int ActiveSessions { get { lock (_gate) return _activeSessions; } }
    public int PendingHandshakes { get { lock (_gate) return _pendingHandshakes; } }

    /// <summary>
    /// Counts a new connection against its address and the pending-handshake total. False when
    /// either cap is reached; nothing is counted then. Loopback skips the per-address cap only.
    /// </summary>
    public bool TryBeginHandshake(IPAddress remote, int maxPendingHandshakes)
    {
        var limited = !ClientAddress.IsLoopback(remote);
        var key = ClientAddress.Bucket(remote);
        lock (_gate)
        {
            if (_pendingHandshakes >= maxPendingHandshakes) return false;
            if (limited)
            {
                _perAddress.TryGetValue(key, out var forAddress);
                if (forAddress >= SessionLimits.MaxSessionsPerAddress) return false;
                _perAddress[key] = forAddress + 1;
            }
            _pendingHandshakes++;
            return true;
        }
    }

    /// <summary>Ends the handshake stage and takes a session slot if one is free.</summary>
    public bool TryEnterSession(int maxSessions)
    {
        lock (_gate)
        {
            _pendingHandshakes--;
            if (_activeSessions >= maxSessions) return false;
            _activeSessions++;
            return true;
        }
    }

    /// <summary>Undoes what <see cref="TryBeginHandshake"/> and <see cref="TryEnterSession"/> counted.</summary>
    public void Release(IPAddress remote, bool handshaking, bool hasSlot)
    {
        var limited = !ClientAddress.IsLoopback(remote);
        var key = ClientAddress.Bucket(remote);
        lock (_gate)
        {
            if (limited && _perAddress.TryGetValue(key, out var n))
            {
                if (n <= 1) _perAddress.Remove(key); else _perAddress[key] = n - 1;
            }
            if (handshaking) _pendingHandshakes--;
            if (hasSlot) _activeSessions--;
        }
    }
}
