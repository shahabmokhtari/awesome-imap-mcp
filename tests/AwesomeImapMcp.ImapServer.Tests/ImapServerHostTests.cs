using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.Core.Coordination;
using AwesomeImapMcp.Core.Database;
using AwesomeImapMcp.ImapClient.Repositories;
using AwesomeImapMcp.ImapServer.Auth;
using AwesomeImapMcp.ImapServer.Hosting;
using AwesomeImapMcp.ImapServer.Mailboxes;
using AwesomeImapMcp.ImapServer.Session;
using MailKit;
using MailImapClient = MailKit.Net.Imap.ImapClient;
using MailKit.Security;

namespace AwesomeImapMcp.ImapServer.Tests;

public class ImapServerHostTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"test_{Guid.NewGuid()}.db");
    private readonly string _accountsPath = Path.Combine(Path.GetTempPath(), $"test_accounts_{Guid.NewGuid()}.json");
    private readonly string _dataDir = Directory.CreateTempSubdirectory("imap_host_").FullName;
    private string Secret = "";
    private bool _started;

    private AppConfig Config { get; } = new();
    private FakeCoordinator Coordinator { get; } = new();
    private CapturingLogger<ImapServerHost> Logger { get; } = new();
    private ImapServerHost Host { get; }

    private sealed class FakeCoordinator : IInstanceCoordinator
    {
        public volatile bool IsLeader = true;
        bool IInstanceCoordinator.IsLeader => IsLeader;
        public string InstanceId => "test";
        public IReadOnlyList<InstanceHeartbeat> GetLiveInstances() => [];
        public Task<bool> RequestShutdownAsync(string instanceId) => Task.FromResult(false);
    }

    public ImapServerHostTests()
    {
        var db = new AppDatabase(_dbPath);
        MigrationRunner.Migrate(db);
        var store = new AccountsStore(_accountsPath);
        var accounts = new AccountRepository(store);
        var folders = new FolderRepository(db);
        var passwords = new AppPasswordStore(Path.Combine(_dataDir, AppPasswordStore.FileName), TimeProvider.System);

        void Add(string id, string name) => accounts.Insert(id, name, "imap.example.test", 993, null, 587, false,
            "alice@example.test", "password", "enc", "generic", null);
        Add("a1", "Work");
        folders.Insert("a1", "INBOX", "INBOX", "inbox", "/");
        folders.Insert("a1", "Sent", "Sent", "sent", "/");
        Add("a2", "Personal");
        folders.Insert("a2", "INBOX", "INBOX", "inbox", ".");
        folders.Insert("a2", "Entwürfe", "Entwürfe", "drafts", ".");
        Secret = passwords.Create("Laptop").Secret;

        Config.ImapServer.Enabled = true;
        Config.ImapServer.Port = 0;
        Host = new ImapServerHost(Config, Coordinator, new CertificateProvider(Config.ImapServer, new CapturingLogger<CertificateProvider>()),
            passwords, new LoginThrottle(TimeProvider.System), new MailboxNamespace(accounts, folders),
            TimeProvider.System, Logger)
        { LeaderPollInterval = TimeSpan.FromMilliseconds(50) };
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_started) await Host.StopAsync(CancellationToken.None);
        Host.Dispose();
        foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm", _accountsPath })
            try { File.Delete(p); } catch { /* best effort */ }
        try { Directory.Delete(_dataDir, true); } catch { /* best effort */ }
    }

    private async Task StartAsync()
    {
        _started = true;
        await Host.StartAsync(CancellationToken.None);
        if (Config.ImapServer.Enabled && Coordinator.IsLeader && Config.ImapServer.BindAddress == "localhost")
            await WaitUntil(() => Host.BoundPort is not null);
        else
            await Task.Delay(300);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met");
            await Task.Delay(20);
        }
    }

    private async Task<MailImapClient> ConnectAsync()
    {
        var c = new MailImapClient { ServerCertificateValidationCallback = (_, _, _, _) => true, Timeout = 5000 };
        try
        {
            await c.ConnectAsync("127.0.0.1", Host.BoundPort!.Value, SecureSocketOptions.SslOnConnect);
        }
        catch
        {
            c.Dispose();
            throw;
        }
        return c;
    }

    private static async Task<int> ReadWithTimeoutAsync(Stream s, byte[] buf)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { return await s.ReadAsync(buf, cts.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { return 0; }
    }

    [Fact] public async Task Disabled_NeverListens()
    { Config.ImapServer.Enabled = false; await StartAsync(); Assert.Null(Host.BoundPort); }

    [Fact] public async Task MailKit_LogsInAndListsFolders()
    {
        await StartAsync();
        using var c = await ConnectAsync();
        await c.AuthenticateAsync("mail", Secret);
        var names = (await c.GetFoldersAsync(c.PersonalNamespaces[0], StatusItems.None, false)).Select(f => f.FullName);
        Assert.Contains("Work", names);
        var work = await c.GetFolderAsync("Work");
        Assert.Contains("Work/Sent", (await work.GetSubfoldersAsync()).Select(f => f.FullName));
        Assert.Equal("Entwürfe", (await (await c.GetFolderAsync("Personal")).GetSubfoldersAsync()).Single(f => f.Attributes.HasFlag(FolderAttributes.Drafts)).Name);
    }

    [Fact] public async Task MailKit_WrongPassword_Throws()
    {
        await StartAsync(); using var c = await ConnectAsync();
        await Assert.ThrowsAsync<AuthenticationException>(() => c.AuthenticateAsync("mail", "aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa"));
    }

    [Fact] public async Task PlaintextClient_GetsNoImapGreeting()
    {
        await StartAsync();
        using var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, Host.BoundPort!.Value);
        await tcp.GetStream().WriteAsync("a1 CAPABILITY\r\n"u8.ToArray());
        var buf = new byte[64];
        var n = await ReadWithTimeoutAsync(tcp.GetStream(), buf);
        Assert.DoesNotContain("OK", Encoding.ASCII.GetString(buf, 0, n));
    }

    [Fact] public void ServerTls_EnablesOnlyTls12And13()
    {
        // Asserted on the server's own settings: whether a client can still offer TLS 1.1 depends on
        // its OS, so a refused client handshake alone would not prove the server refused it.
        var options = Host.ServerAuthenticationOptions();
#pragma warning disable SYSLIB0039 // naming the obsolete protocols to assert they are off
        Assert.Equal(System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
            options.EnabledSslProtocols);
        Assert.False(options.EnabledSslProtocols.HasFlag(System.Security.Authentication.SslProtocols.Tls11));
        Assert.False(options.EnabledSslProtocols.HasFlag(System.Security.Authentication.SslProtocols.Tls));
#pragma warning restore SYSLIB0039
        Assert.False(options.ClientCertificateRequired);
        Assert.NotNull(options.ServerCertificate);
    }

    [Fact] public async Task NotLeader_DoesNotListen_ThenListensAfterPromotion_ThenStopsAfterDemotion()
    {
        Coordinator.IsLeader = false; await StartAsync();
        Assert.Null(Host.BoundPort);
        Coordinator.IsLeader = true; await WaitUntil(() => Host.BoundPort is not null);
        using var c = await ConnectAsync(); await c.AuthenticateAsync("mail", Secret);
        Coordinator.IsLeader = false; await WaitUntil(() => Host.BoundPort is null);
        await WaitUntil(() => Host.ActiveSessions == 0);
    }

    [Fact] public async Task NonLoopbackWithoutCertificate_RefusesToListen()
    {
        Config.ImapServer.BindAddress = "0.0.0.0"; await StartAsync();
        Assert.Null(Host.BoundPort);
        Assert.Contains(Logger.Errors, e => e.Contains("cert_path"));
    }

    [Fact] public async Task SessionCap_RejectsExtraConnection_AndFreesSlotOnDisconnect()
    {
        Config.ImapServer.MaxSessions = 1; await StartAsync();
        var first = await ConnectAsync();
        await WaitUntil(() => Host.ActiveSessions == 1);
        Assert.Equal("* BYE Too many connections", await ReadFirstLineOverTlsAsync());   // instead of a greeting
        first.Dispose(); await WaitUntil(() => Host.ActiveSessions == 0);
        using var again = await ConnectAsync();
    }

    [Fact] public async Task AbruptClientDisconnect_ReleasesSlot_AndAcceptLoopSurvives()
    {
        await StartAsync();
        var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, Host.BoundPort!.Value);
        var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true); await ssl.AuthenticateAsClientAsync("localhost");
        await ssl.WriteAsync("a1 LOGIN {50+}\r\npart"u8.ToArray()); tcp.Client.Close(0);   // RST
        await WaitUntil(() => Host.ActiveSessions == 0);
        using var c = await ConnectAsync(); await c.AuthenticateAsync("mail", Secret);
    }

    [Fact] public async Task FailedHandshake_DoesNotConsumeASlot()
    {
        Config.ImapServer.MaxSessions = 1; await StartAsync();
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, Host.BoundPort!.Value);
            await tcp.GetStream().WriteAsync("garbage\r\n"u8.ToArray());
            await ReadWithTimeoutAsync(tcp.GetStream(), new byte[16]);
        }
        await WaitUntil(() => Host.ActiveSessions == 0);
        using var c = await ConnectAsync(); await c.AuthenticateAsync("mail", Secret);
    }

    [Fact] public async Task Loopback_AlsoListensOnIPv6_WhenAvailable()
    {
        if (!CanBindIPv6Loopback()) return;   // no usable ::1 on this machine, so the host rightly skips it
        await StartAsync();
        using var c = new MailImapClient { ServerCertificateValidationCallback = (_, _, _, _) => true, Timeout = 5000 };
        await c.ConnectAsync("::1", Host.BoundPort!.Value, SecureSocketOptions.SslOnConnect);
        await c.AuthenticateAsync("mail", Secret);
    }

    private static bool CanBindIPv6Loopback()
    {
        if (!Socket.OSSupportsIPv6) return false;
        try
        {
            using var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
            s.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
            return true;
        }
        catch (SocketException) { return false; }
    }

    /// <summary>Completes a TLS handshake on a raw socket and returns the first line the server sends.</summary>
    private async Task<string?> ReadFirstLineOverTlsAsync()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, Host.BoundPort!.Value);
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, cts.Token);
        using var reader = new StreamReader(ssl, Encoding.ASCII);
        return await reader.ReadLineAsync(cts.Token);
    }

    private async Task<bool> TlsHandshakeSucceedsAsync()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, Host.BoundPort!.Value);
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, cts.Token); return true; }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException
                                       or SocketException or OperationCanceledException) { return false; }
    }

    [Fact] public async Task ChurnedConnections_AreNotLeftTracked()
    {
        await StartAsync();
        for (var i = 0; i < 200; i++)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, Host.BoundPort!.Value);
            tcp.Client.Close(0);   // RST before any TLS
        }
        await WaitUntil(() => Host.TrackedConnections == 0);
        Assert.Equal(0, Host.ActiveSessions);
    }

    // The per-address cap itself is covered by ConnectionAdmissionTests with non-loopback addresses.
    [Fact] public async Task Loopback_IsExemptFromThePerAddressCap()
    {
        Config.ImapServer.MaxSessions = 100; await StartAsync();
        var clients = new List<MailImapClient>();
        try
        {
            var count = SessionLimits.MaxSessionsPerAddress + 4;
            for (var i = 0; i < count; i++)
            {
                var c = await ConnectAsync();
                clients.Add(c);
                await c.AuthenticateAsync("mail", Secret);
            }
            await WaitUntil(() => Host.ActiveSessions == count);
            Assert.True(await TlsHandshakeSucceedsAsync());
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }
    }

    [Fact] public void AccessDenied_LogsAnErrorWithTheFix_OncePerRunOfFailures()
    {
        var denied = new SocketException((int)SocketError.AccessDenied);
        Host.RecordBindFailure(denied, "cannot bind port 993");
        Host.RecordBindFailure(denied, "cannot bind port 993");
        var error = Assert.Single(Logger.Errors);
        Assert.Contains("Ports below 1024 need elevated privileges", error);
        Assert.Contains("imap_server.port", error);
        Assert.Contains("1993", error);
    }

    [Fact] public void OtherBindFailures_AreNotReportedAsErrors()
    {
        Host.RecordBindFailure(new SocketException((int)SocketError.AddressAlreadyInUse), "cannot bind port 993");
        Assert.Empty(Logger.Errors);
        Assert.Contains(Logger.Messages, m => m.Contains("will keep retrying"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyOneCertificatePath_LogsAWarning(bool certOnly)
    {
        if (certOnly) Config.ImapServer.CertPath = Path.Combine(_dataDir, "server.crt");
        else Config.ImapServer.KeyPath = Path.Combine(_dataDir, "server.key");
        await StartAsync();
        Assert.Contains(Logger.Messages, m => m.Contains("only one of imap_server.cert_path and key_path is set"));
    }

    [Fact] public async Task BothOrNeitherCertificatePath_LogsNoPathWarning()
    {
        await StartAsync();
        Assert.DoesNotContain(Logger.Messages, m => m.Contains("only one of imap_server.cert_path"));
    }

    [Fact] public async Task IdlePreHandshakeSocket_DoesNotConsumeSessionSlot()
    {
        Config.ImapServer.MaxSessions = 1; await StartAsync();
        using var idle = new TcpClient(); await idle.ConnectAsync(IPAddress.Loopback, Host.BoundPort!.Value);
        await WaitUntil(() => Host.TrackedConnections == 1);
        Assert.Equal(0, Host.ActiveSessions);
        using var c = await ConnectAsync(); await c.AuthenticateAsync("mail", Secret);
        Assert.Equal(1, Host.ActiveSessions);
    }

    [Fact] public async Task PendingHandshakeCap_ClosesExtraConnectionWithoutTls()
    {
        Host.MaxPendingHandshakes = 2; await StartAsync();
        var idle = new List<TcpClient>();
        for (var i = 0; i < 2; i++)
        {
            var t = new TcpClient(); await t.ConnectAsync(IPAddress.Loopback, Host.BoundPort!.Value); idle.Add(t);
        }
        await WaitUntil(() => Host.TrackedConnections == 2);

        Assert.False(await TlsHandshakeSucceedsAsync());

        foreach (var t in idle) t.Dispose();
        await WaitUntil(() => Host.TrackedConnections == 0);
        Assert.True(await TlsHandshakeSucceedsAsync());
    }
}
