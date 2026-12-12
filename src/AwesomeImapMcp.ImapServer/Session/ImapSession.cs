using System.Net;
using System.Text;
using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.ImapServer.Auth;
using AwesomeImapMcp.ImapServer.Mailboxes;
using AwesomeImapMcp.ImapServer.Wire;
using Microsoft.Extensions.Logging;

namespace AwesomeImapMcp.ImapServer.Session;

/// <summary>
/// One client connection: greeting, login and the not-yet-selected commands up to LIST.
/// Commands run strictly one at a time. The caller owns <c>stream</c> and closes it once
/// <see cref="RunAsync"/> returns. Client-supplied text is never logged and never echoed
/// except a tag made only of letters, digits, '.', '-' and '_'.
/// </summary>
public sealed class ImapSession(Stream stream, IPAddress remote, ImapServerConfig config,
    AppPasswordStore passwords, LoginThrottle throttle, MailboxNamespace mailboxes,
    TimeProvider time, ILogger logger)
{
    public const string Capabilities = "IMAP4rev1 AUTH=PLAIN LITERAL+ SASL-IR NAMESPACE CHILDREN SPECIAL-USE ID ENABLE";

    private static readonly TimeSpan ByeWriteTimeout = TimeSpan.FromSeconds(5);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly ImapResponseWriter _writer = new(stream);
    private ImapCommandReader _reader = null!; // created in RunAsync so it shares _writer
    private SessionScope? _scope;
    private int _preAuthCommands;
    private CancellationToken _sessionToken;

    private bool Authenticated => _scope is not null;

    /// <summary>Returns when the client logs out, disconnects, times out or is dropped; never throws.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        _sessionToken = ct;
        _reader = new ImapCommandReader(stream, _writer);
        _reader.MaxLineBytes = SessionLimits.PreAuthLineBytes;
        _reader.MaxLiteralBytes = SessionLimits.PreAuthLiteralBytes;
        try
        {
            await RunCoreAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Client went away or the server is stopping.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "IMAP session from {Remote} failed unexpectedly", remote);
            await ByeAsync("Internal error").ConfigureAwait(false);
        }
    }

    private async Task RunCoreAsync(CancellationToken ct)
    {
        // Before login one absolute deadline runs from connection start to a successful login; it
        // exists before the greeting so a stalled peer cannot slip past it. After login the deadline
        // covers reading one command and handling it, and restarts for the next.
        var deadline = new Deadline(ct, SessionLimits.PreAuthTimeout, time);
        void NextCommand()
        {
            if (!Authenticated) return;
            deadline.Dispose();
            deadline = new Deadline(ct, SessionLimits.PostAuthTimeout, time);
        }
        try
        {
            await _writer.UntaggedAsync($"OK [CAPABILITY {Capabilities}] IMAP ready", deadline.Token).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    ImapCommand? cmd;
                    try { cmd = await _reader.ReadAsync(deadline.Token).ConfigureAwait(false); }
                    catch (ImapProtocolException ex) when (!ex.Fatal)
                    {
                        if (!CountPreAuthCommand()) { await ByeAsync("Too many commands before login").ConfigureAwait(false); return; }
                        await _writer.TaggedAsync(SafeTag(ex.Tag), "BAD", ex.Message, deadline.Token).ConfigureAwait(false);
                        NextCommand();
                        continue;
                    }

                    if (cmd is null) return;
                    if (!CountPreAuthCommand()) { await ByeAsync("Too many commands before login").ConfigureAwait(false); return; }
                    if (!IsSafeTag(cmd.Tag))
                    {
                        // The reader accepts tags that could pass for untagged output; never echo or run them.
                        await _writer.UntaggedAsync("BAD Invalid tag", deadline.Token).ConfigureAwait(false);
                        NextCommand();
                        continue;
                    }
                    if (!await DispatchAsync(cmd, deadline.Token).ConfigureAwait(false)) return;
                }
                catch (ImapProtocolException ex)
                {
                    // Fatal: a resource limit was exceeded. The message is a server-side constant.
                    await ByeAsync(ex.Message).ConfigureAwait(false);
                    return;
                }
                NextCommand();
            }
        }
        catch (OperationCanceledException) when (deadline.TimedOut && !ct.IsCancellationRequested)
        {
            await ByeAsync("Autologout; idle for too long").ConfigureAwait(false);
        }
        finally
        {
            deadline.Dispose();
        }
    }

    private bool CountPreAuthCommand() => Authenticated || ++_preAuthCommands <= SessionLimits.PreAuthCommands;

    private async Task<bool> DispatchAsync(ImapCommand cmd, CancellationToken ct)
    {
        switch (cmd.Name)
        {
            case "CAPABILITY" when cmd.Args.Count == 0:
                await _writer.UntaggedAsync($"CAPABILITY {Capabilities}", ct).ConfigureAwait(false);
                return await Completed(cmd, "CAPABILITY", ct).ConfigureAwait(false);
            case "NOOP" when cmd.Args.Count == 0:
                return await Completed(cmd, "NOOP", ct).ConfigureAwait(false);
            case "LOGOUT" when cmd.Args.Count == 0:
                await _writer.UntaggedAsync("BYE Logging out", ct).ConfigureAwait(false);
                await Completed(cmd, "LOGOUT", ct).ConfigureAwait(false);
                return false;
            case "ID" when cmd.Args.Count == 1 && cmd.Args[0].Kind is ImapTokenKind.List or ImapTokenKind.Nil:
                await _writer.UntaggedAsync("ID (\"name\" \"awesome-imap-mcp\")", ct).ConfigureAwait(false);
                return await Completed(cmd, "ID", ct).ConfigureAwait(false);
            case "LOGIN":
                if (Authenticated) return await Reply(cmd, "BAD", "Already authenticated", ct).ConfigureAwait(false);
                if (cmd.Args.Count != 2 || Text(cmd.Args[0]) is not { } user || Text(cmd.Args[1]) is not { } pass)
                    return await Reply(cmd, "BAD", "Invalid arguments", ct).ConfigureAwait(false);
                return await LoginAsync(cmd, user, pass, "LOGIN", ct).ConfigureAwait(false);
            case "AUTHENTICATE":
                if (Authenticated) return await Reply(cmd, "BAD", "Already authenticated", ct).ConfigureAwait(false);
                return await AuthenticateAsync(cmd, ct).ConfigureAwait(false);
            case "ENABLE" or "NAMESPACE" or "LIST" or "LSUB" or "SUBSCRIBE" or "UNSUBSCRIBE":
                if (!Authenticated) return await Reply(cmd, "BAD", "Not authenticated", ct).ConfigureAwait(false);
                return await DispatchAuthenticatedAsync(cmd, ct).ConfigureAwait(false);
            default:
                return await Reply(cmd, "BAD", "Unknown or unsupported command", ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> DispatchAuthenticatedAsync(ImapCommand cmd, CancellationToken ct)
    {
        switch (cmd.Name)
        {
            case "ENABLE" when cmd.Args.Count >= 1:
                // No extension that needs enabling is implemented, so nothing is ever enabled.
                await _writer.UntaggedAsync("ENABLED", ct).ConfigureAwait(false);
                return await Completed(cmd, "ENABLE", ct).ConfigureAwait(false);
            case "NAMESPACE" when cmd.Args.Count == 0:
                await _writer.UntaggedAsync("NAMESPACE ((\"\" \"/\")) NIL NIL", ct).ConfigureAwait(false);
                return await Completed(cmd, "NAMESPACE", ct).ConfigureAwait(false);
            case "LIST" or "LSUB" when cmd.Args.Count == 2 && Text(cmd.Args[0]) is { } rawReference && Text(cmd.Args[1]) is { } rawPattern:
            {
                var reference = ModifiedUtf7.Decode(rawReference);
                var pattern = ModifiedUtf7.Decode(rawPattern);
                if (TooLong(reference) || TooLong(pattern)) return await Reply(cmd, "BAD", "Argument too long", ct).ConfigureAwait(false);
                // Every mailbox is subscribed, so LSUB answers exactly what LIST does.
                foreach (var e in mailboxes.List(_scope!, reference, pattern))
                {
                    await _writer.UntaggedAsync(
                        $"{cmd.Name} ({string.Join(' ', e.Attributes)}) \"{MailboxNamespace.Delimiter}\" {ImapString.Quote(ModifiedUtf7.Encode(e.Name))}",
                        ct).ConfigureAwait(false);
                }
                return await Completed(cmd, cmd.Name, ct).ConfigureAwait(false);
            }
            case "SUBSCRIBE" when cmd.Args.Count == 1 && Text(cmd.Args[0]) is { } rawName:
            {
                var name = ModifiedUtf7.Decode(rawName);
                if (TooLong(name)) return await Reply(cmd, "BAD", "Argument too long", ct).ConfigureAwait(false);
                return mailboxes.Resolve(_scope!, name) is null
                    ? await Reply(cmd, "NO", "[NONEXISTENT] No such mailbox", ct).ConfigureAwait(false)
                    : await Completed(cmd, "SUBSCRIBE", ct).ConfigureAwait(false);
            }
            case "UNSUBSCRIBE" when cmd.Args.Count == 1 && Text(cmd.Args[0]) is { } rawName:
                if (TooLong(ModifiedUtf7.Decode(rawName))) return await Reply(cmd, "BAD", "Argument too long", ct).ConfigureAwait(false);
                return await Reply(cmd, "NO", "[CANNOT] Subscriptions are fixed", ct).ConfigureAwait(false);
            default:
                return await Reply(cmd, "BAD", "Invalid arguments", ct).ConfigureAwait(false);
        }
    }

    private static bool TooLong(string decoded) => decoded.Length > SessionLimits.MaxMailboxArgumentChars;

    private async Task<bool> AuthenticateAsync(ImapCommand cmd, CancellationToken ct)
    {
        if (cmd.Args.Count is < 1 or > 2 || Text(cmd.Args[0]) is not { } mechanism)
            return await Reply(cmd, "BAD", "Invalid arguments", ct).ConfigureAwait(false);
        if (!mechanism.Equals("PLAIN", StringComparison.OrdinalIgnoreCase))
            return await Reply(cmd, "NO", "[CANNOT] Unsupported mechanism", ct).ConfigureAwait(false);

        string? response = null;
        if (cmd.Args.Count == 2 && (response = Text(cmd.Args[1])) is null)
            return await Reply(cmd, "BAD", "Invalid arguments", ct).ConfigureAwait(false);
        if (response is null)
        {
            await _writer.ContinuationAsync("", ct).ConfigureAwait(false);
            response = await _reader.ReadContinuationLineAsync(ct).ConfigureAwait(false);
            if (response is null) return false;
            if (response == "*") return await Reply(cmd, "BAD", "AUTHENTICATE cancelled", ct).ConfigureAwait(false);
        }

        var credentials = DecodePlain(response == "=" ? "" : response);
        return await LoginAsync(cmd, credentials?.User, credentials?.Password, "AUTHENTICATE", ct).ConfigureAwait(false);
    }

    /// <summary>RFC 4616 PLAIN: authzid NUL authcid NUL password. Null when malformed.</summary>
    private static (string User, string Password)? DecodePlain(string base64)
    {
        var buffer = new byte[base64.Length / 4 * 3 + 3];
        if (!Convert.TryFromBase64String(base64, buffer, out var written)) return null;
        string decoded;
        try { decoded = StrictUtf8.GetString(buffer, 0, written); }
        catch (DecoderFallbackException) { return null; }

        var parts = decoded.Split('\0');
        if (parts.Length != 3) return null;
        if (parts[0].Length != 0 && !string.Equals(parts[0], parts[1], StringComparison.Ordinal)) return null;
        return (parts[1], parts[2]);
    }

    /// <summary>Handles the outcome of LOGIN / AUTHENTICATE. Null credentials count as a failed login.</summary>
    private async Task<bool> LoginAsync(ImapCommand cmd, string? user, string? password, string verb, CancellationToken ct)
    {
        if (throttle.IsLockedOut(remote, out var firstRefusal))
        {
            if (firstRefusal)
                logger.LogWarning("IMAP login from {Remote} refused: address locked out (logged once per lockout)", remote);
            await Reply(cmd, "NO", "[UNAVAILABLE] Too many failed logins", ct).ConfigureAwait(false);
            await ByeAsync("Too many failed logins").ConfigureAwait(false);
            return false;
        }

        var login = user is null || password is null ? null : TryLogin(user, password);
        if (login is not { } ok)
        {
            throttle.RecordFailure(remote);
            logger.LogWarning("IMAP login from {Remote} failed", remote);
            await Task.Delay(LoginThrottle.FailureDelay, time, ct).ConfigureAwait(false);
            return await Reply(cmd, "NO", "[AUTHENTICATIONFAILED] Authentication failed", ct).ConfigureAwait(false);
        }

        throttle.RecordSuccess(remote);
        try
        {
            passwords.RecordUse(ok.PasswordId, remote.ToString());
        }
        catch (Exception ex)
        {
            // Bookkeeping only: the login itself succeeded. Only the password id is logged.
            logger.LogWarning("Could not record the last use of IMAP app password {PasswordId} ({Error})",
                ok.PasswordId, ex.GetType().Name);
        }
        _scope = ok.Scope;
        _reader.MaxLineBytes = SessionLimits.PostAuthLineBytes;
        _reader.MaxLiteralBytes = SessionLimits.PostAuthLiteralBytes;
        logger.LogInformation("IMAP login from {Remote} succeeded with app password {PasswordId}", remote, ok.PasswordId);
        return await Reply(cmd, "OK", $"[CAPABILITY {Capabilities}] {verb} completed", ct).ConfigureAwait(false);
    }

    /// <summary>Checks user and secret together; every rejection looks the same to the caller.</summary>
    private (SessionScope Scope, string PasswordId)? TryLogin(string user, string password)
    {
        // Verify first, always, so a wrong user name costs the same as a wrong secret.
        var info = password.Length == 0 ? null : passwords.Verify(password);

        var plus = user.IndexOf('+');
        var name = plus < 0 ? user : user[..plus];
        var suffix = plus < 0 ? null : user[(plus + 1)..];
        if (info is null || !string.Equals(name, config.Username, StringComparison.OrdinalIgnoreCase)) return null;

        string? accountId = null;
        if (suffix is not null)
        {
            if (suffix.Length == 0 || mailboxes.ResolveAccountId(suffix) is not { } named) return null;
            accountId = named;
        }

        if (info.AccountScopeId is { } pinned)
        {
            // The scope is an account id plus that account's creation time: a rename keeps it, and no
            // other account can inherit it, not even one re-created under the same (name-derived) id.
            // A scope without a recorded creation time matches nothing.
            if (info.AccountCreatedAt is not { } createdAt || !mailboxes.IsExposed(pinned, createdAt)) return null;
            if (accountId is not null && accountId != pinned) return null;
            accountId = pinned;
        }

        // UnifiedLogin governs only the all-accounts view; a single-account login is always allowed.
        if (accountId is null && !config.UnifiedLogin) return null;
        return (new SessionScope(accountId, info.ReadOnly), info.Id);
    }

    private static string? Text(ImapToken t) =>
        t.Kind is ImapTokenKind.Atom or ImapTokenKind.Quoted or ImapTokenKind.Literal ? t.Text : null;

    // The reader accepts any atom as a tag; only echo one that cannot disturb the response line.
    private static string SafeTag(string? tag) => IsSafeTag(tag) ? tag! : "*";

    private static bool IsSafeTag(string? tag) =>
        tag is { Length: > 0 } && tag.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-' or '_');

    private async Task<bool> Completed(ImapCommand cmd, string name, CancellationToken ct) =>
        await Reply(cmd, "OK", $"{name} completed", ct).ConfigureAwait(false);

    private async Task<bool> Reply(ImapCommand cmd, string status, string text, CancellationToken ct)
    {
        await _writer.TaggedAsync(cmd.Tag, status, text, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Best-effort goodbye; bounded so a peer that never reads cannot hold the session.</summary>
    private async Task ByeAsync(string reason)
    {
        using var limit = new CancellationTokenSource(ByeWriteTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_sessionToken, limit.Token);
        try { await _writer.UntaggedAsync($"BYE {reason}", linked.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private sealed class Deadline : IDisposable
    {
        private readonly CancellationTokenSource _timeout;
        private readonly CancellationTokenSource _linked;

        public Deadline(CancellationToken ct, TimeSpan span, TimeProvider time)
        {
            _timeout = new CancellationTokenSource(span, time);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _timeout.Token);
        }

        public CancellationToken Token => _linked.Token;
        public bool TimedOut => _timeout.IsCancellationRequested;

        public void Dispose()
        {
            _linked.Dispose();
            _timeout.Dispose();
        }
    }
}
