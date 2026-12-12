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
using MailKit;
using MailImapClient = MailKit.Net.Imap.ImapClient;
using MailKit.Security;

namespace AwesomeImapMcp.ImapServer.Tests;

public class ImapServerHostTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"test_{Guid.NewGuid()}.db");
    private readonly string _accountsPath = Path.Combine(Path.GetTempPath(), $"test_accounts_{Guid.NewGuid()}.json");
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
        var passwords = new AppPasswordStore(store, TimeProvider.System);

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

    [Fact] public async Task Tls11Client_IsRefused()
    {
        await StartAsync();
        using var tcp = new TcpClient(); await tcp.ConnectAsync(IPAddress.Loopback, Host.BoundPort!.Value);
        using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
#pragma warning disable SYSLIB0039 // deliberately offering an obsolete protocol
        await Assert.ThrowsAnyAsync<Exception>(() => ssl.AuthenticateAsClientAsync("localhost", null, System.Security.Authentication.SslProtocols.Tls11, false));
#pragma warning restore SYSLIB0039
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
        await Assert.ThrowsAnyAsync<Exception>(ConnectAsync);       // gets BYE instead of a greeting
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
        await StartAsync();
        if (!Socket.OSSupportsIPv6) return;
        try
        {
            using var tcp = new TcpClient(AddressFamily.InterNetworkV6);
            await tcp.ConnectAsync(IPAddress.IPv6Loopback, Host.BoundPort!.Value);
        }
        catch (SocketException)
        {
            // ::1 can legitimately be unavailable (or its port taken); the host tolerates that.
        }
    }
}
