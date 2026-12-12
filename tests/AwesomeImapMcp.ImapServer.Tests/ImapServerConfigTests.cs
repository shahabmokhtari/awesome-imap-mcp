using AwesomeImapMcp.Core.Configuration;

namespace AwesomeImapMcp.ImapServer.Tests;

public class ImapServerConfigTests
{
    [Fact]
    public void Defaults_AreOffAndLoopback()
    {
        var c = new AppConfig().ImapServer;
        Assert.False(c.Enabled);
        Assert.Equal(993, c.Port);
        Assert.Equal("localhost", c.BindAddress);
        Assert.Null(c.CertPath);
        Assert.Null(c.KeyPath);
        Assert.Equal("mail", c.Username);
        Assert.True(c.UnifiedLogin);
        Assert.Equal(1024, c.RawCacheMaxMb);
        Assert.Equal(2, c.UpstreamConnectionsMax);
        Assert.Equal(60, c.HotPollInterval);
        Assert.Equal(32, c.MaxSessions);
    }

    [Fact]
    public void Load_ReadsSnakeCaseBlock()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cfg_{Guid.NewGuid()}.json");
        File.WriteAllText(path, """
            { "imap_server": { "enabled": true, "port": 1993, "bind_address": "0.0.0.0",
              "cert_path": "/c.pem", "key_path": "/k.pem", "username": "me", "unified_login": false } }
            """);
        try
        {
            var c = ConfigLoader.LoadFromFile(path).ImapServer;
            Assert.True(c.Enabled);
            Assert.Equal(1993, c.Port);
            Assert.Equal("0.0.0.0", c.BindAddress);
            Assert.Equal("/c.pem", c.CertPath);
            Assert.Equal("me", c.Username);
            Assert.False(c.UnifiedLogin);
        }
        finally { File.Delete(path); }
    }
}
