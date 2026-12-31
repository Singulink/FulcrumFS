using System.Net;
using System.Net.Sockets;

namespace FulcrumFS.Sntp;

/// <summary>
/// What an <see cref="SntpTimeSource"/> needs of the network, which its tests replace. Every failure is a <see cref="SocketException"/>.
/// </summary>
internal interface ISntpNetwork
{
    /// <summary>
    /// Gets the servers that refused to be asked, for every source that uses the network.
    /// </summary>
    SntpRefusals Refusals { get; }

    /// <summary>
    /// Looks up the addresses of a host name, in the order in which they should be used. It does not always end when it is cancelled.
    /// </summary>
    Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken);

    /// <summary>
    /// Returns whether an address is one of this machine. Nothing is sent, and it does not fail: an address that cannot be reached is not of this machine.
    /// </summary>
    bool IsThisMachine(IPAddress address);

    /// <summary>
    /// Gets the addresses of the network interfaces of this machine, or none if they cannot be read. It does not fail.
    /// </summary>
    IReadOnlyList<IPAddress> GetOwnAddresses();

    /// <summary>
    /// Opens a UDP socket at a port of its own.
    /// </summary>
    ISntpSocket OpenSocket(AddressFamily addressFamily);
}
