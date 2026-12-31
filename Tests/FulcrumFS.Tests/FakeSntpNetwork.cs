using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using FulcrumFS.Sntp;

namespace FulcrumFS;

// A network of time servers whose answers a test scripts. Nothing of it waits in real time: an answer moves the clock on by the time that it takes, and a
// socket that has nothing more to receive waits until it is cancelled. Everything runs on the thread of the test until then, so once a question has been asked
// and is not completed, every one of its servers is waiting. What follows a time limit runs on other threads, for several servers at the same time.
internal sealed class FakeSntpNetwork(ManualTimeProvider time) : ISntpNetwork
{
    // The seconds from 1900-01-01 to 1970-01-01, by RFC 868.
    private const long UnixEpoch = 2_208_988_800;

    private readonly Lock _sync = new();
    private readonly List<string> _resolved = [];
    private readonly List<(IPEndPoint Receiver, byte[] Datagram)> _requests = [];
    private readonly ManualTimeProvider _time = time;
    private readonly DateTimeOffset _start = time.UtcNow;
    private readonly Dictionary<string, FakeSntpServer> _servers = [];
    private int _openSockets;

    // What the servers have for the right time. It moves with the monotonic clock only, so a test can set the system clock as it likes.
    public DateTimeOffset ReferenceTime => _start + TimeSpan.FromTicks(_time.GetTimestamp());

    public int OpenSockets => Volatile.Read(ref _openSockets);

    public SntpRefusals Refusals { get; } = new();

    // The addresses that are this machine's own.
    public HashSet<IPAddress> OwnAddresses { get; } = [];

    public IEnumerable<string> Hosts => _servers.Keys;

    // The names that were looked up so far.
    public List<string> Resolved
    {
        get {
            lock (_sync)
                return [.. _resolved];
        }
    }

    // The requests that were sent so far.
    public List<(IPEndPoint Receiver, byte[] Datagram)> Requests
    {
        get {
            lock (_sync)
                return [.. _requests];
        }
    }

    // Adds a server at an address of its own, which answers in 20 ms that it is this far from the right time.
    public FakeSntpServer Add(string host, double errorInSeconds = 0)
    {
        var server = new FakeSntpServer { Addresses = [IPAddress.Parse($"192.0.2.{_servers.Count + 1}")] };
        server.Answers = request => [new(TimeSpan.FromMilliseconds(20), () => GetAnswer(request, errorInSeconds))];

        _servers.Add(host, server);
        return server;
    }

    // A right answer to a request, at the present time.
    public byte[] GetAnswer(byte[] request, double errorInSeconds = 0)
    {
        ulong now = ToTimestamp(ReferenceTime.AddSeconds(errorInSeconds));
        return SntpPacketTests.NewAnswer(now, now, BinaryPrimitives.ReadUInt64BigEndian(request.AsSpan(40)));
    }

    // Whether no server answers any more.
    public bool IsSilent { get; set; }

    // The task of the last lookup that waited for FakeSntpServer.StuckLookup.
    public Task? LastStuckLookup { get; set; }

    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        var task = ResolveCoreAsync(host, cancellationToken);

        if (_servers.TryGetValue(host, out var server) && server.StuckLookup is not null)
            LastStuckLookup = task;

        return task;
    }

    private async Task<IReadOnlyList<IPAddress>> ResolveCoreAsync(string host, CancellationToken cancellationToken)
    {
        lock (_sync)
            _resolved.Add(host);

        if (!_servers.TryGetValue(host, out var server))
            throw new SocketException((int)SocketError.HostNotFound);

        if (server.IsNeverResolved)
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

        if (server.StuckLookup is { } lookup)
            await lookup;

        return server.Addresses;
    }

    public bool IsThisMachine(IPAddress address) => OwnAddresses.Contains(address);

    public IReadOnlyList<IPAddress> GetOwnAddresses() => [.. OwnAddresses];

    public ISntpSocket OpenSocket(AddressFamily addressFamily) => new FakeSocket(this, addressFamily);

    private static ulong ToTimestamp(DateTimeOffset time)
    {
        long ticks = (time - DateTimeOffset.UnixEpoch).Ticks + (UnixEpoch * TimeSpan.TicksPerSecond);
        long seconds = ticks / TimeSpan.TicksPerSecond;
        ulong fraction = (((ulong)(ticks % TimeSpan.TicksPerSecond) << 32) + (ulong)TimeSpan.TicksPerSecond - 1) / (ulong)TimeSpan.TicksPerSecond;

        return ((ulong)seconds << 32) | fraction;
    }

    private sealed class FakeSocket : ISntpSocket
    {
        private readonly FakeSntpNetwork _network;
        private readonly AddressFamily _addressFamily;
        private readonly Queue<FakeSntpDatagram> _datagrams = [];
        private IPEndPoint? _receiver;
        private bool _isDisposed;

        public FakeSocket(FakeSntpNetwork network, AddressFamily addressFamily)
        {
            _network = network;
            _addressFamily = addressFamily;
            Interlocked.Increment(ref network._openSockets);
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, IPEndPoint receiver, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            receiver.AddressFamily.ShouldBe(_addressFamily);

            byte[] request = datagram.ToArray();
            _receiver = receiver;

            lock (_network._sync)
                _network._requests.Add((receiver, request));

            if (!_network.IsSilent && _network._servers.Values.FirstOrDefault(s => s.Addresses.Contains(receiver.Address)) is { } server)
            {
                foreach (var answer in server.Answers(request))
                    _datagrams.Enqueue(answer);
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask<(int Length, IPEndPoint Sender)> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!_datagrams.TryDequeue(out var datagram))
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            // Half of the time passes on each way, and the server takes none.
            _network._time.Advance(datagram!.Delay / 2);
            byte[] data = datagram.GetData();
            _network._time.Advance(datagram.Delay / 2);

            data.CopyTo(buffer);
            return (data.Length, datagram.Sender ?? new IPEndPoint(_receiver!.Address, _receiver.Port));
        }

        public void Dispose()
        {
            if (!_isDisposed)
                Interlocked.Decrement(ref _network._openSockets);

            _isDisposed = true;
        }
    }
}

internal sealed class FakeSntpServer
{
    public required IPAddress[] Addresses { get; set; }

    public bool IsNeverResolved { get; set; }

    // What the lookup waits for without regard to its cancellation, as that of Linux does.
    public Task? StuckLookup { get; set; }

    // The datagrams that come after a request.
    public Func<byte[], IEnumerable<FakeSntpDatagram>> Answers { get; set; } = _ => [];
}

// A datagram that arrives this long after the socket began to wait for it, from the address that was asked if there is no other. Its data is made half way.
internal sealed record FakeSntpDatagram(TimeSpan Delay, Func<byte[]> GetData, IPEndPoint? Sender = null);
