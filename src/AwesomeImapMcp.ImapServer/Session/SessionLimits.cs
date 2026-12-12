namespace AwesomeImapMcp.ImapServer.Session;

/// <summary>Resource limits per session; the pre-auth set is deliberately tight.</summary>
public static class SessionLimits
{
    public const int PreAuthLineBytes = 8192;
    public const int PreAuthLiteralBytes = 1024;
    public const int PreAuthCommands = 10;
    public const int PostAuthLineBytes = 65536;
    public const int PostAuthLiteralBytes = 1024 * 1024;
    public static readonly TimeSpan PreAuthTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan PostAuthTimeout = TimeSpan.FromMinutes(30);
    public const int MaxSessionsPerAddress = 8;

    /// <summary>Longest decoded mailbox name, reference or pattern accepted; longer gets BAD.</summary>
    public const int MaxMailboxArgumentChars = 1024;

    /// <summary>Connections allowed to sit in the TLS handshake at once, across all addresses.</summary>
    public const int MaxPendingHandshakes = 64;
}
