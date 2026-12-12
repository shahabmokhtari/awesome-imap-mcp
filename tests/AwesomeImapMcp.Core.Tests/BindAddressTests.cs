using System.Net;
using AwesomeImapMcp.Core;

namespace AwesomeImapMcp.Core.Tests;

public class BindAddressTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("loopback")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    public void Resolve_LoopbackForms_StayOffTheNetwork(string? value)
    {
        Assert.Null(BindAddress.Resolve(value));
        Assert.True(BindAddress.IsLoopbackOnly(value));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("*")]
    [InlineData("+")]
    public void Resolve_Wildcards_BindEveryInterface(string value)
    {
        Assert.Equal(IPAddress.Any, BindAddress.Resolve(value));
        Assert.False(BindAddress.IsLoopbackOnly(value));
    }

    [Fact]
    public void Resolve_SpecificLanAddress_IsHonoured()
    {
        Assert.Equal(IPAddress.Parse("192.168.1.20"), BindAddress.Resolve("192.168.1.20"));
        Assert.False(BindAddress.IsLoopbackOnly("192.168.1.20"));
    }

    [Fact]
    public void Resolve_Garbage_FailsLoudlyInsteadOfOpeningUp()
    {
        Assert.Throws<ArgumentException>(() => BindAddress.Resolve("0.0.0.O"));
    }
}
