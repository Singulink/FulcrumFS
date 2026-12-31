using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using FulcrumFS.Backup;
using FulcrumFS.Sntp;

namespace FulcrumFS;

// What the independent review of slice C2 found, and the gaps that it closed in the tests of the slice.
[PrefixTestClass]
public sealed class SntpTimeSourceReviewTests
{
    private const uint Locl = 0x4C4F_434C;

    private static readonly DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(_now);
    private readonly FakeSntpNetwork _network;

    public SntpTimeSourceReviewTests()
    {
        _network = new FakeSntpNetwork(_time);
    }

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- Findings ---

    // What the domain controllers of a domain without an outside source send, as logged at learn.microsoft.com/answers/questions/391884, where they were 6.8
    // hours wrong: the first says stratum 1, LOCL ("uncalibrated local clock", RFC 4330 figure 2) and a root dispersion of 10 s, the others follow it.
    [TestMethod]
    public async Task ServersThatFollowAnUncalibratedLocalClock_AreNotAReference()
    {
        AddServerWithHeader("dc1", 1, 10.0246, Locl);
        AddServerWithHeader("dc2", 2, 10.2718, 0xC000_0201);
        AddServerWithHeader("dc3", 2, 10.4065, 0xC000_0201);

        (await AskAsync()).ShouldBeNull();
    }

    [TestMethod]
    public async Task ServerThatNamesItsUncalibratedLocalClock_IsNotUsed()
    {
        AddServerWithHeader("dc1", 1, 0, Locl);
        AddServerWithHeader("dc2", 1, 0, Locl);

        (await AskAsync()).ShouldBeNull();
    }

    // RFC 5905 (A.5.1.1, packet()): root delay / 2 + root dispersion >= MAXDISP (16 s) is an invalid header.
    [TestMethod]
    public async Task ServerWhoseSourceExpiredLongAgo_IsNotUsed()
    {
        AddServerWithHeader("a", 2, 3600, 0xC000_0263);
        AddServerWithHeader("b", 2, 3600, 0xC000_0263);

        (await AskAsync()).ShouldBeNull();
    }

    // Three servers that all have a working IPv4 address, on a machine whose IPv6 is configured and leads nowhere.
    [TestMethod]
    public async Task BrokenIPv6_DoesNotSilenceServersThatAnswerOverIPv4()
    {
        foreach (int i in Enumerable.Range(1, 3))
            _network.Add($"v4-{i}");

        foreach (int i in Enumerable.Range(1, 3))
        {
            var server = _network.Add($"dual{i}");
            server.Addresses = [IPAddress.Parse($"2001:db8::{i}"), IPAddress.Parse($"192.0.2.{i}")];
            server.Answers = _ => [];
        }

        var question = NewSource("dual1", "dual2", "dual3").AskAsync(Token);

        // The servers are asked over IPv4 at the same time after that, so the 20 ms that each takes can be part of the exchange of another.
        _time.Advance(SntpTimeSource.MaxAnswerTime);
        (await question).ShouldNotBeNull().ShouldBe(TimeSpan.Zero, TimeSpan.FromMilliseconds(60));
    }

    // Two repositories whose options were built separately, so that they share one validation, which asks with the source of whichever repository looks.
    [TestMethod]
    public async Task ServerThatRefused_IsLeftAloneByEverySourceOfTheSameServers()
    {
        AddServers(3)[1].Answers = NewKiss("RATE");
        var first = NewSource();
        var second = NewSource();

        ((IReferenceTimeSourceKey)first).ValidationKey.Equals(((IReferenceTimeSourceKey)second).ValidationKey).ShouldBeTrue();

        await first.AskAsync(Token);
        _time.Advance(TimeSpan.FromMinutes(1));
        await second.AskAsync(Token);

        _network.Requests.Count(r => r.Receiver.Address.ToString() is "192.0.2.2").ShouldBe(1);
    }

    // A server that has just started says stratum 0 and INIT. After a power failure they all do. RFC 5905 (7.4 d) gives no meaning to such a code.
    [TestMethod]
    public async Task ServersThatHaveJustStarted_AreNotLeftAloneForAnHour()
    {
        var servers = AddServers(3);
        var answers = servers.Select(s => s.Answers).ToList();

        foreach (var server in servers)
            server.Answers = NewKiss("INIT");

        var source = NewSource();
        (await source.AskAsync(Token)).ShouldBeNull();

        for (int i = 0; i < 3; i++)
            servers[i].Answers = answers[i];

        _time.Advance(TimeSpan.FromMinutes(10));
        (await source.AskAsync(Token)).ShouldBe(TimeSpan.Zero);
    }

