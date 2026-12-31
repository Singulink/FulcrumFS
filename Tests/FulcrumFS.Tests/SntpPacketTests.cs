using System.Buffers.Binary;
using FulcrumFS.Sntp;

namespace FulcrumFS;

// The packets, against vectors that were worked out by hand from RFC 4330. The timestamps are in the hexadecimal form of section 3 of the RFC: seconds since
// 1900 in the first 8 digits and the fraction in the last 8, so that 40000000 is a quarter of a second, 80000000 a half and C0000000 three quarters.
[PrefixTestClass]
public sealed class SntpPacketTests
{
    private const ulong Id = 0x0123_4567_89AB_CDEF;

    // 2026-12-31 00:00:00 is 46,385 days after 1900-01-01, which are 4,007,664,000 seconds or EEE01980.
    private const ulong December31 = 0xEEE0_1980_0000_0000;

    // 2040-01-01 00:00:00 is 51,134 days after 1900-01-01. Less the 2^32 seconds of the first era they are 123,010,304 seconds or 0754FD00.
    private const ulong January2040 = 0x0754_FD00_0000_0000;

    private static readonly DateTime _december31 = new(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime _january2040 = new(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // T1 = 0, T2 = 5.25, T3 = 5.5 and T4 = 0.75 seconds. t = ((T2 - T1) + (T3 - T4)) / 2 = (5.25 + 4.75) / 2 = 5, by which the server is ahead.
    [TestMethod]
    public void Offset_IsThatOfTheRfcWithTheSignTurnedAround_InTheFirstEra()
    {
        var packet = Parse(NewAnswer(December31 + 0x5_4000_0000, December31 + 0x5_8000_0000));

        GetOffset(packet, _december31, _december31.AddSeconds(0.75)).ShouldBe(TimeSpan.FromSeconds(-5));
    }

    // T1 = 10, T2 = 0.5, T3 = 0.5 and T4 = 10.5 seconds. t = ((0.5 - 10) + (0.5 - 10.5)) / 2 = -9.75, by which the server is behind.
    [TestMethod]
    public void Offset_IsPositiveWhenTheSystemClockIsAhead_InTheSecondEra()
    {
        var packet = Parse(NewAnswer(January2040 + 0x8000_0000, January2040 + 0x8000_0000));

        GetOffset(packet, _january2040.AddSeconds(10), _january2040.AddSeconds(10.5)).ShouldBe(TimeSpan.FromSeconds(9.75));
    }

    // The second era begins at 06:28:16 on 7 February 2036 (section 3). T1 = :14.5, T2 = :15.5 (the last second of the first era), T3 = :16.25 (the first of the
    // second) and T4 = :15.75. t = ((15.5 - 14.5) + (16.25 - 15.75)) / 2 = 0.75.
    [TestMethod]
    public void Offset_IsRightWhenTheEraChangesDuringTheExchange()
    {
        var packet = Parse(NewAnswer(0xFFFF_FFFF_8000_0000, 0x0000_0000_4000_0000));
        var minute = new DateTime(2036, 2, 7, 6, 28, 0, DateTimeKind.Utc);

        GetOffset(packet, minute.AddSeconds(14.5), minute.AddSeconds(15.75)).ShouldBe(TimeSpan.FromSeconds(-0.75));
    }

    // The ends of the two eras by the convention of section 3: the first bit is set from second 2^31 (in 1968), and the second era ends 2^31 seconds after its
    // begin (in 2104). The client's clock is at the time itself, so the offset is zero whatever the year that the clock is in.
    [TestMethod]
    [DataRow(0x8000_0000_0000_0000, "1968-01-20T03:14:08Z")]
    [DataRow(0xFFFF_FFFF_0000_0000, "2036-02-07T06:28:15Z")]
    [DataRow(0x0000_0001_0000_0000UL, "2036-02-07T06:28:17Z")]
    [DataRow(0x7FFF_FFFF_0000_0000UL, "2104-02-26T09:42:23Z")]
    public void Era_IsToldByTheFirstBit(ulong timestamp, string time)
    {
        var clock = DateTimeOffset.Parse(time, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;

        GetOffset(Parse(NewAnswer(timestamp, timestamp, referenceTimestamp: timestamp)), clock, clock).ShouldBe(TimeSpan.Zero);
    }

    // A system clock that is in the wrong era has the offset of the years between.
    [TestMethod]
    public void Offset_AcrossTheEras_DoesNotDependOnTheSystemClock()
    {
        GetOffset(Parse(NewAnswer(January2040, January2040)), _december31, _december31).ShouldBe(_december31 - _january2040);
        GetOffset(Parse(NewAnswer(December31, December31)), _january2040, _january2040).ShouldBe(_january2040 - _december31);
    }

    // Section 5: all fields of a request are zero except the version (4), the mode (3, client) and the transmit timestamp. 4 in bits 2 to 4 and 3 in bits 5 to 7
    // of the first byte are 00 100 011, or 23.
    [TestMethod]
    public void Request_HasTheVersionTheModeAndTheTransmitTimestampOnly()
    {
        byte[] request = new byte[SntpPacket.Size];
        request.AsSpan().Fill(0xFF);

        SntpPacket.WriteRequest(request, Id);

        Convert.ToHexString(request).ShouldBe("23" + new string('0', 78) + "0123456789ABCDEF");
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(47)]
    [DataRow(49)]
    [DataRow(68)] // with an authenticator, which was not asked for
    public void TryParse_AnotherLength_IsRefused(int length)
    {
        byte[] data = new byte[length];
        NewAnswer(December31, December31).AsSpan(0, Math.Min(length, SntpPacket.Size)).CopyTo(data);

        SntpPacket.TryParse(data, out _).ShouldBeFalse();
    }

    // The first byte is the leap indicator (2 bits), the version (3 bits) and the mode (3 bits).
    [TestMethod]
    [DataRow(0b00_100_100, 1, true)]
    [DataRow(0b01_100_100, 2, true)] // a leap second is announced
    [DataRow(0b10_100_100, 15, true)]
    [DataRow(0b11_100_100, 1, false)] // not synchronized
    [DataRow(0b00_011_100, 1, true)] // version 3, which Windows servers answer with
    [DataRow(0b11_011_100, 1, false)]
    [DataRow(0b00_011_011, 1, false)]
    [DataRow(0b00_000_100, 1, false)] // versions that were not asked for
    [DataRow(0b00_010_100, 1, false)]
    [DataRow(0b00_101_100, 1, false)]
    [DataRow(0b00_100_000, 1, false)] // modes that are not that of a server
    [DataRow(0b00_100_001, 1, false)]
    [DataRow(0b00_100_010, 1, false)]
    [DataRow(0b00_100_011, 1, false)]
    [DataRow(0b00_100_101, 1, false)]
    [DataRow(0b00_100_110, 1, false)]
    [DataRow(0b00_100_111, 1, false)]
    [DataRow(0b00_100_100, 0, false)] // a kiss-o'-death
    [DataRow(0b00_100_100, 16, false)] // reserved strata
    [DataRow(0b00_100_100, 255, false)]
    public void Answer_IsUsedOnlyFromAServerThatKnowsTheTime(int flags, int stratum, bool isUsed)
    {
        byte[] data = NewAnswer(December31, December31);
        data[0] = (byte)flags;
        data[1] = (byte)stratum;

        Parse(data).TryGetClockOffset(_december31, _december31, out _).ShouldBe(isUsed);
    }

    [TestMethod]
    public void Answer_WithoutATimestamp_IsRefused()
    {
        // The clock is where a zero would put the server, at the begin of the second era, so that only the check of the timestamps can refuse them.
        var clock = new DateTime(2036, 2, 7, 6, 28, 16, DateTimeKind.Utc);

        Parse(NewAnswer(1, 1)).TryGetClockOffset(clock, clock, out _).ShouldBeTrue();
        Parse(NewAnswer(1, 0)).TryGetClockOffset(clock, clock, out _).ShouldBeFalse();
        Parse(NewAnswer(0, 1)).TryGetClockOffset(clock, clock, out _).ShouldBeFalse();
    }

    // By RFC 4330 (section 4) half of the root delay and the root dispersion are fixed-point numbers with 16 bits for the fraction. The limit is 9.9 seconds, or
    // 648,806.4 of 2^16. Half of a delay of 2 seconds is one second.
    [TestMethod]
    [DataRow(0, 0u, true)]
    [DataRow(0, 7u << 16, true)] // a Windows server with a source
    [DataRow(0, 648_806u, true)]
    [DataRow(0, 648_807u, false)]
    [DataRow(0, 10u << 16, false)] // one with only its hardware clock
    [DataRow(0, uint.MaxValue, false)]
    [DataRow(2 << 16, 583_270u, true)]
    [DataRow(2 << 16, 583_271u, false)]
    [DataRow(-2 << 16, 583_271u, false)] // a delay below zero makes nothing better
    [DataRow(-655, 7u << 16, true)] // a few milliseconds below zero are allowed
    [DataRow(int.MinValue, 0u, false)]
    [DataRow(20 << 16, 0u, false)]
    public void Answer_OfAServerThatIsTooFarFromItsSource_IsRefused(int rootDelay, uint rootDispersion, bool isUsed)
    {
        // Its clock was set just now, so the time since then adds nothing.
        byte[] data = NewAnswer(December31, December31, referenceTimestamp: December31);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(4), rootDelay);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), rootDispersion);

        ShouldBeUsedInBothVersions(data, isUsed);
    }

