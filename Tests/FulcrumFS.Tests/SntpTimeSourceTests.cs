using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Sntp;

namespace FulcrumFS;

// The question to several servers, on a network and a clock that the tests script (see FakeSntpNetwork). The packets are in SntpPacketTests.
[PrefixTestClass]
public sealed class SntpTimeSourceTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(_now);
    private readonly FakeSntpNetwork _network;

    public SntpTimeSourceTests()
    {
        _network = new FakeSntpNetwork(_time);
    }

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- The offset ---

    [TestMethod]
    [DataRow(0)]
    [DataRow(400)]
    [DataRow(-400)]
    [DataRow(1_000_000_000)] // 2058, in the second era of the timestamps
    [DataRow(-1_000_000_000)]
    public async Task Offset_IsHowFarTheSystemClockIsAhead(int seconds)
    {
        AddServers(3);
        _time.UtcNow += TimeSpan.FromSeconds(seconds);

        (await AskAsync()).ShouldBe(TimeSpan.FromSeconds(seconds));
        _network.OpenSockets.ShouldBe(0);
    }

    [TestMethod]
    public async Task Offset_AfterTheEraChange_IsRight()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2036, 2, 7, 6, 28, 15, 990, TimeSpan.Zero));
        var network = new FakeSntpNetwork(time);
        network.Add("a");
        network.Add("b");
        network.Add("c");
        time.UtcNow += TimeSpan.FromSeconds(3);

        // The first answer is made in the last hundredth of a second of the first era, and the others in the second.
        (await new SntpTimeSource(["a", "b", "c"], network, time.ManualTimers).AskAsync(Token)).ShouldBe(TimeSpan.FromSeconds(3));
    }

    [TestMethod]
    public async Task SystemClockThatIsSetDuringTheExchange_DoesNotChangeTheOffset()
    {
        foreach (var server in AddServers(3))
        {
            var answers = server.Answers;

            server.Answers = request => {
                _time.UtcNow += TimeSpan.FromHours(1);
                return answers(request);
            };
        }

        _time.UtcNow += TimeSpan.FromSeconds(7);

        (await AskAsync()).ShouldBe(TimeSpan.FromSeconds(7));
        _time.UtcNow.ShouldBeGreaterThan(_now.AddHours(3));
    }

    // --- The agreement ---

    // Each server is this many seconds ahead of the right time. The system clock is right, so the result has the opposite sign.
    [TestMethod]
    [DataRow(new[] { 0.0, 1.0 }, -0.5)]
    [DataRow(new[] { 0.0, 1.001 }, null)]
    [DataRow(new[] { 0.0, 600.0 }, null)]
    [DataRow(new[] { 600.0, 0.2, 0.0 }, -0.1)] // one of three is wrong
    [DataRow(new[] { 0.3, -600.0, 0.1 }, -0.2)]
    [DataRow(new[] { 0.0, 600.0, -600.0 }, null)]
    [DataRow(new[] { 0.9, 0.0, 0.1 }, -0.1)] // the median and not the mean
    [DataRow(new[] { 0.0, 0.875, 1.75 }, -1.3125)] // two sets of two that agree equally well: one of them, and not all three
    [DataRow(new[] { 0.0, 0.9, 1.5 }, -1.2)] // the two that are closer together
    [DataRow(new[] { 0.0, 0.6, 1.5 }, -0.3)]
    [DataRow(new[] { 0.0, 0.0, 600.0, 600.0 }, null)] // half is not more than half
    [DataRow(new[] { 0.0, 0.1, 600.0, 0.3 }, -0.1)]
    [DataRow(new[] { 0.0, 600.0, 0.2, 601.0, 0.4 }, -0.2)] // two of five are wrong together
    [DataRow(new[] { 0.0, 600.0, 0.2, 601.0, 1200.0 }, null)]
    public async Task Servers_HaveToAgree(double[] errors, double? expected)
    {
        for (int i = 0; i < errors.Length; i++)
            _network.Add($"server{i}", errors[i]);

        var offset = await AskAsync();

        if (expected is { } value)
            offset.ShouldNotBeNull().ShouldBe(TimeSpan.FromSeconds(value), TimeSpan.FromMicroseconds(1));
        else
            offset.ShouldBeNull();
    }

    [TestMethod]
    public async Task TwoServers_OneSilent_GiveNothing_AfterTheLimit()
    {
        AddServers(2)[1].Answers = _ => [];

        var question = AskAsync();
        question.IsCompleted.ShouldBeFalse();
        _network.OpenSockets.ShouldBe(1);

        // The other server's answer took 20 ms of its second.
        _time.Advance(SntpTimeSource.MaxAnswerTime - TimeSpan.FromMilliseconds(21));
        question.IsCompleted.ShouldBeFalse();

        _time.Advance(TimeSpan.FromMilliseconds(21));
        (await question).ShouldBeNull();
        _network.OpenSockets.ShouldBe(0);
    }

    [TestMethod]
    public async Task ThreeServers_OneSilent_GiveTheOffsetOfTheOthers_AfterTheLimit()
    {
        AddServers(3)[0].Answers = _ => [];
        _time.UtcNow += TimeSpan.FromSeconds(2);

        var question = AskAsync();
        question.IsCompleted.ShouldBeFalse();

        _time.Advance(SntpTimeSource.MaxAnswerTime);
        (await question).ShouldBe(TimeSpan.FromSeconds(2));
    }

    // What counts is how many servers were named, and not how many of them answered.
    [TestMethod]
    [DataRow(4, 2, false)]
    [DataRow(4, 3, true)]
    [DataRow(5, 2, false)]
    [DataRow(5, 3, true)]
    public async Task SilentServers_CountAgainstTheAgreement(int serverCount, int answerCount, bool isAgreed)
    {
        foreach (var server in AddServers(serverCount).Skip(answerCount))
            server.Answers = _ => [];

        var question = AskAsync();
        _time.Advance(SntpTimeSource.MaxAnswerTime);
        (await question).ShouldBe(isAgreed ? TimeSpan.Zero : null);
    }

    [TestMethod]
    public async Task ServersAtOneAddress_CountOnce()
    {
        var servers = AddServers(3);
        servers[1].Addresses = servers[0].Addresses;
        servers[2].Answers = _ => [];

        var question = AskAsync();
        _time.Advance(SntpTimeSource.MaxAnswerTime);
        (await question).ShouldBeNull();

        // Neither does the other form of an IPv4 address, or another port, make it another server.
        servers[1].Addresses = [servers[0].Addresses[0].MapToIPv6()];
        question = AskAsync("server0", "server1:1123", "server2");
        _time.Advance(SntpTimeSource.MaxAnswerTime);
        (await question).ShouldBeNull();

        servers[1].Addresses = [IPAddress.Parse("192.0.2.77")];
        question = AskAsync();
        _time.Advance(SntpTimeSource.MaxAnswerTime);
        (await question).ShouldBe(TimeSpan.Zero);
    }

    // --- The answers ---

    // The server that sends what is not its answer to this request is asked with one other, so that nothing comes of the question without it.
    [TestMethod]
    [DataRow("another request")]
    [DataRow("zero")]
    [DataRow("another address")]
    [DataRow("another port")]
    [DataRow("short")]
    [DataRow("long")]
    [DataRow("empty")]
    public async Task DatagramThatIsNotTheAnswer_IsIgnored(string kind)
    {
        var server = AddServers(2)[0];
        var address = server.Addresses[0];
        var delay = TimeSpan.FromMilliseconds(20);

        FakeSntpDatagram NewDatagram(byte[] request)
        {
            // The false ones are an hour off, as the message of somebody who wants the clock to be believed would be.
            byte[] answer = _network.GetAnswer(request, errorInSeconds: 3600);

            return kind switch {
                "another request" => new(delay, () => Change(answer, 31)),
                "zero" => new(delay, () => [.. answer.AsSpan(0, 24), .. new byte[8], .. answer.AsSpan(32)]),
                "another address" => new(delay, () => answer, new IPEndPoint(IPAddress.Parse("192.0.2.99"), 123)),
                "another port" => new(delay, () => answer, new IPEndPoint(address, 124)),
                "short" => new(delay, () => answer[..47]),
                "long" => new(delay, () => [.. answer, 0]),
                _ => new(delay, () => []),
            };
        }

        server.Answers = request => [NewDatagram(request)];

        var question = AskAsync();
        question.IsCompleted.ShouldBeFalse();
        _time.Advance(SntpTimeSource.MaxAnswerTime);
        (await question).ShouldBeNull();

        // It does not keep the true answer from being heard either, which is then 20 ms late, so the way back of its exchange is the longer one.
        server.Answers = request => [NewDatagram(request), new(delay, () => _network.GetAnswer(request))];
        (await AskAsync()).ShouldNotBeNull().ShouldBe(TimeSpan.Zero, TimeSpan.FromMilliseconds(10));
    }

    [TestMethod]
    [DataRow(0, 0xE4)] // not synchronized
    [DataRow(0, 0x14)] // version 2
    [DataRow(0, 0x25)] // broadcast
    [DataRow(1, 16)] // a reserved stratum
    public async Task AnswerThatIsNotUsable_EndsTheQuestionToItsServer(int index, int value)
    {
        AddServers(2)[0].Answers = request => [
            new(TimeSpan.FromMilliseconds(20), () => {
                byte[] answer = _network.GetAnswer(request);
                answer[index] = (byte)value;
                return answer;
            }),
        ];

        // It is not waited for another.
        (await AskAsync()).ShouldBeNull();
        _network.OpenSockets.ShouldBe(0);
    }

    [TestMethod]
    [DataRow(1000, true)]
    [DataRow(1001, false)]
    public async Task AnswerThatTakesLongerThanTheLimit_IsDropped(int milliseconds, bool isUsed)
    {
        // The server that is asked second, so that the time that passes is that of its own exchange. The clock's timers never fire, as those of a busy machine
        // are late.
        AddServers(2)[1].Answers = request => [new(TimeSpan.FromMilliseconds(milliseconds), () => _network.GetAnswer(request))];
        var source = new SntpTimeSource(["server0", "server1"], _network, new LateTimers(_time));

        (await source.AskAsync(Token)).ShouldBe(isUsed ? TimeSpan.Zero : null);
    }

    // --- Servers that refuse to be asked ---

    [TestMethod]
    [DataRow("DENY")]
    [DataRow("RSTR")]
    public async Task ServerThatRefusesToBeAsked_IsLeftAloneForADay(string code)
    {
        var server = AddServers(3)[1];
        var answers = server.Answers;
        server.Answers = NewKiss(code);

        (await AskAsync()).ShouldBe(TimeSpan.Zero);
        server.Answers = answers;

        _time.Advance(SntpRefusals.MaxRestTime - TimeSpan.FromMinutes(1));
        (await AskAsync()).ShouldBe(TimeSpan.Zero);
        RequestsTo(server).ShouldBe(1);

        _time.Advance(TimeSpan.FromMinutes(1));
        (await AskAsync()).ShouldBe(TimeSpan.Zero);
        RequestsTo(server).ShouldBe(2);
    }

    [TestMethod]
    public async Task ServerThatIsAskedTooOften_IsAskedLessOftenEachTime_UntilItAnswers()
    {
        var server = AddServers(3)[1];
        var answers = server.Answers;
        server.Answers = NewKiss("RATE");

        await AskAsync();
        int requests = 1;

        foreach (int minutes in new[] { 15, 30, 60, 120, 240, 480, 960, 1440, 1440 })
        {
            _time.Advance(TimeSpan.FromMinutes(minutes - 1));
            await AskAsync();
            RequestsTo(server).ShouldBe(requests);

            _time.Advance(TimeSpan.FromMinutes(1));
            await AskAsync();
            RequestsTo(server).ShouldBe(++requests);
        }

        // An answer makes it forgotten, so the next time is a first time again.
        _time.Advance(TimeSpan.FromDays(1));
        server.Answers = answers;
        await AskAsync();
        server.Answers = NewKiss("RATE");
        await AskAsync();
        _time.Advance(TimeSpan.FromMinutes(15));
        await AskAsync();
        RequestsTo(server).ShouldBe(requests + 3);
    }

    [TestMethod]
    [DataRow("INIT")]
    [DataRow("STEP")]
    [DataRow("XRAT")]
    [DataRow("\0\0\0\0")]
    public async Task OtherKissCodes_AreNoAnswer_AndHaveNoEffectAfterwards(string code)
    {
        var server = AddServers(2)[0];
        var answers = server.Answers;
        server.Answers = NewKiss(code);
        (await AskAsync()).ShouldBeNull();

        server.Answers = answers;
        (await AskAsync()).ShouldBe(TimeSpan.Zero);
    }

    // The monotonic clock of Linux has another frequency than that of Windows, which the manual clock has.
    [TestMethod]
    public void Refusals_LastAsLongOnAClockWithAnotherFrequency()
    {
        var clock = new NanosecondClock(_time);
        var server = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 123);
        var refusals = new SntpRefusals();
        refusals.Add(server, 0x5241_5445, clock);

        _time.Advance(SntpRefusals.FirstRateRestTime - TimeSpan.FromSeconds(1));
        refusals.IsResting(server, clock).ShouldBeTrue();
        refusals.IsResting(new IPEndPoint(server.Address, 124), clock).ShouldBeFalse();

        _time.Advance(TimeSpan.FromSeconds(1));
        refusals.IsResting(server, clock).ShouldBeFalse();
    }

    // Two names of one server are asked at the same time, and it refuses both.
    [TestMethod]
    public void Refusals_OfTheSameMoment_CountOnce()
    {
        var server = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 123);
        var refusals = new SntpRefusals();
        refusals.Add(server, 0x5241_5445, _time);
        refusals.Add(server, 0x5241_5445, _time);

        _time.Advance(SntpRefusals.FirstRateRestTime);
        refusals.IsResting(server, _time).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Offset_OnAClockWithAnotherFrequency_IsRight()
    {
        AddServers(3);
        _time.UtcNow += TimeSpan.FromSeconds(5);

        (await new SntpTimeSource([.. _network.Hosts], _network, new NanosecondClock(_time)).AskAsync(Token)).ShouldBe(TimeSpan.FromSeconds(5));
    }

    // --- The two families of addresses ---

    [TestMethod]
    public async Task SecondFamily_IsAskedOnlyIfTheFirstDoesNotAnswer()
    {
        var servers = AddDualStackServers(3);

        // The first answers.
        (await AskAsync("dual1", "dual2", "dual3")).ShouldBe(TimeSpan.Zero);
        _network.Requests.Count.ShouldBe(3);

        // It cannot be reached. IPv4 can be the one that comes first as well.
        foreach (var server in servers)
            server.Answers = _ => throw new SocketException((int)SocketError.NetworkUnreachable);

        servers[1].Addresses = [.. servers[1].Addresses.Reverse()];
        servers[2].Addresses = [servers[2].Addresses[0], IPAddress.Parse("2001:db8::33"), servers[2].Addresses[1]];
        (await AskAsync("dual1", "dual2", "dual3")).ShouldBe(TimeSpan.Zero);
        _network.Requests.Skip(3).Select(r => r.Receiver.Address.ToString()).ShouldBe(
            ["2001:db8::1", "192.0.2.1", "192.0.2.2", "2001:db8::3", "192.0.2.3"]);
    }

    // An answer that is too late is none, also where the timer of the limit is late as well.
    [TestMethod]
    public async Task SecondFamily_IsAskedAlsoIfTheAnswerOfTheFirstIsTooLate()
    {
        var servers = AddDualStackServers(2);
        servers[0].Answers = request => [new(SntpTimeSource.MaxAnswerTime + TimeSpan.FromMilliseconds(1), () => _network.GetAnswer(request))];

        (await new SntpTimeSource(["dual1", "dual2"], _network, new LateTimers(_time)).AskAsync(Token)).ShouldBe(TimeSpan.Zero);
        _network.Requests.Select(r => r.Receiver.Address.ToString()).ShouldBe(["2001:db8::1", "192.0.2.1", "2001:db8::2"]);
    }

    [TestMethod]
    [DataRow("DENY")]
    [DataRow("INIT")]
    public async Task ServerThatAnswersThatItCannotBeUsed_IsNotAskedAtItsOtherAddress(string code)
    {
        foreach (var server in AddDualStackServers(2))
            server.Answers = NewKiss(code);

        (await AskAsync("dual1", "dual2")).ShouldBeNull();
        (await AskAsync("dual1", "dual2")).ShouldBeNull();
        _network.Requests.ShouldAllBe(r => r.Receiver.AddressFamily == AddressFamily.InterNetworkV6);
    }

    // Two names of one machine, one of which is answered over IPv6 and the other over IPv4.
    [TestMethod]
    public async Task TwoNamesOfOneMachine_CountOnce_WhicheverAddressAnswers()
    {
        var servers = AddDualStackServers(2);
        servers[1].Addresses = servers[0].Addresses;
        int requests = 0;
        var answers = servers[0].Answers;
        servers[0].Answers = request => requests++ is 0 ? answers(request) : [];

        var question = AskAsync("dual1", "dual2");
        _time.Advance(SntpTimeSource.MaxAnswerTime);
        (await question).ShouldBeNull();
        _network.Requests.Select(r => r.Receiver.Address.ToString()).ShouldBe(["2001:db8::1", "2001:db8::1", "192.0.2.1"]);
    }

    // The name with both addresses is linked to the other name only by the address that did not give its answer: the first one, which stayed silent, or the
    // second one, which was not asked.
    [TestMethod]
    [DataRow(true, "2001:db8::1")]
    [DataRow(false, "192.0.2.1")]
    public async Task TwoNamesOfOneMachine_CountOnce_AlsoByTheAddressThatGaveNoAnswer(bool isFirstSilent, string otherAddress)
    {
        var servers = AddDualStackServers(1);
        int requests = 0;
        var answers = servers[0].Answers;
        servers[0].Answers = request => requests++ is 0 && isFirstSilent ? [] : answers(request);
        _network.Add("other").Addresses = [IPAddress.Parse(otherAddress)];

        var question = AskAsync("dual1", "other");

        if (isFirstSilent)
            _time.Advance(SntpTimeSource.MaxAnswerTime);

        (await question).ShouldBeNull();
        _network.Requests.Select(r => r.Receiver.Address.ToString()).ShouldBe(
            isFirstSilent ? ["2001:db8::1", "2001:db8::1", "192.0.2.1"] : ["2001:db8::1", "192.0.2.1"]);
    }

    [TestMethod]
    public void Answers_ThatAreLinkedByTheirAddresses_CountOnce()
    {
        SntpAnswer NewAnswer(int first, int second) => new(IPAddress.Parse($"192.0.2.{first}"), TimeSpan.Zero) { OtherAddress = IPAddress.Parse($"2001:db8::{second}") };

        SntpAgreement.Find([NewAnswer(1, 1), NewAnswer(2, 2)], 3).ShouldBe(TimeSpan.Zero);
        SntpAgreement.Find([NewAnswer(1, 1), NewAnswer(2, 1)], 3).ShouldBeNull();

        // The last one shows that the other two are one machine.
        SntpAgreement.Find([NewAnswer(1, 1), NewAnswer(2, 2), NewAnswer(1, 2)], 3).ShouldBeNull();

        // The last one is linked to the first, which the second one was as well.
        SntpAgreement.Find([NewAnswer(1, 1), NewAnswer(2, 1), NewAnswer(1, 3)], 3).ShouldBeNull();
    }

    // Everything that can go wrong one after the other: the lookup ends just in time and no address answers.
    [TestMethod]
    public async Task LongestQuestion_EndsWithRoomInTheTenSecondsOfItsCaller()
    {
        var servers = AddDualStackServers(3);
        var lookup = new TaskCompletionSource();

        foreach (var server in servers)
        {
            server.StuckLookup = lookup.Task;
            server.Answers = _ => [];
        }

        _network.IsSilent = true;
        var question = AskAsync("dual1", "dual2", "dual3");

        _time.Advance(SntpTimeSource.MaxResolveTime - TimeSpan.FromMilliseconds(1));
        lookup.SetResult();
        await SntpTestExtensions.UntilAsync(() => _network.OpenSockets is 3 && _network.Requests.Count is 3, Token);

        _time.Advance(SntpTimeSource.MaxAnswerTime);
        await SntpTestExtensions.UntilAsync(() => _network.OpenSockets is 3 && _network.Requests.Count is 6, Token);
        question.IsCompleted.ShouldBeFalse();

        _time.Advance(SntpTimeSource.MaxAnswerTime);
        (await question).ShouldBeNull();
        (_time.UtcNow - _now).ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(9));
    }

    // --- This machine ---

    [TestMethod]
    [DataRow("127.0.1.1")]
    [DataRow("::1")]
    [DataRow("::ffff:127.0.0.1")]
    [DataRow("0.0.0.0")]
    [DataRow("::")]
    [DataRow("224.0.1.1")]
    [DataRow("ff02::101")]
    [DataRow("192.0.2.70")] // this machine's address on its network
    public async Task NameThatLeadsToThisMachineOrToNoServer_IsNotAsked(string address)
    {
        _network.OwnAddresses.Add(IPAddress.Parse("192.0.2.70"));
        AddServers(2)[0].Addresses = [IPAddress.Parse(address), IPAddress.Parse("2001:db8::5"), IPAddress.Parse("192.0.2.5")];

        (await AskAsync()).ShouldBeNull();
        _network.Requests.Select(r => r.Receiver.Address.ToString()).ShouldBe(["192.0.2.2"]);
    }

    // Many Linux systems have their own name as 127.0.1.1 besides its address on the network, in any order.
    [TestMethod]
    public async Task NameWithALoopbackAddressAmongOthers_IsNotAsked()
    {
        AddServers(2)[0].Addresses = [IPAddress.Parse("192.0.2.5"), IPAddress.Parse("127.0.1.1")];

        (await AskAsync()).ShouldBeNull();
        _network.Requests.Select(r => r.Receiver.Address.ToString()).ShouldBe(["192.0.2.2"]);
    }

    [TestMethod]
    [DataRow("localhost")]
    [DataRow("LOCALHOST.:123")]
    [DataRow("127.0.0.1")]
    [DataRow("127.0.1.1:1123")]
    [DataRow("::1")]
    [DataRow("[::1]:123")]
    [DataRow("::ffff:127.0.0.1")]
    public void New_ThisMachine_Throws(string server)
    {
        Should.Throw<ArgumentException>(() => new SntpTimeSource("a.example", server));
    }

    // --- The clocks ---

    // A machine so overloaded that no reading of the clocks is good enough gives no answer, rather than one that can be wrong by the pause.
    [TestMethod]
    [DataRow(5, int.MaxValue, true)]
    [DataRow(6, int.MaxValue, false)]
    [DataRow(240_000, 4, true)] // the clocks are read again
    public async Task ReadingOfTheClocks_ThatAlwaysTakesTooLong_GivesNothing(int milliseconds, int slowReadings, bool isAnswered)
    {
        AddServers(2);
        var source = new SntpTimeSource([.. _network.Hosts], _network, new SlowClock(_time, TimeSpan.FromMilliseconds(milliseconds), slowReadings));

        var offset = await source.AskAsync(Token);

        if (isAnswered)
            offset.ShouldNotBeNull().ShouldBe(TimeSpan.Zero, SntpTimeSource.MaxReadingTime);
        else
            offset.ShouldBeNull();

        _network.Requests.Count.ShouldBe(isAnswered ? 2 : 0);
    }

    // A pause that is short enough to be accepted and comes after the system clock was read. The offset counts from the reading of the monotonic clock before it,
    // so the pause is not part of it at all.
    [TestMethod]
    public async Task ShortPauseAfterTheReadingOfTheSystemClock_IsNotPartOfTheOffset()
    {
        AddServers(2);
        var source = new SntpTimeSource([.. _network.Hosts], _network, new SlowClock(_time, TimeSpan.FromMilliseconds(4), int.MaxValue) { IsSlowAfterwards = true });

        (await source.AskAsync(Token)).ShouldBe(TimeSpan.Zero);
    }

    // --- The requests ---

    [TestMethod]
    public async Task EachRequest_GoesToThePortOfItsServer_WithANumberOfItsOwn()
    {
        AddServers(2);
        var source = NewSource("server0:1123", "server1");

        await source.AskAsync(Token);
        await source.AskAsync(Token);

        _network.Requests.Select(r => r.Receiver.ToString()).ShouldBe(["192.0.2.1:1123", "192.0.2.2:123", "192.0.2.1:1123", "192.0.2.2:123"]);
        _network.Requests.Select(r => Convert.ToHexString(r.Datagram.AsSpan(40))).Distinct().Count().ShouldBe(4);
    }

    [TestMethod]
    public async Task Names_AreLookedUpForEachQuestion_AndAskedAtTheFirstAddress()
    {
        var servers = AddServers(2);
        var source = NewSource();

        servers[0].Addresses = [IPAddress.Parse("2001:db8::1"), IPAddress.Parse("192.0.2.50")];
        (await source.AskAsync(Token)).ShouldBe(TimeSpan.Zero);

        servers[0].Addresses = [IPAddress.Parse("192.0.2.51")];
        (await source.AskAsync(Token)).ShouldBe(TimeSpan.Zero);

        _network.Resolved.ShouldBe(["server0", "server1", "server0", "server1"]);
        _network.Requests.Select(r => r.Receiver.Address.ToString()).ShouldBe(["2001:db8::1", "192.0.2.2", "192.0.2.51", "192.0.2.2"]);
    }

    [TestMethod]
    public async Task Addresses_AreNotLookedUp()
    {
        AddServers(2);
        _network.Add("v6").Addresses = [IPAddress.Parse("2001:db8::1")];

        (await AskAsync("192.0.2.1", "[2001:DB8::1]:123")).ShouldBe(TimeSpan.Zero);
        _network.Resolved.ShouldBeEmpty();
    }

    [TestMethod]
    public async Task NameThatDoesNotExistOrHasNoAddress_IsAServerWithoutAnAnswer()
    {
        AddServers(2);
        _network.Add("empty").Addresses = [];

        (await AskAsync("server0", "unknown", "server1")).ShouldBe(TimeSpan.Zero);
        (await AskAsync("server0", "empty", "server1")).ShouldBe(TimeSpan.Zero);
        (await AskAsync("server0", "unknown")).ShouldBeNull();
    }

    [TestMethod]
    public async Task NameThatIsNeverResolved_CostsNoMoreThanItsLimit()
    {
        AddServers(3)[0].IsNeverResolved = true;

        var question = AskAsync();
        _time.Advance(SntpTimeSource.MaxResolveTime - TimeSpan.FromMilliseconds(41));
        question.IsCompleted.ShouldBeFalse();

        _time.Advance(TimeSpan.FromMilliseconds(41));
        (await question).ShouldBe(TimeSpan.Zero);
    }

    // What the lookup of Linux does: it goes on after its cancellation, for as long as it likes.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LookupThatIgnoresItsCancellation_DoesNotHoldTheQuestion(bool isCancelled)
    {
        AddServers(3)[0].StuckLookup = new TaskCompletionSource().Task;

        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var question = NewSource().AskAsync(source.Token);
        question.IsCompleted.ShouldBeFalse();

        if (isCancelled)
        {
            await source.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(question);
        }
        else
        {
            _time.Advance(SntpTimeSource.MaxResolveTime);
            (await question).ShouldBe(TimeSpan.Zero);
        }
    }

    [TestMethod]
    public async Task LookupThatFailsAfterItWasAbandoned_IsObserved()
    {
        var failure = new SocketException((int)SocketError.TryAgain);
        bool isUnobserved = false;

        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.InnerExceptions.Contains(failure))
                isUnobserved = true;
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;

        try
        {
            var lookup = await AbandonLookupAsync(failure);
            await SntpTestExtensions.UntilAsync(() => !IsAlive(lookup), Token);
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        isUnobserved.ShouldBeFalse();
    }

    // --- Cancellation ---

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Cancellation_EndsTheQuestionAndClosesTheSockets(bool isBeingResolved)
    {
        foreach (var server in AddServers(3))
        {
            server.Answers = _ => [];
            server.IsNeverResolved = isBeingResolved;
        }

        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var question = NewSource().AskAsync(source.Token);

        question.IsCompleted.ShouldBeFalse();
        _network.OpenSockets.ShouldBe(isBeingResolved ? 0 : 3);

        // The clock stands still, so nothing but the cancellation can end it.
        await source.CancelAsync();
        (await Should.ThrowAsync<OperationCanceledException>(question)).CancellationToken.ShouldBe(source.Token);

        _network.OpenSockets.ShouldBe(0);
        _time.ManualTimersSet.ShouldBe(0);
    }

    [TestMethod]
    public async Task CancelledToken_AsksNothing()
    {
        AddServers(2);

        await Should.ThrowAsync<OperationCanceledException>(() => NewSource().AskAsync(new CancellationToken(true)));
        _network.Resolved.ShouldBeEmpty();
    }

    // --- The servers ---

    [TestMethod]
    [DataRow("a.example", "A.Example")]
    [DataRow("a.example", "a.example:123")]
    [DataRow("a.example", "a.example:1123")]
    [DataRow("192.0.2.1", "192.0.2.1:1123")]
    [DataRow("2001:db8::1", "[2001:DB8:0::1]")]
    [DataRow("192.0.2.1", "::ffff:192.0.2.1")]
    [DataRow("a.example", "a.example.")]
    [DataRow("B\u00DCCHER.example", "xn--bcher-kva.example")]
    public void New_TheSameServerTwice_Throws(string first, string second)
    {
        Should.Throw<ArgumentException>(() => new SntpTimeSource(first, second));
        Should.Throw<ArgumentException>(() => new SntpTimeSource(first, "b.example", second));
    }

    [TestMethod]
    public void New_FewerThanTwoServers_Throws()
    {
        Should.Throw<ArgumentException>(() => new SntpTimeSource([], _network, _time));
        Should.Throw<ArgumentException>(() => new SntpTimeSource(["a.example"], _network, _time));
        Should.Throw<ArgumentException>(() => new SntpTimeSource("a.example", null!));
        Should.Throw<ArgumentException>(() => new SntpTimeSource("a.example", string.Empty));
    }

    [TestMethod]
    [DataRow(" ")]
    [DataRow(":123")]
    [DataRow("a.example:")]
    [DataRow("a.example:0")]
    [DataRow("a.example:65536")]
    [DataRow("a.example:+1")]
    [DataRow("a.example:ntp")]
    [DataRow("a b")]
    [DataRow("a.example/x")]
    [DataRow("ntp://a.example")]
    [DataRow("[a.example]")]
    [DataRow("[192.0.2.1]")]
    [DataRow("[2001:db8::1")]
    [DataRow("[2001:db8::1]:")]
    [DataRow("[]")]
    [DataRow("[")]
    [DataRow("[[2001:db8::1]]")]
    [DataRow("2001:db8::1/64")]
    [DataRow("192.0.2.010")]
    [DataRow("192.0.2.1.")]
    [DataRow("192.0.2.256")]
    [DataRow("192.0.2.1.5")]
    [DataRow("0xC0.0.2.1")]
    [DataRow("0xC0000201")]
    [DataRow("0xC0.0x1")]
    [DataRow("192.0.2.0x1")]
    [DataRow("3221225985")]
    [DataRow("\uFF11.\uFF12.\uFF13.\uFF14")] // full-width digits, which an internationalised name maps to 1.2.3.4
    [DataRow("a.example.123")]
    [DataRow("a..example")]
    [DataRow(".")]
    [DataRow("0.0.0.0")]
    [DataRow("0.0.0.1")]
    [DataRow("::")]
    [DataRow("255.255.255.255")]
    [DataRow("224.0.1.1")]
    [DataRow("240.0.0.1")]
    [DataRow("ff02::101")]
    public void New_NotAServer_Throws(string server)
    {
        Should.Throw<ArgumentException>(() => new SntpTimeSource("b.example", server));
    }

    [TestMethod]
    [DataRow("NTP.example.com", "ntp.example.com", 123)]
    [DataRow("ntp.example.com:1123", "ntp.example.com", 1123)]
    [DataRow("ntp", "ntp", 123)]
    [DataRow("192.0.2.1", "192.0.2.1", 123)]
    [DataRow("223.255.255.254", "223.255.255.254", 123)]
    [DataRow("1.pool.example", "1.pool.example", 123)]
    [DataRow("time-1", "time-1", 123)]
    [DataRow("fd00::1", "fd00::1", 123)]
    [DataRow("192.0.2.1:65535", "192.0.2.1", 65535)]
    [DataRow("2001:DB8::1", "2001:db8::1", 123)]
    [DataRow("2001:db8:0:0::123", "2001:db8::123", 123)]
    [DataRow("[2001:db8::1]", "2001:db8::1", 123)]
    [DataRow("[2001:db8::1]:1", "2001:db8::1", 1)]
    public void Server_IsParsed(string text, string host, int port)
    {
        SntpServer.Parse(text).ShouldBe(new SntpServer(host, port));
    }

    // --- The key ---

    [TestMethod]
    public void ValidationKey_IsEqualForTheSameServersOnly()
    {
        object key = GetKey(new SntpTimeSource("a.example", "b.example", "c.example:1123"));

        foreach (var same in new[] {
            new SntpTimeSource("a.example", "b.example", "c.example:1123"),
            new SntpTimeSource("C.EXAMPLE:1123", "B.example:123", "a.Example"),
            new SntpTimeSource("a.example.", "b.example", "c.example.:1123"),
        })
        {
            GetKey(same).Equals(key).ShouldBeTrue();
            GetKey(same).GetHashCode().ShouldBe(key.GetHashCode());
        }

        foreach (var other in new[] {
            new SntpTimeSource("a.example", "b.example"),
            new SntpTimeSource("a.example", "b.example", "c.example"),
            new SntpTimeSource("a.example", "b.example", "d.example:1123"),
            new SntpTimeSource("a.example", "b.example", "c.example:1123", "d.example"),
        })
        {
            GetKey(other).Equals(key).ShouldBeFalse();
        }
    }

    // --- The network of the operating system ---

    // Between two sockets of this machine, which needs no network. It is all that the scripted network stands in for but the lookup of a name.
    [TestMethod]
    public async Task OperatingSystemNetwork_SendsReceivesAndEndsAWait()
    {
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var endpoint = (IPEndPoint)server.LocalEndPoint!;

        using var client = SntpNetwork.Instance.OpenSocket(AddressFamily.InterNetwork);
        await client.SendAsync(new byte[] { 1, 2, 3 }, endpoint, Token);

        byte[] buffer = new byte[ushort.MaxValue];
        var request = await server.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), Token);
        buffer[..request.ReceivedBytes].ShouldBe([1, 2, 3]);

        await server.SendToAsync(new byte[2000], SocketFlags.None, request.RemoteEndPoint, Token);
        var (length, sender) = await client.ReceiveAsync(buffer, Token);
        length.ShouldBe(2000);
        sender.ShouldBe(endpoint);

        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var wait = client.ReceiveAsync(buffer, source.Token).AsTask();
        await source.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(wait);
    }

    // The name that every machine has, and whose lookup needs no network.
    [TestMethod]
    public async Task OperatingSystemNetwork_LooksUpAName()
    {
        var addresses = await SntpNetwork.Instance.ResolveAsync("localhost", Token).OrFailAsync();

        addresses.ShouldNotBeEmpty();
        addresses.ShouldAllBe(a => IPAddress.IsLoopback(a));
    }

    [TestMethod]
    public void OperatingSystemNetwork_KnowsTheAddressesOfThisMachine()
    {
        SntpNetwork.Instance.IsThisMachine(IPAddress.Loopback).ShouldBeTrue();

        if (Socket.OSSupportsIPv6)
            SntpNetwork.Instance.IsThisMachine(IPAddress.IPv6Loopback).ShouldBeTrue();

        // Addresses that are on no machine. There can be no route to them, which is no failure of the check.
        SntpNetwork.Instance.IsThisMachine(IPAddress.Parse("192.0.2.1")).ShouldBeFalse();
        SntpNetwork.Instance.IsThisMachine(IPAddress.Parse("2001:db8::1")).ShouldBeFalse();
    }

    // Without a route, or without a socket at all, the interfaces still tell it.
    [TestMethod]
    public void OperatingSystemNetwork_KnowsTheAddressesOfItsInterfaces()
    {
        var network = new SntpNetwork(_ => throw new SocketException((int)SocketError.NetworkUnreachable));

        network.IsThisMachine(IPAddress.Loopback).ShouldBeTrue();
        network.IsThisMachine(IPAddress.Parse("192.0.2.1")).ShouldBeFalse();
    }

    [TestMethod]
    public void OperatingSystemNetwork_KnowsThisMachineAlsoIfTheInterfacesCannotBeRead()
    {
        var network = new SntpNetwork(getInterfaces: () => throw new NetworkInformationException());

        network.GetOwnAddresses().ShouldBeEmpty();
        network.IsThisMachine(IPAddress.Loopback).ShouldBeTrue();
    }

    // Link-local addresses are the ones that have a zone, and can be named without it.
    [TestMethod]
    public void OperatingSystemNetwork_KnowsItsLinkLocalAddresses_WithAndWithoutTheZone()
    {
        foreach (var address in SntpNetwork.Instance.GetOwnAddresses().Where(a => a.IsIPv6LinkLocal))
        {
            SntpNetwork.Instance.IsThisMachine(address).ShouldBeTrue();
            SntpNetwork.Instance.IsThisMachine(new IPAddress(address.GetAddressBytes())).ShouldBeTrue();
        }
    }

    [TestMethod]
    public void OperatingSystemNetwork_ClosesItsSockets()
    {
        var sockets = new List<Socket>();

        var network = new SntpNetwork(family => {
            var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
            sockets.Add(socket);
            return socket;
        });

        network.IsThisMachine(IPAddress.Loopback);
        network.IsThisMachine(IPAddress.Parse("192.0.2.1"));
        network.OpenSocket(AddressFamily.InterNetwork).Dispose();

        sockets.Count.ShouldBe(3);
        sockets.ShouldAllBe(s => s.SafeHandle.IsClosed);
    }

    private int RequestsTo(FakeSntpServer server) => _network.Requests.Count(r => server.Addresses.Contains(r.Receiver.Address));

    private static bool IsAlive(WeakReference reference)
    {
        GC.Collect();
        return reference.IsAlive;
    }

    // Asks with a lookup that is given up and fails afterwards, and returns its task, which nothing refers to any more.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference> AbandonLookupAsync(Exception failure)
    {
        var network = new FakeSntpNetwork(_time);
        network.Add("b");
        network.Add("c");
        var lookup = new TaskCompletionSource();
        network.Add("a").StuckLookup = lookup.Task;

        var question = new SntpTimeSource(["a", "b", "c"], network, _time.ManualTimers).AskAsync(Token);
        _time.Advance(SntpTimeSource.MaxResolveTime);
        (await question).ShouldBe(TimeSpan.Zero);

        var reference = new WeakReference(network.LastStuckLookup);
        network.LastStuckLookup = null;
        lookup.SetException(failure);
        _ = lookup.Task.Exception;
        return reference;
    }

    private static Func<byte[], IEnumerable<FakeSntpDatagram>> NewKiss(string code)
    {
        return request => [
            new(TimeSpan.FromMilliseconds(20), () => {
                byte[] answer = SntpPacketTests.NewAnswer(0, 0, BinaryPrimitives.ReadUInt64BigEndian(request.AsSpan(40)));
                answer[0] = 0xE4;
                answer[1] = 0;
                Encoding.Latin1.GetBytes(code).CopyTo(answer, 12);
                return answer;
            }),
        ];
    }

    // Adds servers under the names dual1, dual2 and so on that have an IPv6 address first and then an IPv4 address. At the IPv4 address they always answer.
    private List<FakeSntpServer> AddDualStackServers(int count)
    {
        foreach (int i in Enumerable.Range(1, count))
            _network.Add($"v4-{i}");

        var servers = new List<FakeSntpServer>();

        foreach (int i in Enumerable.Range(1, count))
        {
            var server = _network.Add($"dual{i}");
            server.Addresses = [IPAddress.Parse($"2001:db8::{i}"), IPAddress.Parse($"192.0.2.{i}")];
            servers.Add(server);
        }

        return servers;
    }

    private static object GetKey(IReferenceTimeSourceKey source) => source.ValidationKey;

    private static byte[] Change(byte[] data, int index)
    {
        data[index] ^= 1;
        return data;
    }

    // Adds servers that are right, under the names server0, server1 and so on.
    private List<FakeSntpServer> AddServers(int count) => [.. Enumerable.Range(0, count).Select(i => _network.Add($"server{i}"))];

    private SntpTimeSource NewSource(params string[] servers)
    {
        return new SntpTimeSource(servers.Length > 0 ? servers : [.. _network.Hosts], _network, _time.ManualTimers);
    }

    private Task<TimeSpan?> AskAsync(params string[] servers) => NewSource(servers).AskAsync(Token);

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

    // A clock whose monotonic reading counts nanoseconds.
    private sealed class NanosecondClock(ManualTimeProvider clock) : TimeProvider
    {
        public override long TimestampFrequency => 1_000_000_000;

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override long GetTimestamp() => clock.GetTimestamp() * (TimestampFrequency / clock.TimestampFrequency);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            return clock.ManualTimers.CreateTimer(callback, state, dueTime, period);
        }
    }

    // A clock on which this many readings of the system time take this long.
    private sealed class SlowClock(ManualTimeProvider clock, TimeSpan delay, int slowReadings) : TimeProvider
    {
        private int _readings;

        // Whether the time passes after the reading, and not before it.
        public bool IsSlowAfterwards { get; init; }

        public override long TimestampFrequency => clock.TimestampFrequency;

        public override DateTimeOffset GetUtcNow()
        {
            var now = clock.GetUtcNow();

            if (_readings++ < slowReadings)
                clock.Advance(delay);

            return IsSlowAfterwards ? now : clock.GetUtcNow();
        }

        public override long GetTimestamp() => clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            return clock.ManualTimers.CreateTimer(callback, state, dueTime, period);
        }
    }
}
