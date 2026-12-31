using FulcrumFS.Backup;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// Which manifests are merged. Run n seals at the hour that is its number unless a test says otherwise, so the runs 24 to 47 are those of the second day. The
// newest manifest is 30 days ahead unless a test is about its time.
[PrefixTestClass]
public sealed class BackupMergeDecisionTests
{
    private const BackupTimeValidation SystemClock = BackupTimeValidation.SystemClock;

    [TestMethod]
    public void ManifestsOfADay_AreMerged_AWeekAfterItsEnd()
    {
        var chain = Chain(60);
        ManifestHeader[] manifests = [.. Validated(20, 50)];

        Merge(chain, manifests).ShouldBe([new(20, 23, 4), new(24, 47, 24), new(48, 50, 3)]);

        // The first day ends at hour 24.
        Merge(chain, manifests, newest: 24 + (7 * 24)).ShouldBe([new(20, 23, 4)]);
        Merge(chain, manifests, newest: 23.98 + (7 * 24)).ShouldBeEmpty();
        Merge(chain, manifests, newest: 1).ShouldBeEmpty();

        // One manifest is no group, merged or not.
        Merge(chain, [Header(23), Header(24, 47), Header(48)]).ShouldBeEmpty();
        Merge(chain, []).ShouldBeEmpty();
    }

    [TestMethod]
    public void NoGroup_ReachesAcrossTheFirstRestorableRun()
    {
        Merge(Chain(60, firstRestorableRun: 30), Validated(24, 40)).ShouldBe([new(24, 29, 6), new(30, 40, 11)]);
        Merge(Chain(60, firstRestorableRun: 40), Validated(24, 40)).ShouldBe([new(24, 39, 16)]);

        // A manifest that does already is left alone.
        Merge(Chain(60, firstRestorableRun: 30), [Header(24), Header(25), Header(26, 32), Header(33), Header(34)]).ShouldBe([new(24, 25, 2), new(33, 34, 2)]);
    }

    [TestMethod]
    public void Group_EndsAtTheManifestThatGivesRunsBeforeTheFirstRestorableOneTheirTime()
    {
        var chain = Chain(60, firstRestorableRun: 26);
        ManifestHeader[] manifests = [Header(24), Header(25, 25, Times(25, null)), Header(26, 26, Times(26, null)), .. Validated(27, 40)];

        // Before the merge the chain serves every restore point from an hour after 27 on, and it still does.
        Merge(chain, manifests).ShouldBe([new(26, 27, 2), new(28, 40, 13)]);
        RestoreSpanFinder.Find(chain, [Header(24), manifests[1], Header(26, 27), Header(28, 40)], Hour(28.1), TimeSpan.Zero)
            .Span.ShouldBe(new RestoreSpan(28, 60));

        // Where they have a time without it, it is a member like the others.
        manifests[1] = Header(25);
        Merge(chain, manifests).ShouldBe([new(24, 25, 2), new(26, 40, 15)]);
    }

    [TestMethod]
    public void NoGroup_ReachesAcrossTheRunOfTheRecord()
    {
        var chain = Chain(60) with { SealedBefore = new BackupRunBound(30, Hour(31)) };
        ManifestHeader[] manifests = [.. Enumerable.Range(24, 17).Select(r => Header(r, r, Times(r, null)))];

        Merge(chain, manifests).ShouldBe([new(24, 30, 7), new(31, 40, 10)]);
    }

    [TestMethod]
    public void ManifestsThatWereTrimmed_OrAreAfterTheRunThatTheChainIsAsOf_AreInNoGroup()
    {
        Merge(Chain(30), Validated(24, 31)).ShouldBe([new(24, 30, 7)]);
        Merge(Chain(30) with { TrimmedThrough = new BackupRunBound(26, Hour(26)) }, Validated(24, 31)).ShouldBe([new(27, 30, 4)]);
        Merge(Chain(30) with { AsOf = null, FirstRestorableRun = null }, Validated(24, 31)).ShouldBeEmpty();
    }

    [TestMethod]
    public void Group_EndsAtAMemberWhoseTimesCount_OrHasNoValidatedTime()
    {
        var chain = Chain(60);

        // Runs 27 and 28 have no time that counts: none, and one that is too early. The second is in no group, and ends one.
        ManifestHeader[] notCounted = [Header(27, 27, Times(27, null)), Header(28, 28, Times(24.5))];
        Merge(chain, [.. Validated(24, 26), notCounted[0], Header(28)]).ShouldBe([new(24, 28, 5)]);
        Merge(chain, [.. Validated(24, 26), .. notCounted]).ShouldBe([new(24, 26, 3)]);
        Merge(chain, [.. Validated(24, 26), .. notCounted, Header(29)]).ShouldBe([new(24, 26, 3)]);
        Merge(chain, [.. Validated(24, 26), .. notCounted, .. Validated(29, 31)]).ShouldBe([new(24, 26, 3), new(29, 31, 3)]);

        ManifestHeader[] none = [.. Enumerable.Range(24, 3).Select(r => Header(r, r, Times(r, null)))];
        Merge(chain, none).ShouldBe([new(24, 26, 3)]);
        Merge(chain, [.. none, Header(27, 27, Times(27, null))]).ShouldBe([new(24, 27, 4)]);

        // Those after the last whose times count are a group of their own, up to one that has a validated time.
        Merge(chain, [Header(23, 23, Times(26)), .. none, Header(27, 27, Times(25))]).ShouldBe([new(24, 26, 3)]);
        Merge(chain, [Header(22, 22, Times(24)), Header(23, 23, Times(24.5)), .. none]).ShouldBe([new(22, 23, 2), new(24, 26, 3)]);
        Merge(chain, [Header(23, 23, Times(26)), none[0]]).ShouldBeEmpty();
    }

