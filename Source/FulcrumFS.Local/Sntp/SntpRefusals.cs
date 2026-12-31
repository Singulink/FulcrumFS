using System.Net;

namespace FulcrumFS.Sntp;

/// <summary>
/// Remembers which servers sent a "kiss-o'-death" that asks not to be asked, and for how long they are left alone. There is one for the process (see
/// <see cref="ISntpNetwork.Refusals"/>), because the sources of several repositories ask the same servers in turn.
/// </summary>
/// <remarks>
/// <para>
/// RFC 5905 (section 7.4) gives a meaning to three codes. For <c>DENY</c> and <c>RSTR</c> a client must stop sending to the server. It names no end, and this
/// takes one day: that is as often as a server that answers is asked, and one that is asked again after its operator has let this machine in is found again
/// without a restart. For <c>RATE</c> a client must ask less often, and less often again each time that it gets the code: the first time is the 15 minutes that
/// RFC 4330 (section 10) gives as the least for a well-behaved client, and each further one is twice as long, up to one day. The first usable answer ends
/// that. Every other code has no meaning for the protocol. <c>INIT</c> is one of them, which a server sends while it starts, as all of them do after a power
/// failure.</para>
/// <para>
/// <b>What a forged code costs.</b> It has to repeat the 64 random bits of a request, so it can only come from somebody who sees the traffic, and who could
/// forge the time as well. It keeps one address from being asked for the times above, and backups that would have expired stay for as much longer.</para>
/// </remarks>
internal sealed class SntpRefusals
{
    /// <summary>
    /// How long a server is left alone that refuses to be asked at all, and the longest that any server is.
    /// </summary>
    public static readonly TimeSpan MaxRestTime = TimeSpan.FromDays(1);

    /// <summary>
    /// How long a server is left alone the first time that it says it is asked too often.
    /// </summary>
    public static readonly TimeSpan FirstRateRestTime = TimeSpan.FromMinutes(15);

    private const uint Deny = 0x44454E59; // "DENY"
    private const uint Restrict = 0x52535452; // "RSTR"
    private const uint Rate = 0x52415445; // "RATE"

    private readonly Lock _sync = new();
    private readonly Dictionary<IPEndPoint, Rest> _rests = [];

    /// <summary>
    /// Returns whether a server is not to be asked now.
    /// </summary>
    public bool IsResting(IPEndPoint server, TimeProvider time)
    {
        lock (_sync)
            return _rests.TryGetValue(server, out var rest) && time.GetElapsedTime(rest.Since) < rest.Duration;
    }

    /// <summary>
    /// Records the kiss code that a server sent.
    /// </summary>
    public void Add(IPEndPoint server, uint kissCode, TimeProvider time)
    {
        if (kissCode is not (Deny or Restrict or Rate))
            return;

        lock (_sync)
        {
            // Those that ended long ago go, so that a name that leads to other addresses each day leaves nothing behind.
            foreach (var (other, rest) in _rests)
            {
                if (time.GetElapsedTime(rest.Since) > rest.Duration + MaxRestTime)
                    _rests.Remove(other);
            }

            var duration = MaxRestTime;

            if (kissCode is Rate)
            {
                duration = FirstRateRestTime;

                if (_rests.TryGetValue(server, out var last))
                {
                    // It can have been asked twice at the same time.
                    if (time.GetElapsedTime(last.Since) < last.Duration)
                        return;

                    duration = last.Duration * 2 < MaxRestTime ? last.Duration * 2 : MaxRestTime;
                }
            }

            _rests[server] = new Rest(time.GetTimestamp(), duration);
        }
    }

    /// <summary>
    /// Forgets what a server sent, because it has answered.
    /// </summary>
    public void Remove(IPEndPoint server)
    {
        lock (_sync)
            _rests.Remove(server);
    }

    // The reading of the monotonic clock at which the rest began, and its length.
    private readonly record struct Rest(long Since, TimeSpan Duration);
}
