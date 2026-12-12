using AwesomeImapMcp.Core.Configuration;
using AwesomeImapMcp.ImapServer.Hosting;

namespace AwesomeImapMcp.ImapServer.Tests;

public class ImapServerBannerTests
{
    [Fact] public void Disabled_HasNoLine() =>
        Assert.Null(ImapServerHost.StartupSummary(new ImapServerConfig()));

    [Fact] public void Loopback_ShowsTheUrl_ForTheLeaderOnly() =>
        Assert.Equal("IMAP server: imaps://localhost:993 (leader instance only)",
            ImapServerHost.StartupSummary(new ImapServerConfig { Enabled = true }));

    [Fact] public void NonLoopbackWithoutCertificate_SaysNotStarted() =>
        Assert.Equal("IMAP server: not started (cert_path/key_path required for a non-loopback bind)",
            ImapServerHost.StartupSummary(new ImapServerConfig { Enabled = true, BindAddress = "0.0.0.0" }));

    [Fact] public void NonLoopbackWithOnlyOnePath_SaysNotStarted() =>
        Assert.StartsWith("IMAP server: not started",
            ImapServerHost.StartupSummary(new ImapServerConfig { Enabled = true, BindAddress = "192.0.2.5", CertPath = "/x.crt" }));

    [Fact] public void NonLoopbackWithCertificate_ShowsTheUrl() =>
        Assert.Equal("IMAP server: imaps://192.0.2.5:1993 (leader instance only)",
            ImapServerHost.StartupSummary(new ImapServerConfig
            {
                Enabled = true, BindAddress = "192.0.2.5", Port = 1993, CertPath = "/x.crt", KeyPath = "/x.key",
            }));

    [Fact] public void InvalidBindAddress_SaysNotStarted() =>
        Assert.StartsWith("IMAP server: not started",
            ImapServerHost.StartupSummary(new ImapServerConfig { Enabled = true, BindAddress = "not-an-address" }));
}