    [TestMethod]
    [DataRow(1, "LOCL", false)]
    [DataRow(1, "LCL\0", false)]
    [DataRow(1, "LOOP", false)]
    [DataRow(1, "\x7F\x7F\x01\x01", false)]
    [DataRow(1, "GPS\0", true)]
    [DataRow(1, "\0\0\0\0", false)] // no reference clock
    [DataRow(2, "\x7F\x7F\x01\x01", false)] // 127.127.1.1, chronyd with "local"
    [DataRow(6, "\x7F\x7F\x01\x00", false)] // 127.127.1.0, ntpd's driver for the local clock
    [DataRow(6, "\x7F\x00\x00\x01", false)] // 127.0.0.1, an orphan parent
    [DataRow(2, "\x7F\x7F\x14\x00", true)] // 127.127.20.0, ntpd's driver for a satellite receiver
    [DataRow(3, "LOCL", false)]
    [DataRow(4, "VMTP", true)] // what time.windows.com sends, at a stratum where the RFC has an address
    public void Answer_OfAServerThatFollowsItsOwnClock_IsRefused(int stratum, string referenceId, bool isUsed)
    {
        byte[] data = NewAnswer(December31, December31);
        data[1] = (byte)stratum;
        System.Text.Encoding.Latin1.GetBytes(referenceId, data.AsSpan(12, 4)).ShouldBe(4);

        ShouldBeUsedInBothVersions(data, isUsed);
    }