    // The process does not run for four minutes between the reading of the system clock and that of the monotonic clock. Both clocks go on, so the caller finds
    // no step. Every server is compared with the same wrong start, so all agree.
    [TestMethod]
    [DataRow(0)]
    [DataRow(8)]
    public async Task PauseBetweenTheTwoReadingsOfTheClocks_IsNotPartOfTheOffset(int minutesAhead)
    {
        AddServers(3);
        _time.UtcNow += TimeSpan.FromMinutes(minutesAhead);

        var source = new SntpTimeSource([.. _network.Hosts], _network, new PausingClock(_time, TimeSpan.FromMinutes(4)));
        var offset = await source.AskAsync(Token);

        (offset is null || offset == TimeSpan.FromMinutes(minutesAhead)).ShouldBeTrue($"{offset}");
    }

    // A machine that serves time itself, asked at its two loopback addresses, always agrees with its own clock.
    [TestMethod]
    public async Task ThisMachine_IsNotAReferenceForItself()
    {
        FakeSntpServer[] servers = [_network.Add("localhost"), _network.Add("v4")];
        servers[0].Addresses = [IPAddress.IPv6Loopback];
        servers[1].Addresses = [IPAddress.Loopback];
        _time.UtcNow += TimeSpan.FromHours(5);

        // The servers read the clock of the machine.
        foreach (var server in servers)
            server.Answers = request => [new(TimeSpan.FromMilliseconds(1), () => _network.GetAnswer(request, 5 * 3600))];

        TimeSpan? offset = null;

        try
        {
            offset = await AskAsync("localhost", "127.0.0.1");
        }
        catch (ArgumentException)
        {
            // Refusing the names is as good.
        }

        offset.ShouldBeNull();
    }

    [TestMethod]
    [DataRow("a.example", "a.example.")]
    [DataRow("b\u00FCcher.example", "xn--bcher-kva.example")]
    public void OneNameInTwoForms_IsOneServer(string first, string second)
    {
        SntpServer.Parse(second).ShouldBe(SntpServer.Parse(first));
    }

    [TestMethod]
    [DataRow("[[2001:db8::1]]")]
    [DataRow("192.0.2.010")] // read as octal, so it asks 192.0.2.8
    [DataRow("127.1")]
    [DataRow("1")] // 0.0.0.1
    [DataRow("0.0.0.0")]
    [DataRow("255.255.255.255")]
    [DataRow("224.0.1.1")]
    public void AddressThatIsNotThatOfAServer_Throws(string server)
    {
        Should.Throw<ArgumentException>(() => SntpServer.Parse(server));
    }

    // --- Gaps in the tests of the slice ---

    // By hand, in seconds of the server's minute: the system clock is 10 ahead. T1 = 10.0, T2 = 0.1, T3 = 0.2, T4 = 10.3 (0.1 each way and 0.1 of work).
    // t = ((0.1 - 10.0) + (0.2 - 10.3)) / 2 = -10 is the server against the client, so "how far the system clock is ahead of the reference" is +10.
    [TestMethod]
    public async Task Sign_IsThatOfTheInterface()
    {
        // 2026-12-31 12:00:00 is EEE01980 + 43200 (A8C0) = EEE0C240 seconds after 1900.
        const ulong Noon = 0xEEE0_C240_0000_0000;

        foreach (var server in AddServers(2))
        {
            server.Answers = request => [
                new(TimeSpan.FromMilliseconds(300), () => {
                    byte[] answer = _network.GetAnswer(request);
                    BinaryPrimitives.WriteUInt64BigEndian(answer.AsSpan(32), Noon + 0x1999_9999);
                    BinaryPrimitives.WriteUInt64BigEndian(answer.AsSpan(40), Noon + 0x3333_3333);
                    return answer;
                }),
            ];
        }

        // One exchange after the other in the fake, so the second one is 0.3 seconds later by the client's clock: +10 and +10.3, whose median is +10.15.
        _time.UtcNow += TimeSpan.FromSeconds(10);
        (await AskAsync()).ShouldNotBeNull().ShouldBe(TimeSpan.FromSeconds(10.15), TimeSpan.FromMicroseconds(1));
    }

