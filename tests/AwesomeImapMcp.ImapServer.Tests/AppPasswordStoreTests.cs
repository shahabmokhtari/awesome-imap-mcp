using AwesomeImapMcp.ImapServer.Auth;

namespace AwesomeImapMcp.ImapServer.Tests;

public class AppPasswordStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pw_test_").FullName;
    private readonly FakeTime _time = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
    private CapturingLogger<AppPasswordStore> Logger { get; } = new();
    private string FilePath => Path.Combine(_dir, "imap-app-passwords.json");
    private AppPasswordStore New() => new(FilePath, _time, Logger);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    [Fact] public void PathBesideAccounts_IsASiblingOfAccountsJson() =>
        Assert.Equal(Path.Combine(_dir, "imap-app-passwords.json"),
            AppPasswordStore.PathBesideAccounts(Path.Combine(_dir, "accounts.json")));

    [Fact] public void Create_ReturnsGroupedBase32Secret()
    {
        var p = New().Create("Laptop");
        Assert.Matches("^([a-z2-7]{4}-){7}[a-z2-7]{4}$", p.Secret);
        Assert.Matches("^[0-9a-f]{8}$", p.Id);
    }

    [Fact] public void Create_WritesItsOwnFile_WithTheEntryArray()
    {
        New().Create("Laptop");
        var json = File.ReadAllText(FilePath);
        Assert.Contains("\"imap_app_passwords\"", json);
        Assert.Contains("\"device_name\"", json);
        Assert.Contains("Laptop", json);
    }

    [Fact] public void Verify_AcceptsSecretIgnoringDashesSpacesAndCase()
    {
        var s = New(); var p = s.Create("Laptop");
        Assert.Equal(p.Id, s.Verify(p.Secret)!.Id);
        Assert.Equal(p.Id, s.Verify(p.Secret.Replace("-", " ").ToUpperInvariant())!.Id);
    }

    [Fact] public void Verify_RejectsWrongEmptyAndNull()
    {
        var s = New(); s.Create("Laptop");
        Assert.Null(s.Verify("aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa-aaaa"));
        Assert.Null(s.Verify(""));
        Assert.Null(s.Verify(null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_WithoutDeviceName_Throws(string? device)
    {
        Assert.Throws<ArgumentException>(() => New().Create(device!));
        Assert.False(File.Exists(FilePath));
    }

    [Fact] public void Create_RegeneratesAnIdThatCollides()
    {
        var ids = new Queue<string>(["0badc0de", "0badc0de", "feedface"]);
        var s = new AppPasswordStore(FilePath, _time, Logger) { NewId = () => ids.Dequeue() };
        Assert.Equal("0badc0de", s.Create("Laptop").Id);
        Assert.Equal("feedface", s.Create("Phone").Id);
        Assert.Equal(2, s.List().Select(e => e.Id).Distinct().Count());
    }

    [Fact] public void SecretIsNotStored()
    {
        var s = New(); var p = s.Create("Laptop");
        var file = File.ReadAllText(FilePath);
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
        var p = New().Create("Phone", accountScopeId: "a1", readOnly: true);
        var info = New().Verify(p.Secret)!;
        Assert.Equal("a1", info.AccountScopeId);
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

    // --- Two instances on one file: A stands for the running server, B for the CLI. ---

    [Fact] public void RevokeOnB_IsSeenByA_AndARecordUseDoesNotBringTheEntryBack()
    {
        var a = New(); var b = New();
        var p = a.Create("Laptop");
        Assert.NotNull(a.Verify(p.Secret));

        Assert.True(b.Revoke(p.Id));
        Assert.Null(a.Verify(p.Secret));

        _time.Advance(TimeSpan.FromMinutes(5));
        a.RecordUse(p.Id, "192.0.2.1");
        Assert.Empty(b.List());
        Assert.Null(New().Verify(p.Secret));
    }

    [Fact] public void CreateOnB_VerifiesOnA()
    {
        var a = New(); var b = New();
        a.Create("Laptop");
        Assert.Single(a.List());
        var p = b.Create("Phone");
        Assert.Equal(p.Id, a.Verify(p.Secret)!.Id);
    }

    [Fact] public void RecordUseOnA_IsVisibleOnB_AndBsOtherEntriesSurvive()
    {
        var a = New(); var b = New();
        var laptop = a.Create("Laptop");
        var phone = b.Create("Phone");
        var tablet = b.Create("Tablet");

        a.RecordUse(laptop.Id, "192.0.2.7");

        var listed = b.List().ToDictionary(e => e.Id);
        Assert.Equal(3, listed.Count);
        Assert.Equal("192.0.2.7", listed[laptop.Id].LastUsedAddress);
        Assert.NotNull(listed[laptop.Id].LastUsedAt);
        Assert.Contains(phone.Id, listed.Keys);
        Assert.Contains(tablet.Id, listed.Keys);
    }

    [Fact] public void CorruptFile_FailsClosed_RefusesWrites_AndIsLeftUntouched()
    {
        var s = New(); var p = s.Create("Laptop");
        File.WriteAllText(FilePath, "{ \"imap_app_passwords\": [ { broken");
        var before = File.ReadAllBytes(FilePath);

        Assert.Null(s.Verify(p.Secret));
        Assert.Empty(s.List());
        Assert.Throws<InvalidOperationException>(() => s.Create("Phone"));
        Assert.Throws<InvalidOperationException>(() => s.Revoke(p.Id));
        Assert.Equal(before, File.ReadAllBytes(FilePath));
        Assert.Single(Logger.Errors);          // once per file state, not once per call
        Assert.DoesNotContain(Logger.Messages, m => m.Contains(p.Secret));
    }

    [Fact] public void CorruptFile_RecordUseThrows_AndLeavesTheFileUntouched()
    {
        var s = New(); var p = s.Create("Laptop");
        File.WriteAllText(FilePath, "not json");
        var before = File.ReadAllBytes(FilePath);
        Assert.Throws<InvalidOperationException>(() => s.RecordUse(p.Id, "192.0.2.1"));
        Assert.Equal(before, File.ReadAllBytes(FilePath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("{ \"imap_app_passwords\": null }")]
    public void MissingEmptyOrNullList_IsEmpty_AndWritable(string? content)
    {
        if (content is not null) File.WriteAllText(FilePath, content);
        var s = New();
        Assert.Empty(s.List());
        var p = s.Create("Laptop");
        Assert.NotNull(s.Verify(p.Secret));
        Assert.Empty(Logger.Errors);
    }

    [Fact] public void File_IsOwnerOnly_AfterCreateAndEveryReplace()
    {
        if (OperatingSystem.IsWindows()) return;   // POSIX permissions only
        var s = New(); var p = s.Create("Laptop");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
        s.Create("Phone");
        s.RecordUse(p.Id, "192.0.2.1");
        s.Revoke(p.Id);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
        Assert.Single(Directory.GetFiles(_dir));   // no temp files left behind
    }
}
