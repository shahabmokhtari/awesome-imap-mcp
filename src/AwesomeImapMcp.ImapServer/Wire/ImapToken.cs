namespace AwesomeImapMcp.ImapServer.Wire;

public enum ImapTokenKind { Atom, Quoted, Literal, List, Nil }

/// <summary>One parsed command argument. <c>Bytes</c> carries the raw octets of a literal.</summary>
public sealed record ImapToken(ImapTokenKind Kind, string Text, IReadOnlyList<ImapToken>? Items = null, byte[]? Bytes = null);

/// <summary>A parsed client command. <c>Name</c> is upper-cased.</summary>
public sealed record ImapCommand(string Tag, string Name, IReadOnlyList<ImapToken> Args);

/// <summary>
/// Raised for client input the server cannot or will not parse. <c>Fatal</c> means the session
/// must be closed (resource limit exceeded); otherwise the caller answers a tagged BAD
/// (using <c>Tag</c> when one was readable) and carries on.
/// </summary>
public sealed class ImapProtocolException(string message, bool fatal, string? tag = null) : Exception(message)
{
    public bool Fatal { get; } = fatal;
    public string? Tag { get; } = tag;
}