    [TestMethod]
    public void Group_IsMergedOnlyIfItWouldBeUnderEitherTimeValidation()
    {
        ManifestHeader[] system = [.. Enumerable.Range(24, 3).Select(r => Header(r, r, Times(r, SystemClock)))];

        foreach (var validation in (BackupTimeValidation[])[SystemClock, BackupTimeValidation.ReferenceSource])
        {
            var chain = Chain(60, validation: validation);
            Merge(chain, system).ShouldBe([new(24, 26, 3)]);

            // A trim under a reference source would lose the time of 24, the only one that counts for it.
            Merge(chain, [Header(24), .. system[1..]]).ShouldBe([new(25, 26, 2)]);
            Merge(chain, [.. system, Header(27), Header(28)]).ShouldBe([new(24, 28, 5)]);

            // The times of the two clocks are out of order: 27 counts only where that of the system clock does not.
            Merge(chain, [Header(24, 24, Times(24)), Header(25, 25, Times(40, SystemClock)), Header(26)]).ShouldBeEmpty();

            // The time of 25 has no margin. If 24 were gone after an interruption, it would expire before 24 would have.
            Merge(chain, [Header(24), system[1], Header(26)]).ShouldBe([new(25, 26, 2)]);
            Merge(chain, [Header(24), system[1], Header(26, 26, Times(26, null)), Header(27, 27, Times(27, null))]).ShouldBe([new(26, 27, 2)]);
        }
    }

    [TestMethod]
    public void HoleInTheManifests_OrADamagedOne_EndsAGroup()
    {
        Merge(Chain(60), [.. Validated(24, 26), .. Validated(28, 30)]).ShouldBe([new(24, 26, 3), new(28, 30, 3)]);

        var decision = new BackupMergeDecision(Chain(60), Header(60, 60, Times(1000)));
        decision.Add(Header(24)).ShouldBeEmpty();
        decision.Add(Header(25)).ShouldBeEmpty();
        decision.AddDamaged(26).ShouldBe([new(24, 25, 2)]);

        // Numbers can have gaps. The previous run says whether one is missing.
        var next = new ManifestHeader(ChainId, Reference(30), 30, Reference(27), Times(30));
        decision.Add(Header(27)).ShouldBeEmpty();
        decision.Add(next).ShouldBeEmpty();
        decision.Complete().ShouldBe([new(27, 30, 2)]);

        Should.Throw<ArgumentException>(() => decision.Add(Header(30)));
        Should.Throw<ArgumentException>(() => decision.AddDamaged(30));
    }

    // The record gives run 25 a time that is later than what 26 says, which therefore does not count, whichever clock it is from.
    [TestMethod]
    public void TimeEarlierThanTheRecord_DoesNotCount()
    {
        var chain = Chain(60) with { SealedBefore = new BackupRunBound(25, Hour(30)) };

        foreach (var validatedBy in (BackupTimeValidation[])[SystemClock, BackupTimeValidation.ReferenceSource])
        {
            ManifestHeader[] manifests =
            [
                Header(24, 24, Times(24, null)), Header(25, 25, Times(25, null)),
                Header(26, 26, Times(26, validatedBy)), Header(27, 27, Times(31, validatedBy)), Header(28, 28, Times(32, validatedBy)),
            ];

            Merge(chain, manifests).ShouldBe([new(24, 25, 2), new(27, 28, 2)]);
        }

        // Where the run of the record has a time of the system clock, the record says nothing while that counts, and counts once it does not.
        ManifestHeader[] mixed = [Header(25, 25, Times(25, SystemClock)), Header(26), Header(27, 27, Times(31)), Header(28, 28, Times(32))];
        Merge(chain, mixed).ShouldBe([new(27, 28, 2)]);
    }

    [TestMethod]
    public void MembersOfAMergeThatWasInterrupted_AreMergedWithIt()
    {
        Merge(Chain(60), [Header(26), Header(27), Header(24, 30), Header(31)]).ShouldBe([new(26, 31, 4)]);
    }

    private static ManifestHeader[] Validated(int firstRun, int lastRun) => [.. Enumerable.Range(firstRun, lastRun - firstRun + 1).Select(r => Header(r))];

    private static List<BackupMergeGroup> Merge(BackupChainInfoFile chain, IEnumerable<ManifestHeader> manifests, double newest = 1000)
    {
        var decision = new BackupMergeDecision(chain, Header(60, 60, Times(newest, null)));
        var groups = new List<BackupMergeGroup>();

        foreach (var manifest in manifests)
            groups.AddRange(decision.Add(manifest));

        groups.AddRange(decision.Complete());
        return groups;
    }
}
