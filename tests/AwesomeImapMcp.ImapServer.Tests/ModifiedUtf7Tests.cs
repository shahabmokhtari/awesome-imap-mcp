using AwesomeImapMcp.ImapServer.Wire;

namespace AwesomeImapMcp.ImapServer.Tests;

public class ModifiedUtf7Tests
{
    [Theory]
    [InlineData("INBOX", "INBOX")]
    [InlineData("Entwürfe", "Entw&APw-rfe")]
    [InlineData("Tom & Jerry", "Tom &- Jerry")]
    [InlineData("日本語", "&ZeVnLIqe-")]
    [InlineData("a/b,c", "a/b,c")]
    [InlineData("😀", "&2D3eAA-")]
    public void RoundTrips(string plain, string encoded)
    {
        Assert.Equal(encoded, ModifiedUtf7.Encode(plain));
        Assert.Equal(plain, ModifiedUtf7.Decode(encoded));
    }

    [Theory]
    [InlineData("&&&")]
    [InlineData("&ZeVn")]       // no terminator
    [InlineData("&Z-")]          // invalid base64 length
    [InlineData("&ZeVnL-")]      // odd byte count
    [InlineData("&!!!!-")]       // not base64
    [InlineData("café")]    // raw non-ASCII
    public void Decode_OfInvalidInput_ReturnsInputUnchanged(string input) => Assert.Equal(input, ModifiedUtf7.Decode(input));
}
