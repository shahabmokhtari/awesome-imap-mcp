# IMAP Server — Plan 1 of 7: Listener, TLS, App Passwords, Login, LIST

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A mail app can open a TLS connection to the app, log in with a per-device app password, and see the folder tree of every enabled account — nothing more yet.

**Architecture:** A new `AwesomeImapMcp.ImapServer` project with a `BackgroundService` that listens only on the leader instance. Bytes go through a wire layer (reader/parser/writer) into a per-connection session state machine; the session answers from `AccountRepository`/`FolderRepository` through a namespace mapper. No upstream IMAP traffic happens in this plan.

**Tech Stack:** .NET 10 / C# 13, `TcpListener` + `SslStream`, xUnit, MailKit as the *test* client. No new NuGet packages in `src/`.

**Spec:** `docs/superpowers/specs/2026-12-12-imap-server-design.md` (this plan implements delivery step 1 of §9; sections 6.1, 6.2, 6.3 "Namespace", 6.9, 7).

**Later plans (not written yet):** 2 read path · 3 raw cache and bodies · 4 writes · 5 IDLE · 6 virtual folders · 7 dashboard and acceptance.

## Global Constraints

- `imap_server.enabled` defaults to `false`; with it off, no socket is opened and no existing behaviour changes.
- Implicit TLS only. No `STARTTLS`, no plaintext listener, TLS 1.2 minimum.
- A non-loopback `bind_address` without `cert_path` + `key_path` must refuse to listen.
- Only `IInstanceCoordinator.IsLeader` gates listening.
- Existing public signatures, config keys, tools and features are not changed or removed. Additions only.
- Config keys are snake_case (`ConfigLoader` uses `JsonNamingPolicy.SnakeCaseLower`).
- `TreatWarningsAsErrors` is on; the build must be warning-free.
- Credentials, app-password secrets and `LOGIN`/`AUTHENTICATE` arguments are never logged.
- The repository is public: test data is invented (`alice@example.test`, account names `Work`, `Personal`). No real addresses.
- Work on branch `feat/imap-server-1-listener`; merge by PR only, never push to `main`.
- Advertise only what this plan implements: `IMAP4rev1 AUTH=PLAIN LITERAL+ SASL-IR NAMESPACE CHILDREN SPECIAL-USE ID ENABLE`.
- Any command not implemented in this plan returns tagged `BAD`.

## Review Focus

1. **Client vanishes mid-command or mid-literal** — the session ends, its slot in the session cap is released, nothing throws out of the accept loop. (Task 7)
2. **Endless or oversized line before login** — connection gets `* BYE` and closes; memory stays bounded. (Task 4)
3. **Folder names with spaces, quotes, backslashes or non-ASCII** — `LIST` output round-trips through a real client (quoting + modified UTF-7). (Tasks 4, 5)
4. **Awkward account names** — names containing `/` or `+`, or two names differing only by case, still give an unambiguous tree and `user+account` login. (Task 5)
5. **Certificate file replaced with garbage during renewal** — the last good certificate keeps being served and an error is logged. (Task 7)

## File Structure

```
src/AwesomeImapMcp.Core/Configuration/AppConfig.cs          (modify: ImapServerConfig)
src/AwesomeImapMcp.Core/Configuration/AccountsStore.cs      (modify: imap_app_passwords list)
src/AwesomeImapMcp.Core/BindAddress.cs                      (create: address resolution shared with Dashboard)
src/AwesomeImapMcp.Dashboard/ListenAddress.cs               (modify: delegate Resolve/IsLoopbackOnly to Core)
src/AwesomeImapMcp.ImapServer/
  AwesomeImapMcp.ImapServer.csproj
  Auth/AppPasswordStore.cs        create / verify / list / revoke app passwords
  Auth/LoginThrottle.cs           per-address failure tracking and lockout
  Wire/ImapToken.cs               token model
  Wire/ImapCommandReader.cs       reads one command incl. literals, enforces limits
  Wire/ImapResponseWriter.cs      untagged / tagged / continuation output
  Wire/ImapString.cs              quoting rules
  Wire/ModifiedUtf7.cs            mailbox-name encoding
  Mailboxes/MailboxNamespace.cs   accounts+folders -> IMAP names, LIST matching
  Session/ImapSession.cs          state machine and command handlers
  Session/SessionLimits.cs        limits and timeouts in one place
  Hosting/CertificateProvider.cs  PEM load, reload, self-signed fallback
  Hosting/ImapServerHost.cs       listener, leader gating, session caps
src/AwesomeImapMcp.McpServer/Program.cs                     (modify: registration, CLI flags, banner)
tests/AwesomeImapMcp.ImapServer.Tests/                      one test file per class above
AwesomeImapMcp.slnx, config.example.json, README.md, SECURITY.md (modify)
```

---

### Task 1: Project scaffold and configuration

**Files:**
- Create: `src/AwesomeImapMcp.ImapServer/AwesomeImapMcp.ImapServer.csproj`, `tests/AwesomeImapMcp.ImapServer.Tests/AwesomeImapMcp.ImapServer.Tests.csproj`, `src/AwesomeImapMcp.Core/BindAddress.cs`
- Modify: `AwesomeImapMcp.slnx`, `src/AwesomeImapMcp.Core/Configuration/AppConfig.cs`, `src/AwesomeImapMcp.Dashboard/ListenAddress.cs`, `src/AwesomeImapMcp.McpServer/AwesomeImapMcp.McpServer.csproj`
- Test: `tests/AwesomeImapMcp.ImapServer.Tests/ImapServerConfigTests.cs`, `tests/AwesomeImapMcp.Core.Tests/BindAddressTests.cs`

**Interfaces:**
- Produces: `AppConfig.ImapServer` of type `ImapServerConfig`; `BindAddress.Resolve(string?) : IPAddress?` and `BindAddress.IsLoopbackOnly(string?) : bool` in namespace `AwesomeImapMcp.Core`.

- [ ] **Step 1: Create both projects.** Copy the shape of `AwesomeImapMcp.Queue.csproj` and its test project. `ImapServer` references `Core` and `ImapClient` and package `Microsoft.Extensions.Hosting` 10.0.5. The test project references `ImapServer`, `Core` and `ImapClient`. `InternalsVisibleTo` is not used: tests go through public types. Add both to `AwesomeImapMcp.slnx`; add a `ProjectReference` from `McpServer` to `ImapServer`.

- [ ] **Step 2: Write the failing config test**

