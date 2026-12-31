using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FulcrumFS.Sntp;
using Singulink.Collections;

namespace FulcrumFS;

/// <summary>
/// Checks the system clock against time servers on the network, with the Simple Network Time Protocol (SNTP). It is the reference time source that a backup
/// policy needs by default (see <see cref="FileRepoOptions.UseBackupServices"/>).
/// </summary>
/// <remarks>
/// <para>
/// Backups expire by the system clock, so a clock that is wrong could let them expire too early. This source asks several servers what time it is, and answers
/// only if they agree: more than half of the servers that it was given, and at least two, must answer within 1 second of each other. Otherwise it says that it
/// cannot tell. No backup expires then, and nothing else stops.</para>
/// <para>
/// <b>Name three servers or more.</b> With two, both have to answer and agree each time. With three, one can be down or wrong, and with five, two can.</para>
/// <para>
/// <b>Do not name the servers that this machine sets its own clock from.</b> A server that is wrong would set the clock wrong and then confirm it. What a check
/// is worth depends on how independent the servers are:</para>
/// <list type="bullet">
/// <item>The servers of a company are a good choice if they get their time from outside, such as from a satellite receiver or from public servers, and this
/// machine does not get its time from them. The domain controllers of a Windows domain are a poor one for a machine in the domain, which sets its clock from
/// them. So is the host of a virtual machine that sets the clock of the machine.</item>
/// <item>Servers that take their time from one another, or all from one other server, are wrong together.</item>
/// <item>Name machines that are really separate. Names that lead to one address count as one server, but a machine with two addresses can count as two, because
/// that cannot be seen from here. This machine is no reference for itself: a server that turns out to be this machine, or to take its time from
/// it, is not used. But one that leads back to it through another device, such as a router that forwards a port, cannot be told, and neither can one that takes
/// its time from this machine through a third one.</item>
/// <item>A container uses the clock of its host but does not have the host's address, so a server that takes its time from the host is not recognized. Do not
/// name one. The same goes for a server that takes its time from this machine over IPv6 where the process may not read the network interfaces, as in a systemd
/// service whose <c>RestrictAddressFamilies</c> leaves out <c>AF_NETLINK</c>.</item>
/// <item>Whoever controls more than half of the servers, or the DNS for their names, decides when backups may expire. SNTP is not protected against somebody who
/// can change the traffic on its way either. Where the network between this machine and the servers is not trusted, use servers inside it.</item>
/// </list>
/// <para>
/// <b>A server that does not vouch for its time is not used,</b> even if all of them agree. That is one that says that:</para>
/// <list type="bullet">
/// <item>it is not synchronized, or its clock was never set;</item>
/// <item>it follows its own unchecked clock (reference <c>LOCL</c>, for example), or is a primary server and names no reference clock;</item>
/// <item>it takes its time from this machine, so that it would only confirm this machine's own clock. A server names its source by the address, so a public
/// server that names a private address, such as <c>10.0.0.5</c> or <c>172.17.0.1</c>, is not used by a machine that has the same address itself. If only two
/// servers are named, that means no answer, and never a wrong one;</item>
/// <item>its time can be wrong by about 10 seconds or more (its root dispersion and half of its root delay). A Windows time server that has nothing but its
/// hardware clock says that, and so do the servers that follow it. The time since its clock was last set counts too: a server that has lost its
/// source is not used any more after some days. For the same reason an old standalone Windows server that sets its clock only once a week can drop out late in
/// its week.</item>
/// </list>
/// <para>
/// To see why a domain controller is not used, run <c>w32tm /query /status /verbose</c> on it. A source of <c>Local CMOS Clock</c> or <c>Free-running System
/// Clock</c>, a root dispersion of 10 seconds or more, or a last successful synchronization some days ago means that it has no source that works. Often the
/// fault is with the controller that the others follow, usually the PDC emulator, which needs a source of its own from outside the domain. If the source is this
/// machine, name another server. If all of that is in order, look at the network and the firewall.</para>
/// <para>
/// <b>The network must let UDP out to port 123</b> of the servers, or to the port that is given for one, and let the answers back in. Many cloud and company
/// networks block it.</para>
/// <para>
/// Each question sends one small request to each server, or two to one that has both IPv6 and IPv4 addresses and does not answer at the first. FulcrumFS asks
/// about once a day, however many repositories a process has open, if their sources name the same servers. Public servers have conditions for their use, which
/// are the application's to observe. A server that refuses to be asked is left alone for a day, and one that says it is asked too often for 15 minutes, and for
/// twice as long each time that it says so again.</para>
/// </remarks>
/// <example>
/// <code>
/// options.UseBackupServices(targetProvider, new SntpTimeSource("ntp1.example.com", "ntp2.example.com", "ntp3.example.com"));
/// </code>
/// </example>
public sealed class SntpTimeSource : IReferenceTimeSource, IReferenceTimeSourceKey
{
    // How often the clocks are read if a reading takes longer than MaxReadingTime.
    private const int MaxReadings = 5;

