using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace FulcrumFS.Sntp;

/// <summary>
/// The network of the operating system. There is one for the process.
/// </summary>
internal sealed class SntpNetwork : ISntpNetwork
{
    // Longer than a question takes, so that the interfaces are read once for each, and shorter than the time until the next one.
    private const long OwnAddressesLifetime = 10_000;

    private readonly Func<AddressFamily, Socket> _createSocket;
    private readonly Func<NetworkInterface[]> _getInterfaces;

    // Guards the two below, and is held while the interfaces are read: about 25 ms on Windows and 1 ms on Linux.
    private readonly Lock _sync = new();
    private IReadOnlyList<IPAddress>? _ownAddresses;
    private long _ownAddressesReadAt;

    /// <summary>
    /// Initializes a new instance of the <see cref="SntpNetwork"/> class. Only tests need one of their own, to see the sockets
    /// and to let the system fail.
    /// </summary>
    internal SntpNetwork(Func<AddressFamily, Socket>? createSocket = null, Func<NetworkInterface[]>? getInterfaces = null)
    {
        _createSocket = createSocket ?? (static f => new Socket(f, SocketType.Dgram, ProtocolType.Udp));
        _getInterfaces = getInterfaces ?? NetworkInterface.GetAllNetworkInterfaces;
    }

    public static SntpNetwork Instance { get; } = new();

    /// <inheritdoc/>
    public SntpRefusals Refusals { get; } = new();

    /// <inheritdoc/>
    public async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        return await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public bool IsThisMachine(IPAddress address)
    {
        // Both, because the first does not need the interfaces, which can be hidden from the process, and the second also knows an address that Linux does not
        // send from, such as the second one of an interface in the same network.
        return IsSentFromItself(address) || GetOwnAddresses().Any(a => IsSame(a, address));
    }

    /// <inheritdoc/>
    public IReadOnlyList<IPAddress> GetOwnAddresses()
    {
        lock (_sync)
        {
            if (_ownAddresses is null || Environment.TickCount64 - _ownAddressesReadAt >= OwnAddressesLifetime)
            {
                _ownAddresses = ReadOwnAddresses();
                _ownAddressesReadAt = Environment.TickCount64;
            }

            return _ownAddresses;
        }
    }

    /// <inheritdoc/>
    public ISntpSocket OpenSocket(AddressFamily addressFamily) => new UdpSocket(_createSocket(addressFamily), addressFamily);

    private IReadOnlyList<IPAddress> ReadOwnAddresses()
    {
        try
        {
            return [.. _getInterfaces().SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => a.Address)];
        }
        catch (Exception ex) when (ex is NetworkInformationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // A systemd service with RestrictAddressFamilies, for example. The check by the route goes on alone.
            return [];
        }
    }

    // Connecting a UDP socket sends nothing. It looks up the route and picks the address to send from, which for an address of this machine is mostly that address.
    private bool IsSentFromItself(IPAddress address)
    {
        try
        {
            using var socket = _createSocket(address.AddressFamily);
            socket.Connect(new IPEndPoint(address, SntpServer.DefaultPort));

            return socket.LocalEndPoint is IPEndPoint local && IsSame(local.Address, address);
        }
        catch (SocketException)
        {
            // There is no route to it, which there always is to an address of this machine.
            return false;
        }
    }

    // A link-local address can be given without its zone.
    private static bool IsSame(IPAddress own, IPAddress address)
    {
        if (own.AddressFamily is AddressFamily.InterNetworkV6 && address.AddressFamily is AddressFamily.InterNetworkV6 && address.ScopeId is 0)
            return own.GetAddressBytes().AsSpan().SequenceEqual(address.GetAddressBytes());

        return own.Equals(address);
    }

    private sealed class UdpSocket(Socket socket, AddressFamily addressFamily) : ISntpSocket
    {
        private readonly IPEndPoint _anySender = new(addressFamily is AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);

        public async ValueTask SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint receiver, CancellationToken cancellationToken)
        {
            await socket.SendToAsync(datagram, SocketFlags.None, receiver, cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<(int Length, IPEndPoint Sender)> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, _anySender, cancellationToken).ConfigureAwait(false);
            return (result.ReceivedBytes, (IPEndPoint)result.RemoteEndPoint);
        }

        public void Dispose() => socket.Dispose();
    }
}
