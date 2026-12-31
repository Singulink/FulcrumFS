using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace FulcrumFS.Sntp;

/// <summary>
/// The packets of SNTP (RFC 4330), as far as a client that asks one server needs them: the request that it sends, and the checks of the answer and the clock
/// offset that it gives (sections 4 and 5). Where RFC 4330 leaves it open whether a server knows the time, the checks of RFC 5905 (NTP version 4, appendix
/// A.5.1.1) are made as well.
/// </summary>
/// <remarks>
/// <para>
/// A timestamp is the number of seconds since 1900 in 32 bits, and a fraction in 32 bits, so the seconds start again at zero on 7 February 2036. The RFC's
/// convention (section 3) tells the two eras by the first bit: with it the time is in the years from 1968 to 2036, and without it in those from 2036 to 2104.
/// The system clock has no part in that, as it is what is being checked.</para>
/// </remarks>
internal readonly record struct SntpPacket
{
    /// <summary>
    /// The size of a packet without the optional authenticator, which a server adds only to the answer to a request that has one.
    /// </summary>
    public const int Size = 48;

    // A server should answer with the version of the request (RFC 4330, section 5), but one that knows only version 3 answers with that, as Windows time servers do.
    // The packet is the same.
    private const int Version = 4;
    private const int OldestAnswerVersion = 3;

    private const int ClientMode = 3;
    private const int ServerMode = 4;
    private const int UnsynchronizedLeapIndicator = 3;
    private const int MaxStratum = 15;

    // The reference identifiers of a server that follows its own clock and nothing else. As text, LOCL is the "uncalibrated local clock" of RFC 4330 (section 4,
    // figure 2) and of ntpd's driver for it, whose older versions say LCL, and LOOP is an ntpd that is an orphan parent. The RFC has text at stratum 1 only, but
    // Windows servers have it at others too, and as addresses the three are no likely source. As the address of the source, 127.127.1.x is that driver, and also a
    // chronyd with the "local" directive, and 127.0.0.1 is an orphan parent.
    private const uint LocalClockId = 0x4C4F434C; // "LOCL"
    private const uint OldLocalClockId = 0x4C434C00; // "LCL"
    private const uint OrphanParentId = 0x4C4F4F50; // "LOOP"
    private const uint LocalClockAddressPrefix = 0x7F7F01; // 127.127.1
    private const uint OrphanParentAddress = 0x7F000001; // 127.0.0.1

    private const int RootDelayOffset = 4;
    private const int RootDispersionOffset = 8;
    private const int ReferenceIdOffset = 12;
    private const int ReferenceOffset = 16;
    private const int OriginateOffset = 24;
    private const int ReceiveOffset = 32;
    private const int TransmitOffset = 40;

    /// <summary>
    /// The error of a server's time from which on it is not used: half of its root delay, its root dispersion, and what its clock can have drifted since it was
    /// last set.
    /// </summary>
    /// <remarks>
    /// A Windows time server with no other source than its hardware clock gives a dispersion of 10 seconds: that is the default of its setting
    /// <c>LocalClockDispersion</c>, "the dispersion (in seconds) that you must assume when the only time source is the built-in CMOS clock", and the servers that
    /// follow it add to it. Those that have a source often give a few seconds, so the limit is as close to 10 as it can be with room for rounding. RFC 5905 has
    /// 16 seconds, which would let the hardware clock pass, and RFC 4330 (section 5) proposes 1 second for a "truly paranoid client", which would refuse servers
    /// that are right. The drift alone comes to the limit after 7.6 days, while NTP sets a clock every 36 hours at the least (RFC 4330, section 4).
    /// </remarks>
    public static readonly TimeSpan MaxRootDistance = TimeSpan.FromSeconds(9.9);

    // How much a clock can drift, in seconds for each second (PHI in RFC 5905).
    private const double FrequencyTolerance = 15e-6;

    // How far the time that a server says it worked on a request can be from what is possible. Clocks that are read in coarse steps or are being adjusted make
    // small differences, and a server whose clock was set during the exchange larger ones, by half of which the offset would be wrong.
    private static readonly TimeSpan _maxDelayError = TimeSpan.FromMilliseconds(100);

    private static readonly DateTime _firstEra = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime _secondEra = new(2036, 2, 7, 6, 28, 16, DateTimeKind.Utc);

    // The leap indicator (2 bits), the version (3 bits) and the mode (3 bits).
    private byte Flags { get; init; }

    private byte Stratum { get; init; }

    // In units of 1/65536 of a second.
    private int RootDelay { get; init; }

    private uint RootDispersion { get; init; }

    private uint ReferenceId { get; init; }

    private ulong ReferenceTimestamp { get; init; }

    /// <summary>
    /// Gets the transmit timestamp of the request that the packet answers, as it was sent.
    /// </summary>
    public ulong OriginateTimestamp { get; private init; }

    private ulong ReceiveTimestamp { get; init; }

    private ulong TransmitTimestamp { get; init; }

    /// <summary>
    /// Gets the code of a "kiss-o'-death", four ASCII characters with the first in the highest byte, or <see langword="null"/> if the packet is none (RFC 4330,
    /// section 8, and RFC 5905, section 7.4). What the codes mean is in <see cref="SntpRefusals"/>.
    /// </summary>
    public uint? KissCode => Stratum is 0 ? ReferenceId : null;

    // Whether the server follows a source, by its own word. The leap indicator alone does not say it: once a server has been synchronized it never goes back to 3,
    // even if every source is lost (RFC 4330, section 4).
    private bool IsSynchronized
    {
        get {
            // The value 3 is "clock not synchronized" (RFC 4330, section 4). The table of section 5 takes all four, and RFC 5905 refuses it.
            if (Flags >> 6 is UnsynchronizedLeapIndicator)
                return false;

            if (ReferenceId is LocalClockId or OldLocalClockId or OrphanParentId)
                return false;

            // A primary server has to name its reference clock (RFC 5905, section 7.3). One that does not has none, such as the ntpd of BusyBox without peers.
            if (Stratum is 1 && ReferenceId is 0)
                return false;

            if (ReferenceId >> 8 is LocalClockAddressPrefix || ReferenceId is OrphanParentAddress)
                return false;

            // When the server's clock was last set. Zero is a time that is not there, so it was never set, and one that is still to come is nonsense. The time of
            // the answer itself is right: some servers send that.
            var age = ToTime(TransmitTimestamp) - ToTime(ReferenceTimestamp);

            if (ReferenceTimestamp is 0 || age < TimeSpan.Zero)
                return false;

            // The delay is signed in RFC 4330, where it can be a little below zero, and unsigned in RFC 5905. A value far below zero is a large one in the second.
            double distance = ((Math.Abs((double)RootDelay) / 2) + RootDispersion) / 65536;

            // A server whose source is lost should let its dispersion grow, but a primary server goes on sending zero (RFC 4330, section 6).
            return distance + (age.TotalSeconds * FrequencyTolerance) < MaxRootDistance.TotalSeconds;
        }
    }

    /// <summary>
    /// Returns whether the server takes its time from this machine, and so only gives back the time that it got from here: the loop that RFC 5905 refuses
    /// (appendix A.5.5.3).
    /// </summary>
    /// <remarks>
    /// The identifier of the source is its IPv4 address, or the first four bytes of the MD5 hash of its IPv6 address (RFC 5905, section 7.3). An IPv4 address is
    /// recognized also where the network interfaces cannot be read, and an IPv6 address is not, since a hash can only be compared with those of known addresses.
    /// </remarks>
    public bool IsSynchronizedToThisMachine(ISntpNetwork network)
    {
        if (Stratum < 2)
            return false;

        Span<byte> source = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(source, ReferenceId);

        if (network.IsThisMachine(new IPAddress(source)))
            return true;

        uint referenceId = ReferenceId;
        return network.GetOwnAddresses().Any(a => a.AddressFamily is AddressFamily.InterNetworkV6 && GetHash(a) == referenceId);
    }

    private static uint? GetHash(IPAddress address)
    {
        try
        {
            return BinaryPrimitives.ReadUInt32BigEndian(MD5.HashData(address.GetAddressBytes()));
        }
        catch (CryptographicException)
        {
            // Some systems are set up to have no MD5.
            return null;
        }
    }

    /// <summary>
    /// Writes a request. Its transmit timestamp is any number that is not zero, because all that a server does with it is to send it back (section 5).
    /// </summary>
    public static void WriteRequest(Span<byte> packet, ulong transmitTimestamp)
    {
        packet.Clear();
        packet[0] = (Version << 3) | ClientMode;
        BinaryPrimitives.WriteUInt64BigEndian(packet[TransmitOffset..], transmitTimestamp);
    }

    /// <summary>
    /// Reads the fields of a packet. Only the length is checked.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> data, out SntpPacket packet)
    {
        if (data.Length is not Size)
        {
            packet = default;
            return false;
        }

        packet = new SntpPacket {
            Flags = data[0],
            Stratum = data[1],
            RootDelay = BinaryPrimitives.ReadInt32BigEndian(data[RootDelayOffset..]),
            RootDispersion = BinaryPrimitives.ReadUInt32BigEndian(data[RootDispersionOffset..]),
            ReferenceId = BinaryPrimitives.ReadUInt32BigEndian(data[ReferenceIdOffset..]),
            ReferenceTimestamp = BinaryPrimitives.ReadUInt64BigEndian(data[ReferenceOffset..]),
            OriginateTimestamp = BinaryPrimitives.ReadUInt64BigEndian(data[OriginateOffset..]),
            ReceiveTimestamp = BinaryPrimitives.ReadUInt64BigEndian(data[ReceiveOffset..]),
            TransmitTimestamp = BinaryPrimitives.ReadUInt64BigEndian(data[TransmitOffset..]),
        };

        return true;
    }

    /// <summary>
    /// Gets how far the clock of the client is ahead of that of the server, or returns <see langword="false"/> if the packet is not the answer of a server that
    /// knows the time.
    /// </summary>
    /// <param name="sentTime">The time by the client's clock at which the request was sent (T1 of the RFC).</param>
    /// <param name="receivedTime">The time by the client's clock at which the answer was received (T4 of the RFC).</param>
    /// <param name="offset">The offset. It is that of the RFC with the sign turned around, which gives how far the server is ahead.</param>
    public bool TryGetClockOffset(DateTime sentTime, DateTime receivedTime, out TimeSpan offset)
    {
        offset = default;

        // Zero is a timestamp that is not there. The RFC lists only the transmit timestamp, but the receive timestamp is part of the result as well.
        if (((Flags >> 3) & 7) is < OldestAnswerVersion or > Version ||
            (Flags & 7) is not ServerMode ||
            Stratum is 0 or > MaxStratum ||
            ReceiveTimestamp is 0 ||
            TransmitTimestamp is 0 ||
            !IsSynchronized)
        {
            return false;
        }

        var serverReceivedTime = ToTime(ReceiveTimestamp);
        var serverSentTime = ToTime(TransmitTimestamp);

        // The server cannot have worked on the request for less than no time, or for longer than the exchange took.
        var serverTime = serverSentTime - serverReceivedTime;

        if (serverTime < -_maxDelayError || serverTime > receivedTime - sentTime + _maxDelayError)
            return false;

        offset = ((sentTime - serverReceivedTime) + (receivedTime - serverSentTime)) / 2;
        return true;
    }

    private static DateTime ToTime(ulong timestamp)
    {
        ulong seconds = timestamp >> 32;
        ulong fraction = timestamp & uint.MaxValue;
        var era = seconds >> 31 is 1 ? _firstEra : _secondEra;

        return era.AddTicks((long)((seconds * TimeSpan.TicksPerSecond) + ((fraction * TimeSpan.TicksPerSecond) >> 32)));
    }
}
