using FulcrumFS.Backup;
using static FulcrumFS.RestoreTestHarness;

namespace FulcrumFS;

// The holes that the headers of the manifests and chain.info show. The reference of a run has an ID that is made from its number.
[PrefixTestClass]
public sealed class RestoreHoleFinderTests
{
    [TestMethod]
    public void Find_ChainWithoutAHole()
    {
        Find(Chain(asOf: 1), Header(1)).ShouldBeEmpty();
        Find(Chain(asOf: 4), NoPrevious(1), Header(2), Header(3), Header(4)).ShouldBeEmpty();

        // Numbers with a gap between them, which the manifest after it names rightly.
        Find(Chain(asOf: 9), NoPrevious(1), After(1, 9)).ShouldBeEmpty();

        // An interruption between the manifest and chain.info.
        Find(Chain(asOf: 2), NoPrevious(1), Header(2), Header(3)).ShouldBeEmpty();
    }

    [TestMethod]
    public void Find_MissingManifests()
    {
        Find(Chain(asOf: 4), NoPrevious(1), Header(2), Header(4)).ShouldBe([(2, 3)]);
        Find(Chain(asOf: 6), Header(6), NoPrevious(1), Header(4)).ShouldBe([(1, 3), (4, 5)]);

        // The newest one, which only chain.info names.
        Find(Chain(asOf: 4), NoPrevious(1), Header(2), Header(3)).ShouldBe([(3, 4)]);

        // The first one, and all of them.
        Find(Chain(asOf: 3), Header(2), Header(3)).ShouldBe([(0, 1)]);
        Find(Chain(asOf: 3)).ShouldBe([(0, 3)]);
    }

    // The number is there, and it is another change set.
    [TestMethod]
    public void Find_ComparesIds()
    {
        var other = new ManifestHeader(ChainId, new ChangeSetReference(2, Guid.NewGuid()), 2, Reference(1), Times(2));
        Find(Chain(asOf: 3), NoPrevious(1), other, Header(3)).ShouldBe([(1, 2)]);
    }

    [TestMethod]
    public void Find_TrimmedChain_LacksNoManifestThatWasTrimmed()
    {
        var chain = Chain(asOf: 5) with { TrimmedThrough = new BackupRunBound(3, Hour(3)) };

        Find(chain, Header(4), Header(5)).ShouldBeEmpty();
        Find(chain, Header(2), Header(4), Header(5)).ShouldBeEmpty();
        Find(chain, Header(5)).ShouldBe([(3, 4)]);
        Find(chain with { TrimmedThrough = new BackupRunBound(5, Hour(5)) }).ShouldBeEmpty();
    }

    [TestMethod]
    public void Find_MergedManifests()
    {
        Find(Chain(asOf: 7), NoPrevious(1), Header(2, 6), Header(7)).ShouldBeEmpty();

        // The members that an interrupted merge left are no hole, whichever of them are gone.
        Find(Chain(asOf: 7), NoPrevious(1), Header(3), Header(5), Header(2, 6), Header(7)).ShouldBeEmpty();

        Find(Chain(asOf: 7), NoPrevious(1), Header(3, 6), Header(7)).ShouldBe([(1, 2)]);
        Find(Chain(asOf: 8), NoPrevious(1), Header(2, 6), Header(8)).ShouldBe([(6, 7)]);
    }

    [TestMethod]
    public void Find_DamagedManifests()
    {
        // Each is a hole of its own, also where nothing names the run: of two in a row, and of the one that is ahead of chain.info.
        FindDamaged(Chain(asOf: 4), [2], NoPrevious(1), Header(3), Header(4)).ShouldBe([(1, 2, true)]);
        FindDamaged(Chain(asOf: 5), [2, 3], NoPrevious(1), Header(4), Header(5)).ShouldBe([(1, 2, true), (2, 3, true)]);
        FindDamaged(Chain(asOf: 2), [2, 3], NoPrevious(1)).ShouldBe([(1, 2, true), (2, 3, true)]);
        FindDamaged(Chain(asOf: 2), [3], NoPrevious(1), Header(2)).ShouldBe([(2, 3, true)]);

        // Beside one that is missing.
        FindDamaged(Chain(asOf: 6), [2], NoPrevious(1), Header(3), Header(4), Header(6)).ShouldBe([(1, 2, true), (4, 5, false)]);

        // A member of a merged manifest that is left says nothing that the merged one does not. The merged one itself does.
        FindDamaged(Chain(asOf: 7), [3], NoPrevious(1), Header(2, 6), Header(7)).ShouldBeEmpty();
        FindDamaged(Chain(asOf: 7), [6], NoPrevious(1), Header(2), Header(7)).ShouldBe([(2, 6, true)]);

        // One that an interrupted trim has left.
        var trimmed = Chain(asOf: 5) with { TrimmedThrough = new BackupRunBound(3, Hour(3)) };
        FindDamaged(trimmed, [2], Header(3), Header(4), Header(5)).ShouldBe([(0, 2, true)]);
    }

    private static ManifestHeader NoPrevious(long run) => new(ChainId, Reference(run), run, previous: null, Times(run));

    private static ManifestHeader After(long previous, long run) => new(ChainId, Reference(run), run, Reference(previous), Times(run));

    private static List<(long AfterRun, long ThroughRun)> Find(BackupChainInfoFile chain, params ManifestHeader[] manifests)
    {
        var holes = RestoreHoleFinder.Find(chain, manifests, []);
        holes.ShouldAllBe(g => !g.IsDamaged);

        return [.. holes.Select(g => (g.AfterRun, g.ThroughRun))];
    }

    private static List<(long AfterRun, long ThroughRun, bool IsDamaged)> FindDamaged(
        BackupChainInfoFile chain, long[] damagedRuns, params ManifestHeader[] manifests)
    {
        return [.. RestoreHoleFinder.Find(chain, manifests, damagedRuns).Select(g => (g.AfterRun, g.ThroughRun, g.IsDamaged))];
    }
}
