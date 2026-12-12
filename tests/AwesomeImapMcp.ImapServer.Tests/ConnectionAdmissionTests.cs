using System.Net;
using AwesomeImapMcp.ImapServer.Hosting;
using AwesomeImapMcp.ImapServer.Session;

namespace AwesomeImapMcp.ImapServer.Tests;

/// <summary>
/// The host's connection counting, tested directly so non-loopback addresses can be used
/// (the host tests can only connect from loopback, which is exempt from the per-address cap).
/// </summary>
public class ConnectionAdmissionTests
{
    private const int Plenty = 1000;
    private readonly ConnectionAdmission _admission = new();

    private int AdmitAll(IEnumerable<string> addresses) =>
        addresses.Count(a => _admission.TryBeginHandshake(IPAddress.Parse(a), Plenty));

    [Fact] public void NonLoopback_IsCappedPerAddress_AndReleaseFreesASlot()
    {
        var a = IPAddress.Parse("192.0.2.10");
        for (var i = 0; i < SessionLimits.MaxSessionsPerAddress; i++)
            Assert.True(_admission.TryBeginHandshake(a, Plenty));
        Assert.False(_admission.TryBeginHandshake(a, Plenty));
        Assert.True(_admission.TryBeginHandshake(IPAddress.Parse("192.0.2.11"), Plenty));

        _admission.Release(a, handshaking: true, hasSlot: false);
        Assert.True(_admission.TryBeginHandshake(a, Plenty));
    }

    [Fact] public void PerAddressCap_CountsEstablishedSessionsToo()
    {
        var a = IPAddress.Parse("192.0.2.10");
        for (var i = 0; i < SessionLimits.MaxSessionsPerAddress; i++)
        {
            Assert.True(_admission.TryBeginHandshake(a, Plenty));
            Assert.True(_admission.TryEnterSession(Plenty));
        }
        Assert.Equal(SessionLimits.MaxSessionsPerAddress, _admission.ActiveSessions);
        Assert.False(_admission.TryBeginHandshake(a, Plenty));
        _admission.Release(a, handshaking: false, hasSlot: true);
        Assert.Equal(SessionLimits.MaxSessionsPerAddress - 1, _admission.ActiveSessions);
        Assert.True(_admission.TryBeginHandshake(a, Plenty));
    }

    [Fact] public void IPv6_IsBucketedBySlash64()
    {
        var same = Enumerable.Range(1, SessionLimits.MaxSessionsPerAddress).Select(i => $"2001:db8:0:1::{i:x}");
        Assert.Equal(SessionLimits.MaxSessionsPerAddress, AdmitAll(same));
        Assert.False(_admission.TryBeginHandshake(IPAddress.Parse("2001:db8:0:1:ffff:ffff:ffff:ffff"), Plenty));
        Assert.True(_admission.TryBeginHandshake(IPAddress.Parse("2001:db8:0:2::1"), Plenty));
    }

    [Fact] public void MappedIPv4_SharesTheIPv4Bucket()
    {
        var a = IPAddress.Parse("192.0.2.10");
        for (var i = 0; i < SessionLimits.MaxSessionsPerAddress; i++)
            Assert.True(_admission.TryBeginHandshake(a.MapToIPv6(), Plenty));
        Assert.False(_admission.TryBeginHandshake(a, Plenty));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void Loopback_IsExemptFromThePerAddressCap(string address)
    {
        var lo = IPAddress.Parse(address);
        for (var i = 0; i < SessionLimits.MaxSessionsPerAddress * 4; i++)
            Assert.True(_admission.TryBeginHandshake(lo, Plenty));
    }

    [Fact] public void Loopback_StillCountsAgainstPendingHandshakesAndSessions()
    {
        var lo = IPAddress.Loopback;
        Assert.True(_admission.TryBeginHandshake(lo, maxPendingHandshakes: 2));
        Assert.True(_admission.TryBeginHandshake(lo, maxPendingHandshakes: 2));
        Assert.False(_admission.TryBeginHandshake(lo, maxPendingHandshakes: 2));

        Assert.True(_admission.TryEnterSession(maxSessions: 1));
        Assert.False(_admission.TryEnterSession(maxSessions: 1));   // handshake ends either way
        Assert.Equal(0, _admission.PendingHandshakes);
        Assert.Equal(1, _admission.ActiveSessions);
    }
}
