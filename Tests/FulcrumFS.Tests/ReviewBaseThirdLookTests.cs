using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// The third look at the base of a chain, after its rebase: what a base says of a group in comparison with an apply, and the list of the writes of chain.info that
// can still arrive. The Finding tests failed before what they are about was changed.
[PrefixTestClass]
public sealed class ReviewBaseThirdLookTests
{
    public required TestContext TestContext { get; set; }

    private static Guid File(ushort shard) => BackupTestSupport.MakeFile(shard, shard);

    // Something outside the library removes a group after it was listed and before its turn to be copied comes. An apply knows from its plan that the repository had
    // the file, and reports it and counts it. A base has seen the group itself, and completes without a word.
    [TestMethod]
    [DataRow("base")]
    [DataRow("apply")]
    public async Task Finding_GroupThatIsGoneBetweenItsListingAndItsCopy_IsReportedAndCounted(string by)
    {
        await using var h = await BackupApplyTestHarness.CreateAsync();
        h.MaxBatchGroups = 8;

        if (by is "base")
        {
            h.AddToBase(1, "$main.txt=one");
            h.AddToBase(2, "$main.txt=two");
            h.SealBase();
            h.ClearBase(new FakeBackupTarget(1), hasBegun: true);
        }
        else
        {
            await h.MakeBaseAsync(new FakeBackupTarget(1));
            h.SetGroup(File(1), RepoGroupPlace.Files, "$main.txt=one");
            h.SetGroup(File(2), RepoGroupPlace.Files, "$main.txt=two");
            h.Seal(ChangeSetLine.Added(File(1)), ChangeSetLine.Added(File(2)));
        }

        await h.OpenOwnerAsync();
        bool isGone = false;

        h.Fake.Calling = call =>
        {
            if (!isGone && call.Operation is FakeBackupOperation.Put && call.Key!.StartsWith("files/", StringComparison.Ordinal))
            {
                isGone = true;
                h.RemoveGroup(File(2));
            }

            return Task.CompletedTask;
        };

        await h.ShouldSucceedAsync();
        isGone.ShouldBeTrue();
        GroupsOf(await h.ReadChainAsync()).Keys.ShouldBe([File(1)]);
        var damage = RepoOwnerTestHarness.DrainNotices(h.Owner).Where(n => n.Kind is RepoOwnerNoticeKind.DamagedGroup).Select(n => n.GroupDamage!.Value).ToList();
        damage.Select(d => (d.FileId.Guid, d.Kind)).ShouldBe([(File(2), RepoGroupDamageKind.MissingGroup)]);
        h.Status.FilesLeftOut.ShouldBe(1);
    }

    // A group without a main file is met by the walk, and then its file is deleted and a run that fails before its seal moves the group. The second list of the base
    // meets it again.
    [TestMethod]
    public async Task Finding_DamagedGroup_ThatAFailedRunMovesAfterTheWalk_IsReportedOnce()
    {
        await using var s = await ReviewBaseFindingTests.Repository.CreateAsync();
        var damaged = (await s.H.CommittedAsync(adds: 1)).File;
        await s.H.CommittedAsync(adds: 1);
        string group = s.H.Layout.GetGroupDirectory(damaged).PathExport;
        System.IO.File.Delete(Directory.GetFiles(group).ShouldHaveSingleItem());
        System.IO.File.WriteAllText(Path.Combine(group, "thumb.png"), "1");
        bool isDone = false;

        s.Target.Calling = async call =>
        {
            // At the other group, once the walk is over.
            if (isDone || call.Operation is not FakeBackupOperation.Put || !call.Key!.StartsWith("files/", StringComparison.Ordinal))
                return;

            isDone = true;
            await s.H.CommittedAsync(0, damaged);

            s.H.Run.StepHook = (step, _) =>
            {
                if (step is RepoHousekeepingStep.ReportCompleted)
                    throw new IOException("The run fails before its seal.");
            };

            (await s.H.Run.RunAsync()).SealedRun.ShouldBeNull();
            s.H.Run.StepHook = null;
            s.H.WhereIs(damaged).ShouldBe("retained");
        };

        var status = await s.RunAndWaitAsync(expectUpToDate: true);
        isDone.ShouldBeTrue();
        status.FilesLeftOut.ShouldBe(1);
        var damage = RepoOwnerTestHarness.DrainNotices(s.H.Owner).Where(n => n.Kind is RepoOwnerNoticeKind.DamagedGroup).Select(n => n.GroupDamage!.Value);
        damage.Select(d => (d.FileId.Guid, d.Kind)).ShouldBe([(damaged, RepoGroupDamageKind.MissingMainFile)]);
    }

    // A chain.info whose writes have a condition, as a target keeps it, and a base that begins one write after another. A write lands, never does, or lands later, as
    // long as its condition holds. The chain.info can go and come back. As long as no more writes have been begun since the last one that was found than the
    // list has room for, what is in the chain is always known. A write that another history has begun never is.
    [TestMethod]
    public void WriteIds_KnowEveryWriteThatCanBeInTheChain()
    {
        long looks = 0;
        long late = 0;
        long past = 0;
        long returned = 0;

        for (int seed = 0; seed < 20_000; seed++)
        {
            var random = new Random(seed);
            var file = new BackupBaseFile(Guid.NewGuid(), BackupTargetContent.AllFiles, Reference(1));
            Guid? there = null;
            Guid? gone = null;
            var pending = new List<(Guid Id, Guid? Condition)>();
            int since = 0;
            Guid? last = null;
            int lossOfAnswers = random.Next(1, 100);

            for (int attempt = 0; attempt < 45; attempt++)
            {
                LandLateOnes();
                Look();
                var found = there;
                since = found == last && attempt > 0 ? since + 1 : 0;
                last = found;

                // Another history that began at this file and wrote before this one did.
                var other = file.WithWrite(Guid.NewGuid(), found);

                var id = Guid.NewGuid();
                file = file.WithWrite(id, found);
                file.IsOwnWrite(other.WriteId!.Value).ShouldBeFalse();
                file.PreviousWriteIds.Length.ShouldBeLessThanOrEqualTo(BackupBaseFile.MaxPreviousWriteIds);

                if (found is { } foundId)
                    file.PreviousWriteIds.ShouldContain(foundId);

                BackupBaseFile.Parse(file.GetContent()).File.ShouldBe(file);

                // One can land between the reading and the write, whose condition then does not hold.
                LandLateOnes();

                if (random.Next(100) < lossOfAnswers)
                    pending.Add((id, found));
                else if (there == found)
                    there = id;

                if (seed % 4 is 0 && random.Next(60) is 0)
                    (there, gone) = (gone, there);
            }

            void LandLateOnes()
            {
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    if (random.Next(25) is not 0)
                        continue;

                    if (pending[i].Condition == there)
                    {
                        there = pending[i].Id;
                        late++;
                    }

                    pending.RemoveAt(i);
                }
            }

            void Look()
            {
                looks++;

                if (there is not { } id || file.IsOwnWrite(id))
                    return;

                // Only one that was dropped at the limit, or one of a chain.info that came back after another had been put in its place.
                if (since >= BackupBaseFile.MaxPreviousWriteIds - 1)
                    past++;
                else if (gone is not null)
                    returned++;
                else
                    throw new ShouldAssertException($"seed {seed}: an unknown write after {since} attempts");

                there = file.WriteId;
            }
        }

        late.ShouldBeGreaterThan(10_000);
        TestContext.WriteLine($"{looks} looks, {late} writes that came late; unknown were {past} after more attempts than the list has room for, " +
            $"and {returned} of a chain.info that came back.");
    }
}
