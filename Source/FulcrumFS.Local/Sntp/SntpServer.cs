using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace FulcrumFS.Sntp;

/// <summary>
/// A time server as it was named: a host name in lower case, in ASCII and without a dot at the end, or an IP address in its usual form; and a port. Two that are
/// written differently and mean the same are equal.
/// </summary>
internal readonly record struct SntpServer(string Host, int Port)
{
    /// <summary>
    /// The port that a time server listens at.
    /// </summary>
    public const int DefaultPort = 123;

    // The most characters that a name in the DNS can have.
    private const int MaxHostLength = 253;

    private static readonly IdnMapping _idnMapping = new();

    /// <summary>
    /// Parses a host name, an IPv4 address or an IPv6 address, each with an optional port after a colon. An IPv6 address with a port is in brackets.
    /// </summary>
    /// <exception cref="ArgumentException">The text is none of those, or names this machine or an address that no server can have.</exception>
    public static SntpServer Parse(string server)
    {
        ArgumentNullException.ThrowIfNull(server);

        string host = server;
        int port = DefaultPort;
        int colon = server.LastIndexOf(':');

        // The colons of an IPv6 address are its own, unless it is in brackets.
        if (colon > 0 && (server.IndexOf(':') == colon || server[colon - 1] is ']'))
        {
            host = server[..colon];

            if (!int.TryParse(server.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > ushort.MaxValue)
                throw new ArgumentException($"The time server '{server}' has a port that is not a number from 1 to {ushort.MaxValue}.", nameof(server));
        }

        if (!TryParseAddress(host, out var address))
            return new SntpServer(NormalizeName(host) ?? throw InvalidHost(server), port);

        address = Normalize(address);

        if (!CanBeServer(address))
            throw new ArgumentException($"The time server '{server}' is this machine or an address that no server can have.", nameof(server));

        return new SntpServer(address.ToString(), port);
    }

    /// <summary>
    /// Returns the one form of an address by which it is told from others: an IPv4 address that is written as an IPv6 address is an IPv4 address, and only a
    /// link-local address has a zone.
    /// </summary>
    public static IPAddress Normalize(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4();

        return address.AddressFamily is AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal ? new IPAddress(address.GetAddressBytes()) : address;
    }

    /// <summary>
    /// Returns whether an address, in its one form, can be that of a time server: not of this machine (loopback or unspecified), and not multicast, broadcast or reserved.
    /// </summary>
    public static bool CanBeServer(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
            return false;

        if (address.AddressFamily is AddressFamily.InterNetworkV6)
            return !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any);

        // 0.0.0.0/8 is this machine, and everything from 224.0.0.0 is multicast, reserved or broadcast.
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out _) && bytes[0] is > 0 and < 224;
    }

    private static bool TryParseAddress(string host, [MaybeNullWhen(false)] out IPAddress address)
    {
        bool isInBrackets = host is ['[', .., ']'];
        string text = isInBrackets ? host[1..^1] : host;

        // Parsing takes more than addresses in their usual form: a second pair of brackets or the length of a prefix, and IPv4 addresses with fewer parts or
        // with parts that are octal or hexadecimal.
        if (text.AsSpan().ContainsAny('[', ']', '/') || !IPAddress.TryParse(text, out address))
        {
            address = null;
            return false;
        }

        return address.AddressFamily is AddressFamily.InterNetworkV6 || (!isInBrackets && address.ToString() == text);
    }

    // Returns null for a text that is no host name. "localhost" is none, because this machine is no reference for itself.
    private static string? NormalizeName(string host)
    {
        string name;

        try
        {
            name = _idnMapping.GetAscii(host.EndsWith('.') ? host[..^1] : host).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (name.Length > MaxHostLength || Uri.CheckHostName(name) is not UriHostNameType.Dns || name is "localhost")
            return null;

        // The last part of a name is never a number (RFC 1123, section 2.1), so this is an address that is not written as one.
        return name.AsSpan(name.LastIndexOf('.') + 1).ContainsAnyExceptInRange('0', '9') ? name : null;
    }

    private static ArgumentException InvalidHost(string server)
    {
        return new ArgumentException(
            $"The time server '{server}' is not the name of another host or an IP address, with an optional port. An IPv4 address has four decimal numbers.",
            nameof(server));
    }
}
