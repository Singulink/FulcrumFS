using FulcrumFS.Backup;
using static FulcrumFS.BackupTrimTestHarness;

namespace FulcrumFS;

// What a trim leaves that something ended at one of its calls to the target: a chain that a restore reads as it did before for every span that it still accepts,
// and that a later trim brings to the same end as one that nothing has interrupted.
[PrefixTestClass]
public sealed class BackupChainTrimInterruptionTests
{
    private const long Newest = 6;

    // The files that no run has deleted.
    private static readonly string[] _live = ["keep", "m", "u"];

    private static readonly string[] _kinds = ["crash", "lease", "unreachable", "lost answer", "late", "lease afterwards", "space"];

    public required TestContext TestContext { get; set; }

    private static BackupTrimTestHarness NewHarness(FakeBackupTarget target, HashSet<string> verified)
    {
        return new(new FakeBackupTargetTestHost(target, null)) { Checked = verified };
    }

    // Runs that delete files, one of which is reported again by the next run, and one that was added after the base.
    private static async Task ArrangeAsync(BackupTrimTestHarness h)
    {
        h.Chain.SetGroup("y", ("$main.txt", "content of y"), ("thumb.png", "a variant"), ("same.png@0=thumb@0", string.Empty));

        await h.Chain.BaseAsync(1, ["keep", "x", "y", "z"]);
        await h.Chain.ApplyAsync(2, "D x, A n");
        await h.Chain.ApplyAsync(3, "D x, D y");
        await h.Chain.ApplyAsync(4, "I u");
        await h.Chain.ApplyAsync(5, "D z, D n, R u");
        await h.Chain.ApplyAsync(6, "A m");
    }

    [TestMethod]
    [DataRow("crash", 3)]
    [DataRow("lease", 1)]
    [DataRow("unreachable", 1)]
    [DataRow("lost answer", 1)]
    [DataRow("late", 2)]
    [DataRow("lease afterwards", 1)]
    [DataRow("space", 1)]
    public async Task TrimThatEndsAtAnyOfItsCalls_LeavesAChainThatARestoreReads_AndIsGoneOnWithToTheSameEnd(string what, int seeds)
    {
        int ends = 0;
        int interrupted = 0;
        int restores = 0;
        var verified = new HashSet<string>();

        // Through the newest run, after which no manifest is left, and with the ends of a process also through the third one.
        foreach (long through in what is "crash" ? new[] { 3, Newest } : [Newest])
        {
            var (before, expected, count) = await GetExpectedAsync(through);
            count.ShouldBeGreaterThan(20);

            for (int seed = 0; seed < seeds; seed++)
            {
                for (int end = 1; end <= count; end++)
                {
                    // Another seed each time: what was not flushed is there afterwards or not, and can be seen early or late.
                    var target = new FakeBackupTarget((seed * 1000) + end);
                    await using var h = NewHarness(target, verified);
                    await ArrangeAsync(h);
                    h.Now = DueOf(through);

                    string at = $"{what} at the call {end} of a trim through {through}, seed {target.Seed}";
                    var (isInterrupted, call) = await TrimWithEndAsync(h, target, end, what);
                    at += $", {call?.Operation} {call?.Key}";
                    interrupted += isInterrupted ? 1 : 0;
                    ends++;

                    await h.CheckAsync(before, Newest, _live, at);
                    await h.TrimAsync();
                    (await h.DescribeByNamesAsync()).ShouldBe(expected, at);
                    await h.CheckAsync(before, Newest, _live, at);
                    restores += h.AcceptedRestores;
                }
            }
        }

        TestContext.WriteLine($"{what}: {ends} ends, {interrupted} of them interrupted, {verified.Count} different chains, {restores} restores.");

        // A target can only be out of space where something is written, and only what is written can be carried out before the lease is found to be lost. A manifest that
        // cannot be read once is read again.
        interrupted.ShouldBeGreaterThan(what is "space" or "lease afterwards" ? ends / 5 : ends * 3 / 4);
    }

