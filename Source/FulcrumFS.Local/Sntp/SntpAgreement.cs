using System.Net;

namespace FulcrumFS.Sntp;

/// <summary>
/// The rule by which the answers of several time servers give one offset (the plan's 10.5 and section 19, item 38).
/// </summary>
internal static class SntpAgreement
{
    /// <summary>
    /// The largest difference between two servers that agree.
    /// </summary>
    public static readonly TimeSpan MaxDifference = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets the median of the largest set of answers that are all within <see cref="MaxDifference"/> of each other, or <see langword="null"/> if that is not
    /// more than half of the servers that were named, or fewer than two.
    /// </summary>
    /// <param name="answers">The answer of each server, or <see langword="null"/> for one without a usable answer. Of several that have an address in
    /// common one counts, because they give the time of one clock.</param>
    /// <param name="serverCount">The number of servers that were named, whether they answered or not.</param>
    /// <remarks>
    /// Of two sets of the same size, the one whose answers are closer together is taken. Two sets that are large enough always share a server, so what they
    /// give is never more than <see cref="MaxDifference"/> from that one.
    /// </remarks>
    public static TimeSpan? Find(IEnumerable<SntpAnswer?> answers, int serverCount)
    {
        TimeSpan[] offsets = [.. GetOffsetsOfMachines(answers.OfType<SntpAnswer>()).Order()];
        ReadOnlySpan<TimeSpan> best = [];

        // The offsets are in order, so the answers that agree with the lowest one of a set follow it.
        for (int start = 0; start < offsets.Length; start++)
        {
            int end = start + 1;

            while (end < offsets.Length && offsets[end] - offsets[start] <= MaxDifference)
                end++;

            var set = offsets.AsSpan(start, end - start);

            if (set.Length > best.Length || (set.Length == best.Length && set[^1] - set[0] < best[^1] - best[0]))
                best = set;
        }

        if (best.Length < Math.Max(2, (serverCount / 2) + 1))
            return null;

        // Of an even number of answers it is the middle between the two in the middle.
        var lower = best[(best.Length - 1) / 2];
        var upper = best[best.Length / 2];

        return lower + ((upper - lower) / 2);
    }

    // One name of a machine can have answered at its IPv6 address, and another at its IPv4 address.
    private static IEnumerable<TimeSpan> GetOffsetsOfMachines(IEnumerable<SntpAnswer> answers)
    {
        var machines = new List<(HashSet<IPAddress> Addresses, TimeSpan Offset)>();

        foreach (var answer in answers)
        {
            HashSet<IPAddress> addresses = [answer.Address, answer.OtherAddress ?? answer.Address];
            var offset = answer.ClockOffset;

            // An answer can show that two machines so far are one.
            for (int i = machines.Count - 1; i >= 0; i--)
            {
                if (machines[i].Addresses.Overlaps(addresses))
                {
                    addresses.UnionWith(machines[i].Addresses);
                    offset = machines[i].Offset;
                    machines.RemoveAt(i);
                }
            }

            machines.Add((addresses, offset));
        }

        return machines.Select(m => m.Offset);
    }
}
