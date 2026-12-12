using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace AwesomeImapMcp.ImapServer.Auth;

public sealed record CreatedAppPassword(string Id, string Secret);

/// <summary>What an app password grants. <c>AccountScopeId</c> is an account id; null = every account.</summary>
public sealed record AppPasswordInfo(string Id, string DeviceName, string? AccountScopeId, bool ReadOnly,
    string CreatedAt, string? LastUsedAt, string? LastUsedAddress);

/// <summary>One stored app password. Only a salted hash of the secret is kept.</summary>
internal sealed class AppPasswordEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("device_name")] public string DeviceName { get; set; } = string.Empty;
    [JsonPropertyName("salt")] public string Salt { get; set; } = string.Empty;
    [JsonPropertyName("hash")] public string Hash { get; set; } = string.Empty;
    /// <summary>The id of the one account this password opens; null = every account.</summary>
    [JsonPropertyName("account_scope")] public string? AccountScope { get; set; }
    [JsonPropertyName("read_only")] public bool ReadOnly { get; set; }
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = string.Empty;
    [JsonPropertyName("last_used_at")] public string? LastUsedAt { get; set; }
    [JsonPropertyName("last_used_address")] public string? LastUsedAddress { get; set; }
}

internal sealed class AppPasswordFile
{
    [JsonPropertyName("imap_app_passwords")] public List<AppPasswordEntry?>? ImapAppPasswords { get; set; }
}

/// <summary>
/// Per-device app passwords for the IMAP server front-end, kept in their own file
/// (<c>imap-app-passwords.json</c> beside accounts.json) so no other writer can drop them.
/// Only a salted SHA-256 hash is stored; the secret is shown once at creation. A fast hash is
/// deliberate: the secret carries 160 bits of entropy and mail apps log in on every connection.
/// <para>
/// Several processes may use the file at once (the running server and the CLI). Reads reload
/// whenever the file's write time or length changed; writes always reload first, apply the change
/// and replace the file atomically, owner-only on Unix. A file that cannot be parsed reads as empty
/// (every login fails) and is never overwritten.
/// </para>
/// </summary>
public sealed class AppPasswordStore(string filePath, TimeProvider time, ILogger? logger = null)
{
    public const string FileName = "imap-app-passwords.json";

    private const int SecretBytes = 20;
    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private static readonly TimeSpan UseWriteInterval = TimeSpan.FromMinutes(1);

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly object _gate = new();
    private List<AppPasswordEntry> _entries = [];
    private FileStamp? _stamp;          // null until the first load
    private FileStamp? _corruptStamp;   // the file state last found unreadable (logged once)

    private readonly record struct FileStamp(bool Exists, DateTime LastWriteUtc, long Length);