    // The clock can have drifted by 15 millionths of the time since it was set (RFC 5905), which comes to 9.9 seconds after 660,000 seconds, or 7.6 days. With a
    // dispersion of 9 seconds 60,000 seconds are enough.
    [TestMethod]
    [DataRow(131_072L, 0u, true)] // the longest interval of NTP, 36 hours
    [DataRow(659_999L, 0u, true)]
    [DataRow(660_001L, 0u, false)]
    [DataRow(59_999L, 9u << 16, true)]
    [DataRow(60_001L, 9u << 16, false)]
    public void Answer_OfAServerWhoseClockWasSetTooLongAgo_IsRefused(long seconds, uint rootDispersion, bool isUsed)
    {
        byte[] data = NewAnswer(December31, December31, referenceTimestamp: December31 - ((ulong)seconds << 32));
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), rootDispersion);

        ShouldBeUsedInBothVersions(data, isUsed);
    }

    [TestMethod]
    public void Answer_OfAServerWhoseClockWasNeverSetOrIsStillToBeSet_IsRefused()
    {
        IsUsed(NewAnswer(December31, December31, referenceTimestamp: December31)).ShouldBeTrue();
        IsUsed(NewAnswer(December31, December31, referenceTimestamp: December31 + 0x1000)).ShouldBeFalse();
        IsUsed(NewAnswer(December31, December31, referenceTimestamp: 0)).ShouldBeFalse();

        // Across the change of the era it was set a second before, and not 136 years after.
        var clock = new DateTime(2036, 2, 7, 6, 28, 16, DateTimeKind.Utc);
        Parse(NewAnswer(1, 1, referenceTimestamp: 0xFFFF_FFFF_0000_0000)).TryGetClockOffset(clock, clock, out _).ShouldBeTrue();
        Parse(NewAnswer(1, 1, referenceTimestamp: 0)).TryGetClockOffset(clock, clock, out _).ShouldBeFalse();
        Parse(NewAnswer(0xFFFF_FFFF_0000_0000, 0xFFFF_FFFF_0000_0000, referenceTimestamp: 1)).TryGetClockOffset(clock, clock, out _).ShouldBeFalse();
    }

    [TestMethod]
    public void KissCode_IsThatOfAStratumOfZeroOnly()
    {
        byte[] data = NewAnswer(December31, December31);
        Parse(data).KissCode.ShouldBeNull();

        data[1] = 0;
        "RATE"u8.CopyTo(data.AsSpan(12));
        Parse(data).KissCode.ShouldBe(0x5241_5445u);
    }

    // The exchange took a quarter of a second. The server can have worked on it for as long, give or take 100 ms.
    [TestMethod]
    [DataRow(0, true)]
    [DataRow(250, true)]
    [DataRow(349, true)]
    [DataRow(351, false)]
    [DataRow(-99, true)]
    [DataRow(-101, false)]
    public void Answer_WhoseServerWorkedForAnImpossibleTime_IsRefused(int serverMilliseconds, bool isUsed)
    {
        ulong received = December31 + 0x1_0000_0000;
        ulong sent = received + unchecked((ulong)(serverMilliseconds * (1L << 32) / 1000));

        Parse(NewAnswer(received, sent)).TryGetClockOffset(_december31, _december31.AddSeconds(0.25), out _).ShouldBe(isUsed);
    }

    // An answer of a server of stratum 2 that is synchronized, with a root delay of 0.04 seconds and a root dispersion of 0.04 seconds, and with values in the
    // fields that are not looked at. The server's clock was last set 64 seconds before if nothing else is given.
    internal static byte[] NewAnswer(
        ulong receiveTimestamp, ulong transmitTimestamp, ulong originateTimestamp = Id, ulong? referenceTimestamp = null)
    {
        ulong reference = referenceTimestamp ?? unchecked(transmitTimestamp - (64UL << 32));
        return Convert.FromHexString($"240206EC00000A1200000B34C0000201{reference:X16}{originateTimestamp:X16}{receiveTimestamp:X16}{transmitTimestamp:X16}");
    }

    // Version 4, and version 3 as Windows servers have it.
    private static void ShouldBeUsedInBothVersions(byte[] data, bool isUsed)
    {
        IsUsed(data).ShouldBe(isUsed);
        data[0] = 0b00_011_100;
        IsUsed(data).ShouldBe(isUsed);
    }

    private static bool IsUsed(byte[] data) => Parse(data).TryGetClockOffset(_december31, _december31, out _);

    private static SntpPacket Parse(byte[] data)
    {
        SntpPacket.TryParse(data, out var packet).ShouldBeTrue();
        packet.OriginateTimestamp.ShouldBe(Id);
        return packet;
    }

    private static TimeSpan GetOffset(SntpPacket packet, DateTime sentTime, DateTime receivedTime)
    {
        packet.TryGetClockOffset(sentTime, receivedTime, out var offset).ShouldBeTrue();
        return offset;
    }
}
