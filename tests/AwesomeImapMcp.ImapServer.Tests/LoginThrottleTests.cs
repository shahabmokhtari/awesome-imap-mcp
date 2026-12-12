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

    [Fact] public void ConcurrentFailures_AreAllCounted()
    {
        var th = new LoginThrottle(_t);
        // 400 addresses, each failing exactly 5 times from many threads at once: a lost update leaves one unlocked.
        Parallel.For(0, 2000, i =>
        {
            var ip = new IPAddress([10, 0, (byte)(i % 400 >> 8), (byte)(i % 400)]);
            th.RecordFailure(ip); th.IsLockedOut(ip);
            th.RecordSuccess(new IPAddress([10, 1, 0, (byte)i]));   // unrelated addresses churn the table too
        });
        for (var a = 0; a < 400; a++)
            Assert.True(th.IsLockedOut(new IPAddress([10, 0, (byte)(a >> 8), (byte)a])), $"10.0.x.{a} not locked");
        Assert.False(th.IsLockedOut(IPAddress.Parse("10.2.0.1")));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.2")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void Loopback_IsNeverLockedOut(string address)
    {
        var th = new LoginThrottle(_t);
        var ip = IPAddress.Parse(address);
        for (var i = 0; i < 20; i++) th.RecordFailure(ip);
        Assert.False(th.IsLockedOut(ip));
        Assert.False(th.IsLockedOut(ip, out _));
    }

    [Fact] public void LockoutRefusal_IsReportedOncePerLockoutPeriod()
    {
        var th = new LoginThrottle(_t);
        for (var i = 0; i < 5; i++) th.RecordFailure(A);
        Assert.True(th.IsLockedOut(A, out var first)); Assert.True(first);
        Assert.True(th.IsLockedOut(A, out var second)); Assert.False(second);
        Assert.True(th.IsLockedOut(A)); Assert.True(th.IsLockedOut(A, out var third)); Assert.False(third);

        _t.Advance(TimeSpan.FromMinutes(16));
        Assert.False(th.IsLockedOut(A, out var none)); Assert.False(none);
        for (var i = 0; i < 5; i++) th.RecordFailure(A);
        Assert.True(th.IsLockedOut(A, out var again)); Assert.True(again);   // a new lockout is reported anew
    }
}
