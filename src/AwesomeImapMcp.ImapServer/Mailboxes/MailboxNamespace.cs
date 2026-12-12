using AwesomeImapMcp.ImapClient.Repositories;

namespace AwesomeImapMcp.ImapServer.Mailboxes;

/// <summary>What a session may see. <c>AccountId</c> null = unified view over all accounts.</summary>
public sealed record SessionScope(string? AccountId, bool ReadOnly);

/// <summary>One IMAP mailbox name. <c>UpstreamPath</c> null = not selectable.</summary>
public sealed record MailboxEntry(string Name, IReadOnlyList<string> Attributes,
    string? AccountId, string? UpstreamPath);

/// <summary>
/// Maps configured accounts and their cached folders to IMAP mailbox names.
/// Reads the repositories on every call; nothing is cached.
/// </summary>
public sealed class MailboxNamespace(AccountRepository accounts, FolderRepository folders)
{
    public const char Delimiter = '/';

    private const string Inbox = "INBOX";
    private const string Noselect = "\\Noselect";
    private const string HasChildren = "\\HasChildren";
    private const string HasNoChildren = "\\HasNoChildren";

    private sealed record Node(string Name, string? AccountId, string? UpstreamPath, string? Role);

    /// <summary>Resolves the login suffix (the part after the first '+') to an account id.</summary>
    public string? ResolveAccountId(string loginSuffix) =>
        ExposedAccounts().FirstOrDefault(a =>
            string.Equals(a.TopName, loginSuffix, StringComparison.OrdinalIgnoreCase)).Id;

    /// <summary>
    /// True when the account exists, is enabled and has an IMAP host, so the namespace shows it.
    /// Matched by id, never by name: names are not unique and can change.
    /// </summary>
    public bool IsExposed(string accountId) =>
        accounts.GetById(accountId) is { Enabled: true } a && !string.IsNullOrWhiteSpace(a.ImapHost);

    /// <summary>
    /// True when the account with this id is exposed and was created at <paramref name="createdAt"/>,
    /// i.e. it is the same account, not a later one that reused the id.
    /// </summary>
    public bool IsExposed(string accountId, string createdAt) =>
        accounts.GetById(accountId) is { Enabled: true } a && !string.IsNullOrWhiteSpace(a.ImapHost)
        && string.Equals(a.CreatedAt, createdAt, StringComparison.Ordinal);

    /// <summary>The account's current top-level mailbox name, or null when it is not exposed.</summary>
    public string? TopLevelName(string accountId) =>
        ExposedAccounts().FirstOrDefault(a => a.Id == accountId).TopName;

    public IReadOnlyList<MailboxEntry> List(SessionScope scope, string reference, string pattern)
    {
        if (pattern.Length == 0)
            return [new MailboxEntry("", [Noselect], null, null)];

        var full = reference + pattern;
        return Build(scope)
            .Where(e => Matches(full, e.Name))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
    }

    public MailboxEntry? Resolve(SessionScope scope, string name)
    {
        if (name.Length == 0) return null;
        var entries = Build(scope);
        if (string.Equals(name, Inbox, StringComparison.OrdinalIgnoreCase))
            name = Inbox;
        return entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
    }

    private List<(string Id, string TopName)> ExposedAccounts()
    {
        var result = new List<(string Id, string TopName)>();
        // INBOX is reserved for the unified root entry.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Inbox };
        foreach (var a in accounts.GetAll()
                     .Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.ImapHost))
                     .OrderBy(a => a.Id, StringComparer.Ordinal))
        {
            var top = a.Name.Replace('/', '_');
            var candidate = top;
            for (var n = 2; !used.Add(candidate); n++)
                candidate = $"{top} ({n})";
            result.Add((a.Id, candidate));
        }
        return result;
    }

    private List<MailboxEntry> Build(SessionScope scope)
    {
        var nodes = new List<Node>();
        var exposed = ExposedAccounts();

        if (scope.AccountId is { } only)
        {
            if (exposed.Any(a => a.Id == only))
                nodes.AddRange(AccountNodes(only, ""));
        }
        else
        {
            nodes.Add(new Node(Inbox, null, null, null));
            foreach (var (id, top) in exposed)
            {
                nodes.Add(new Node(top, id, null, null));
                nodes.AddRange(AccountNodes(id, top + Delimiter));
            }
        }

        var names = nodes.Select(n => n.Name).ToList();
        return nodes.Select(n =>
        {
            var prefix = n.Name + Delimiter;
            var hasChildren = names.Any(o => o.StartsWith(prefix, StringComparison.Ordinal));
            var attrs = new List<string>(3);
            if (n.UpstreamPath is null) attrs.Add(Noselect);
            attrs.Add(hasChildren ? HasChildren : HasNoChildren);
            if (SpecialUse(n.Role) is { } su) attrs.Add(su);
            // The unified root INBOX placeholder is selectable (plan 6), not \Noselect.
            if (n.AccountId is null) attrs.Remove(Noselect);
            return new MailboxEntry(n.Name, attrs, n.AccountId, n.UpstreamPath);
        }).ToList();
    }

    /// <summary>Folder nodes for one account, with missing intermediate levels added as unselectable.</summary>
    private IEnumerable<Node> AccountNodes(string accountId, string namePrefix)
    {
        var byName = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var f in folders.GetByAccount(accountId).OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            var segments = f.Delimiter.Length > 0
                ? f.Path.Split(f.Delimiter)
                : [f.Path];
            segments = segments.Select(s => s.Replace('/', '_')).ToArray();
            if (string.Equals(segments[0], Inbox, StringComparison.OrdinalIgnoreCase))
                segments[0] = Inbox;

            // Intermediate levels first, so a real folder row can replace its placeholder.
            for (var i = 1; i < segments.Length; i++)
            {
                var parent = namePrefix + string.Join(Delimiter, segments.Take(i));
                byName.TryAdd(parent, new Node(parent, accountId, null, null));
            }

            // A real folder replaces a placeholder of the same name; two real folders
            // mapping to one name are disambiguated by path order (first keeps the name).
            var name = namePrefix + string.Join(Delimiter, segments);
            var baseName = name;
            for (var n = 2; byName.TryGetValue(name, out var existing) && existing.UpstreamPath is not null; n++)
                name = $"{baseName} ({n})";
            byName[name] = new Node(name, accountId, f.Path, f.Role);
        }
        return byName.Values;
    }

    private static string? SpecialUse(string? role) => role?.ToLowerInvariant() switch
    {
        "sent" => "\\Sent",
        "drafts" => "\\Drafts",
        "trash" => "\\Trash",
        "spam" => "\\Junk",
        "archive" => "\\Archive",
        _ => null,
    };

    /// <summary>IMAP LIST wildcard match: '*' matches anything, '%' anything except the delimiter.</summary>
    private static bool Matches(string pattern, string name)
    {
        var ignoreCase = name == Inbox;
        var cur = new bool[name.Length + 1];
        cur[0] = true;
        foreach (var p in pattern)
        {
            var next = new bool[name.Length + 1];
            if (p is '*' or '%')
            {
                next[0] = cur[0];
                for (var i = 1; i <= name.Length; i++)
                    next[i] = cur[i] || (next[i - 1] && (p == '*' || name[i - 1] != Delimiter));
            }
            else
            {
                for (var i = 1; i <= name.Length; i++)
                    next[i] = cur[i - 1] && (name[i - 1] == p
                        || (ignoreCase && char.ToUpperInvariant(name[i - 1]) == char.ToUpperInvariant(p)));
            }
            cur = next;
        }
        return cur[name.Length];
    }
}
