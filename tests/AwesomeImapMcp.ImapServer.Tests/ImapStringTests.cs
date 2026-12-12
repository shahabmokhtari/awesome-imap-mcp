using AwesomeImapMcp.ImapServer.Wire;

namespace AwesomeImapMcp.ImapServer.Tests;

public class ImapStringTests
{
    [Theory]
    [InlineData("INBOX", "\"INBOX\"")]
    [InlineData("", "\"\"")]
    [InlineData("a \"b\" \\c", "\"a \\\"b\\\" \\\\c\"")]
    [InlineData("line\r\nbreak", "{11}\r\nline\r\nbreak")]
    [InlineData("Entwürfe", "{9}\r\nEntwürfe")]
    public void Quote(string input, string expected) => Assert.Equal(expected, ImapString.Quote(input));
}
