using System.Reflection;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using Microsoft.Win32.SafeHandles;
using static FulcrumFS.RepoHousekeepingTestHarness;
using static FulcrumFS.RepoReportTestHarness;

namespace FulcrumFS;

// The verification of "only a failure to read is one of the input file" (see RepoReportFixReviewTests for what came before it): what a run finds at a group
// while it goes through a waiting file is an outcome still and no failure of the run, and a damaged waiting file that cannot be read to its end is left whole,
// with nothing of the lost file that is not written after all.
[PrefixTestClass]
public sealed class RepoInputFileFailureReviewTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task WaitingFile_WhoseGroupsAreHeldLockedOrUnreachable_IsCarriedOut_AndTheRunCompletes(bool hasPolicy)
    {
        var options = new RepoHousekeepingOptions
        {
            FileLockWait = TimeSpan.Zero,
            RecordBufferSize = JournalReader.MinBufferSize,
            CarriedLineBufferSize = 1,
            Report = new RepoReportOptions { MaxBufferedCandidates = 1, MaxOpenPieces = 2 },
        };

        await using var h = hasPolicy ? await CreateUnderPolicyAsync(options) : await CreateAsync(options);
        var (stuck, busy, denied, healthy, gone) = (h.CreateFile(), h.CreateFile(), h.CreateFile(), h.CreateFile(), NewFileId());
        var adding = await h.OpenAsync(adds: 1);

        h.WriteWaiting(
            JournalWaitingFileName.ForRun(h.UtcNow, 7),
            RecordContent([.. new[] { stuck, busy, denied, gone, adding.File, stuck, healthy }.Select(JournalLine.Delete)]));
        h.NoteWaitingDays();

        IDisposable? denial = null;
        RepoRunStepsResult result;

        using (h.HoldGroup(stuck))
        using (await h.Owner.FileLocks.LockAsync(busy))
        {
            h.At(RepoHousekeepingStep.WaitingFileOpening, () => denial = JournalTestSupport.DenyAccess(h.GetGroupParent(denied)));

            // The report asks where the group of a deleted file is, and cannot go on without an answer.
            h.At(hasPolicy ? RepoHousekeepingStep.DeletionsCarriedOut : RepoHousekeepingStep.CarryWritten, () => denial!.Dispose());

            result = await h.RunAsync(RepoRunCutOff.Everything);
        }

        result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, result.Error?.ToString());
        (result.StuckGroups, result.BusyFiles, result.UnknownFiles, result.FilesAlreadyGone, result.WaitingForAdd).ShouldBe((1, 1, 1, 1, 1));
        (result.WaitingFilesRead, result.UnreadableWaitingFiles, result.FirstUnreadableFile, h.WaitingFiles().Count).ShouldBe((1, 0, null, 0));
        h.WhereIs(healthy).ShouldBe(hasPolicy ? "retained" : "gone");
        TemporaryFiles(h).ShouldBeEmpty();

        await h.RunToCompletionAsync(RepoRunCutOff.Everything);
        new[] { stuck, busy, denied }.Select(h.WhereIs).ShouldAllBe(w => w == (hasPolicy ? "retained" : "gone"));
        h.ReleasedDeletions().ShouldBe([adding.File]);
    }

    // The well-formed lines go into a lost file of the run. One that is not whole must not take the place of the waiting file.
    [TestMethod]
    public async Task DamagedWaitingFileThatFailsBetweenTwoLines_IsLeft_AndTheNextRunWritesAllOfIt()
    {
        await using var h = await CreateUnderPolicyAsync(Smallest);
        var files = await RunOverFailingDamagedFileAsync(h);

        h.WaitingFiles().Count.ShouldBe(1);
        h.LostFiles().ShouldBeEmpty();

        var next = await h.RunToCompletionAsync(RepoRunCutOff.None);

        (next.DamagedWaitingFiles, h.WaitingFiles().Count, h.LostFiles().Count).ShouldBe((1, 0, 1));
        new SealedChangeSets(h).Last.ShouldBe(files.Select(ChangeSetLine.Indeterminate), ignoreOrder: true);
        files.Select(h.WhereIs).ShouldAllBe(w => w == "files");
        TemporaryFiles(h).ShouldBeEmpty();
    }

    [TestMethod]
    public async Task DamagedWaitingFileThatFailsBetweenTwoLines_IsLeft_WithNoTemporaryFile()
    {
        await using var h = await CreateUnderPolicyAsync(Smallest);
        await RunOverFailingDamagedFileAsync(h);

        TemporaryFiles(h).ShouldBeEmpty();
    }

    private static RepoHousekeepingOptions Smallest => new()
    {
        RecordBufferSize = JournalReader.MinBufferSize,
        CarriedLineBufferSize = 1,
        Report = new RepoReportOptions { MaxBufferedCandidates = 1, MaxOpenPieces = 2 },
    };

    // A run over a waiting file that holds damage and of which nothing more can be read once its third line has been given to the report.
    private static async Task<Guid[]> RunOverFailingDamagedFileAsync(RepoHousekeepingTestHarness h)
    {
        var files = h.CreateFiles(6);
        var name = JournalWaitingFileName.ForRun(h.UtcNow, 7);
        h.WriteWaiting(name, [.. RecordContent([.. files.Select(JournalLine.Delete)]), .. "garbage\n"u8]);
        h.NoteWaitingDays();

        string path = name.GetFile(h.Directory.GetWaitingDayFolder(name.Time)).PathExport;

        h.At(RepoHousekeepingStep.WaitingFileOpening, () =>
        {
            int writes = 0;

            GetReport(h.Run).ShouldNotBeNull().WritingHook = _ =>
            {
                if (++writes is not 2)
                    return;

                // Through a handle that may only write, the operating system refuses every read from here on.
                var reader = GetField<JournalRecordLineReader>(h.Run, "_recordReader");
                var field = typeof(JournalRecordLineReader).GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic).ShouldNotBeNull();
                ((SafeFileHandle)field.GetValue(reader).ShouldNotBeNull()).Dispose();
                field.SetValue(reader, File.OpenHandle(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete));
            };
        });

        var result = await h.RunAsync(RepoRunCutOff.None);

        result.Outcome.ShouldBe(RepoRunStepsOutcome.Completed, result.Error?.ToString());
        (result.UnreadableWaitingFiles, result.DamagedWaitingFiles, result.LostFilesWritten).ShouldBe((1, 0, 0));
        result.FirstUnreadableFile.ShouldNotBeNull().ShouldContain(Path.GetFileName(path));

        return files;
    }

    private static List<string> TemporaryFiles(RepoHousekeepingTestHarness h) => [.. h.JournalFiles().Where(n => JournalTemporaryFile.IsName(n))];
}
