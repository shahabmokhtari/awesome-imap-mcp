namespace AwesomeImapMcp.ImapServer.Auth;

/// <summary>
/// One-shot command-line flags for managing IMAP app passwords. Handled before any host starts.
/// Output never contains a stored hash or salt; the secret is printed once, by the add command.
/// </summary>
public static class AppPasswordCli
{
    private const string AddFlag = "--imap-add-password";
    private const string ListFlag = "--imap-list-passwords";
    private const string RevokeFlag = "--imap-revoke-password";
    private const string AccountFlag = "--imap-account";
    private const string ReadOnlyFlag = "--imap-read-only";

    /// <summary>Returns an exit code when a flag was handled, <c>null</c> when none was present.</summary>
    public static int? TryRun(string[] args, AppPasswordStore store, Func<string, bool> accountExists, TextWriter output)
    {
        if (args.Contains(AddFlag)) return Add(args, store, accountExists, output);
        if (args.Contains(ListFlag)) return List(store, output);
        if (args.Contains(RevokeFlag)) return Revoke(args, store, output);
        return null;
    }

    private static int Add(string[] args, AppPasswordStore store, Func<string, bool> accountExists, TextWriter output)
    {
        var device = ValueAfter(args, AddFlag)?.Trim();
        if (string.IsNullOrEmpty(device))
        {
            output.WriteLine($"{AddFlag} needs a device name, for example: {AddFlag} \"Laptop\"");
            return 2;
        }

        string? account = null;
        if (args.Contains(AccountFlag))
        {
            account = ValueAfter(args, AccountFlag)?.Trim();
            if (string.IsNullOrEmpty(account) || !accountExists(account))
            {
                output.WriteLine($"No account named '{account}'. {AccountFlag} must name a configured account.");
                return 2;
            }
        }

        var readOnly = args.Contains(ReadOnlyFlag);
        var created = store.Create(device, account, readOnly);
        output.WriteLine($"Created app password {created.Id} for '{device}'.");
        output.WriteLine($"Scope: {account ?? "all accounts"}{(readOnly ? " (read-only)" : "")}");
        output.WriteLine($"Password: {created.Secret}");
        output.WriteLine("This password is shown only once.");
        return 0;
    }

    private static int List(AppPasswordStore store, TextWriter output)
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
            output.WriteLine(string.Join("  ", new[]
            {
                e.Id,
                e.DeviceName,
                e.AccountScope ?? "all accounts",
                e.ReadOnly ? "read-only" : null,
                $"created {e.CreatedAt}",
                $"last used {lastUsed}",
            }.Where(p => p is not null)));
        }
        return 0;
    }

    private static int Revoke(string[] args, AppPasswordStore store, TextWriter output)
    {
        var id = ValueAfter(args, RevokeFlag)?.Trim();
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

    /// <summary>The argument following <paramref name="flag"/>, or null when absent or itself a flag.</summary>
    private static string? ValueAfter(string[] args, string flag)
    {
        var i = Array.IndexOf(args, flag);
        if (i < 0 || i + 1 >= args.Length) return null;
        var value = args[i + 1];
        return value.StartsWith("--", StringComparison.Ordinal) ? null : value;
    }
}
