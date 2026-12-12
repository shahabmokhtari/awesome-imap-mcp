using System.Net;
using System.Text;
using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.Core.Database;
using AwesomeImapMcp.ImapClient.Repositories;
using AwesomeImapMcp.ImapServer.Auth;
using AwesomeImapMcp.ImapServer.Mailboxes;
using AwesomeImapMcp.ImapServer.Session;

namespace AwesomeImapMcp.ImapServer.Tests;

public class ImapSessionTests : IAsyncLifetime
{
    private static readonly IPAddress Remote = IPAddress.Parse("192.0.2.10");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"test_{Guid.NewGuid()}.db");
    private readonly string _accountsPath = Path.Combine(Path.GetTempPath(), $"test_accounts_{Guid.NewGuid()}.json");
    private readonly string _passwordDir = Directory.CreateTempSubdirectory("pw_session_").FullName;
    private readonly DuplexStream _serverEnd, _clientEnd;
    private readonly CancellationTokenSource _stop = new();
    private string Secret = "";

    private FakeTime Time { get; } = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
    private ImapServerConfig Config { get; } = new();
    private AppPasswordStore Passwords { get; }
    private LoginThrottle Throttle { get; }
    private AccountRepository Accounts { get; }
    private AccountsStore AccountsFile { get; }
    private MailboxNamespace Mailboxes { get; }
    private CapturingLogger Logger { get; } = new();
    private ImapTestClient C { get; }
    private Task SessionTask { get; set; } = Task.CompletedTask;
    private readonly ImapSession _session;
    private string _greeting = "";

    public ImapSessionTests()
    {
        var db = new AppDatabase(_dbPath);
        MigrationRunner.Migrate(db);
        var store = AccountsFile = new AccountsStore(_accountsPath);
        var accounts = Accounts = new AccountRepository(store);
        var folders = new FolderRepository(db);
        Passwords = new AppPasswordStore(Path.Combine(_passwordDir, AppPasswordStore.FileName), Time);
        Throttle = new LoginThrottle(Time);

        void Add(string id, string name) => accounts.Insert(id, name, "imap.example.test", 993, null, 587, false,
            "alice@example.test", "password", "enc", "generic", null);
        Add("a1", "Work");
        folders.Insert("a1", "INBOX", "INBOX", "inbox", "/");
        folders.Insert("a1", "Sent", "Sent", "sent", "/");
        Add("a2", "Personal");
        folders.Insert("a2", "INBOX", "INBOX", "inbox", ".");
        folders.Insert("a2", "Entwürfe", "Entwürfe", "drafts", ".");

        Secret = Passwords.Create("Laptop").Secret;
        (_serverEnd, _clientEnd) = DuplexStream.CreatePair();
        C = new ImapTestClient(_clientEnd, Time);
        Mailboxes = new MailboxNamespace(accounts, folders);
        _session = new ImapSession(_serverEnd, Remote, Config, Passwords, Throttle, Mailboxes, Time, Logger);
    }

    public async Task InitializeAsync()
    {
        SessionTask = Task.Run(async () =>
        {
            try { await _session.RunAsync(_stop.Token); }
            finally { _serverEnd.CompleteWriting(); }   // what the listener does when the session ends
        });
        _greeting = (await C.ReadLineAsync())!;
    }

    public async Task DisposeAsync()
    {
        _stop.Cancel();
        await SessionTask.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm", _accountsPath })
            try { File.Delete(p); } catch { /* best effort */ }
        try { Directory.Delete(_passwordDir, true); } catch { /* best effort */ }
    }

    private ScopedAccount Scope(string id) => new(id, Accounts.GetById(id)!.CreatedAt);

    private void AddAccount(string id, string name) => Accounts.Insert(id, name, "imap.example.test", 993, null, 587, false,
        "alice@example.test", "password", "enc", "generic", null);

    private async Task<string> LoginStatus(string tag, string user, string secret) =>
        (await C.Cmd($"{tag} LOGIN {ImapStringQuote(user)} {secret}", advance: LoginThrottle.FailureDelay))[^1];

    private static string ImapStringQuote(string s) => "\"" + s + "\"";

    /// <summary>A second session sharing this fixture's stores, from another client address.</summary>
    private async Task<ImapTestClient> StartSessionFrom(IPAddress remote)
    {
        var (server, client) = DuplexStream.CreatePair();
        var session = new ImapSession(server, remote, Config, Passwords, Throttle, Mailboxes, Time, Logger);
        _ = Task.Run(async () =>
        {
            try { await session.RunAsync(_stop.Token); }
            finally { server.CompleteWriting(); }
        });
        var c = new ImapTestClient(client, Time);
        Assert.StartsWith("* OK", await c.ReadLineAsync());
        return c;
    }

    [Fact] public void Greeting_AdvertisesExactCapabilities() =>
        Assert.Equal($"* OK [CAPABILITY {ImapSession.Capabilities}] IMAP ready", _greeting);

    [Fact] public void Capabilities_DoNotAdvertiseUnimplementedExtensions()
    {
        foreach (var x in new[] { "STARTTLS", "IDLE", "UIDPLUS", "MOVE", "CONDSTORE", "LOGINDISABLED" })
            Assert.DoesNotContain(x, ImapSession.Capabilities.Split(' '));
    }

    [Fact] public async Task Capability_Noop_AndId_WorkBeforeLogin()
    {
        Assert.Equal([$"* CAPABILITY {ImapSession.Capabilities}", "a1 OK CAPABILITY completed"], await C.Cmd("a1 CAPABILITY"));
        Assert.Equal(["a2 OK NOOP completed"], await C.Cmd("a2 NOOP"));
        Assert.Equal(["* ID (\"name\" \"awesome-imap-mcp\")", "a3 OK ID completed"], await C.Cmd("a3 ID NIL"));
    }

    [Fact] public async Task Login_Unified_ThenList()
    {
        await C.Login("mail", Secret);
        var lines = await C.Cmd("a2 LIST \"\" \"%\"");
        Assert.Contains("* LIST (\\HasNoChildren) \"/\" \"INBOX\"", lines);
        Assert.Contains("* LIST (\\Noselect \\HasChildren) \"/\" \"Work\"", lines);
        Assert.Equal("a2 OK LIST completed", lines[^1]);
    }

    [Fact] public async Task Login_Success_ReplyCarriesCapabilities()
    {
        Assert.Equal([$"a1 OK [CAPABILITY {ImapSession.Capabilities}] LOGIN completed"], await C.Cmd($"a1 LOGIN mail {Secret}"));
    }

    [Fact] public async Task Login_UsernameIsCaseInsensitive()
    {
        Assert.StartsWith("a1 OK", (await C.Cmd($"a1 LOGIN MAIL+WORK {Secret}"))[^1]);
    }

    [Fact] public async Task Login_WithAccountSuffix_ScopesToThatAccount()
    {
        await C.Login("mail+work", Secret);
        var lines = await C.Cmd("a2 LIST \"\" \"*\"");
        Assert.Contains("* LIST (\\HasNoChildren \\Sent) \"/\" \"Sent\"", lines);
        Assert.DoesNotContain(lines, l => l.Contains("Personal"));
    }

    [Fact] public async Task List_EncodesNonAsciiNames()
    {
        await C.Login("mail+personal", Secret);
        Assert.Contains("* LIST (\\HasNoChildren \\Drafts) \"/\" \"Entw&APw-rfe\"", await C.Cmd("a2 LIST \"\" \"*\""));
    }

    [Fact] public async Task List_DecodesModifiedUtf7Pattern()
    {
        await C.Login("mail+personal", Secret);
        Assert.Contains("* LIST (\\HasNoChildren \\Drafts) \"/\" \"Entw&APw-rfe\"", await C.Cmd("a2 LIST \"\" \"Entw&APw-*\""));
    }

    [Fact] public async Task Lsub_ReturnsTheSameEntriesAsList()
    {
        await C.Login("mail+work", Secret);
        var lines = await C.Cmd("a2 LSUB \"\" \"*\"");
        Assert.Contains("* LSUB (\\HasNoChildren \\Sent) \"/\" \"Sent\"", lines);
        Assert.Equal("a2 OK LSUB completed", lines[^1]);
    }

    [Fact] public async Task List_EmptyPattern_ReturnsDelimiter()
    {
        await C.Login("mail", Secret);
        Assert.Contains("* LIST (\\Noselect) \"/\" \"\"", await C.Cmd("a2 LIST \"\" \"\""));
    }

    [Theory]
    [InlineData("mail", "aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa")]   // wrong password
    [InlineData("root", null)]                                         // wrong user, right password
    [InlineData("mail+nosuch", null)]                                  // unknown account
    [InlineData("mail+", null)]                                        // empty suffix
    public async Task Login_Failures_AreIndistinguishable(string user, string? pass)
    {
        var lines = await C.Cmd($"a1 LOGIN {user} {pass ?? Secret}", advance: LoginThrottle.FailureDelay);
        Assert.Equal(["a1 NO [AUTHENTICATIONFAILED] Authentication failed"], lines);
    }

    [Fact] public async Task FailedLogin_IsHeldForTheFailureDelay()
    {
        var pending = C.Cmd("a1 LOGIN mail wrong-wrong");
        await Task.Delay(50);
        Assert.False(pending.IsCompleted);
        Time.Advance(LoginThrottle.FailureDelay);
        await pending;
    }

    [Fact] public async Task FailedLogin_IsRecordedAgainstTheAddress()
    {
        await C.Cmd("a1 LOGIN mail wrong-wrong", advance: LoginThrottle.FailureDelay);
        for (var i = 0; i < 3; i++) Throttle.RecordFailure(Remote);
        Assert.False(Throttle.IsLockedOut(Remote));   // 1 + 3 = 4 failures
        Throttle.RecordFailure(Remote);
        Assert.True(Throttle.IsLockedOut(Remote));    // the session's failure counted as the 5th
    }

    [Fact] public async Task UnifiedLoginDisabled_RejectsBareUsername()
    {
        Config.UnifiedLogin = false;
        Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", (await C.Cmd("a1 LOGIN mail " + Secret, advance: LoginThrottle.FailureDelay))[^1]);
    }

    [Fact] public async Task ScopedPassword_CannotOpenAnotherAccount()
    {
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        Assert.StartsWith("a1 NO", (await C.Cmd("a1 LOGIN mail+personal " + scoped, advance: LoginThrottle.FailureDelay))[^1]);
    }

    [Fact] public async Task ScopedPassword_WithMatchingSuffix_Works()
    {
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        await C.Login("mail+work", scoped);
    }

    [Fact] public async Task ScopedPassword_WithBareUsername_GetsItsAccountOnly()
    {
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        await C.Login("mail", scoped);
        var lines = await C.Cmd("a2 LIST \"\" \"*\"");
        Assert.DoesNotContain(lines, l => l.Contains("Personal"));
        Assert.Contains("* LIST (\\HasNoChildren \\Sent) \"/\" \"Sent\"", lines);
    }

    [Fact] public async Task ScopedPassword_BareUsername_WorksWhenUnifiedLoginIsOff()
    {
        Config.UnifiedLogin = false;
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        await C.Login("mail", scoped);
        var lines = await C.Cmd("a2 LIST \"\" \"*\"");
        Assert.DoesNotContain(lines, l => l.Contains("Personal"));
        Assert.Contains("* LIST (\\HasNoChildren \\Sent) \"/\" \"Sent\"", lines);
    }

    [Theory]
    [InlineData("*x")]
    [InlineData("a%b")]
    [InlineData("é1")]
    public async Task InvalidTag_IsAnsweredWithUntaggedBad_AndSessionContinues(string tag)
    {
        await C.SendAsync($"{tag} NOOP");
        Assert.Equal("* BAD Invalid tag", await C.ReadLineAsync());
        Assert.Equal("a2 OK NOOP completed", (await C.Cmd("a2 NOOP"))[^1]);
    }

    [Fact] public async Task InvalidTag_Login_DoesNotAuthenticate()
    {
        await C.SendAsync($"*x LOGIN mail {Secret}");
        Assert.Equal("* BAD Invalid tag", await C.ReadLineAsync());
        Assert.Equal("a2 BAD Not authenticated", (await C.Cmd("a2 LIST \"\" \"*\""))[^1]);
    }

    [Fact] public async Task InvalidTag_CountsAsAPreAuthCommand()
    {
        for (var i = 0; i < SessionLimits.PreAuthCommands; i++)
        {
            await C.SendAsync("*x NOOP");
            Assert.Equal("* BAD Invalid tag", await C.ReadLineAsync());
        }
        await C.SendAsync("a1 NOOP");
        Assert.StartsWith("* BYE", await C.ReadLineAsync());
    }

    [Fact] public async Task ScopedPassword_ForAMissingAccount_Fails()
    {
        var scoped = Passwords.Create("Phone", new ScopedAccount("gone", "2026-01-01 00:00:00")).Secret;
        Assert.StartsWith("a1 NO", (await C.Cmd("a1 LOGIN mail " + scoped, advance: LoginThrottle.FailureDelay))[^1]);
    }

    [Fact] public async Task ScopedPassword_SurvivesAnAccountRename()
    {
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        Accounts.Update("a1", "Office", null, null, null, null, null, null, null);
        Assert.StartsWith("a1 OK", await LoginStatus("a1", "mail+office", scoped));
        var lines = await C.Cmd("a2 LIST \"\" \"*\"");
        Assert.Contains("* LIST (\\HasNoChildren \\Sent) \"/\" \"Sent\"", lines);
        Assert.DoesNotContain(lines, l => l.Contains("Personal"));
    }

    [Fact] public async Task ScopedPassword_FailsOnceItsAccountIsDisabled()
    {
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        Accounts.SetEnabled("a1", false);
        Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", await LoginStatus("a1", "mail", scoped));
        Assert.StartsWith("a2 NO [AUTHENTICATIONFAILED]", await LoginStatus("a2", "mail+work", scoped));
    }

    [Fact] public async Task ScopedPassword_DoesNotPassToANewAccountWithTheSameName()
    {
        // add_account_imap and config import derive the id from the name, so a re-added
        // "Work" gets the SAME id back; only its creation time differs.
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        Accounts.Delete("a1");
        AddAccount("a1", "Work");
        AccountsFile.Write(d => d.Accounts.Single(a => a.Id == "a1").CreatedAt = "2026-06-01 00:00:00");
        Assert.True(Mailboxes.IsExposed("a1"));
        Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", await LoginStatus("a1", "mail", scoped));
        Assert.StartsWith("a2 NO [AUTHENTICATIONFAILED]", await LoginStatus("a2", "mail+work", scoped));
    }

    [Fact] public async Task ScopedPassword_KeepsWorkingAfterDisableThenEnable()
    {
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        Accounts.SetEnabled("a1", false);
        Accounts.SetEnabled("a1", true);
        Accounts.Update("a1", "Office", null, null, null, null, null, null, null);
        Assert.StartsWith("a1 OK", await LoginStatus("a1", "mail+office", scoped));
    }

    [Fact] public async Task ScopedPassword_WithoutRecordedCreationTime_FailsClosed()
    {
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        var file = Path.Combine(_passwordDir, AppPasswordStore.FileName);
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        foreach (var e in json["imap_app_passwords"]!.AsArray()) e!.AsObject().Remove("account_created_at");
        File.WriteAllText(file, json.ToJsonString());
        Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", await LoginStatus("a1", "mail", scoped));
        Assert.StartsWith("a2 NO [AUTHENTICATIONFAILED]", await LoginStatus("a2", "mail+work", scoped));
    }

    [Fact] public async Task ScopedPassword_NeverOpensAnAccountWhoseNameDiffersOnlyByCase()
    {
        AddAccount("a3", "work");                   // listed as "work (2)" beside "Work"
        var scoped = Passwords.Create("Phone", Scope("a1")).Secret;
        Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", await LoginStatus("a1", "mail+work (2)", scoped));

        Accounts.SetEnabled("a1", false);           // now "work" alone names a3
        Assert.StartsWith("a2 NO [AUTHENTICATIONFAILED]", await LoginStatus("a2", "mail+work", scoped));
        Assert.StartsWith("a3 NO [AUTHENTICATIONFAILED]", await LoginStatus("a3", "mail", scoped));
    }

    [Fact] public async Task ScopedPassword_ForTheSecondOfTwoCaseVariants_OpensOnlyThatOne()
    {
        AddAccount("a3", "work");
        var scoped = Passwords.Create("Phone", Scope("a3")).Secret;
        Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", await LoginStatus("a1", "mail+work", scoped));
        Assert.StartsWith("a2 OK", await LoginStatus("a2", "mail", scoped));
        var lines = await C.Cmd("a3 LIST \"\" \"*\"");
        Assert.DoesNotContain(lines, l => l.Contains("Sent"));   // a3 has no folders; a1's Sent stays hidden
    }

    [Fact] public async Task AuthenticatePlain_WithInitialResponse()
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0mail\0{Secret}"));
        Assert.StartsWith("a1 OK", (await C.Cmd($"a1 AUTHENTICATE PLAIN {b64}"))[^1]);
    }

    [Fact] public async Task AuthenticatePlain_WithContinuation()
    {
        await C.SendAsync("a1 AUTHENTICATE PLAIN");
        Assert.Equal("+ ", await C.ReadLineAsync());
        await C.SendAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0mail\0{Secret}")));
        Assert.StartsWith("a1 OK", (await C.ReadUntilTaggedAsync("a1"))[^1]);
    }

    [Fact] public async Task AuthenticatePlain_WrongSecret_FailsLikeLogin()
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0mail\0nope-nope"));
        Assert.Equal(["a1 NO [AUTHENTICATIONFAILED] Authentication failed"],
            await C.Cmd($"a1 AUTHENTICATE PLAIN {b64}", advance: LoginThrottle.FailureDelay));
    }

    [Fact] public async Task AuthenticatePlain_Cancelled()
    {
        await C.SendAsync("a1 AUTHENTICATE PLAIN"); await C.ReadLineAsync(); await C.SendAsync("*");
        Assert.Equal("a1 BAD AUTHENTICATE cancelled", (await C.ReadUntilTaggedAsync("a1"))[^1]);
    }

    [Fact] public async Task AuthenticatePlain_InvalidBase64_FailsLikeBadPassword() =>
        Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", (await C.Cmd("a1 AUTHENTICATE PLAIN !!!!", advance: LoginThrottle.FailureDelay))[^1]);

    [Fact] public async Task AuthenticatePlain_WrongFieldCount_FailsLikeBadPassword()
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"mail\0{Secret}"));
        Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", (await C.Cmd($"a1 AUTHENTICATE PLAIN {b64}", advance: LoginThrottle.FailureDelay))[^1]);
    }

    [Fact] public async Task Authenticate_OtherMechanism_IsRefused() =>
        Assert.Equal("a1 NO [CANNOT] Unsupported mechanism", (await C.Cmd("a1 AUTHENTICATE CRAM-MD5"))[^1]);

    [Fact] public async Task FiveFailures_LockOutAndDisconnect()
    {
        for (var i = 0; i < 5; i++) Throttle.RecordFailure(Remote);
        var lines = await C.Cmd("a1 LOGIN mail " + Secret);
        Assert.Equal("a1 NO [UNAVAILABLE] Too many failed logins", lines[^1]);
        Assert.StartsWith("* BYE", await C.ReadLineAsync());
        Assert.True(await C.IsClosedAsync());
        Assert.Single(Logger.Messages, m => m.Contains("locked out"));
    }

    [Fact] public async Task LockedOutAddress_IsLoggedOncePerLockout_NotPerAttempt()
    {
        for (var i = 0; i < 5; i++) Throttle.RecordFailure(Remote);
        Assert.True(Throttle.IsLockedOut(Remote, out var first) && first);   // an earlier session already reported it
        Assert.Equal("a1 NO [UNAVAILABLE] Too many failed logins", (await C.Cmd("a1 LOGIN mail " + Secret))[^1]);
        Assert.DoesNotContain(Logger.Messages, m => m.Contains("locked out"));
    }

    [Fact] public async Task Loopback_FailedLoginsAreStillDelayed_ButNeverLockOut()
    {
        var c = await StartSessionFrom(IPAddress.Loopback);
        var pending = c.Cmd("a1 LOGIN mail wrong-wrong");
        await Task.Delay(50);
        Assert.False(pending.IsCompleted);
        Time.Advance(LoginThrottle.FailureDelay);
        Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", (await pending)[^1]);

        for (var i = 0; i < 6; i++)
            Assert.StartsWith($"b{i} NO [AUTHENTICATIONFAILED]",
                (await c.Cmd($"b{i} LOGIN mail wrong-wrong", advance: LoginThrottle.FailureDelay))[^1]);
        Assert.False(Throttle.IsLockedOut(IPAddress.Loopback));
        Assert.StartsWith("z1 OK", (await c.Cmd($"z1 LOGIN mail {Secret}"))[^1]);
    }

    [Fact] public async Task RecordUseFailure_DoesNotFailTheLogin()
    {
        if (OperatingSystem.IsWindows()) return;   // relies on POSIX directory permissions
        var id = Passwords.List().Single().Id;
        var mode = File.GetUnixFileMode(_passwordDir);
        File.SetUnixFileMode(_passwordDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);   // reads work, writes fail
        try
        {
            Assert.Equal([$"a1 OK [CAPABILITY {ImapSession.Capabilities}] LOGIN completed"], await C.Cmd($"a1 LOGIN mail {Secret}"));
            Assert.Equal("a2 OK NOOP completed", (await C.Cmd("a2 NOOP"))[^1]);
        }
        finally
        {
            File.SetUnixFileMode(_passwordDir, mode);
        }
        Assert.Null(Passwords.List().Single().LastUsedAt);
        Assert.Contains(Logger.Messages, m => m.Contains(id) && m.Contains("last use"));
        Assert.DoesNotContain(Logger.Messages, m => m.Contains(Secret));
        Assert.Empty(Logger.Errors);
    }

    [Fact] public async Task LockedOut_WithCorrectSecret_StillRefused()
    {
        for (var i = 0; i < 5; i++) Throttle.RecordFailure(Remote);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0mail\0{Secret}"));
        Assert.Equal("a1 NO [UNAVAILABLE] Too many failed logins", (await C.Cmd($"a1 AUTHENTICATE PLAIN {b64}"))[^1]);
    }

    [Theory]
    [InlineData("LIST \"\" \"*\"")]
    [InlineData("LSUB \"\" \"*\"")]
    [InlineData("NAMESPACE")]
    [InlineData("ENABLE UTF8=ACCEPT")]
    [InlineData("SUBSCRIBE INBOX")]
    [InlineData("UNSUBSCRIBE INBOX")]
    public async Task AuthenticatedCommands_BeforeLogin_AreRejected(string command) =>
        Assert.Equal("a1 BAD Not authenticated", (await C.Cmd($"a1 {command}"))[^1]);

    [Fact] public async Task LoginAfterLogin_IsRejected()
    {
        await C.Login("mail", Secret);
        Assert.Equal("a2 BAD Already authenticated", (await C.Cmd($"a2 LOGIN mail {Secret}"))[^1]);
        Assert.Equal("a3 BAD Already authenticated", (await C.Cmd("a3 AUTHENTICATE PLAIN"))[^1]);
    }

    [Fact] public async Task UnknownCommand_IsBad_AndSessionContinues()
    {
        await C.Login("mail", Secret);
        Assert.Equal("a2 BAD Unknown or unsupported command", (await C.Cmd("a2 SELECT INBOX"))[^1]);
        Assert.Equal("a3 OK NOOP completed", (await C.Cmd("a3 NOOP"))[^1]);
    }

    [Fact] public async Task MalformedCommand_IsBadWithTag_AndSessionContinues()
    {
        Assert.StartsWith("a1 BAD", (await C.Cmd("a1 LOGIN \"unterminated"))[^1]);
        Assert.Equal("a2 OK NOOP completed", (await C.Cmd("a2 NOOP"))[^1]);
    }

    [Fact] public async Task MalformedCommand_WithUnsafeTag_IsAnsweredWithStar()
    {
        await C.SendAsync("a]b \"unterminated");
        Assert.StartsWith("* BAD", await C.ReadLineAsync());
        Assert.Equal("a2 OK NOOP completed", (await C.Cmd("a2 NOOP"))[^1]);
    }

    [Fact] public async Task TooManyPreAuthCommands_Disconnects()
    {
        for (var i = 0; i < SessionLimits.PreAuthCommands; i++) await C.Cmd($"n{i} NOOP");
        await C.SendAsync("x NOOP");
        Assert.StartsWith("* BYE", await C.ReadLineAsync());
        Assert.True(await C.IsClosedAsync());
    }

    [Fact] public async Task PostAuth_CommandCountIsNotLimited()
    {
        await C.Login("mail", Secret);
        for (var i = 0; i < SessionLimits.PreAuthCommands + 5; i++)
            Assert.Equal($"n{i} OK NOOP completed", (await C.Cmd($"n{i} NOOP"))[^1]);
    }

    [Fact] public async Task PreAuthTimeout_Disconnects()
    {
        Time.Advance(SessionLimits.PreAuthTimeout + TimeSpan.FromSeconds(1));
        Assert.StartsWith("* BYE", await C.ReadLineAsync());
        Assert.True(await C.IsClosedAsync());
    }

    [Fact] public async Task PreAuthDeadline_IsAbsolute_CommandsDoNotRestartIt()
    {
        await C.Cmd("a1 NOOP");
        Time.Advance(SessionLimits.PreAuthTimeout - TimeSpan.FromSeconds(2));
        Assert.Equal("a2 OK NOOP completed", (await C.Cmd("a2 NOOP"))[^1]);
        Time.Advance(TimeSpan.FromSeconds(3));
        Assert.StartsWith("* BYE", await C.ReadLineAsync());
        Assert.True(await C.IsClosedAsync());
    }

    [Fact] public async Task PostAuthIdleTimeout_RestartsOnEachCommand()
    {
        await C.Login("mail", Secret);
        Time.Advance(SessionLimits.PostAuthTimeout - TimeSpan.FromSeconds(1));
        Assert.Equal("a2 OK NOOP completed", (await C.Cmd("a2 NOOP"))[^1]);
        Time.Advance(SessionLimits.PostAuthTimeout - TimeSpan.FromSeconds(1));
        Assert.Equal("a3 OK NOOP completed", (await C.Cmd("a3 NOOP"))[^1]);
    }

    [Theory]
    [InlineData("LIST \"\" \"{0}\"")]
    [InlineData("LIST \"{0}\" \"*\"")]
    [InlineData("LSUB \"\" \"{0}\"")]
    [InlineData("LSUB \"{0}\" \"%\"")]
    [InlineData("SUBSCRIBE \"{0}\"")]
    [InlineData("UNSUBSCRIBE \"{0}\"")]
    public async Task MailboxArgumentOver1024Chars_IsBad(string command)
    {
        await C.Login("mail", Secret);
        Assert.Equal(["a2 BAD Argument too long"], await C.Cmd("a2 " + string.Format(command, new string('x', 1025))));
        // Exactly 1024 is handled normally (OK, or NO for a mailbox that does not exist).
        Assert.Matches("^a3 (OK|NO) ", (await C.Cmd("a3 " + string.Format(command, new string('x', 1024))))[^1]);
    }

    [Fact] public async Task PostAuth_UsesTheLongerTimeout()
    {
        await C.Login("mail", Secret);
        Time.Advance(SessionLimits.PreAuthTimeout + TimeSpan.FromSeconds(1));
        Assert.Equal("a2 OK NOOP completed", (await C.Cmd("a2 NOOP"))[^1]);
        Time.Advance(SessionLimits.PostAuthTimeout + TimeSpan.FromSeconds(1));
        Assert.StartsWith("* BYE", await C.ReadLineAsync());
    }

    [Fact] public async Task OversizedPreAuthLine_Disconnects()
    {
        await C.SendAsync("a1 LOGIN " + new string('x', SessionLimits.PreAuthLineBytes + 10));
        Assert.StartsWith("* BYE", await C.ReadLineAsync());
        Assert.True(await C.IsClosedAsync());
    }

    [Fact] public async Task ClientDisconnectMidLiteral_EndsRunWithoutThrowing()
    {
        await C.SendRawAsync("a1 LOGIN {50+}\r\npartial"); C.Close();
        await SessionTask.WaitAsync(TimeSpan.FromSeconds(5));   // completes, does not fault
    }

    [Fact] public async Task Cancellation_EndsRunWithoutThrowing()
    {
        _stop.Cancel();
        await SessionTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact] public async Task Logs_NeverContainSecretOrLoginArguments()
    {
        await C.Cmd("a1 LOGIN mail wrong-secret-value", advance: LoginThrottle.FailureDelay);
        await C.Login("mail+work", Secret);
        Assert.NotEmpty(Logger.Messages);
        Assert.DoesNotContain(Logger.Messages, m => m.Contains(Secret) || m.Contains("wrong-secret-value") || m.Contains("mail+work"));
    }

    [Fact] public async Task Login_Success_LogsThePasswordId()
    {
        var id = Passwords.List().Single().Id;
        await C.Login("mail", Secret);
        Assert.Contains(Logger.Messages, m => m.Contains(id));
    }

    [Fact] public async Task Login_RecordsUseOfThePassword()
    {
        await C.Login("mail", Secret);
        Assert.Equal(Remote.ToString(), Passwords.List().Single().LastUsedAddress);
    }

    [Fact] public async Task Namespace_Id_Enable_Subscribe_Unsubscribe_Logout()
    {
        await C.Login("mail", Secret);
        Assert.Contains("* NAMESPACE ((\"\" \"/\")) NIL NIL", await C.Cmd("a2 NAMESPACE"));
        Assert.Contains("* ID (\"name\" \"awesome-imap-mcp\")", await C.Cmd("a3 ID (\"name\" \"x\")"));
        Assert.Contains("* ENABLED", await C.Cmd("a4 ENABLE UTF8=ACCEPT"));
        Assert.Equal("a5 OK SUBSCRIBE completed", (await C.Cmd("a5 SUBSCRIBE \"Work/INBOX\""))[^1]);
        Assert.Equal("a6 NO [NONEXISTENT] No such mailbox", (await C.Cmd("a6 SUBSCRIBE \"Nope\""))[^1]);
        Assert.Equal("a7 NO [CANNOT] Subscriptions are fixed", (await C.Cmd("a7 UNSUBSCRIBE \"Work/INBOX\""))[^1]);
        Assert.Equal(["* BYE Logging out", "a8 OK LOGOUT completed"], await C.Cmd("a8 LOGOUT"));
        Assert.True(await C.IsClosedAsync());
    }
}