    // Every pattern of silent, right and wrong servers for 2 to 6 servers, and many for 7 with shared addresses, against a search through all subsets.
    [TestMethod]
    public void Agreement_IsThatOfAnExhaustiveSearch()
    {
        double?[] states = [null, 0, 0.6, 1.0, 1.5, 600, 600.7];

        for (int count = 2; count <= 6; count++)
        {
            int patterns = (int)Math.Pow(states.Length, count);

            for (int pattern = 0; pattern < patterns; pattern++)
            {
                int rest = pattern;
                var answers = new SntpAnswer?[count];

                for (int i = 0; i < count; i++, rest /= states.Length)
                    answers[i] = NewAnswer(i, states[rest % states.Length]);

                CheckAgreement(answers);
            }
        }

        var random = new Random(4330);

        for (int round = 0; round < 50_000; round++)
        {
            int count = random.Next(2, 8);
            CheckAgreement([.. Enumerable.Range(0, count).Select(_ => NewAnswer(random.Next(count), states[random.Next(states.Length)]))]);
        }

        static SntpAnswer? NewAnswer(int address, double? offset)
        {
            return offset is { } value ? new SntpAnswer(IPAddress.Parse($"192.0.2.{address + 1}"), TimeSpan.FromSeconds(value)) : null;
        }
    }

    // A forged kiss-o'-death must not silence a server for an hour.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ForgedKiss_IsIgnored(bool isFromAnotherAddress)
    {
        var server = AddServers(2)[0];
        var delay = TimeSpan.FromMilliseconds(5);

        server.Answers = request => [
            new(
                delay,
                () => {
                    byte[] kiss = _network.GetAnswer(request);
                    kiss[1] = 0;
                    kiss[31] ^= (byte)(isFromAnotherAddress ? 0 : 1);
                    return kiss;
                },
                isFromAnotherAddress ? new IPEndPoint(IPAddress.Parse("192.0.2.99"), 123) : null),
            new(delay, () => _network.GetAnswer(request)),
        ];

        var source = NewSource();
        (await source.AskAsync(Token)).ShouldNotBeNull();
        (await source.AskAsync(Token)).ShouldNotBeNull();
    }

    // Datagrams of a stranger, one every 10 ms and without end, on a machine whose timers are late.
    [TestMethod]
    public async Task FloodOfForeignDatagrams_EndsWithTheLimit()
    {
        var stranger = new IPEndPoint(IPAddress.Parse("192.0.2.99"), 123);
        int received = 0;

        AddServers(2)[0].Answers = request => Enumerable.Repeat(
            new FakeSntpDatagram(
                TimeSpan.FromMilliseconds(10),
                () => {
                    received++;
                    return _network.GetAnswer(request, 3600);
                },
                stranger),
            1000);

        var source = new SntpTimeSource([.. _network.Hosts], _network, new LateTimers(_time));
        (await source.AskAsync(Token)).ShouldBeNull();
        received.ShouldBe(101);
        _network.OpenSockets.ShouldBe(0);
    }

    // What Windows gives for a closed port: the wait fails.
    [TestMethod]
    public async Task SocketThatFails_IsAServerWithoutAnAnswer()
    {
        AddServers(3)[1].Answers = _ => [new(TimeSpan.Zero, () => throw new SocketException((int)SocketError.ConnectionReset))];

        (await AskAsync()).ShouldBe(TimeSpan.Zero);
        _network.OpenSockets.ShouldBe(0);
    }

    // All 64 bits have to be unpredictable: of 64 requests, each bit is set in some and not in others.
    [TestMethod]
    public async Task RequestIds_AreRandomInEveryBit()
    {
        AddServers(2);
        var source = NewSource();

        for (int i = 0; i < 32; i++)
            await source.AskAsync(Token);

        ulong[] ids = [.. _network.Requests.Select(r => BinaryPrimitives.ReadUInt64BigEndian(r.Datagram.AsSpan(40)))];
        ids.Aggregate(0UL, (x, y) => x | y).ShouldBe(ulong.MaxValue);
        ids.Aggregate(ulong.MaxValue, (x, y) => x & y).ShouldBe(0UL);

        // Neither do they rise, as the time or a counter would.
        ids.Order().SequenceEqual(ids).ShouldBeFalse();
    }

