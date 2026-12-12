using System.Globalization;
using System.Security.Cryptography;
using AwesomeImapMcp.Core.Configuration;

namespace AwesomeImapMcp.ImapServer.Auth;

public sealed record CreatedAppPassword(string Id, string Secret);

public sealed record AppPasswordInfo(string Id, string DeviceName, string? AccountScope, bool ReadOnly,
    string CreatedAt, string? LastUsedAt, string? LastUsedAddress);

/// <summary>
/// Per-device app passwords for the IMAP server front-end, persisted in accounts.json.
/// Only a salted SHA-256 hash is stored; the secret is shown once at creation. A fast hash is
/// deliberate: the secret carries 160 bits of entropy and mail apps log in on every connection.
/// </summary>
public sealed class AppPasswordStore(AccountsStore store, TimeProvider time)
{
    private const int SecretBytes = 20;
    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private static readonly TimeSpan UseWriteInterval = TimeSpan.FromMinutes(1);

    public CreatedAppPassword Create(string deviceName, string? accountScope = null, bool readOnly = false)
    {
        var secretBytes = RandomNumberGenerator.GetBytes(SecretBytes);
        var salt = RandomNumberGenerator.GetBytes(16);
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

        var entry = new ImapAppPasswordEntry
        {
            Id = id,
            DeviceName = deviceName,
            Salt = Convert.ToBase64String(salt),
            Hash = Convert.ToBase64String(Hash(salt, secretBytes)),
            AccountScope = accountScope,
            ReadOnly = readOnly,
            CreatedAt = Timestamp(),
        };

        store.Write(d => d.ImapAppPasswords = [.. d.ImapAppPasswords, entry]);
        return new CreatedAppPassword(id, FormatSecret(secretBytes));
    }

    public AppPasswordInfo? Verify(string secret)
    {
        var secretBytes = ParseSecret(secret);
        if (secretBytes is null) return null;

        AppPasswordInfo? match = null;
        // Check every entry (no early exit) so timing does not reveal which entry matched.
        foreach (var e in store.Read().ImapAppPasswords)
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

    public IReadOnlyList<AppPasswordInfo> List() =>
        store.Read().ImapAppPasswords.Select(ToInfo).ToList();

    public bool Revoke(string id)
    {
        if (!store.Read().ImapAppPasswords.Any(e => e.Id == id)) return false;

        var removed = false;
        store.Write(d =>
        {
            var kept = d.ImapAppPasswords.Where(e => e.Id != id).ToList();
            removed = kept.Count != d.ImapAppPasswords.Count;
            d.ImapAppPasswords = kept;
        });
        return removed;
    }

    public void RecordUse(string id, string remoteAddress)
    {
        var now = time.GetUtcNow();
        if (!IsDue(store.Read().ImapAppPasswords.FirstOrDefault(e => e.Id == id), now)) return;

        store.Write(d =>
        {
            var current = d.ImapAppPasswords.FirstOrDefault(e => e.Id == id);
            if (!IsDue(current, now)) return;
            current!.LastUsedAt = Timestamp();
            current.LastUsedAddress = remoteAddress;
        });
    }

    private bool IsDue(ImapAppPasswordEntry? entry, DateTimeOffset now) =>
        entry is not null
        && (entry.LastUsedAt is null
            || !DateTimeOffset.TryParse(entry.LastUsedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var last)
            || now - last >= UseWriteInterval);

    private string Timestamp() => time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private static AppPasswordInfo ToInfo(ImapAppPasswordEntry e) =>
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
