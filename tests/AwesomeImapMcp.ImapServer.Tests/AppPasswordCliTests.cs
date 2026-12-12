using System.Text.RegularExpressions;
using AwesomeImapMcp.ImapServer.Auth;

namespace AwesomeImapMcp.ImapServer.Tests;

public class AppPasswordCliTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pw_cli_test_").FullName;
    private readonly FakeTime _time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
    private readonly Dictionary<string, (string Name, string CreatedAt)> _accounts = new() { ["a1"] = ("Work", "2026-01-01 00:00:00") };
    private string FilePath => Path.Combine(_dir, "imap-app-passwords.json");
    private AppPasswordStore Store { get; }

    public AppPasswordCliTests() => Store = new AppPasswordStore(FilePath, _time);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private int? Run(string[] args, StringWriter o) =>
        AppPasswordCli.TryRun(args, Store,
            name => _accounts.Where(a => a.Value.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(a => new ScopedAccount(a.Key, a.Value.CreatedAt)).FirstOrDefault(),
            scope => _accounts.TryGetValue(scope.Id, out var a) && a.CreatedAt == scope.CreatedAt ? a.Name : null, o);

    [Fact] public void Add_PrintsSecretOnce_AndItVerifies()
    {
        var o = new StringWriter();
        Assert.Equal(0, Run(["--imap-add-password", "Laptop"], o));
        var secret = Regex.Match(o.ToString(), "([a-z2-7]{4}-){7}[a-z2-7]{4}").Value;
        Assert.NotEmpty(secret);
        Assert.Single(Regex.Matches(o.ToString(), Regex.Escape(secret)));
        Assert.Contains("This password is shown only once.", o.ToString());
        Assert.Equal("Laptop", Store.Verify(secret)!.DeviceName);
    }

    [Fact] public void Add_WithAccountAndReadOnly_StoresTheAccountId()
    {
        Run(["--imap-add-password", "Phone", "--imap-account", "Work", "--imap-read-only"], new StringWriter());
        var e = Store.List().Single();
        Assert.Equal(("a1", "2026-01-01 00:00:00", true), (e.AccountScopeId, e.AccountCreatedAt, e.ReadOnly));
    }

    [Fact] public void Add_AcceptsFlagEqualsValue()
    {
        Assert.Equal(0, Run(["--imap-add-password=Phone", "--imap-account=Work"], new StringWriter()));
        var e = Store.List().Single();
        Assert.Equal(("Phone", "a1"), (e.DeviceName, e.AccountScopeId));
    }

    [Fact] public void Revoke_AcceptsFlagEqualsValue()
    {
        var p = Store.Create("Laptop");
        Assert.Equal(0, Run([$"--imap-revoke-password={p.Id}"], new StringWriter()));
        Assert.Empty(Store.List());
    }

    [Fact] public void Add_EmptyDevice_ExitsTwo() =>
        Assert.Equal(2, Run(["--imap-add-password", ""], new StringWriter()));

    [Fact] public void Add_EmptyInlineDevice_ExitsTwo() =>
        Assert.Equal(2, Run(["--imap-add-password="], new StringWriter()));

    [Fact] public void Add_MissingDevice_ExitsTwo() =>
        Assert.Equal(2, Run(["--imap-add-password"], new StringWriter()));

    [Fact] public void Add_UnknownAccount_ExitsTwo_AndCreatesNothing()
    {
        Assert.Equal(2, Run(["--imap-add-password", "X", "--imap-account", "Nope"], new StringWriter()));
        Assert.Empty(Store.List());
    }

    [Theory]
    [InlineData("--imap-bogus")]
    [InlineData("--imap-list-password")]
    [InlineData("--imap-list-passwords=yes")]
    [InlineData("--imap-read-only=true")]
    public void UnknownImapFlag_PrintsUsage_AndExitsTwo(string flag)
    {
        var o = new StringWriter();
        Assert.Equal(2, Run(["--imap-add-password", "Laptop", flag], o));
        Assert.Contains("Usage:", o.ToString());
        Assert.Empty(Store.List());
    }

    [Theory]
    [InlineData("--imap-account", "Work")]
    [InlineData("--imap-account=Work")]
    [InlineData("--imap-read-only")]
    [InlineData("--imap-read-only", "--imap-list-passwords")]
    public void AccountOrReadOnly_WithoutAdd_PrintsUsage_AndExitsTwo(params string[] args)
    {
        var o = new StringWriter();
        Assert.Equal(2, Run(args, o));
        Assert.Contains("Usage:", o.ToString());
    }

    [Fact] public void List_ShowsEntriesWithoutSecrets()
    {
        var p = Store.Create("Laptop");
        var o = new StringWriter();
        Assert.Equal(0, Run(["--imap-list-passwords"], o));
        Assert.Contains(p.Id, o.ToString());
        Assert.Contains("Laptop", o.ToString());
        Assert.Contains("all accounts", o.ToString());
        Assert.Contains("never", o.ToString());
        Assert.DoesNotContain(p.Secret, o.ToString());
    }

    [Fact] public void List_ShowsTheScopedAccountsCurrentName_AndReadOnly()
    {
        Store.Create("Phone", new ScopedAccount("a1", "2026-01-01 00:00:00"), readOnly: true);
        _accounts["a1"] = ("Office", "2026-01-01 00:00:00");   // renamed since the password was created
        var o = new StringWriter();
        Run(["--imap-list-passwords"], o);
        Assert.Contains("Office", o.ToString());
        Assert.Contains("read-only", o.ToString());
    }

    [Fact] public void List_ShowsMissingAccount_WhenTheScopeNoLongerResolves()
    {
        Store.Create("Phone", new ScopedAccount("a9", "2026-01-01 00:00:00"));
        var o = new StringWriter();
        Run(["--imap-list-passwords"], o);
        Assert.Contains("missing account a9", o.ToString());
    }

    [Fact] public void List_ShowsMissingAccount_WhenTheIdNowBelongsToANewerAccount()
    {
        Store.Create("Phone", new ScopedAccount("a1", "2026-01-01 00:00:00"));
        _accounts["a1"] = ("Work", "2026-02-01 00:00:00");   // deleted and re-added under the same id
        var o = new StringWriter();
        Run(["--imap-list-passwords"], o);
        Assert.Contains("missing account a1", o.ToString());
        Assert.DoesNotContain("Work", o.ToString());
    }

    [Theory]
    [InlineData("--imap-list-passwords")]
    [InlineData("--imap-add-password", "Laptop")]
    [InlineData("--imap-revoke-password", "0badc0de")]
    public void CorruptPasswordFile_EveryCommandPrintsOneErrorLine_AndExitsOne(params string[] args)
    {
        File.WriteAllText(FilePath, "not json");
        var o = new StringWriter();
        Assert.Equal(1, Run(args, o));
        var lines = o.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(FilePath, Assert.Single(lines));
        Assert.DoesNotContain("No app passwords", o.ToString());
        Assert.Equal("not json", File.ReadAllText(FilePath));
    }

    [Fact] public void Revoke_KnownAndUnknown()
    {
        var p = Store.Create("Laptop");
        var o = new StringWriter();
        Assert.Equal(0, Run(["--imap-revoke-password", p.Id], o));
        Assert.Contains($"Revoked {p.Id}", o.ToString());
        o = new StringWriter();
        Assert.Equal(1, Run(["--imap-revoke-password", p.Id], o));
        Assert.Contains($"No app password with id {p.Id}", o.ToString());
    }

    [Fact] public void NoImapFlags_ReturnsNull() =>
        Assert.Null(Run(["--transport", "http"], new StringWriter()));
}
