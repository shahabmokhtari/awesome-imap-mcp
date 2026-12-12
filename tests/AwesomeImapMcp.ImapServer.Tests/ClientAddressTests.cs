using System.Net;
using AwesomeImapMcp.ImapServer.Auth;

namespace AwesomeImapMcp.ImapServer.Tests;

public class ClientAddressTests
{
    [Theory]
    [InlineData("192.0.2.10", "192.0.2.10")]
    [InlineData("::ffff:192.0.2.10", "192.0.2.10")]
    [InlineData("2001:db8:0:1:aaaa:bbbb:cccc:dddd", "2001:db8:0:1::")]
    [InlineData("::1", "::")]
    public void Bucket_MapsToIPv4AndIPv6Slash64(string input, string expected) =>
        Assert.Equal(IPAddress.Parse(expected), ClientAddress.Bucket(IPAddress.Parse(input)));

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.9.9.9", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("192.0.2.10", false)]
    [InlineData("::ffff:192.0.2.10", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("::", false)]
    public void IsLoopback(string input, bool expected) =>
        Assert.Equal(expected, ClientAddress.IsLoopback(IPAddress.Parse(input)));
}