    // One end after another, each in what the trim after the one before does, and sometimes at a later time.
    [TestMethod]
    public async Task TrimThatEndsAgainAndAgain_ComesToTheSameEnd()
    {
        var (before, expected, _) = await GetExpectedAsync(Newest);
        var verified = new HashSet<string>();

        for (int seed = 1; seed <= 25; seed++)
        {
            var random = new Random(seed);
            var target = new FakeBackupTarget(seed) { PageLength = 1 + (seed % 3), YieldsCalls = seed % 4 is 0 };
            await using var h = NewHarness(target, verified);
            await ArrangeAsync(h);
            var ends = new List<string>();

            for (int i = 0; i < 8; i++)
            {
                h.Now = DueOf(Math.Min(Newest, 1 + i));
                string what = _kinds[random.Next(_kinds.Length)];
                var (_, call) = await TrimWithEndAsync(h, target, random.Next(1, 25), what);
                ends.Add($"{what} at {call?.Operation} {call?.Key}");
                await h.CheckAsync(before, Newest, _live, $"seed {seed}: {string.Join("; ", ends)}");
            }

            await h.TrimAsync(DueOf(Newest));
            (await h.DescribeByNamesAsync()).ShouldBe(expected, $"seed {seed}: {string.Join("; ", ends)}");
        }
    }

    // The targets that ship, with a call whose answer is lost, and the end of the process, in a shorter history.
    [TestMethod]
    [DataRow("file system")]
    [DataRow("S3")]
    public async Task RealTarget_TrimThatEndsAtAnyCall_IsGoneOnWithToTheSameEnd(string kind)
    {
        await using var h = new BackupTrimTestHarness(NewHost(kind));
        var target = new EndingBackupTarget(h.Host);
        await ArrangeShortAsync(h);
        var before = await h.RestoreAllAsync(4);
        h.Now = DueOf(3);
        (await h.TryTrimAsync(target)).ShouldNotBeNull().TrimmedManifests.ShouldBe(3);
        string expected = await h.DescribeByNamesAsync();
        int count = target.Calls;
        int interrupted = 0;

        foreach (var how in new[] { BackupCallEnd.After, BackupCallEnd.Process })
        {
            for (int end = 1; end <= count; end++)
            {
                string at = $"{how} at the call {end} of {count}";
                h.UseNewChain();
                await ArrangeShortAsync(h);

                (target.Calls, target.EndAt, target.How) = (0, end, how);

                try
                {
                    await h.TryTrimAsync(target);
                }
                catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.Unreachable)
                {
                    interrupted++;
                }

                target.EndAt = 0;
                await h.Host.WaitForAbandonedLeaseAsync(TestContext.CancellationToken);

                await h.CheckAsync(before, 4, ["keep"], at);
                await h.TrimAsync();
                (await h.DescribeByNamesAsync()).ShouldBe(expected, at);
                await h.CheckAsync(before, 4, ["keep"], at);
            }
        }

