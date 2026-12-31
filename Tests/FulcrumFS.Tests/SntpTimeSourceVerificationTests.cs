using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using FulcrumFS.Sntp;

namespace FulcrumFS;

// What the verification of the fixes for the review of slice C2 found, and the gaps that it closed in the tests.
[PrefixTestClass]
public sealed class SntpTimeSourceVerificationTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly ManualTimeProvider _time = new(_now);
    private readonly FakeSntpNetwork _network;

    public SntpTimeSourceVerificationTests()
    {
        _network = new FakeSntpNetwork(_time);
    }

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    // --- Findings ---

    // The headers that time.windows.com and time.nist.gov sent on 2026-12-31 to a request of version 4. Windows time servers know version 3 only, whose packet is
    // the same.
    [TestMethod]
    public async Task ServersThatAnswerWithVersion3_AreUsed()
    {
        AddServer("time.windows.com", 0x1C, 4, 0.0001, 0.0101, "VMTP", 7.61);
        AddServer("time.nist.gov", 0x1C, 1, 0.0002, 0.0005, "NIST", 92.65);

        (await AskAsync()).ShouldBe(TimeSpan.Zero);
    }

    // This machine serves time itself, from its own clock that is 5 hours ahead, and two of the three servers set theirs from it: the reference identifier of a
    // server of stratum 2 and up is the IPv4 address of its source. RFC 5905 (A.5.5.3, fit()) refuses such a loop: p->refid == p->dstaddr.
    [TestMethod]
    public async Task ServersThatFollowThisMachine_AreNotAReferenceForIt()
    {
        _network.OwnAddresses.Add(IPAddress.Parse("192.0.2.70"));
        _time.UtcNow += TimeSpan.FromHours(5);

        AddServer("a", 0x24, 3, 0.001, 0.02, "\xC0\x00\x02\x46", 64, errorInSeconds: 5 * 3600);
        AddServer("b", 0x24, 3, 0.001, 0.02, "\xC0\x00\x02\x46", 64, errorInSeconds: 5 * 3600);
        AddServer("c", 0x24, 2, 0.001, 0.02, "\xC6\x33\x64\x01", 64);

        (await AskAsync()).ShouldBeNull();
    }

    // The same over IPv6, where the identifier is the first four bytes of the MD5 hash of the address (RFC 5905, section 7.3). The MD5 hash of the 16 bytes
    // 20010DB8000000000000000000000070 begins with AB05214C.
    [TestMethod]
    [DataRow("2001:db8::70", true)]
    [DataRow("2001:db8::71", false)]
    public async Task ServersThatFollowThisMachineOverIPv6_AreNotAReferenceForIt(string ownAddress, bool isLoop)
    {
        _network.OwnAddresses.Add(IPAddress.Parse(ownAddress));
        AddServer("a", 0x24, 3, 0.001, 0.02, "\xAB\x05\x21\x4C", 64);
        AddServer("b", 0x1C, 3, 0.001, 0.02, "\xAB\x05\x21\x4C", 64);

        (await AskAsync()).ShouldBe(isLoop ? null : TimeSpan.Zero);
    }

    // At stratum 1 the identifier is text and no address: "GPS" is 71.80.83.0.
    [TestMethod]
    public async Task IdentifierOfAPrimaryServer_IsNotTakenForAnAddress()
    {
        _network.OwnAddresses.Add(IPAddress.Parse("71.80.83.0"));
        AddServer("a", 0x24, 1, 0, 0, "GPS\0", 64);
        AddServer("b", 0x24, 1, 0, 0, "GPS\0", 64);

        (await AskAsync()).ShouldBe(TimeSpan.Zero);
    }

    // Primary servers as RFC 4330 (section 6) has them, whose receivers failed a year ago: the leap indicator stays, the root delay and dispersion are 0, and only
    // the time of the last update shows it. The longest interval between two updates in NTP is 2^17 seconds, or 36 hours (section 4), which has to be let through.
    [TestMethod]
    [DataRow(131_072.0, true)]
    [DataRow(365 * 86_400.0, false)]
    public async Task ServersWhoseClockWasLastSetLongAgo_AreNotUsed(double age, bool isUsed)
    {
        AddServer("a", 0x24, 1, 0, 0, "GPS\0", age);
        AddServer("b", 0x24, 1, 0, 0, "GPS\0", age);

        (await AskAsync()).ShouldBe(isUsed ? TimeSpan.Zero : null);
    }

    // On Linux this fails where an interface has a second IPv4 address in the same network: the system sends to that one from the first one. On a machine
    // without one it passes.
    [TestMethod]
    public void EveryAddressOfThisMachine_IsKnown()
    {
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(i => i.OperationalStatus is OperationalStatus.Up || i.Name.StartsWith("dummy", StringComparison.Ordinal))
            .SelectMany(i => i.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily is AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));

        addresses.Where(a => !SntpNetwork.Instance.IsThisMachine(a)).ShouldBeEmpty();
    }

    [TestMethod]
    public void LoopbackAddressWithAZone_IsThisMachine()
    {
        Should.Throw<ArgumentException>(() => SntpServer.Parse("::1%1"));
    }

    // --- Gaps in the tests ---

    // The cancellation of the caller while the servers are asked at their second address.
    [TestMethod]
    public async Task Cancellation_WhileTheSecondAddressIsAsked_EndsTheQuestionAndClosesTheSockets()
    {
        foreach (int i in Enumerable.Range(1, 2))
            _network.Add($"dual{i}").Addresses = [IPAddress.Parse($"2001:db8::{i}"), IPAddress.Parse($"192.0.2.{i}")];

        _network.IsSilent = true;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var question = NewSource().AskAsync(source.Token);

        _time.Advance(SntpTimeSource.MaxAnswerTime);

        await SntpTestExtensions.UntilAsync(() => _network.OpenSockets is 2 && _network.Requests.Count is 4, Token);

        await source.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(question);
        _network.OpenSockets.ShouldBe(0);
        _time.ManualTimersSet.ShouldBe(0);
    }

    // What a server sent is forgotten a day after its rest has ended, so the memory does not grow with every address that a name ever led to.
    [TestMethod]
    public void Refusals_AreForgottenADayAfterTheyEnded()
    {
        const uint Rate = 0x5241_5445;
        var server = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 123);
        var refusals = new SntpRefusals();

        refusals.Add(server, Rate, _time);
        _time.Advance(SntpRefusals.FirstRateRestTime + SntpRefusals.MaxRestTime + TimeSpan.FromSeconds(1));
        refusals.Add(new IPEndPoint(IPAddress.Parse("192.0.2.2"), 123), Rate, _time);
        refusals.Add(server, Rate, _time);

        // A first time again, and not the second one with twice the rest.
        _time.Advance(SntpRefusals.FirstRateRestTime);
        refusals.IsResting(server, _time).ShouldBeFalse();
    }

    // DENY during the rest that RATE gave is the stronger one, and RATE does not shorten that of DENY.
    [TestMethod]
    [DataRow(0x5241_5445u, 0x4445_4E59u)]
    [DataRow(0x4445_4E59u, 0x5241_5445u)]
    public void Refusals_TheLongerRestCounts(uint first, uint second)
    {
        var server = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 123);
        var refusals = new SntpRefusals();
        refusals.Add(server, first, _time);
        refusals.Add(server, second, _time);

        _time.Advance(SntpRefusals.MaxRestTime - TimeSpan.FromSeconds(1));
        refusals.IsResting(server, _time).ShouldBeTrue();
    }

    // The resolver of Linux asks the second name server after 5 seconds if the first is down, which took 5.20 seconds in all on a real one.
    [TestMethod]
    public async Task LookupThatNeedsTheSecondNameServer_IsWaitedFor()
    {
        var lookup = new TaskCompletionSource();
        _network.Add("a").StuckLookup = lookup.Task;
        _network.Add("b").StuckLookup = lookup.Task;

        var question = AskAsync();
        _time.Advance(TimeSpan.FromSeconds(5.5));
        lookup.SetResult();

        (await question).ShouldNotBeNull().ShouldBe(TimeSpan.Zero, TimeSpan.FromMilliseconds(60));
    }

    // Only a usable answer ends the doubling of the rest, and not one of a server that is not synchronized or that follows this machine.
    [TestMethod]
    [DataRow((byte)0xE4, "\xC0\x00\x02\x63")]
    [DataRow((byte)0x24, "\xC0\x00\x02\x46")]
    public async Task UnusableAnswer_DoesNotMakeARefusalForgotten(byte flags, string referenceId)
    {
        _network.OwnAddresses.Add(IPAddress.Parse("192.0.2.70"));
        const uint Rate = 0x5241_5445;
        _network.Add("a");
        _network.Add("b");
        AddServer("c", flags, 2, 0, 0, referenceId, 64);
        var server = new IPEndPoint(IPAddress.Parse("192.0.2.3"), 123);

        _network.Refusals.Add(server, Rate, _time);
        _time.Advance(SntpRefusals.FirstRateRestTime);
        (await AskAsync()).ShouldBe(TimeSpan.Zero);
        _network.Requests.Count.ShouldBe(3);

        _network.Refusals.Add(server, Rate, _time);
        _time.Advance(SntpRefusals.FirstRateRestTime);
        _network.Refusals.IsResting(server, _time).ShouldBeTrue();
    }

    // Adds a server at an address of its own that answers with this header, and whose clock was last set this many seconds ago.
    private void AddServer(
        string host, byte flags, byte stratum, double rootDelay, double rootDispersion, string referenceId, double age, double errorInSeconds = 0)
    {
        _network.Add(host).Answers = request => [
            new(TimeSpan.FromMilliseconds(20), () => {
                byte[] answer = _network.GetAnswer(request, errorInSeconds);
                answer[0] = flags;
                answer[1] = stratum;
                BinaryPrimitives.WriteInt32BigEndian(answer.AsSpan(4), (int)(rootDelay * 65536));
                BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(8), (uint)(rootDispersion * 65536));
                Encoding.Latin1.GetBytes(referenceId).CopyTo(answer, 12);

                ulong sent = BinaryPrimitives.ReadUInt64BigEndian(answer.AsSpan(40));
                BinaryPrimitives.WriteUInt64BigEndian(answer.AsSpan(16), sent - (ulong)(age * (1L << 32)));
                return answer;
            }),
        ];
    }

    private SntpTimeSource NewSource() => new([.. _network.Hosts], _network, _time.ManualTimers);

    private Task<TimeSpan?> AskAsync() => NewSource().AskAsync(Token);
}