```csharp
public class ImapServerConfigTests
{
    [Fact]
    public void Defaults_AreOffAndLoopback()
    {
        var c = new AppConfig().ImapServer;
        Assert.False(c.Enabled);
        Assert.Equal(993, c.Port);
        Assert.Equal("localhost", c.BindAddress);
        Assert.Null(c.CertPath);
        Assert.Null(c.KeyPath);
        Assert.Equal("mail", c.Username);
        Assert.True(c.UnifiedLogin);
        Assert.Equal(1024, c.RawCacheMaxMb);
        Assert.Equal(2, c.UpstreamConnectionsMax);
        Assert.Equal(60, c.HotPollInterval);
        Assert.Equal(32, c.MaxSessions);
    }

    [Fact]
    public void Load_ReadsSnakeCaseBlock()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cfg_{Guid.NewGuid()}.json");
        File.WriteAllText(path, """
            { "imap_server": { "enabled": true, "port": 1993, "bind_address": "0.0.0.0",
              "cert_path": "/c.pem", "key_path": "/k.pem", "username": "me", "unified_login": false } }
            """);
        var c = ConfigLoader.LoadFromFile(path).ImapServer;
        Assert.True(c.Enabled);
        Assert.Equal(1993, c.Port);
        Assert.Equal("0.0.0.0", c.BindAddress);
        Assert.Equal("/c.pem", c.CertPath);
        Assert.Equal("me", c.Username);
        Assert.False(c.UnifiedLogin);
    }
}
```



- [ ] **Step 3: Run** `dotnet test tests/AwesomeImapMcp.ImapServer.Tests` — expected: compile failure, `ImapServer` not a member of `AppConfig`.

- [ ] **Step 4: Add `ImapServerConfig`** to `AppConfig.cs` with the eleven properties asserted above plus `VirtualFolders` (class `ImapVirtualFoldersConfig { bool Labels = true; bool BuiltinViews = true; List<ImapSavedSearchConfig> SavedSearches = []; }`, parsed now, used in plan 6). Add `public ImapServerConfig ImapServer { get; set; } = new();` to `AppConfig`.

- [ ] **Step 5: Move address resolution to Core.** Write `BindAddressTests` mirroring the `Resolve`/`IsLoopbackOnly` cases already in `tests/AwesomeImapMcp.Dashboard.Tests/ListenAddressTests.cs`. Create `BindAddress` in Core with the bodies currently in `ListenAddress.Resolve` and `ListenAddress.IsLoopbackOnly`; make those two `ListenAddress` methods one-line delegates. `ListenAddress`'s public surface is unchanged.

- [ ] **Step 6: Run** `dotnet build && dotnet test` — expected: all existing tests plus the new ones pass.

- [ ] **Step 7: Commit** — `feat(imap-server): project scaffold and imap_server config`

---

### Task 2: App passwords

**Files:**
- Modify: `src/AwesomeImapMcp.Core/Configuration/AccountsStore.cs`
- Create: `src/AwesomeImapMcp.ImapServer/Auth/AppPasswordStore.cs`
- Test: `tests/AwesomeImapMcp.ImapServer.Tests/AppPasswordStoreTests.cs`

**Interfaces:**
- Consumes: `AccountsStore.Read()`, `AccountsStore.Write(Action<AccountsData>)`.
- Produces:

```csharp
public sealed record CreatedAppPassword(string Id, string Secret);
public sealed record AppPasswordInfo(string Id, string DeviceName, string? AccountScope, bool ReadOnly,
    string CreatedAt, string? LastUsedAt, string? LastUsedAddress);

public sealed class AppPasswordStore(AccountsStore store, TimeProvider time)
{
    public CreatedAppPassword Create(string deviceName, string? accountScope = null, bool readOnly = false);
    public AppPasswordInfo? Verify(string secret);          // null when no entry matches
    public IReadOnlyList<AppPasswordInfo> List();
    public bool Revoke(string id);
    public void RecordUse(string id, string remoteAddress); // persists at most once per minute per id
}
```

**Decisions:**
- Secret = 20 bytes from `RandomNumberGenerator`, rendered as 32 lowercase base32 characters in groups of four separated by `-`. `Verify` ignores `-`, spaces and case.
- Stored per entry: `id` (8 hex chars), `device_name`, `salt` (16 random bytes, base64), `hash` = SHA-256(salt ‖ secret bytes) base64, `account_scope`, `read_only`, `created_at`, `last_used_at`, `last_used_address`. A fast hash is deliberate: the secret has 160 bits of entropy and mail apps log in on every connection. Comparison uses `CryptographicOperations.FixedTimeEquals`.
- Entries live in `AccountsData` under `imap_app_passwords` (new `List<ImapAppPasswordEntry>`, `[JsonPropertyName]` on each field like the neighbouring entries).
- There is no method that accepts a caller-chosen secret.

- [ ] **Step 1: Write the failing tests**

```csharp
public class AppPasswordStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"acc_{Guid.NewGuid()}.json");
    private readonly FakeTime _time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
    private AppPasswordStore New() => new(new AccountsStore(_path), _time);
    public void Dispose() => File.Delete(_path);

    [Fact] public void Create_ReturnsGroupedBase32Secret()
    {
        var p = New().Create("Laptop");
        Assert.Matches("^([a-z2-7]{4}-){7}[a-z2-7]{4}$", p.Secret);
        Assert.Matches("^[0-9a-f]{8}$", p.Id);
    }

    [Fact] public void Verify_AcceptsSecretIgnoringDashesSpacesAndCase()
    {
        var s = New(); var p = s.Create("Laptop");
        Assert.Equal(p.Id, s.Verify(p.Secret)!.Id);
        Assert.Equal(p.Id, s.Verify(p.Secret.Replace("-", " ").ToUpperInvariant())!.Id);
    }

    [Fact] public void Verify_RejectsWrongAndEmpty()
    {
        var s = New(); s.Create("Laptop");
        Assert.Null(s.Verify("aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa"));
        Assert.Null(s.Verify(""));
    }

    [Fact] public void SecretIsNotStored()
    {
        var s = New(); var p = s.Create("Laptop");
        var file = File.ReadAllText(_path);
        Assert.DoesNotContain(p.Secret, file);
        Assert.DoesNotContain(p.Secret.Replace("-", ""), file);
    }

    [Fact] public void Revoke_StopsVerification()
    {
        var s = New(); var p = s.Create("Laptop");
        Assert.True(s.Revoke(p.Id));
        Assert.Null(s.Verify(p.Secret));
        Assert.False(s.Revoke(p.Id));
    }

    [Fact] public void ScopeAndReadOnly_RoundTripAcrossReload()
    {
        var p = New().Create("Phone", accountScope: "Work", readOnly: true);
        var info = New().Verify(p.Secret)!;
        Assert.Equal("Work", info.AccountScope);
        Assert.True(info.ReadOnly);
    }

    [Fact] public void RecordUse_PersistsAtMostOncePerMinute()
    {
        var s = New(); var p = s.Create("Laptop");
        s.RecordUse(p.Id, "192.0.2.1");
        _time.Advance(TimeSpan.FromSeconds(30)); s.RecordUse(p.Id, "192.0.2.2");
        Assert.Equal("192.0.2.1", s.List().Single().LastUsedAddress);
        _time.Advance(TimeSpan.FromSeconds(31)); s.RecordUse(p.Id, "192.0.2.2");
        Assert.Equal("192.0.2.2", s.List().Single().LastUsedAddress);
    }
}
```