    // The largest datagram there is, so that one that is too long for an answer is received whole on every platform.
    private const int ReceiveBufferSize = ushort.MaxValue;

    // The timeline of a question. The caller gives it 10 seconds, and all servers are asked at the same time, so it is the same for one as for all:
    //
    //   0 s to 7 s   the lookup of the name (MaxResolveTime)
    //   7 s to 8 s   the exchange with its first address (MaxAnswerTime)
    //   8 s to 9 s   the exchange with its first address of the other family, if the first gave no answer
    //
    // That leaves 1 second for timers and threads that are late.

    // The resolver of Linux waits 5 seconds for the first name server before it asks the second, so a lookup needs a little more than that where the first is
    // down. The limit is there because the other servers can be enough without the one whose name is never found.
    internal static readonly TimeSpan MaxResolveTime = TimeSpan.FromSeconds(7);

    // An answer that takes longer is dropped: the offset can be wrong by half of the time that the exchange took.
    internal static readonly TimeSpan MaxAnswerTime = TimeSpan.FromSeconds(1);

    // How long the reading of the two clocks can take, by which every offset can be wrong.
    internal static readonly TimeSpan MaxReadingTime = TimeSpan.FromMilliseconds(5);

    private readonly ImmutableArray<SntpServer> _servers;
    private readonly EquatableArray<SntpServer> _key;
    private readonly ISntpNetwork _network;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the <see cref="SntpTimeSource"/> class. Nothing is asked or looked up yet.
    /// </summary>
    /// <param name="firstServer">The first server. Each server is given as a host name or an IP address, with a port after a colon if it is not 123:
    /// <c>ntp.example.com</c>, <c>ntp.example.com:1123</c>, <c>192.0.2.1</c>, <c>2001:db8::1</c> or <c>[2001:db8::1]:1123</c>. The order of the servers means
    /// nothing.</param>
    /// <param name="secondServer">The second server.</param>
    /// <param name="moreServers">The other servers. At least one is recommended (see the remarks of <see cref="SntpTimeSource"/>).</param>
    /// <remarks>
    /// A host name is looked up again for each question, and the first of its addresses is asked. If that does not answer, the first one of the other kind is
    /// asked as well, IPv4 after IPv6 or the other way around.
    /// </remarks>
    /// <exception cref="ArgumentException">A server is not valid or is this machine (<c>localhost</c> or a loopback address), or two have the same name or address,
    /// without regard to case and to their ports.</exception>
    public SntpTimeSource(string firstServer, string secondServer, params IReadOnlyList<string> moreServers)
        : this([firstServer, secondServer, .. moreServers], SntpNetwork.Instance, TimeProvider.System)
    {
    }

    internal SntpTimeSource(IReadOnlyList<string> servers, ISntpNetwork network, TimeProvider timeProvider)
    {
        _servers = [.. servers.Select(SntpServer.Parse)];

        if (_servers.Length < 2)
            throw new ArgumentException("At least two servers are needed.", nameof(servers));

        var ordered = _servers.Sort(static (x, y) => string.CompareOrdinal(x.Host, y.Host));

        for (int i = 1; i < ordered.Length; i++)
        {
            // Two ports of one machine give the time of one clock.
            if (ordered[i].Host == ordered[i - 1].Host)
                throw new ArgumentException($"The server '{ordered[i].Host}' is given twice.", nameof(servers));
        }

        _key = EquatableArray.Create(ordered);
        _network = network;
        _time = timeProvider;
    }