        // A manifest that cannot be read once is read again, unless the process has ended.
        interrupted.ShouldBeGreaterThan(count);
        TestContext.WriteLine($"{kind}: {2 * count} ends, {interrupted} of them interrupted, {h.Restores} restores, {h.AcceptedRestores} of them accepted.");
    }

    private static async Task ArrangeShortAsync(BackupTrimTestHarness h)
    {
        h.Chain.SetGroup("y", ("$main.txt", "content of y"), ("thumb.png", "a variant"));
        await h.Chain.BaseAsync(1, ["keep", "x", "y"]);
        await h.Chain.ApplyAsync(2, "D x");
        await h.Chain.ApplyAsync(3, "D x, D y");
        await h.Chain.ApplyAsync(4);
    }

    // The removal of a closed chain that has aged out: until the mark is there the chain is whole, and after it no restore accepts it and a later trim removes what
    // is left, without a look at the clock.
    [TestMethod]
    [DataRow("crash")]
    [DataRow("lease")]
    [DataRow("unreachable")]
    [DataRow("lost answer")]
    [DataRow("late")]
    [DataRow("lease afterwards")]
    [DataRow("space")]
    public async Task RemovalThatEndsAtAnyOfItsCalls_IsGoneOnWith(string what)
    {
        Dictionary<(long First, long Last), string>? before = null;
        var verified = new HashSet<string>();
        int marked = 0;

        for (int end = 1; ; end++)
        {
            var target = new FakeBackupTarget(end);
            await using var h = NewHarness(target, verified);
            await ArrangeAsync(h);
            before ??= await h.RestoreAllAsync(Newest);

            await h.Chain.SetInfoAsync(i => i with { Closing = new BackupChainClosing(Newest, RestoreTestHarness.Hour(Newest + 1)) });
            h.Now = DueOf(Newest + 1);

            var (_, call) = await TrimWithEndAsync(h, target, end, what);
            string at = $"{what} at the call {end}, {call?.Operation} {call?.Key}";

            if (call is null)
                break;

            var objects = target.GetObjects(h.Chain.Address);

            if (objects.Count > 0)
            {
                var info = await h.ReadInfoAsync();
                await h.CheckAsync(before, Newest, _live, at);
                marked += info.IsBeingDeleted ? 1 : 0;

                // None of it was trimmed one by one before.
                info.TrimmedThrough.ShouldBeNull(at);

                int looks = h.Looks;
                (await h.TrimAsync()).IsChainRemoved.ShouldBeTrue(at);
                (h.Looks - looks).ShouldBe(info.IsBeingDeleted ? 0 : 1, at);
            }

            target.GetObjects(h.Chain.Address).ShouldBeEmpty(at);
            (await h.TryTrimAsync()).ShouldBeNull(at);
        }

        // Nothing but the mark itself needs space.
        marked.ShouldBeGreaterThan(what is "crash" or "lease" ? 10 : what is "space" ? -1 : 0);
    }

    // What the chain is before the trim and after one that nothing interrupts, and how many calls that makes.
    private static async Task<(Dictionary<(long First, long Last), string> Before, string Expected, int Calls)> GetExpectedAsync(long through)
    {
        var target = new FakeBackupTarget(0);
        await using var h = NewHarness(target, []);
        await ArrangeAsync(h);
        var before = await h.RestoreAllAsync(Newest);

        // Every span after the base, and the empty one at the end.
        before.Keys.Count(s => s.First >= 2).ShouldBe(16);

        int calls = 0;

        target.Calling = _ =>
        {
            calls++;
            return Task.CompletedTask;
        };

        h.Now = DueOf(through);
        (await h.TryTrimAsync()).ShouldNotBeNull().TrimmedManifests.ShouldBe((int)through);
        target.Calling = null;

        return (before, await h.DescribeByNamesAsync(), calls);
    }

    // Makes a trim and has it end at one of its calls. Returns whether it failed, and the call, or null if it made fewer.
    private static async Task<(bool IsInterrupted, FakeBackupCall? Call)> TrimWithEndAsync(BackupTrimTestHarness h, FakeBackupTarget target, int end, string what)
    {
        int calls = 0;
        FakeBackupCall? ended = null;

        target.Calling = call =>
        {
            if (++calls == end)
            {
                ended = call;

                // A step of a removal does not fail by itself.
                if (call.Operation is not FakeBackupOperation.DeleteChainStep || what is "crash" or "lease")
                    BackupChainInterruptionTests.End(target, h.Chain.Address, call, what);
            }

            return Task.CompletedTask;
        };

        try
        {
            await h.TryTrimAsync();
            return (false, ended);
        }
        catch (Exception ex) when (ex is BackupTargetException or FakeBackupCrashException)
        {
            return (true, ended);
        }
        finally
        {
            target.Calling = null;
        }
    }
}
