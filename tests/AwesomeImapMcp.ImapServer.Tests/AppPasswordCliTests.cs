using System.Text.RegularExpressions;
using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.ImapServer.Auth;

namespace AwesomeImapMcp.ImapServer.Tests;

public class AppPasswordCliTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"acc_{Guid.NewGuid()}.json");
    private readonly FakeTime _time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
    private AppPasswordStore Store { get; }

    public AppPasswordCliTests() => Store = new AppPasswordStore(new AccountsStore(_path), _time);
    public void Dispose() => File.Delete(_path);

    private int? Run(string[] args, StringWriter o) =>
        AppPasswordCli.TryRun(args, Store, name => name == "Work", o);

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

    [Fact] public void Add_WithAccountAndReadOnly()
    {
        Run(["--imap-add-password", "Phone", "--imap-account", "Work", "--imap-read-only"], new StringWriter());
        var e = Store.List().Single();
        Assert.Equal(("Work", true), (e.AccountScope, e.ReadOnly));
    }

    [Fact] public void Add_EmptyDevice_ExitsTwo() =>
        Assert.Equal(2, Run(["--imap-add-password", ""], new StringWriter()));

    [Fact] public void Add_MissingDevice_ExitsTwo() =>
        Assert.Equal(2, Run(["--imap-add-password"], new StringWriter()));

    [Fact] public void Add_UnknownAccount_ExitsTwo_AndCreatesNothing()
    {
        Assert.Equal(2, Run(["--imap-add-password", "X", "--imap-account", "Nope"], new StringWriter()));
        Assert.Empty(Store.List());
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

    [Fact] public void List_ShowsScopeAndReadOnly()
    {
        Store.Create("Phone", "Work", readOnly: true);
        var o = new StringWriter();
        Run(["--imap-list-passwords"], o);
        Assert.Contains("Work", o.ToString());
        Assert.Contains("read-only", o.ToString());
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