`FakeTime` is a small `TimeProvider` subclass with `Advance`, placed in `tests/AwesomeImapMcp.ImapServer.Tests/FakeTime.cs` and reused by later tasks.

- [ ] **Step 2: Run** `dotnet test tests/AwesomeImapMcp.ImapServer.Tests --filter AppPasswordStoreTests` — expected: compile failure.
- [ ] **Step 3: Implement** `ImapAppPasswordEntry`, the `AccountsData` list, and `AppPasswordStore` per the decisions above.
- [ ] **Step 4: Run** the same filter — expected: 7 passed. Then `dotnet test` — expected: existing accounts-store tests still pass (an old `accounts.json` without the new key loads as an empty list).
- [ ] **Step 5: Commit** — `feat(imap-server): per-device app passwords`

---

### Task 3: Login throttle

**Files:**
- Create: `src/AwesomeImapMcp.ImapServer/Auth/LoginThrottle.cs`
- Test: `tests/AwesomeImapMcp.ImapServer.Tests/LoginThrottleTests.cs`

**Interfaces:**
- Produces:

```csharp
public sealed class LoginThrottle(TimeProvider time)
{
    public static readonly TimeSpan FailureDelay = TimeSpan.FromSeconds(1);
    public bool IsLockedOut(IPAddress address);
    public void RecordFailure(IPAddress address);
    public void RecordSuccess(IPAddress address);   // clears that address's failures
}
```

**Decisions:** 5 failures within 10 minutes lock the address out for 15 minutes. IPv4-mapped IPv6 addresses are normalised to IPv4; IPv6 addresses are tracked by /64. State is in memory only and capped at 10,000 addresses (oldest dropped).

- [ ] **Step 1: Write the failing tests**

```csharp
public class LoginThrottleTests
{
    private static readonly IPAddress A = IPAddress.Parse("192.0.2.10");
    private readonly FakeTime _t = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));

    [Fact] public void FourFailures_DoNotLock()
    { var th = new LoginThrottle(_t); for (var i = 0; i < 4; i++) th.RecordFailure(A); Assert.False(th.IsLockedOut(A)); }

    [Fact] public void FiveFailures_LockForFifteenMinutes()
    {
        var th = new LoginThrottle(_t); for (var i = 0; i < 5; i++) th.RecordFailure(A);
        Assert.True(th.IsLockedOut(A));
        _t.Advance(TimeSpan.FromMinutes(14)); Assert.True(th.IsLockedOut(A));
        _t.Advance(TimeSpan.FromMinutes(2));  Assert.False(th.IsLockedOut(A));
    }

    [Fact] public void FailuresOlderThanTenMinutes_DoNotCount()
    {
        var th = new LoginThrottle(_t); for (var i = 0; i < 4; i++) th.RecordFailure(A);
        _t.Advance(TimeSpan.FromMinutes(11)); th.RecordFailure(A);
        Assert.False(th.IsLockedOut(A));
    }

    [Fact] public void Success_ClearsFailures()
    { var th = new LoginThrottle(_t); for (var i = 0; i < 4; i++) th.RecordFailure(A); th.RecordSuccess(A); th.RecordFailure(A); Assert.False(th.IsLockedOut(A)); }

    [Fact] public void OtherAddress_Unaffected()
    { var th = new LoginThrottle(_t); for (var i = 0; i < 5; i++) th.RecordFailure(A); Assert.False(th.IsLockedOut(IPAddress.Parse("192.0.2.11"))); }

    [Fact] public void MappedIPv6_SharesIPv4Bucket()
    { var th = new LoginThrottle(_t); for (var i = 0; i < 5; i++) th.RecordFailure(A.MapToIPv6()); Assert.True(th.IsLockedOut(A)); }

    [Fact] public void IPv6_TrackedBySlash64()
    {
        var th = new LoginThrottle(_t);
        for (var i = 0; i < 5; i++) th.RecordFailure(IPAddress.Parse($"2001:db8:0:1::{i + 1}"));
        Assert.True(th.IsLockedOut(IPAddress.Parse("2001:db8:0:1::ffff")));
        Assert.False(th.IsLockedOut(IPAddress.Parse("2001:db8:0:2::1")));
    }
}
```

- [ ] **Step 2: Run** `--filter LoginThrottleTests` — expected: compile failure.
- [ ] **Step 3: Implement** `LoginThrottle`.
- [ ] **Step 4: Run** — expected: 7 passed.
- [ ] **Step 5: Commit** — `feat(imap-server): failed-login lockout`

---

### Task 4: Wire layer

**Files:**
- Create: `Wire/ImapToken.cs`, `Wire/ImapCommandReader.cs`, `Wire/ImapResponseWriter.cs`, `Wire/ImapString.cs`, `Wire/ModifiedUtf7.cs`, `Session/SessionLimits.cs`
- Test: `ImapCommandReaderTests.cs`, `ImapStringTests.cs`, `ModifiedUtf7Tests.cs`

**Interfaces:**
- Produces:

```csharp
public enum ImapTokenKind { Atom, Quoted, Literal, List, Nil }
public sealed record ImapToken(ImapTokenKind Kind, string Text, IReadOnlyList<ImapToken>? Items = null, byte[]? Bytes = null);
public sealed record ImapCommand(string Tag, string Name, IReadOnlyList<ImapToken> Args);   // Name upper-cased

public sealed class ImapProtocolException(string message, bool fatal, string? tag = null) : Exception(message)
{ public bool Fatal { get; } = fatal; public string? Tag { get; } = tag; }

public sealed class ImapCommandReader(Stream input, ImapResponseWriter writer)
{
    public int MaxLineBytes { get; set; }      // set by the session from SessionLimits
    public int MaxLiteralBytes { get; set; }
    public Task<ImapCommand?> ReadAsync(CancellationToken ct);        // null on clean EOF
    public Task<string?> ReadContinuationLineAsync(CancellationToken ct);   // for AUTHENTICATE
}

public sealed class ImapResponseWriter(Stream output)
{
    public Task UntaggedAsync(string text, CancellationToken ct);                    // "* text\r\n"
    public Task TaggedAsync(string tag, string status, string text, CancellationToken ct); // "tag OK text\r\n"
    public Task ContinuationAsync(string text, CancellationToken ct);                // "+ text\r\n"
}

public static class ImapString { public static string Quote(string value); }   // quoted, or {n}\r\n literal when it holds CR, LF or non-ASCII
public static class ModifiedUtf7 { public static string Encode(string s); public static string Decode(string s); }

public static class SessionLimits
{
    public const int PreAuthLineBytes = 8192, PreAuthLiteralBytes = 1024, PreAuthCommands = 10;
    public const int PostAuthLineBytes = 65536, PostAuthLiteralBytes = 1024 * 1024;
    public static readonly TimeSpan PreAuthTimeout = TimeSpan.FromSeconds(60), PostAuthTimeout = TimeSpan.FromMinutes(30);
    public const int MaxSessionsPerAddress = 8;
}
```

