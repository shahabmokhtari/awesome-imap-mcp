using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.Core.Database;
using AwesomeImapMcp.ImapClient.Repositories;
using AwesomeImapMcp.ImapServer.Mailboxes;

namespace AwesomeImapMcp.ImapServer.Tests;

public class MailboxNamespaceTests : IDisposable
{
    private const string WorkId = "a1", PersonalId = "a2", OffId = "a3";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"test_{Guid.NewGuid()}.db");
    private readonly string _accountsPath = Path.Combine(Path.GetTempPath(), $"test_accounts_{Guid.NewGuid()}.json");
    private readonly AccountRepository Accounts;
    private readonly FolderRepository Folders;
    private readonly MailboxNamespace Ns;
    private int _next = 10;
    private static readonly SessionScope Unified = new(null, false);

    public MailboxNamespaceTests()
    {
        var db = new AppDatabase(_dbPath);
        MigrationRunner.Migrate(db);
        Accounts = new AccountRepository(new AccountsStore(_accountsPath));
        Folders = new FolderRepository(db);
        Ns = new MailboxNamespace(Accounts, Folders);

        Add(WorkId, "Work");
        Folders.Insert(WorkId, "INBOX", "INBOX", "inbox", "/");
        Folders.Insert(WorkId, "Sent", "Sent", "sent", "/");
        Folders.Insert(WorkId, "Projects", "Projects", null, "/");
        Folders.Insert(WorkId, "Projects/Alpha", "Alpha", null, "/");

        Add(PersonalId, "Personal");
        Folders.Insert(PersonalId, "INBOX", "INBOX", "inbox", ".");
        Folders.Insert(PersonalId, "Archive.2024", "2024", null, ".");
        Folders.Insert(PersonalId, "Entwürfe", "Entwürfe", "drafts", ".");

        Add(OffId, "Off");
        Folders.Insert(OffId, "INBOX", "INBOX", "inbox", "/");
        Accounts.SetEnabled(OffId, false);
    }

    private string Add(string id, string name)
    {
        Accounts.Insert(id, name, "imap.example.test", 993, null, 587, false,
            "alice@example.test", "password", "enc", "generic", null);
        return id;
    }

    private string AddAccount(string name) => Add($"a{_next++}", name);

    public void Dispose()
    {
        foreach (var p in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm", _accountsPath })
            try { File.Delete(p); } catch { /* best effort */ }
    }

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

    [Fact] public void Attributes_AreInFixedOrder()
    {
        var l = Ns.List(Unified, "", "*").ToDictionary(e => e.Name, e => e.Attributes);
        Assert.Equal(["\\Noselect", "\\HasChildren"], l["Work"]);
        Assert.Equal(["\\HasNoChildren", "\\Sent"], l["Work/Sent"]);
        Assert.Equal(["\\HasNoChildren"], l["INBOX"]);
        Assert.Equal(["\\Noselect"], Ns.List(Unified, "", "").Single().Attributes);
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

    [Fact] public void GeneratedSuffixNames_NeverCollide()
    {
        AddAccount("work");
        AddAccount("Work (2)");
        var top = Ns.List(Unified, "", "%").Select(e => e.Name).Where(n => n != "INBOX" && n != "Personal").ToList();
        Assert.Equal(3, top.Count);
        Assert.Equal(3, top.Select(n => n.ToLowerInvariant()).Distinct().Count());
        Assert.Equal(3, top.Select(n => Ns.ResolveAccountId(n)).Distinct().Count());
        Assert.DoesNotContain(null, top.Select(n => Ns.ResolveAccountId(n)));
    }

    [Fact] public void AccountNamedInbox_DoesNotCollideWithRootInbox()
    {
        var id = AddAccount("Inbox");
        Folders.Insert(id, "Stuff", "Stuff", null, "/");
        var all = Ns.List(Unified, "", "*").ToDictionary(e => e.Name);
        Assert.Equal(["\\HasNoChildren"], all["INBOX"].Attributes);
        Assert.Null(Ns.Resolve(Unified, "INBOX")!.UpstreamPath);
        Assert.Contains("Inbox (2)", all.Keys);
        Assert.Contains("Inbox (2)/Stuff", all.Keys);
        Assert.Equal(id, Ns.ResolveAccountId("inbox (2)"));
    }

    [Fact] public void FoldersMappingToSameName_AreBothReachable()
    {
        var id = AddAccount("Dots");
        Folders.Insert(id, "a/b", null, null, ".");
        Folders.Insert(id, "a_b", null, null, ".");
        var scope = new SessionScope(id, false);
        Assert.Equal(["a_b", "a_b (2)"], Ns.List(scope, "", "*").Select(e => e.Name));
        var paths = new[] { "a_b", "a_b (2)" }.Select(n => Ns.Resolve(scope, n)!.UpstreamPath).ToList();
        Assert.Equal(["a/b", "a_b"], paths);
    }

    [Fact] public void EnabledAccountWithEmptyImapHost_IsNotExposed()
    {
        Accounts.Insert("a99", "Nohost", "", 993, null, 587, false,
            "alice@example.test", "password", "enc", "generic", null);
        Assert.DoesNotContain(Ns.List(Unified, "", "%"), e => e.Name == "Nohost");
        Assert.Null(Ns.ResolveAccountId("Nohost"));
    }

    [Fact] public void IsExposed_IsByIdAndFollowsEnabledAndHost()
    {
        Assert.True(Ns.IsExposed(WorkId));
        Assert.False(Ns.IsExposed(OffId));                 // disabled
        Assert.False(Ns.IsExposed("Work"));                // a name is not an id
        Assert.False(Ns.IsExposed("nope"));
        Accounts.Insert("a98", "Nohost", "", 993, null, 587, false,
            "alice@example.test", "password", "enc", "generic", null);
        Assert.False(Ns.IsExposed("a98"));
    }

    [Fact] public void TopLevelName_FollowsRenamesAndCaseSuffixes()
    {
        Assert.Equal("Work", Ns.TopLevelName(WorkId));
        var lower = AddAccount("work");
        Assert.Equal("work (2)", Ns.TopLevelName(lower));
        Accounts.Update(WorkId, "Office", null, null, null, null, null, null, null);
        Assert.Equal("Office", Ns.TopLevelName(WorkId));
        Assert.Equal("work", Ns.TopLevelName(lower));
        Assert.Null(Ns.TopLevelName(OffId));
    }
}