    /// <summary>The app-password file that sits beside the given accounts.json.</summary>
    public static string PathBesideAccounts(string accountsPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(accountsPath))!, FileName);

    /// <summary>Id generator; replaceable so tests can force a collision.</summary>
    internal Func<string> NewId { get; init; } = () => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

    public CreatedAppPassword Create(string deviceName, string? accountScopeId = null, bool readOnly = false)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            throw new ArgumentException("A device name is required.", nameof(deviceName));

        var secretBytes = RandomNumberGenerator.GetBytes(SecretBytes);
        var salt = RandomNumberGenerator.GetBytes(16);
        string id = "";
        Mutate(entries =>
        {
            do id = NewId(); while (entries.Any(e => e.Id == id));
            entries.Add(new AppPasswordEntry
            {
                Id = id,
                DeviceName = deviceName,
                Salt = Convert.ToBase64String(salt),
                Hash = Convert.ToBase64String(Hash(salt, secretBytes)),
                AccountScope = accountScopeId,
                ReadOnly = readOnly,
                CreatedAt = Timestamp(),
            });
            return true;
        });
        return new CreatedAppPassword(id, FormatSecret(secretBytes));
    }

    public AppPasswordInfo? Verify(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return null;
        var secretBytes = ParseSecret(secret);
        if (secretBytes is null) return null;

        AppPasswordInfo? match = null;
        // Check every entry (no early exit) so timing does not reveal which entry matched.
        foreach (var e in Snapshot())
        {
            byte[] salt, expected;
            try
            {
                salt = Convert.FromBase64String(e.Salt);
                expected = Convert.FromBase64String(e.Hash);
            }
            catch (FormatException)
            {
                continue;
            }

            if (CryptographicOperations.FixedTimeEquals(Hash(salt, secretBytes), expected))
                match ??= ToInfo(e);
        }
        return match;
    }

    public IReadOnlyList<AppPasswordInfo> List() => Snapshot().Select(ToInfo).ToList();

    public bool Revoke(string id)
    {
        var removed = false;
        Mutate(entries =>
        {
            removed = entries.RemoveAll(e => e.Id == id) > 0;
            return removed;
        });
        return removed;
    }

    public void RecordUse(string id, string remoteAddress)
    {
        var now = time.GetUtcNow();
        // Writes at most once a minute per password; the reload happens either way.
        Mutate(entries =>
        {
            var current = entries.FirstOrDefault(e => e.Id == id);
            if (!IsDue(current, now)) return false;   // revoked meanwhile, or recorded by another writer
            current!.LastUsedAt = Timestamp();
            current.LastUsedAddress = remoteAddress;
            return true;
        });
    }

    /// <summary>The current entries, reloaded first when the file changed since the last look.</summary>
    private List<AppPasswordEntry> Snapshot()
    {
        lock (_gate)
        {
            var stamp = ReadStamp();
            if (_stamp != stamp)
            {
                // An unreadable file reads as empty: every login fails rather than trusting stale data.
                _entries = TryLoad(stamp, out var loaded) ? loaded : [];
                _stamp = stamp;
            }
            return _entries;
        }
    }

    /// <summary>
    /// Reloads from disk, applies <paramref name="change"/> (which returns whether it changed
    /// anything) and, if it did, replaces the file atomically.
    /// </summary>
    private void Mutate(Func<List<AppPasswordEntry>, bool> change)
    {
        lock (_gate)
        {
            var stamp = ReadStamp();
            if (!TryLoad(stamp, out var entries))
            {
                _entries = [];
                _stamp = stamp;
                throw new InvalidOperationException(
                    $"The IMAP app-password file {filePath} cannot be read or parsed; refusing to overwrite it. " +
                    "Fix or remove the file, then try again.");
            }

            if (!change(entries))
            {
                _entries = entries;
                _stamp = stamp;
                return;
            }

            var json = JsonSerializer.Serialize(new AppPasswordFile { ImapAppPasswords = [.. entries] }, WriteOptions);
            OwnerOnlyFile.WriteAllTextAtomic(filePath, json);
            _entries = entries;
            _stamp = ReadStamp();
        }
    }

    private FileStamp ReadStamp()
    {
        var info = new FileInfo(filePath);
        return info.Exists ? new FileStamp(true, info.LastWriteTimeUtc, info.Length) : new FileStamp(false, default, -1);
    }

    /// <summary>Loads the file. False (logged once per file state) when it exists but cannot be used.</summary>
    private bool TryLoad(FileStamp stamp, out List<AppPasswordEntry> entries)
    {
        entries = [];
        if (!stamp.Exists) return true;
        try
        {
            var json = File.ReadAllText(filePath);
            if (string.IsNullOrWhiteSpace(json)) return true;
            var data = JsonSerializer.Deserialize<AppPasswordFile>(json, ReadOptions);
            entries = data?.ImapAppPasswords?.OfType<AppPasswordEntry>().ToList() ?? [];
            _corruptStamp = null;
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;   // removed between the stamp and the read
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            if (_corruptStamp != stamp)
            {
                _corruptStamp = stamp;
                // The exception is not logged: its message can quote file content.
                logger?.LogError("The IMAP app-password file {Path} cannot be read or parsed ({Error}); " +
                                 "every IMAP login will fail until it is fixed or removed", filePath, ex.GetType().Name);
            }
            return false;
        }
    }

    private bool IsDue(AppPasswordEntry? entry, DateTimeOffset now) =>
        entry is not null
        && (entry.LastUsedAt is null
            || !DateTimeOffset.TryParse(entry.LastUsedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var last)
            || now - last >= UseWriteInterval);

    private string Timestamp() => time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private static AppPasswordInfo ToInfo(AppPasswordEntry e) =>
        new(e.Id, e.DeviceName, e.AccountScope, e.ReadOnly, e.CreatedAt, e.LastUsedAt, e.LastUsedAddress);

    private static byte[] Hash(byte[] salt, byte[] secret) => SHA256.HashData([.. salt, .. secret]);

    private static string FormatSecret(byte[] bytes)
    {
        // 20 bytes = 160 bits = exactly 32 base32 characters.
        var chars = new char[bytes.Length * 8 / 5];
        int buffer = 0, bits = 0, n = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                chars[n++] = Base32Alphabet[(buffer >> (bits - 5)) & 31];
                bits -= 5;
            }
            buffer &= (1 << bits) - 1;
        }
        return string.Join('-', Enumerable.Range(0, chars.Length / 4)
            .Select(i => new string(chars, i * 4, 4)));
    }

    private static byte[]? ParseSecret(string secret)
    {
        var normalized = new string(secret.Where(c => c is not ('-' or ' ')).ToArray()).ToLowerInvariant();
        if (normalized.Length != SecretBytes * 8 / 5) return null;

        var bytes = new byte[SecretBytes];
        int buffer = 0, bits = 0, n = 0;
        foreach (var c in normalized)
        {
            var v = Base32Alphabet.IndexOf(c);
            if (v < 0) return null;
            buffer = (buffer << 5) | v;
            bits += 5;
            if (bits >= 8)
            {
                bytes[n++] = (byte)((buffer >> (bits - 8)) & 0xFF);
                bits -= 8;
                buffer &= (1 << bits) - 1;
            }
        }
        return bytes;
    }
}