**Decisions:**
- A synchronising literal `{n}` gets `+ OK` before the reader consumes `n` bytes; `{n+}` (LITERAL+) gets none.
- A line or literal over the limit throws `ImapProtocolException(fatal: true)`; the over-limit bytes are never buffered. A literal over the limit is rejected **before** the continuation is sent.
- A syntactically broken line throws `fatal: false` carrying the tag when one was readable.
- A bare LF line ending is accepted; EOF inside a line or literal returns `null`.

- [ ] **Step 1: Write the failing tests**

```csharp
public class ImapCommandReaderTests
{
    private static (ImapCommandReader r, MemoryStream outp) Make(string input, int line = 8192, int lit = 1024)
    {
        var outp = new MemoryStream();
        var r = new ImapCommandReader(new MemoryStream(Encoding.ASCII.GetBytes(input)), new ImapResponseWriter(outp))
            { MaxLineBytes = line, MaxLiteralBytes = lit };
        return (r, outp);
    }
    private static string Out(MemoryStream m) => Encoding.ASCII.GetString(m.ToArray());

    [Fact] public async Task ParsesTagNameAndAtoms()
    {
        var c = await Make("a1 login alice secret\r\n").r.ReadAsync(default);
        Assert.Equal(("a1", "LOGIN"), (c!.Tag, c.Name));
        Assert.Equal(["alice", "secret"], c.Args.Select(a => a.Text));
    }

    [Fact] public async Task ParsesQuotedWithEscapes()
    {
        var c = await Make("a LIST \"\" \"My \\\"Box\\\\\"\r\n").r.ReadAsync(default);
        Assert.Equal("", c!.Args[0].Text);
        Assert.Equal("My \"Box\\", c.Args[1].Text);
        Assert.Equal(ImapTokenKind.Quoted, c.Args[1].Kind);
    }

    [Fact] public async Task SyncLiteral_SendsContinuationThenReads()
    {
        var (r, o) = Make("a LOGIN {5}\r\nalice {3}\r\nabc\r\n");
        var c = await r.ReadAsync(default);
        Assert.Equal(["alice", "abc"], c!.Args.Select(a => a.Text));
        Assert.Equal("+ OK\r\n+ OK\r\n", Out(o));
    }

    [Fact] public async Task NonSyncLiteral_SendsNoContinuation()
    {
        var (r, o) = Make("a LOGIN {5+}\r\nalice pw\r\n");
        Assert.Equal("alice", (await r.ReadAsync(default))!.Args[0].Text);
        Assert.Equal("", Out(o));
    }

    [Fact] public async Task ParsesNestedListsAndNil()
    {
        var c = await Make("a ID (\"name\" \"x\" (a b) NIL)\r\n").r.ReadAsync(default);
        var list = c!.Args[0];
        Assert.Equal(ImapTokenKind.List, list.Kind);
        Assert.Equal(4, list.Items!.Count);
        Assert.Equal(ImapTokenKind.List, list.Items[2].Kind);
        Assert.Equal(ImapTokenKind.Nil, list.Items[3].Kind);
    }

    [Fact] public async Task TwoCommandsInOneBuffer_ReadSeparately()
    {
        var r = Make("a NOOP\r\nb NOOP\r\n").r;
        Assert.Equal("a", (await r.ReadAsync(default))!.Tag);
        Assert.Equal("b", (await r.ReadAsync(default))!.Tag);
        Assert.Null(await r.ReadAsync(default));
    }

    [Fact] public async Task OversizedLine_IsFatal()
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make("a " + new string('x', 200) + "\r\n", line: 64).r.ReadAsync(default));
        Assert.True(ex.Fatal);
    }

    [Fact] public async Task LineWithNoTerminator_IsFatalWithoutUnboundedBuffering()
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make(new string('x', 100_000), line: 64).r.ReadAsync(default));
        Assert.True(ex.Fatal);
    }

    [Fact] public async Task OversizedLiteral_IsFatalBeforeContinuation()
    {
        var (r, o) = Make("a LOGIN {99999}\r\n", lit: 1024);
        Assert.True((await Assert.ThrowsAsync<ImapProtocolException>(() => r.ReadAsync(default))).Fatal);
        Assert.Equal("", Out(o));
    }

    [Theory]
    [InlineData("a LOGIN \"unterminated\r\n")]
    [InlineData("a LOGIN (unclosed\r\n")]
    [InlineData("a LOGIN {x}\r\n")]
    public async Task Malformed_IsNonFatalAndCarriesTag(string input)
    {
        var ex = await Assert.ThrowsAsync<ImapProtocolException>(() => Make(input).r.ReadAsync(default));
        Assert.False(ex.Fatal);
        Assert.Equal("a", ex.Tag);
    }

    [Fact] public async Task EofMidLiteral_ReturnsNull() => Assert.Null(await Make("a LOGIN {10+}\r\nabc").r.ReadAsync(default));
    [Fact] public async Task EmptyLine_IsNonFatal() => Assert.False((await Assert.ThrowsAsync<ImapProtocolException>(() => Make("\r\n").r.ReadAsync(default))).Fatal);
    [Fact] public async Task BareLf_Accepted() => Assert.Equal("NOOP", (await Make("a NOOP\n").r.ReadAsync(default))!.Name);
}

public class ImapStringTests
{
    [Theory]
    [InlineData("INBOX", "\"INBOX\"")]
    [InlineData("", "\"\"")]
    [InlineData("a \"b\" \\c", "\"a \\\"b\\\" \\\\c\"")]
    [InlineData("line\r\nbreak", "{11}\r\nline\r\nbreak")]
    public void Quote(string input, string expected) => Assert.Equal(expected, ImapString.Quote(input));
}

public class ModifiedUtf7Tests
{
    [Theory]
    [InlineData("INBOX", "INBOX")]
    [InlineData("Entwürfe", "Entw&APw-rfe")]
    [InlineData("Tom & Jerry", "Tom &- Jerry")]
    [InlineData("日本語", "&ZeVnLIqe-")]
    public void RoundTrips(string plain, string encoded)
    {
        Assert.Equal(encoded, ModifiedUtf7.Encode(plain));
        Assert.Equal(plain, ModifiedUtf7.Decode(encoded));
    }

    [Fact] public void Decode_OfInvalidInput_ReturnsInputUnchanged() => Assert.Equal("&&&", ModifiedUtf7.Decode("&&&"));
}
```

- [ ] **Step 2: Run** `--filter "ImapCommandReaderTests|ImapStringTests|ModifiedUtf7Tests"` — expected: compile failure.
- [ ] **Step 3: Implement** the six files. The reader keeps its own byte buffer (commands can arrive split or batched) and never reads past the current command's terminator into a literal it has not been asked for.
- [ ] **Step 4: Run** — expected: all pass.
- [ ] **Step 5: Commit** — `feat(imap-server): wire reader, writer and name encoding`

