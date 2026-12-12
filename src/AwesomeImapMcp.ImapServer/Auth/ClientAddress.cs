using System.Net;
using System.Net.Sockets;

namespace AwesomeImapMcp.ImapServer.Auth;

/// <summary>How a client address is grouped for per-address limits (login lockout, connection cap).</summary>
internal static class ClientAddress
{
    /// <summary>
    /// The bucket an address counts against: IPv4-mapped IPv6 becomes IPv4, and IPv6 is grouped by
    /// its /64, since one host commonly holds a whole /64.
    /// </summary>
    public static IPAddress Bucket(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address;
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes);
    }

    /// <summary>
    /// True for 127.0.0.0/8, ::1 and their IPv4-mapped forms. Every local mail app shares these
    /// addresses, so per-address limits would let one misbehaving app lock out all the others.
    /// </summary>
    public static bool IsLoopback(IPAddress address) =>
        IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
}
