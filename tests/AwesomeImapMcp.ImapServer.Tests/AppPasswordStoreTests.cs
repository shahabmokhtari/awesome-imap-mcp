using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.ImapServer.Auth;

namespace AwesomeImapMcp.ImapServer.Tests;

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
