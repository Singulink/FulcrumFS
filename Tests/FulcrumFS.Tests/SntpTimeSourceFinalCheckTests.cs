using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FulcrumFS.Sntp;

namespace FulcrumFS;

// What the last check of slice C2 found, and the gaps that it closed in the tests.
[PrefixTestClass]
public sealed class SntpTimeSourceFinalCheckTests
{
    private readonly ManualTimeProvider _time = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeSntpNetwork _network;

    public SntpTimeSourceFinalCheckTests()
    {
        _network = new FakeSntpNetwork(_time);
    }

    public required TestContext TestContext { get; set; }

    // --- Findings ---

    // A systemd service with RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX: the interfaces cannot be read (NetworkInformationException), and a socket can be
    // connected. This machine is 5 hours ahead and the servers follow it, at an IPv4 address that the connect check knows.
    [TestMethod]
    public async Task ServersThatFollowThisMachine_AreRefusedAlsoIfTheInterfacesCannotBeRead()
    {
        _network.OwnAddresses.Add(IPAddress.Parse("192.0.2.70"));
        _time.UtcNow += TimeSpan.FromHours(5);
        AddServer("a", 3, 0.02, "\xC0\x00\x02\x46", errorInSeconds: 5 * 3600);
        AddServer("b", 3, 0.02, "\xC0\x00\x02\x46", errorInSeconds: 5 * 3600);

        var source = new SntpTimeSource(["a", "b"], new NetworkWithHiddenInterfaces(_network), _time.ManualTimers);
        (await source.AskAsync(TestContext.CancellationToken)).ShouldBeNull();
    }

    // What the ntpd of BusyBox sends as a server that was given no peers ("ntpd -l"): its own unchecked clock at stratum 1, with no error, set just now, and with
    // no identifier, since it has no reference clock that it could name.
    [TestMethod]
    public async Task PrimaryServersThatNameNoReferenceClock_AreNotUsed()
    {
        AddServer("a", 1, 0, "\0\0\0\0", age: 0);
        AddServer("b", 1, 0, "\0\0\0\0", age: 0);

        (await AskAsync()).ShouldBeNull();
    }

    // --- Gaps in the tests ---

    // What time.cloudflare.com sends: a source with a private address. Only the same address is a loop, and not another one of the same network.
    [TestMethod]
    public async Task SourceWithAPrivateAddress_IsUsed_UnlessItIsThisMachine()
    {
        _network.OwnAddresses.Add(IPAddress.Parse("10.214.8.5"));
        AddServer("a", 3, 0.0006, "\x0A\xD6\x08\x04");
        AddServer("b", 3, 0.0006, "\x0A\xD6\x08\x04");

        (await AskAsync()).ShouldBe(TimeSpan.Zero);
    }

    // A loop is an answer that cannot be used, and not a silence that sends the question to the other address. The servers have stratum 2, as
    // those have that follow a machine with nothing but its own clock (stratum 1, LOCL).
    [TestMethod]
    public async Task ServerThatFollowsThisMachine_IsNotAskedAtItsOtherAddress()
    {
        _network.OwnAddresses.Add(IPAddress.Parse("192.0.2.70"));

        foreach (string host in (string[])["a", "b"])
            AddServer(host, 2, 0.02, "\xC0\x00\x02\x46").Addresses = [IPAddress.Parse($"2001:db8::{host}"), IPAddress.Parse($"198.51.100.{(int)host[0]}")];

        (await AskAsync()).ShouldBeNull();
        _network.Requests.Count.ShouldBe(2);
    }

    private Task<TimeSpan?> AskAsync()
    {
        return new SntpTimeSource([.. _network.Hosts], _network, _time.ManualTimers).AskAsync(TestContext.CancellationToken);
    }

    private FakeSntpServer AddServer(string host, byte stratum, double rootDispersion, string referenceId, double age = 64, double errorInSeconds = 0)
    {
        var server = _network.Add(host);

        server.Answers = request => [
            new(TimeSpan.FromMilliseconds(20), () => {
                byte[] answer = _network.GetAnswer(request, errorInSeconds);
                answer[1] = stratum;
                BinaryPrimitives.WriteInt32BigEndian(answer.AsSpan(4), 0);
                BinaryPrimitives.WriteUInt32BigEndian(answer.AsSpan(8), (uint)(rootDispersion * 65536));
                Encoding.Latin1.GetBytes(referenceId).CopyTo(answer, 12);
                BinaryPrimitives.WriteUInt64BigEndian(answer.AsSpan(16), BinaryPrimitives.ReadUInt64BigEndian(answer.AsSpan(40)) - (ulong)(age * (1L << 32)));
                return answer;
            }),
        ];

        return server;
    }

    private sealed class NetworkWithHiddenInterfaces(FakeSntpNetwork network) : ISntpNetwork
    {
        public SntpRefusals Refusals => network.Refusals;

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken) => network.ResolveAsync(host, cancellationToken);

        public bool IsThisMachine(IPAddress address) => network.IsThisMachine(address);

        public IReadOnlyList<IPAddress> GetOwnAddresses() => [];

        public ISntpSocket OpenSocket(AddressFamily addressFamily) => network.OpenSocket(addressFamily);
    }
}
