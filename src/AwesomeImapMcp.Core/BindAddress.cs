using System.Net;

namespace AwesomeImapMcp.Core;

/// <summary>
/// Resolves a configured <c>bind_address</c> to the interface a listener binds
/// to. Shared by every network listener so they all treat the value the same way.
/// </summary>
public static class BindAddress
{
    /// <summary>
    /// Resolves a configured <c>bind_address</c>. Returns <c>null</c> for
    /// loopback (the default), <see cref="IPAddress.Any"/> for every interface,
    /// or the specific address requested.
    /// </summary>
    public static IPAddress? Resolve(string? bindAddress)
    {
        var value = bindAddress?.Trim();
        if (string.IsNullOrEmpty(value)
            || value.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || value.Equals("loopback", StringComparison.OrdinalIgnoreCase))
            return null;

        if (value is "*" or "0.0.0.0" or "+")
            return IPAddress.Any;

        if (!IPAddress.TryParse(value.Trim('[', ']'), out var address))
            throw new ArgumentException(
                $"Invalid bind_address '{bindAddress}'. Use \"localhost\", \"0.0.0.0\", or an IP address.",
                nameof(bindAddress));

        return IPAddress.IsLoopback(address) ? null : address;
    }

    /// <summary>True when the address keeps the listener off the network.</summary>
    public static bool IsLoopbackOnly(string? bindAddress) => Resolve(bindAddress) is null;
}
