using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using AwesomeImapMcp.Core;
using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.Core.Coordination;
using AwesomeImapMcp.ImapServer.Auth;
using AwesomeImapMcp.ImapServer.Mailboxes;
using AwesomeImapMcp.ImapServer.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AwesomeImapMcp.ImapServer.Hosting;

/// <summary>
/// The network-facing IMAP listener (implicit TLS only). It listens only while this instance
/// is the leader; losing leadership closes the sockets and cancels every session.
/// </summary>
public sealed class ImapServerHost(AppConfig config, IInstanceCoordinator coordinator, CertificateProvider certs,
    AppPasswordStore passwords, LoginThrottle throttle, MailboxNamespace mailboxes,
    TimeProvider time, ILogger<ImapServerHost> logger) : BackgroundService
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ByeWriteTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly byte[] TooManyConnections = Encoding.ASCII.GetBytes("* BYE Too many connections\r\n");

    private readonly object _countGate = new();
    private readonly Dictionary<IPAddress, int> _perAddress = [];
    private readonly HashSet<Task> _clientTasks = [];
    private int _activeSessions;
    private int _pendingHandshakes;
    private int _boundPort;

    private CancellationTokenSource? _listenerCts;
    private List<(TcpListener Listener, Task Loop)> _listeners = [];
    private int _bindFailures;
    private DateTimeOffset _retryNotBefore;
    private bool _refusalLogged;

    /// <summary>How often leadership is checked. Settable so tests can run fast.</summary>
    public TimeSpan LeaderPollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The port in use while listening (the real port when configured as 0); null otherwise.</summary>
    public int? BoundPort => Volatile.Read(ref _boundPort) is var p and not 0 ? p : null;

    /// <summary>Established sessions: past the TLS handshake and holding a session slot.</summary>
    public int ActiveSessions => Volatile.Read(ref _activeSessions);

    /// <summary>Connections the host is currently tracking, in any state (handshaking or in session).</summary>
    public int TrackedConnections { get { lock (_countGate) return _clientTasks.Count; } }

    /// <summary>Most connections allowed in the TLS handshake at once; further ones are closed without TLS.</summary>
    public int MaxPendingHandshakes { get; set; } = SessionLimits.MaxPendingHandshakes;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.ImapServer.Enabled)
            return;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var leader = coordinator.IsLeader;
                    if (leader && _listenerCts is null && time.GetUtcNow() >= _retryNotBefore)
                        TryStartListening(stoppingToken);
                    else if (!leader && _listenerCts is not null)
                    {
                        logger.LogInformation("IMAP server: no longer the leader — stopping the listener");
                        await StopListeningAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "IMAP server supervisor error");
                }

                await Task.Delay(LeaderPollInterval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
        finally
        {
            await StopListeningAsync().ConfigureAwait(false);
        }
    }

    private void TryStartListening(CancellationToken stoppingToken)
    {
        var cfg = config.ImapServer;
        IPAddress? bind;
        try
        {
            bind = BindAddress.Resolve(cfg.BindAddress);
        }
        catch (ArgumentException ex)
        {
            LogRefusalOnce(ex.Message);
            return;
        }

        var loopbackOnly = bind is null;
        if (!loopbackOnly && !certs.HasConfiguredCertificate)
        {
            LogRefusalOnce("IMAP server is bound to a non-loopback address but imap_server.cert_path/key_path are not set; " +
                           "refusing to listen. Set both, or use bind_address \"localhost\".");
            return;
        }

        try
        {
            certs.GetCurrent();   // fail here, not in the first handshake
        }
        catch (InvalidOperationException ex)
        {
            RecordBindFailure(ex, "certificate unavailable");
            return;
        }

        var listeners = new List<TcpListener>();
        try
        {
            if (loopbackOnly)
            {
                var v4 = new TcpListener(IPAddress.Loopback, cfg.Port);
                v4.Start();
                listeners.Add(v4);
                var port = ((IPEndPoint)v4.LocalEndpoint).Port;
                try
                {
                    var v6 = new TcpListener(IPAddress.IPv6Loopback, port);
                    v6.Server.DualMode = false;
                    v6.Start();
                    listeners.Add(v6);
                }
                catch (SocketException ex)
                {
                    logger.LogDebug(ex, "IMAP server could not bind ::1 on port {Port}; continuing on 127.0.0.1 only", port);
                }
            }
            else
            {
                var l = new TcpListener(bind!, cfg.Port);
                l.Start();
                listeners.Add(l);
            }
        }
        catch (SocketException ex)
        {
            foreach (var l in listeners) l.Stop();
            RecordBindFailure(ex, $"cannot bind port {cfg.Port}");
            return;
        }

        if (loopbackOnly && !certs.HasConfiguredCertificate)
            logger.LogWarning("IMAP server is running in local-test mode with a self-signed certificate (loopback only)");

        _bindFailures = 0;
        _refusalLogged = false;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _listenerCts = cts;
        _listeners = listeners.Select(l => (l, Task.Run(() => AcceptLoopAsync(l, cts.Token)))).ToList();
        var boundPort = ((IPEndPoint)listeners[0].LocalEndpoint).Port;
        Volatile.Write(ref _boundPort, boundPort);
        logger.LogInformation("IMAP server listening on {Address}:{Port} (implicit TLS)",
            loopbackOnly ? "localhost" : cfg.BindAddress, boundPort);
    }

    private void LogRefusalOnce(string message)
    {
        if (_refusalLogged) return;
        _refusalLogged = true;
        logger.LogError("{Message}", message);
    }

    private void RecordBindFailure(Exception ex, string what)
    {
        _bindFailures++;
        if (_bindFailures == 1)
            logger.LogWarning(ex, "IMAP server: {What} — will keep retrying with backoff", what);
        else
            logger.LogDebug(ex, "IMAP server: {What} (retry #{Count})", what, _bindFailures);

        var delay = TimeSpan.FromTicks(Math.Min(MaxRetryDelay.Ticks,
            LeaderPollInterval.Ticks * (1L << Math.Min(_bindFailures, 10))));
        _retryNotBefore = time.GetUtcNow() + delay;
    }

    private async Task StopListeningAsync()
    {
        var cts = _listenerCts;
        if (cts is null) return;
        _listenerCts = null;
        Volatile.Write(ref _boundPort, 0);
        var listeners = _listeners;
        _listeners = [];

        await cts.CancelAsync().ConfigureAwait(false);
        foreach (var (listener, _) in listeners)
            listener.Stop();

        Task[] pending;
        lock (_countGate)
            pending = [.. _clientTasks, .. listeners.Select(l => l.Loop)];
        try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("IMAP server: sessions did not end within 10 s of stopping");
        }
        cts.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "IMAP server accept failed");
                try { await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            // Start and register under one lock: the task's own removal (in finally) waits for the add.
            lock (_countGate)
            {
                Task task = null!;
                task = Task.Run(async () =>
                {
                    try { await HandleClientAsync(client, ct).ConfigureAwait(false); }
                    finally { lock (_countGate) _clientTasks.Remove(task); }
                }, CancellationToken.None);
                _clientTasks.Add(task);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        IPAddress? address = null;
        var tracked = false;       // counted against its address
        var handshaking = false;   // counted in the pending-handshake total
        var hasSlot = false;       // holds a session slot
        SslStream? ssl = null;
        try
        {
            address = (client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (!TryTrack(address))
                return;   // per-address or pending-handshake cap: close without TLS
            tracked = true;
            handshaking = true;

            client.NoDelay = true;
            ssl = new SslStream(client.GetStream(), false);
            using (var handshakeTimer = new CancellationTokenSource(HandshakeTimeout, time))
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct, handshakeTimer.Token))
            {
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certs.GetCurrent(),
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateRequired = false,
                    CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                }, handshake.Token).ConfigureAwait(false);
            }

            hasSlot = TryTakeSessionSlot(ref handshaking);
            if (!hasSlot)
            {
                using var writeTimer = new CancellationTokenSource(ByeWriteTimeout, time);
                using var write = CancellationTokenSource.CreateLinkedTokenSource(ct, writeTimer.Token);
                await ssl.WriteAsync(TooManyConnections, write.Token).ConfigureAwait(false);
                await ssl.FlushAsync(write.Token).ConfigureAwait(false);
                return;
            }

            var session = new ImapSession(ssl, address, config.ImapServer, passwords, throttle, mailboxes, time, logger);
            await session.RunAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException
                                       or ObjectDisposedException or SocketException)
        {
            logger.LogDebug(ex, "IMAP connection from {Remote} dropped", address);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "IMAP connection from {Remote} failed unexpectedly", address);
        }
        finally
        {
            Release(address, tracked, handshaking, hasSlot);
            if (ssl is not null) await ssl.DisposeAsync().ConfigureAwait(false);
            client.Dispose();
        }
    }

    /// <summary>
    /// Counts a new connection against its address (any state) and the pending-handshake total.
    /// False when either cap is reached; nothing is counted then.
    /// </summary>
    private bool TryTrack(IPAddress address)
    {
        lock (_countGate)
        {
            _perAddress.TryGetValue(address, out var forAddress);
            if (forAddress >= SessionLimits.MaxSessionsPerAddress || _pendingHandshakes >= MaxPendingHandshakes)
                return false;
            _perAddress[address] = forAddress + 1;
            _pendingHandshakes++;
            return true;
        }
    }

    /// <summary>Ends the handshake stage and takes a total session slot if one is free.</summary>
    private bool TryTakeSessionSlot(ref bool handshaking)
    {
        lock (_countGate)
        {
            _pendingHandshakes--;
            handshaking = false;
            if (_activeSessions >= config.ImapServer.MaxSessions)
                return false;
            Interlocked.Increment(ref _activeSessions);
            return true;
        }
    }

    private void Release(IPAddress? address, bool tracked, bool handshaking, bool hasSlot)
    {
        if (!tracked) return;
        lock (_countGate)
        {
            if (address is not null && _perAddress.TryGetValue(address, out var n))
            {
                if (n <= 1) _perAddress.Remove(address); else _perAddress[address] = n - 1;
            }
            if (handshaking) _pendingHandshakes--;
            if (hasSlot) Interlocked.Decrement(ref _activeSessions);
        }
    }
}
