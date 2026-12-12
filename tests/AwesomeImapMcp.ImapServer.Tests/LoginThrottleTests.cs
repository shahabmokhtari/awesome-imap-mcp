using System.Net;
using AwesomeImapMcp.ImapServer.Auth;

namespace AwesomeImapMcp.ImapServer.Tests;

public class LoginThrottleTests
{
    private static readonly IPAddress A = IPAddress.Parse("192.0.2.10");
    private readonly FakeTime _t = new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));

    [Fact] public void FourFailures_DoNotLock()
    { var th = new LoginThrottle(_t); for (var i = 0; i < 4; i++) th.RecordFailure(A); Assert.False(th.IsLockedOut(A)); }

    [Fact] public void FiveFailures_LockForFifteenMinutes()
    {
        var th = new LoginThrottle(_t); for (var i = 0; i < 5; i++) th.RecordFailure(A);
        Assert.True(th.IsLockedOut(A));
        _t.Advance(TimeSpan.FromMinutes(14)); Assert.True(th.IsLockedOut(A));
        _t.Advance(TimeSpan.FromMinutes(2));  Assert.False(th.IsLockedOut(A));
    }

    [Fact] public void FailuresOlderThanTenMinutes_DoNotCount()
    {
        var th = new LoginThrottle(_t); for (var i = 0; i < 4; i++) th.RecordFailure(A);
        _t.Advance(TimeSpan.FromMinutes(11)); th.RecordFailure(A);
        Assert.False(th.IsLockedOut(A));
    }

    [Fact] public void Success_ClearsFailures()
    { var th = new LoginThrottle(_t); for (var i = 0; i < 4; i++) th.RecordFailure(A); th.RecordSuccess(A); th.RecordFailure(A); Assert.False(th.IsLockedOut(A)); }

    [Fact] public void OtherAddress_Unaffected()
    { var th = new LoginThrottle(_t); for (var i = 0; i < 5; i++) th.RecordFailure(A); Assert.False(th.IsLockedOut(IPAddress.Parse("192.0.2.11"))); }

    [Fact] public void MappedIPv6_SharesIPv4Bucket()
    { var th = new LoginThrottle(_t); for (var i = 0; i < 5; i++) th.RecordFailure(A.MapToIPv6()); Assert.True(th.IsLockedOut(A)); }

    [Fact] public void IPv6_TrackedBySlash64()
    {
        var th = new LoginThrottle(_t);
        for (var i = 0; i < 5; i++) th.RecordFailure(IPAddress.Parse($"2001:db8:0:1::{i + 1}"));
        Assert.True(th.IsLockedOut(IPAddress.Parse("2001:db8:0:1::ffff")));
        Assert.False(th.IsLockedOut(IPAddress.Parse("2001:db8:0:2::1")));
    }

    [Fact] public void TrackedAddresses_AreCappedAtTenThousand_OldestDropped()
    {
        var th = new LoginThrottle(_t);
        for (var i = 0; i < 5; i++) th.RecordFailure(A);
        for (var i = 0; i < 10_000; i++)
        {
            _t.Advance(TimeSpan.FromMilliseconds(1));
            th.RecordFailure(new IPAddress([10, (byte)(i >> 16), (byte)(i >> 8), (byte)i]));
        }
        Assert.False(th.IsLockedOut(A)); // oldest entry evicted
    }

    [Fact] public void ConcurrentUse_IsSafe()
    {
        var th = new LoginThrottle(_t);
        Parallel.For(0, 2000, i =>
        {
            var ip = new IPAddress([10, 0, (byte)(i >> 8), (byte)i]);
            th.RecordFailure(ip); th.IsLockedOut(ip); if (i % 3 == 0) th.RecordSuccess(ip);
        });
    }
}