    [TestMethod]
    public async Task OperatingSystemNetwork_IPv6_TheSenderEqualsTheEndpointThatWasAsked()
    {
        if (!Socket.OSSupportsIPv6)
            return;

        using var server = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        var endpoint = new IPEndPoint(IPAddress.Parse("::1"), ((IPEndPoint)server.LocalEndPoint!).Port);

        using var client = SntpNetwork.Instance.OpenSocket(AddressFamily.InterNetworkV6);
        await client.SendAsync(new byte[] { 1 }, endpoint, Token);

        byte[] buffer = new byte[100];
        var request = await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.IPv6Any, 0), Token);
        await server.SendToAsync(new byte[] { 2 }, SocketFlags.None, request.RemoteEndPoint, Token);

        (await client.ReceiveAsync(buffer, Token)).Sender.Equals(endpoint).ShouldBeTrue();
    }

    [TestMethod]
    public void New_TakesAnArrayAndAList()
    {
        object expected = ((IReferenceTimeSourceKey)new SntpTimeSource("a.example", "b.example", "c.example", "d.example")).ValidationKey;
        string[] array = ["c.example", "d.example"];

        ((IReferenceTimeSourceKey)new SntpTimeSource("a.example", "b.example", array)).ValidationKey.ShouldBe(expected);
        ((IReferenceTimeSourceKey)new SntpTimeSource("a.example", "b.example", array.ToList())).ValidationKey.ShouldBe(expected);
    }

    [TestMethod]
    public void New_MoreServersNull_IsAnArgumentException()
    {
        Should.Throw<ArgumentException>(() => new SntpTimeSource("a.example", "b.example", (IReadOnlyList<string>)null!));
    }

    private static void CheckAgreement(SntpAnswer?[] answers)
    {
        int needed = Math.Max(2, (answers.Length / 2) + 1);
        TimeSpan[] offsets = [.. answers.OfType<SntpAnswer>().DistinctBy(a => a.Address).Select(a => a.ClockOffset).Order()];

        var sets = Enumerable.Range(1, (1 << offsets.Length) - 1)
            .Select(mask => offsets.Where((_, i) => (mask & (1 << i)) != 0).ToArray())
            .Where(set => set.Length >= needed && set[^1] - set[0] <= TimeSpan.FromSeconds(1))
            .ToList();

        var result = SntpAgreement.Find(answers, answers.Length);

        if (sets.Count is 0)
        {
            result.ShouldBeNull();
            return;
        }

        int size = sets.Max(s => s.Length);
        var spread = sets.Where(s => s.Length == size).Min(s => s[^1] - s[0]);

        sets.Where(s => s.Length == size && s[^1] - s[0] == spread)
            .Select(s => (s[(size - 1) / 2] + s[size / 2]) / 2)
            .ShouldContain(result.ShouldNotBeNull());
    }

    private Func<byte[], IEnumerable<FakeSntpDatagram>> NewKiss(string code)
    {
        return request => [
            new(TimeSpan.FromMilliseconds(20), () => {
                byte[] answer = _network.GetAnswer(request);
                answer[0] = 0xE4;
                answer[1] = 0;
                System.Text.Encoding.ASCII.GetBytes(code).CopyTo(answer, 12);
                return answer;
            }),
        ];
    }

    private void AddServerWithHeader(string host, byte stratum, double rootDispersion, uint referenceId)
    {
        _network.Add(host).Answers = request => [
            new(TimeSpan.FromMilliseconds(20), () => {
                byte[] answer = _network.GetAnswer(request);
                answer[1] = stratum;
                BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(4), 0);
                BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(8), (uint)(rootDispersion * 65536));
                BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(12), referenceId);
                return answer;
            }),
        ];
    }

    private List<FakeSntpServer> AddServers(int count) => [.. Enumerable.Range(0, count).Select(i => _network.Add($"server{i}"))];

    private SntpTimeSource NewSource(params string[] servers)
    {
        return new SntpTimeSource(servers.Length > 0 ? servers : [.. _network.Hosts], _network, _time.ManualTimers);
    }

    private Task<TimeSpan?> AskAsync(params string[] servers) => NewSource(servers).AskAsync(Token);

    // A clock on which this much time passes right after the first reading of the system time.
    private sealed class PausingClock(ManualTimeProvider clock, TimeSpan pause) : TimeProvider
    {
        private bool _hasPaused;

        public override long TimestampFrequency => clock.TimestampFrequency;

        public override long GetTimestamp() => clock.GetTimestamp();

        public override DateTimeOffset GetUtcNow()
        {
            var now = clock.GetUtcNow();

            if (!_hasPaused)
            {
                _hasPaused = true;
                clock.Advance(pause);
            }

            return now;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            return clock.ManualTimers.CreateTimer(callback, state, dueTime, period);
        }
    }

    // The readings of a clock whose timers never fire.
    private sealed class LateTimers(TimeProvider clock) : TimeProvider
    {
        public override long TimestampFrequency => clock.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override long GetTimestamp() => clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }
}
