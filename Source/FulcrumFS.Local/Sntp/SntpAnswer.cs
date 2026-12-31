using System.Net;

namespace FulcrumFS.Sntp;

/// <summary>
/// The usable answer of a time server.
/// </summary>
/// <param name="Address">The address that was asked and that answered.</param>
/// <param name="ClockOffset">How far the system clock is ahead of the server, negative if it is behind.</param>
internal readonly record struct SntpAnswer(IPAddress Address, TimeSpan ClockOffset)
{
    /// <summary>
    /// Gets the other address at which the server was asked, or would have been, or <see langword="null"/> if it has none.
    /// </summary>
    public IPAddress? OtherAddress { get; init; }
}
