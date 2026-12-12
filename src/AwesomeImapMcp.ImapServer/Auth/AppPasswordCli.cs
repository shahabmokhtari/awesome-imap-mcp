namespace AwesomeImapMcp.ImapServer.Auth;

/// <summary>
/// One-shot command-line flags for managing IMAP app passwords. Handled before any host starts.
/// Output never contains a stored hash or salt; the secret is printed once, by the add command.
/// Values may follow a flag as the next argument or after <c>=</c> (<c>--imap-account=Work</c>).
/// </summary>
public static class AppPasswordCli
{
    private const string Prefix = "--imap-";
    private const string AddFlag = "--imap-add-password";
    private const string ListFlag = "--imap-list-passwords";
    private const string RevokeFlag = "--imap-revoke-password";
    private const string AccountFlag = "--imap-account";
    private const string ReadOnlyFlag = "--imap-read-only";

    private const string Usage =
        "Usage:\n" +
        $"  {AddFlag} <device> [{AccountFlag} <name>] [{ReadOnlyFlag}]\n" +
        $"  {ListFlag}\n" +
        $"  {RevokeFlag} <id>";

    /// <summary>
    /// Returns an exit code when an <c>--imap-</c> flag was present, <c>null</c> when none was.
    /// </summary>
    /// <param name="resolveAccountId">Maps an account name to its id, or null when no such account is exposed.</param>
    /// <param name="accountName">Maps an account id to its current name, or null when it no longer exists.</param>
    public static int? TryRun(string[] args, AppPasswordStore store, Func<string, string?> resolveAccountId,
        Func<string, string?> accountName, TextWriter output)
    {
        if (!args.Any(a => a.StartsWith(Prefix, StringComparison.Ordinal))) return null;
        if (!TryParse(args, out var flags))
        {
            output.WriteLine(Usage);
            return 2;
        }

        if (!flags.ContainsKey(AddFlag) && (flags.ContainsKey(AccountFlag) || flags.ContainsKey(ReadOnlyFlag)))
        {
            output.WriteLine($"{AccountFlag} and {ReadOnlyFlag} are only valid with {AddFlag}.");
            output.WriteLine(Usage);
            return 2;
        }

        try
        {
            if (flags.ContainsKey(AddFlag)) return Add(flags, store, resolveAccountId, output);
            if (flags.ContainsKey(ListFlag)) return List(store, accountName, output);
            return Revoke(flags[RevokeFlag], store, output);
        }
        catch (InvalidOperationException ex)
        {
            // The store refuses to overwrite a password file it cannot parse; the message names the file.
            output.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Collects every <c>--imap-</c> flag and its value (null when it has none). False for an unknown
    /// <c>--imap-</c> flag, or a value given to a flag that takes none.
    /// </summary>
    private static bool TryParse(string[] args, out Dictionary<string, string?> flags)
    {
        flags = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith(Prefix, StringComparison.Ordinal)) continue;
            var eq = args[i].IndexOf('=');
            var name = eq < 0 ? args[i] : args[i][..eq];
            var inline = eq < 0 ? null : args[i][(eq + 1)..];
            switch (name)
            {
                case AddFlag or RevokeFlag or AccountFlag:
                    if (inline is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        inline = args[++i];
                    flags[name] = inline;
                    break;
                case ListFlag or ReadOnlyFlag when inline is null:
                    flags[name] = null;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    private static int Add(Dictionary<string, string?> flags, AppPasswordStore store,
        Func<string, string?> resolveAccountId, TextWriter output)
    {
        var device = flags[AddFlag]?.Trim();
        if (string.IsNullOrEmpty(device))
        {
            output.WriteLine($"{AddFlag} needs a device name, for example: {AddFlag} \"Laptop\"");
            return 2;
        }

        string? account = null, accountId = null;
        if (flags.TryGetValue(AccountFlag, out var accountValue))
        {
            account = accountValue?.Trim();
            if (string.IsNullOrEmpty(account) || resolveAccountId(account) is not { } id)
            {
                output.WriteLine($"No account named '{account}'. {AccountFlag} must name a configured account.");
                return 2;
            }
            accountId = id;
        }

        var readOnly = flags.ContainsKey(ReadOnlyFlag);
        var created = store.Create(device, accountId, readOnly);
        output.WriteLine($"Created app password {created.Id} for '{device}'.");
        output.WriteLine($"Scope: {(account is null ? "all accounts" : $"{account} (account id {accountId})")}{(readOnly ? " (read-only)" : "")}");
        output.WriteLine($"Password: {created.Secret}");
        output.WriteLine("This password is shown only once.");
        return 0;
    }

    private static int List(AppPasswordStore store, Func<string, string?> accountName, TextWriter output)
    {
        var entries = store.List();
        if (entries.Count == 0)
        {
            output.WriteLine("No app passwords.");
            return 0;
        }

        foreach (var e in entries)
        {
            var lastUsed = e.LastUsedAt is null ? "never" : $"{e.LastUsedAt} from {e.LastUsedAddress ?? "unknown"}";
            var scope = e.AccountScopeId is not { } id ? "all accounts" : accountName(id) ?? $"missing account {id}";
            output.WriteLine(string.Join("  ", new[]
            {
                e.Id,
                e.DeviceName,
                scope,
                e.ReadOnly ? "read-only" : null,
                $"created {e.CreatedAt}",
                $"last used {lastUsed}",
            }.Where(p => p is not null)));
        }
        return 0;
    }

    private static int Revoke(string? value, AppPasswordStore store, TextWriter output)
    {
        var id = value?.Trim();
        if (string.IsNullOrEmpty(id))
        {
            output.WriteLine($"{RevokeFlag} needs an app password id (see {ListFlag}).");
            return 2;
        }

        if (store.Revoke(id))
        {
            output.WriteLine($"Revoked {id}");
            return 0;
        }
        output.WriteLine($"No app password with id {id}");
        return 1;
    }
}