---

### Task 5: Mailbox namespace

**Files:**
- Create: `Mailboxes/MailboxNamespace.cs`
- Test: `MailboxNamespaceTests.cs`

**Interfaces:**
- Consumes: `AccountRepository.GetAll()`, `FolderRepository.GetByAccount(accountId)`, `FolderRecord` (`Path`, `Delimiter`, `Role`).
- Produces:

```csharp
public sealed record SessionScope(string? AccountId, bool ReadOnly);          // AccountId null = unified
public sealed record MailboxEntry(string Name, IReadOnlyList<string> Attributes,
    string? AccountId, string? UpstreamPath);                                 // UpstreamPath null = not selectable

public sealed class MailboxNamespace(AccountRepository accounts, FolderRepository folders)
{
    public const char Delimiter = '/';
    public string? ResolveAccountId(string loginSuffix);                       // the part after '+', matched to an account
    public IReadOnlyList<MailboxEntry> List(SessionScope scope, string reference, string pattern);
    public MailboxEntry? Resolve(SessionScope scope, string name);
}
```

**Decisions:**
- An account is exposed when it is enabled and its IMAP host is non-empty.
- The account's top-level name is its account name with `/` replaced by `_`. If two exposed accounts map to the same name ignoring case, the later ones (ordered by account id) get ` (2)`, ` (3)` appended.
- `ResolveAccountId` matches the suffix against that same top-level name, ignoring case; a name containing `+` works because the login splits on the **first** `+` only.
- Upstream delimiters are translated to `/`. A `/` inside an upstream folder segment (possible when the upstream delimiter is `.`) becomes `_` in the IMAP name; `Resolve` maps back through the stored list, never by string reversal.
- Unified scope: account folders are `\Noselect`; a root `INBOX` entry is listed with no attributes beyond `\HasNoChildren` (it becomes the merged inbox in plan 6; until then it is listed so clients that require it are satisfied, and selecting it is plan 2's concern).
- Single-account scope: the account's inbox is named exactly `INBOX` whatever its upstream case.
- Attributes: `\HasChildren`/`\HasNoChildren` on every entry; special-use from `Role`: `sent`→`\Sent`, `drafts`→`\Drafts`, `trash`→`\Trash`, `spam`→`\Junk`, `archive`→`\Archive`.
- `pattern`: `*` matches anything, `%` anything except `/`. `reference` is prefixed to the pattern. An empty pattern returns the single root entry `("", ["\Noselect"])`, which the session renders as the delimiter response.
- Names are returned decoded (Unicode); the session applies `ModifiedUtf7` and `ImapString.Quote`.

- [ ] **Step 1: Write the failing tests.** Fixture: temp DB + accounts file as in `QueueManagerTests`, with accounts `Work` (folders `INBOX`, `Sent` role sent, `Projects`, `Projects/Alpha`, delimiter `/`), `Personal` (folders `INBOX`, `Archive.2024`, `Entwürfe` role drafts, delimiter `.`), and `Off` (disabled).

```csharp
[Fact] public void Unified_ListStar_ShowsAccountsAsNoselectParents()
{
    var names = Ns.List(Unified, "", "*").Select(e => e.Name).ToList();
    Assert.Equal(["INBOX", "Personal", "Personal/Archive", "Personal/Archive/2024", "Personal/Entwürfe", "Personal/INBOX",
                  "Work", "Work/INBOX", "Work/Projects", "Work/Projects/Alpha", "Work/Sent"], names);
    Assert.Contains("\\Noselect", Ns.List(Unified, "", "Work").Single().Attributes);
    Assert.DoesNotContain(names, n => n.StartsWith("Off"));
}

[Fact] public void Percent_MatchesOneLevelOnly() =>
    Assert.Equal(["INBOX", "Personal", "Work"], Ns.List(Unified, "", "%").Select(e => e.Name));

[Fact] public void Reference_IsPrefixedToPattern() =>
    Assert.Equal(["Work/INBOX", "Work/Projects", "Work/Sent"], Ns.List(Unified, "Work/", "%").Select(e => e.Name));

[Fact] public void SingleAccount_FoldersAtRoot()
{
    var scope = new SessionScope(WorkId, false);
    Assert.Equal(["INBOX", "Projects", "Projects/Alpha", "Sent"], Ns.List(scope, "", "*").Select(e => e.Name));
}

[Fact] public void Attributes_ChildrenAndSpecialUse()
{
    var l = Ns.List(Unified, "", "*").ToDictionary(e => e.Name, e => e.Attributes);
    Assert.Contains("\\HasChildren", l["Work/Projects"]);
    Assert.Contains("\\HasNoChildren", l["Work/Projects/Alpha"]);
    Assert.Contains("\\Sent", l["Work/Sent"]);
    Assert.Contains("\\Drafts", l["Personal/Entwürfe"]);
}

[Fact] public void MissingIntermediateFolder_IsListedAsNoselect() =>
    Assert.Contains("\\Noselect", Ns.List(Unified, "", "Personal/Archive").Single().Attributes);

[Fact] public void Resolve_MapsBackToUpstreamPath()
{
    var e = Ns.Resolve(Unified, "Personal/Archive/2024")!;
    Assert.Equal((PersonalId, "Archive.2024"), (e.AccountId, e.UpstreamPath));
    Assert.Null(Ns.Resolve(Unified, "Work")!.UpstreamPath);
    Assert.Null(Ns.Resolve(Unified, "Nope/INBOX"));
}

[Fact] public void Resolve_InboxIsCaseInsensitive_OtherNamesAreNot()
{
    var scope = new SessionScope(WorkId, false);
    Assert.NotNull(Ns.Resolve(scope, "inbox"));
    Assert.Null(Ns.Resolve(scope, "sent"));
}

[Fact] public void EmptyPattern_ReturnsRootDelimiterEntry()
{
    var e = Ns.List(Unified, "", "").Single();
    Assert.Equal("", e.Name);
    Assert.Contains("\\Noselect", e.Attributes);
}

[Fact] public void AccountNameWithSlashAndPlus_IsSanitisedAndResolvable()
{
    AddAccount("Team/A+B");
    Assert.Contains(Ns.List(Unified, "", "%"), e => e.Name == "Team_A+B");
    Assert.NotNull(Ns.ResolveAccountId("team_a+b"));
}

[Fact] public void AccountNamesDifferingOnlyByCase_GetSuffix()
{
    AddAccount("work");
    var top = Ns.List(Unified, "", "%").Select(e => e.Name).ToList();
    Assert.Contains("Work", top);
    Assert.Contains("work (2)", top);
    Assert.NotEqual(Ns.ResolveAccountId("Work"), Ns.ResolveAccountId("work (2)"));
}

[Fact] public void DisablingAccount_RemovesItFromNextList()
{
    Accounts.SetEnabled(WorkId, false);
    Assert.DoesNotContain(Ns.List(Unified, "", "*"), e => e.Name.StartsWith("Work"));
}
```

- [ ] **Step 2: Run** `--filter MailboxNamespaceTests` — expected: compile failure.
- [ ] **Step 3: Implement** `MailboxNamespace`. It reads the repositories on every call (no caching in this plan).
- [ ] **Step 4: Run** — expected: 12 passed.
- [ ] **Step 5: Commit** — `feat(imap-server): account and folder namespace`

---

### Task 6: Session state machine

**Files:**
- Create: `Session/ImapSession.cs`
- Test: `ImapSessionTests.cs`

**Interfaces:**
- Consumes: everything produced by Tasks 2–5; `ImapServerConfig`.
- Produces:

```csharp
public sealed class ImapSession(Stream stream, IPAddress remote, ImapServerConfig config,
    AppPasswordStore passwords, LoginThrottle throttle, MailboxNamespace mailboxes,
    TimeProvider time, ILogger logger)
{
    public const string Capabilities = "IMAP4rev1 AUTH=PLAIN LITERAL+ SASL-IR NAMESPACE CHILDREN SPECIAL-USE ID ENABLE";
    public Task RunAsync(CancellationToken ct);   // returns when the client logs out, disconnects, times out or is dropped
}
```

**Behaviour (exact response text matters to the tests):**

| Input | Response |
| --- | --- |
| connect | `* OK [CAPABILITY <caps>] IMAP ready` |
| `CAPABILITY` | `* CAPABILITY <caps>` / `OK CAPABILITY completed` |
| `NOOP` | `OK NOOP completed` |
| `LOGOUT` | `* BYE Logging out` / `OK LOGOUT completed`, then close |
| `ID (...)` or `ID NIL` | `* ID ("name" "awesome-imap-mcp")` / `OK ID completed` — no version disclosed |
| `LOGIN user pass` | `OK [CAPABILITY <caps>] LOGIN completed`, or after `LoginThrottle.FailureDelay`: `NO [AUTHENTICATIONFAILED] Authentication failed` |
| `AUTHENTICATE PLAIN [initial]` | without initial response send `+ ` and read one line; base64 of `authzid\0authcid\0password`; same results as `LOGIN`. A `*` line cancels: `BAD AUTHENTICATE cancelled`. Other mechanisms: `NO [CANNOT] Unsupported mechanism` |
| locked-out address, any login | `NO [UNAVAILABLE] Too many failed logins`, then `* BYE` and close |
| `ENABLE ...` (authenticated) | `* ENABLED` / `OK ENABLE completed` |
| `NAMESPACE` | `* NAMESPACE (("" "/")) NIL NIL` / `OK NAMESPACE completed` |
| `LIST ref pattern` | one `* LIST (<attrs>) "/" <name>` per entry, name = `ImapString.Quote(ModifiedUtf7.Encode(name))`; `OK LIST completed` |
| `LSUB ref pattern` | same entries as `* LSUB` (every mailbox is subscribed) |
| `SUBSCRIBE name` | `OK SUBSCRIBE completed` if the mailbox exists, else `NO [NONEXISTENT] No such mailbox` |
| `UNSUBSCRIBE name` | `NO [CANNOT] Subscriptions are fixed` |
| authenticated-only command before login | `BAD Not authenticated` |
| `LOGIN`/`AUTHENTICATE` after login | `BAD Already authenticated` |
| anything else | `BAD Unknown or unsupported command` |
| non-fatal parse error | `<tag or *> BAD <message>`; session continues |
| fatal parse error, pre-auth command count over `PreAuthCommands`, or timeout | `* BYE <reason>`, close |

**Login rules:**
- Username is split on the first `+`. The part before must equal `config.Username` (ordinal, case-insensitive).
- No suffix: allowed only when `config.UnifiedLogin` is true → unified scope.
- Suffix: `MailboxNamespace.ResolveAccountId(suffix)` must return an account.
- The password must `Verify`. If the matched app password has an `AccountScope`, the session is forced to that account; a login whose suffix names a *different* account fails. A scoped password with no suffix yields that account's single-account scope.
- Every failure — wrong user, wrong suffix, wrong password — produces the identical delayed `NO [AUTHENTICATIONFAILED]` and one `RecordFailure`. Success calls `RecordSuccess` and `RecordUse`.
- Log lines contain the remote address, the outcome and the app-password **id**; never the username argument, secret or raw command.
- After login the reader limits switch to the post-auth values and the idle timeout to `PostAuthTimeout`.

- [ ] **Step 1: Write the failing tests.** Harness: a duplex in-memory stream pair (`System.IO.Pipelines` `Pipe` ×2 wrapped as a `Stream`) in `tests/.../DuplexStream.cs`; helper `Client` with `SendAsync(string)` and `ReadUntilTaggedAsync(tag)` returning the lines. `FakeTime` drives the failure delay and timeouts. Fixture accounts as in Task 5.

```csharp
[Fact] public async Task Greeting_AdvertisesExactCapabilities() =>
    Assert.Equal($"* OK [CAPABILITY {ImapSession.Capabilities}] IMAP ready", await C.ReadLineAsync());

[Fact] public async Task Capabilities_DoNotAdvertiseUnimplementedExtensions()
{
    foreach (var x in new[] { "STARTTLS", "IDLE", "UIDPLUS", "MOVE", "CONDSTORE", "LOGINDISABLED" })
        Assert.DoesNotContain(x, ImapSession.Capabilities.Split(' '));
}

[Fact] public async Task Login_Unified_ThenList()
{
    await C.Login("mail", Secret);
    var lines = await C.Cmd("a2 LIST \"\" \"%\"");
    Assert.Contains("* LIST (\\HasNoChildren) \"/\" \"INBOX\"", lines);
    Assert.Contains("* LIST (\\Noselect \\HasChildren) \"/\" \"Work\"", lines);
    Assert.Equal("a2 OK LIST completed", lines[^1]);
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

[Fact] public async Task List_EmptyPattern_ReturnsDelimiter()
{
    await C.Login("mail", Secret);
    Assert.Contains("* LIST (\\Noselect) \"/\" \"\"", await C.Cmd("a2 LIST \"\" \"\""));
}

[Theory]
[InlineData("mail", "aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa")]   // wrong password
[InlineData("root", null)]                                         // wrong user, right password
[InlineData("mail+nosuch", null)]                                  // unknown account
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

[Fact] public async Task UnifiedLoginDisabled_RejectsBareUsername()
{
    Config.UnifiedLogin = false;
    Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", (await C.Cmd("a1 LOGIN mail " + Secret, advance: LoginThrottle.FailureDelay))[^1]);
}

[Fact] public async Task ScopedPassword_CannotOpenAnotherAccount()
{
    var scoped = Passwords.Create("Phone", accountScope: "Work").Secret;
    Assert.StartsWith("a1 NO", (await C.Cmd("a1 LOGIN mail+personal " + scoped, advance: LoginThrottle.FailureDelay))[^1]);
}

[Fact] public async Task ScopedPassword_WithBareUsername_GetsItsAccountOnly()
{
    var scoped = Passwords.Create("Phone", accountScope: "Work").Secret;
    await C.Login("mail", scoped);
    Assert.DoesNotContain(await C.Cmd("a2 LIST \"\" \"*\""), l => l.Contains("Personal"));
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

[Fact] public async Task AuthenticatePlain_Cancelled()
{
    await C.SendAsync("a1 AUTHENTICATE PLAIN"); await C.ReadLineAsync(); await C.SendAsync("*");
    Assert.Equal("a1 BAD AUTHENTICATE cancelled", (await C.ReadUntilTaggedAsync("a1"))[^1]);
}

[Fact] public async Task AuthenticatePlain_InvalidBase64_FailsLikeBadPassword() =>
    Assert.StartsWith("a1 NO [AUTHENTICATIONFAILED]", (await C.Cmd("a1 AUTHENTICATE PLAIN !!!!", advance: LoginThrottle.FailureDelay))[^1]);

[Fact] public async Task FiveFailures_LockOutAndDisconnect()
{
    for (var i = 0; i < 5; i++) Throttle.RecordFailure(Remote);
    var lines = await C.Cmd("a1 LOGIN mail " + Secret);
    Assert.Equal("a1 NO [UNAVAILABLE] Too many failed logins", lines[^1]);
    Assert.True(await C.IsClosedAsync());
}

[Fact] public async Task ListBeforeLogin_IsRejected() =>
    Assert.Equal("a1 BAD Not authenticated", (await C.Cmd("a1 LIST \"\" \"*\""))[^1]);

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

[Fact] public async Task TooManyPreAuthCommands_Disconnects()
{
    for (var i = 0; i < SessionLimits.PreAuthCommands; i++) await C.Cmd($"n{i} NOOP");
    await C.SendAsync("x NOOP");
    Assert.StartsWith("* BYE", await C.ReadLineAsync());
    Assert.True(await C.IsClosedAsync());
}

[Fact] public async Task PreAuthTimeout_Disconnects()
{
    Time.Advance(SessionLimits.PreAuthTimeout + TimeSpan.FromSeconds(1));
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

[Fact] public async Task Logs_NeverContainSecretOrLoginArguments()
{
    await C.Cmd("a1 LOGIN mail wrong-secret-value", advance: LoginThrottle.FailureDelay);
    await C.Login("mail", Secret);
    Assert.DoesNotContain(Logger.Messages, m => m.Contains(Secret) || m.Contains("wrong-secret-value"));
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
}
```

- [ ] **Step 2: Run** `--filter ImapSessionTests` — expected: compile failure.
- [ ] **Step 3: Implement** `ImapSession`. One command at a time; the failure delay and timeouts use `time` so the tests can drive them.
- [ ] **Step 4: Run** — expected: all pass.
- [ ] **Step 5: Commit** — `feat(imap-server): session with login, namespace and LIST`

---

### Task 7: TLS host, leader gating, end-to-end

**Files:**
- Create: `Hosting/CertificateProvider.cs`, `Hosting/ImapServerHost.cs`
- Modify: `src/AwesomeImapMcp.McpServer/Program.cs` (register services and hosted service next to `HttpMcpTransportHost`; add a banner line `IMAP server: imaps://<address>:<port>` when enabled)
- Test: `CertificateProviderTests.cs`, `ImapServerHostTests.cs`

**Interfaces:**
- Produces:

```csharp
public sealed class CertificateProvider(ImapServerConfig config, ILogger<CertificateProvider> logger)
{
    public bool HasConfiguredCertificate { get; }      // both paths set
    public X509Certificate2 GetCurrent();               // reloads when either file's last-write time changed
}

public sealed class ImapServerHost(AppConfig config, IInstanceCoordinator coordinator, CertificateProvider certs,
    AppPasswordStore passwords, LoginThrottle throttle, MailboxNamespace mailboxes,
    TimeProvider time, ILogger<ImapServerHost> logger) : BackgroundService
{
    public int? BoundPort { get; }        // null while not listening; the real port when config port is 0
    public int ActiveSessions { get; }
}
```

**Decisions:**
- `enabled: false` → `ExecuteAsync` returns immediately.
- Leadership is polled every 5 s. Becoming leader starts the listener; losing leadership stops it and cancels every session.
- Non-loopback bind with no configured certificate → log an error naming `imap_server.cert_path`/`key_path`, never listen. The app keeps running.
- Loopback bind with no certificate → self-signed certificate (RSA 2048, CN `localhost`, SANs `localhost`, `127.0.0.1`, `::1`, valid 1 year) generated in memory, with a warning that the listener is in local-test mode.
- Loopback binds both `127.0.0.1` and `::1`; a failure to bind `::1` is tolerated.
- `SslStream` server options: TLS 1.2 and 1.3 only, no client certificate, 10 s handshake timeout. A failed handshake is logged at debug and dropped.
- Reload failure (unreadable or invalid PEM) keeps the last good certificate and logs an error once per change.
- Over `MaxSessions` total or `SessionLimits.MaxSessionsPerAddress` per address: after the handshake send `* BYE Too many connections` and close.
- A bind failure retries with the backoff pattern used by `HttpMcpTransportHost`.
- An exception in one session is logged and never stops the accept loop; the session count is decremented in `finally`.

- [ ] **Step 1: Write the failing tests.** `CertificateProviderTests` generate PEM pairs into a temp dir with `CertificateRequest`. `ImapServerHostTests` start the host on port 0 with a fake `IInstanceCoordinator` whose `IsLeader` is settable, then connect with MailKit (`ImapClient`, `ServerCertificateValidationCallback = (_,_,_,_) => true`, `SecureSocketOptions.SslOnConnect`).

```csharp
// CertificateProviderTests
[Fact] public void LoadsConfiguredPem() => Assert.Equal("CN=one.example.test", New(pem1).GetCurrent().Subject);

[Fact] public void ReloadsWhenFilesChange()
{
    var p = New(pem1); p.GetCurrent(); Overwrite(pem2);
    Assert.Equal("CN=two.example.test", p.GetCurrent().Subject);
}

[Fact] public void GarbageDuringRenewal_KeepsLastGoodCertificate()
{
    var p = New(pem1); p.GetCurrent(); File.WriteAllText(CertPath, "not a certificate");
    Assert.Equal("CN=one.example.test", p.GetCurrent().Subject);
    Assert.Single(Logger.Errors);
    p.GetCurrent();
    Assert.Single(Logger.Errors);      // logged once per change, not per connection
}

[Fact] public void NoPaths_GivesSelfSignedLocalhost()
{
    var p = New(null);
    Assert.False(p.HasConfiguredCertificate);
    Assert.Contains("localhost", p.GetCurrent().Subject);
}

// ImapServerHostTests
[Fact] public async Task Disabled_NeverListens()
{ Config.ImapServer.Enabled = false; await StartAsync(); Assert.Null(Host.BoundPort); }

[Fact] public async Task MailKit_LogsInAndListsFolders()
{
    await StartAsync();
    using var c = await ConnectAsync();
    await c.AuthenticateAsync("mail", Secret);
    var names = (await c.GetFoldersAsync(c.PersonalNamespaces[0], subscribedOnly: false)).Select(f => f.FullName);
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

[Fact] public async Task NotLeader_DoesNotListen_ThenListensAfterPromotion_ThenStopsAfterDemotion()
{
    Coordinator.IsLeader = false; await StartAsync();
    Assert.Null(Host.BoundPort);
    Coordinator.IsLeader = true;  await WaitUntil(() => Host.BoundPort is not null);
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
    var ssl = new SslStream(tcp.GetStream(), false, (_,_,_,_) => true); await ssl.AuthenticateAsClientAsync("localhost");
    await ssl.WriteAsync("a1 LOGIN {50+}\r\npart"u8.ToArray()); tcp.Client.Close(0);   // RST
    await WaitUntil(() => Host.ActiveSessions == 0);
    using var c = await ConnectAsync(); await c.AuthenticateAsync("mail", Secret);
}
```

- [ ] **Step 2: Run** `--filter "CertificateProviderTests|ImapServerHostTests"` — expected: compile failure.
- [ ] **Step 3: Implement** `CertificateProvider` and `ImapServerHost`; register `TimeProvider.System`, `AppPasswordStore`, `LoginThrottle`, `MailboxNamespace`, `CertificateProvider` and the hosted service in `Program.cs`.
- [ ] **Step 4: Run** the filter — expected: all pass. Then `dotnet build && dotnet test` — expected: whole suite passes with no warnings.
- [ ] **Step 5: Commit** — `feat(imap-server): TLS listener gated on leadership`

---

### Task 8: CLI for app passwords, docs

**Files:**
- Create: `src/AwesomeImapMcp.ImapServer/Auth/AppPasswordCli.cs`
- Modify: `src/AwesomeImapMcp.McpServer/Program.cs`, `config.example.json`, `README.md`, `SECURITY.md`
- Test: `AppPasswordCliTests.cs`

**Interfaces:**
- Produces: `public static class AppPasswordCli { public static int? TryRun(string[] args, AppPasswordStore store, Func<string, bool> accountExists, TextWriter output); }` — returns an exit code when it handled a flag, `null` otherwise. `Program.cs` calls it right after the accounts store and `AccountRepository` exist, passing `name => accountRepo.GetByName(name) is not null`, and exits with the code before any host starts.

**Flags:**
- `--imap-add-password <device> [--imap-account <name>] [--imap-read-only]` → prints the id, the secret once, and the line `This password is shown only once.`; exit 0. Empty device name → message on output, exit 2. `--imap-account` naming no existing account → exit 2.
- `--imap-list-passwords` → one line per entry: id, device, scope or `all accounts`, `read-only` when set, created, last used and address or `never`. Never prints secrets or hashes. Exit 0.
- `--imap-revoke-password <id>` → `Revoked <id>` exit 0, or `No app password with id <id>` exit 1.

(The dashboard UI for this arrives in plan 7; until then the CLI is the only way to create one. The read-only flag is stored now and enforced when writes arrive in plan 4.)

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Add_PrintsSecretOnce_AndItVerifies()
{
    var o = new StringWriter();
    Assert.Equal(0, Run(["--imap-add-password", "Laptop"], o));
    var secret = Regex.Match(o.ToString(), "([a-z2-7]{4}-){7}[a-z2-7]{4}").Value;
    Assert.NotEmpty(secret);
    Assert.Contains("shown only once", o.ToString());
    Assert.Equal("Laptop", Store.Verify(secret)!.DeviceName);
}

[Fact] public void Add_WithAccountAndReadOnly()
{
    Run(["--imap-add-password", "Phone", "--imap-account", "Work", "--imap-read-only"], new StringWriter());
    var e = Store.List().Single();
    Assert.Equal(("Work", true), (e.AccountScope, e.ReadOnly));
}

[Fact] public void Add_EmptyDevice_ExitsTwo() => Assert.Equal(2, Run(["--imap-add-password", ""], new StringWriter()));
[Fact] public void Add_UnknownAccount_ExitsTwo_AndCreatesNothing()
{ Assert.Equal(2, Run(["--imap-add-password", "X", "--imap-account", "Nope"], new StringWriter())); Assert.Empty(Store.List()); }

[Fact] public void List_ShowsEntriesWithoutSecrets()
{
    var p = Store.Create("Laptop"); var o = new StringWriter();
    Assert.Equal(0, Run(["--imap-list-passwords"], o));
    Assert.Contains(p.Id, o.ToString()); Assert.Contains("Laptop", o.ToString()); Assert.Contains("never", o.ToString());
    Assert.DoesNotContain(p.Secret, o.ToString());
}

[Fact] public void Revoke_KnownAndUnknown()
{
    var p = Store.Create("Laptop");
    Assert.Equal(0, Run(["--imap-revoke-password", p.Id], new StringWriter()));
    Assert.Equal(1, Run(["--imap-revoke-password", p.Id], new StringWriter()));
}

[Fact] public void NoImapFlags_ReturnsNull() => Assert.Null(Run(["--transport", "http"], new StringWriter()));
```

In these tests `Run(args, output)` is a local helper calling `AppPasswordCli.TryRun(args, Store, name => name == "Work", output)`.

- [ ] **Step 2: Run** `--filter AppPasswordCliTests` — expected: compile failure.
- [ ] **Step 3: Implement** `AppPasswordCli` and the `Program.cs` call.
- [ ] **Step 4: Update docs.** `config.example.json`: add the `imap_server` block from spec §7 with `enabled: false`. `README.md`: a short "IMAP server (preview)" section — what works in this release (login and folder list only; mail apps will show folders but no messages yet), how to enable, how to create a password, the client settings (host, port 993, SSL/TLS, username `mail` or `mail+<account>`). `SECURITY.md`: the listener's threat model — TLS only, app passwords hashed, lockout, the refusal to bind publicly without a certificate.
- [ ] **Step 5: Run** `dotnet build && dotnet test && (cd dashboard/client && npm run build)` — expected: everything passes.
- [ ] **Step 6: Manual check.** Start with `enabled: true` on loopback, create a password, then:

```bash
openssl s_client -connect localhost:993 -quiet
```

Type `a1 LOGIN mail <secret>` then `a2 LIST "" "*"` — expected: the real folder tree of the configured accounts, then `a2 OK LIST completed`. Record the result in the PR description (folder names redacted).

- [ ] **Step 7: Commit** — `feat(imap-server): app-password CLI and docs` — then push the branch and open the PR.