    /// <inheritdoc/>
    object IReferenceTimeSourceKey.ValidationKey => _key;

    /// <summary>
    /// Asks the servers, and gets how far the system clock was ahead of them when the call began.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the question.</param>
    /// <returns>The time that the system clock was ahead, negative if it was behind, or <see langword="null"/> if not enough servers answered and agreed. It is
    /// the median of the servers that agree.</returns>
    /// <remarks>
    /// <para>
    /// A question takes 9 seconds at most, on a machine that is not overloaded: 7 for a name that cannot be looked up, and 1 for each of the two addresses of a
    /// server that do not answer. The servers are asked at the same time.</para>
    /// <para>
    /// The result is right only if the system clock was not set during the call, and the machine did not sleep. A change of the clock is not part of the result,
    /// and on Linux and macOS a sleep makes it wrong by the time of the sleep. A caller has to see for itself that neither happened: the system clock and the
    /// monotonic clock then moved on by the same amount during the call.</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">The question was cancelled.</exception>
    public async ValueTask<TimeSpan?> GetSystemClockOffsetAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryReadClocks(out var start))
            return null;

        // Every exchange has ended and closed its socket when this returns or throws.
        var answers = await Task.WhenAll(_servers.Select(s => AskAsync(s, start, cancellationToken))).ConfigureAwait(false);

        return SntpAgreement.Find(answers, _servers.Length);
    }

    // Reads the system clock once for the whole question. The monotonic clock gives every later time, so a step of the system clock changes nothing and every
    // server is compared with the same clock. For the same reason, all of them would agree on an error of this reading: if the process does not run for a while
    // between the readings of the two clocks, the offset is wrong by that. So the monotonic clock is read on both sides.
    private bool TryReadClocks(out ClockReading reading)
    {
        for (int i = 0; i < MaxReadings; i++)
        {
            long before = _time.GetTimestamp();
            var systemTime = _time.GetUtcNow().UtcDateTime;

            if (_time.GetElapsedTime(before) <= MaxReadingTime)
            {
                reading = new ClockReading(systemTime, before);
                return true;
            }
        }

        reading = default;
        return false;
    }

    private async Task<SntpAnswer?> AskAsync(SntpServer server, ClockReading start, CancellationToken cancellationToken)
    {
        var (address, otherAddress) = await GetAddressesAsync(server.Host, cancellationToken).ConfigureAwait(false);

        if (address is null)
            return null;

        var (hasAnswered, offset) = await TryExchangeAsync(new IPEndPoint(address, server.Port), start, cancellationToken).ConfigureAwait(false);

        // A machine can have an IPv6 address, or an IPv4 address, that leads nowhere.
        if (!hasAnswered && otherAddress is not null)
        {
            (address, otherAddress) = (otherAddress, address);
            (_, offset) = await TryExchangeAsync(new IPEndPoint(address, server.Port), start, cancellationToken).ConfigureAwait(false);
        }

        return offset is { } value ? new SntpAnswer(address, value) { OtherAddress = otherAddress } : null;
    }

    // Gets the first address of a host, and the first one of the other family if there is one; or none if the host is not found in time or is no server.
    private async Task<(IPAddress? First, IPAddress? Other)> GetAddressesAsync(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return (literal, null);

        IPAddress[] addresses;

        using (var limitSource = new CancellationTokenSource(MaxResolveTime, _time))
        using (var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limitSource.Token))
        {
            var lookup = _network.ResolveAsync(host, linkedSource.Token);

            try
            {
                // Linux and macOS have no way to end a lookup that has begun, so it is left to end by itself.
                addresses = [.. (await lookup.WaitAsync(linkedSource.Token).ConfigureAwait(false)).Select(SntpServer.Normalize)];
            }
            catch (SocketException)
            {
                return default;
            }
            catch (OperationCanceledException)
            {
                // If it fails after all, nobody is there to see it, which the host would be told of as an exception that was not observed.
                _ = lookup.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                // Without a cancellation by the caller, it is the time limit.
                cancellationToken.ThrowIfCancellationRequested();
                return default;
            }
        }

        // One address that is a loopback address makes the name one of this machine, whose other addresses are no better. The others that cannot be a server
        // are what a DNS filter gives for a name that it blocks.
        if (addresses.Length is 0 || !addresses.All(SntpServer.CanBeServer))
            return default;

        return (addresses[0], addresses.FirstOrDefault(a => a.AddressFamily != addresses[0].AddressFamily));
    }

    // Asks a server at one address. If it answered, or must not be asked, it is not to be asked at another address, whether there is an offset or not.
    private async Task<(bool HasAnswered, TimeSpan? Offset)> TryExchangeAsync(IPEndPoint endpoint, ClockReading start, CancellationToken cancellationToken)
    {
        if (_network.Refusals.IsResting(endpoint, _time))
            return (true, null);

        try
        {
            if (_network.IsThisMachine(endpoint.Address))
                return (true, null);

            return (true, await ExchangeAsync(endpoint, start, cancellationToken).ConfigureAwait(false));
        }
        catch (SocketException)
        {
            // The server cannot be reached.
            return (false, null);
        }
        catch (OperationCanceledException)
        {
            // Without a cancellation by the caller, it is the time limit.
            cancellationToken.ThrowIfCancellationRequested();
            return (false, null);
        }
    }

    // Returns null if the answer cannot be used. Throws an OperationCanceledException also if there is none in time.
    private async Task<TimeSpan?> ExchangeAsync(IPEndPoint endpoint, ClockReading start, CancellationToken cancellationToken)
    {
        using var limitSource = new CancellationTokenSource(MaxAnswerTime, _time);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limitSource.Token);
        using var socket = _network.OpenSocket(endpoint.AddressFamily);

        ulong requestId = CreateRequestId();
        byte[] request = new byte[SntpPacket.Size];
        SntpPacket.WriteRequest(request, requestId);

        byte[] buffer = new byte[ReceiveBufferSize];

        long sentAt = _time.GetTimestamp();
        await socket.SendAsync(request, endpoint, linkedSource.Token).ConfigureAwait(false);

        while (true)
        {
            var (length, sender) = await socket.ReceiveAsync(buffer, linkedSource.Token).ConfigureAwait(false);
            long receivedAt = _time.GetTimestamp();

            // The timer of the limit can be late.
            if (_time.GetElapsedTime(sentAt, receivedAt) > MaxAnswerTime)
                throw new OperationCanceledException();

            // Anybody can send a datagram to the socket. One that does not answer this request says nothing about the server, whose answer can still come.
            if (!sender.Equals(endpoint) || !SntpPacket.TryParse(buffer.AsSpan(0, length), out var packet) || packet.OriginateTimestamp != requestId)
                continue;

            if (packet.KissCode is { } kissCode)
            {
                _network.Refusals.Add(endpoint, kissCode, _time);
                return null;
            }

            var sentTime = start.SystemTime + _time.GetElapsedTime(start.Timestamp, sentAt);
            var receivedTime = start.SystemTime + _time.GetElapsedTime(start.Timestamp, receivedAt);

            if (!packet.TryGetClockOffset(sentTime, receivedTime, out var offset) || packet.IsSynchronizedToThisMachine(_network))
                return null;

            _network.Refusals.Remove(endpoint);
            return offset;
        }
    }

    // A random number that is not zero, which stands for a timestamp that is not there.
    private static ulong CreateRequestId()
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        ulong id;

        do
        {
            RandomNumberGenerator.Fill(bytes);
            id = BitConverter.ToUInt64(bytes);
        }
        while (id is 0);

        return id;
    }

    // The system clock and the monotonic clock at one moment.
    private readonly record struct ClockReading(DateTime SystemTime, long Timestamp);
}
