using Microsoft.Extensions.Time.Testing;

namespace AwesomeImapMcp.ImapServer.Tests;

public sealed class FakeTime(DateTimeOffset start) : FakeTimeProvider(start);
