using System.Net;

namespace FulcrumFS.Sntp;

/// <summary>
/// A UDP socket of an <see cref="ISntpNetwork"/>. It receives from every sender, so the caller compares the address.
/// </summary>
internal interface ISntpSocket : IDisposable
{
    /// <summary>
    /// Sends a datagram.
    /// </summary>
    ValueTask SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint receiver, CancellationToken cancellationToken);

    /// <summary>
    /// Waits for the next datagram, and returns its length and its sender.
    /// </summary>
    ValueTask<(int Length, IPEndPoint Sender)> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
}
