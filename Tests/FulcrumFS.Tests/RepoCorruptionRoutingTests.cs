using FulcrumFS.Journal;
using static FulcrumFS.RepoHousekeepingTestHarness;

namespace FulcrumFS;

// Which files of the journal a run reports as corruption: a file that holds damage raises the corruption event, with the file's path from the base
// directory, and a file that cannot be read for an input or output error is no damage, raises nothing and is only counted in the run's result.
[PrefixTestClass]
public sealed class RepoCorruptionRoutingTests
{
    private const string IOFailure = "input or output";
    private const string AccessFailure = "access";

    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    // Waiting files

    [TestMethod]
    public async Task WaitingFile_ThatHoldsDamage_RaisesCorruption_NamingTheFile()
    {
        await using var h = await CreateAsync();
        var (first, second) = (h.CreateFile(), h.CreateFile());
        var name = JournalWaitingFileName.ForRun(h.UtcNow, 7);
        var raised = Subscribe(h);

        h.WriteWaiting(name, [.. RecordContent(JournalLine.Delete(first)), .. "garbage\n"u8, .. RecordContent(JournalLine.Delete(second))[^39..]]);
        h.NoteWaitingDays();
        h.Time.Advance(Day);

        var result = await h.Run.RunAsync(h.Due);

        (result.Outcome, result.DamagedWaitingFiles, result.UnreadableWaitingFiles).ShouldBe((FileRepoRunOutcome.Completed, 1, 0));
        ShouldBeDamage(raised, $"journal/waiting/{name.Time:yyyyMMdd}/{name}");
    }

    [TestMethod]
    [DataRow(IOFailure)]
    [DataRow(AccessFailure)]
    public async Task WaitingFile_ThatCannotBeRead_RaisesNothing_AndIsCountedInTheResult(string failure)
    {
        await using var h = await CreateAsync();
        string unreadable = h.WriteWaiting(h.UtcNow, 7, h.CreateFile());
        var raised = Subscribe(h);

        h.NoteWaitingDays();
        h.Time.Advance(Day);

        h.Run.StepHook = (step, name) =>
        {
            if (step is RepoHousekeepingStep.WaitingFileOpening && unreadable.EndsWith(name!, StringComparison.Ordinal))
                throw NewFailure(failure);
        };

        var result = await h.Run.RunAsync(h.Due);

        (result.Outcome, result.UnreadableWaitingFiles, result.DamagedWaitingFiles).ShouldBe((FileRepoRunOutcome.Completed, 1, 0));
        (raised.Count, h.Owner.NoticeCount).ShouldBe((0, 0));

        // Nothing is raised, so the result is what names the file and says why.
        result.FirstUnreadableFile.ShouldBe("journal/waiting/" + unreadable.Replace('\\', '/'));
        ShouldBeFailure(result.FirstUnreadableFileFailure, failure);
    }

    // Lost files

    [TestMethod]
    public async Task LostFile_OfALateCommit_ThatHoldsDamage_RaisesCorruption_NamingTheFile()
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 0, deleted);

        h.Time.Advance(2 * Second);
        await h.RunToCompletionAsync(h.Due);

        string name = h.LostFiles().ShouldHaveSingleItem();
        var file = h.Directory.LostDirectory.CombineFile(name, PathOptions.None);

        byte[] line = RecordContent(JournalLine.Delete(deleted));
        File.WriteAllBytes(file.PathExport, [.. line, .. "garbage\n"u8, .. line[^39..]]);

        await h.CommitLateAsync(tx);
        h.Time.Advance(2 * Second);

        var raised = Subscribe(h);
        var result = await h.Run.RunAsync(h.Due);

        (result.Outcome, result.DamagedLostFiles, result.UnreadableLostFiles).ShouldBe((FileRepoRunOutcome.Completed, 1, 0));
        ShouldBeDamage(raised, $"journal/lost/{name}");
    }

    [TestMethod]
    [DataRow(IOFailure)]
    [DataRow(AccessFailure)]
    public async Task LostFile_OfALateCommit_ThatCannotBeRead_RaisesNothing_AndIsCountedInTheResult(string failure)
    {
        await using var h = await CreateAsync();
        var deleted = h.CreateFile();
        var tx = await h.LostAsync(adds: 1, deleted);

        h.Time.Advance(2 * Second);
        await h.RunToCompletionAsync(h.Due);
        await h.CommitLateAsync(tx);
        h.Time.Advance(2 * Second);

        h.Run.StepHook = (step, _) =>
        {
            if (step is RepoHousekeepingStep.LostFileOpening)
                throw NewFailure(failure);
        };

        var raised = Subscribe(h);
        var result = await h.Run.RunAsync(h.Due);

        (result.Outcome, result.UnreadableLostFiles, result.DamagedLostFiles).ShouldBe((FileRepoRunOutcome.Completed, 1, 0));
        (raised.Count, h.Owner.NoticeCount).ShouldBe((0, 0));

        string path = result.FirstUnreadableFile.ShouldNotBeNull();

        path.ShouldStartWith("journal/lost/");
        path.ShouldEndWith(".lost");
        ShouldBeFailure(result.FirstUnreadableFileFailure, failure);
    }

    // Segments of the input

    [TestMethod]
    public async Task Segment_ThatHoldsDamage_RaisesCorruption_NamingTheFile()
    {
        await using var h = await CreateAsync();

        await h.CommittedAsync(adds: 0, h.CreateFile());
        h.Time.Advance(2 * Second);

        // Content that is no line and is not the end of a file, in a segment of the input.
        File.WriteAllBytes(JournalSegment.GetFile(h.Directory.Directory, 2).PathExport, [.. JournalSegment.Header, .. "garbage\n"u8]);

        var raised = Subscribe(h);
        var result = await h.Run.RunAsync(h.Due);

        (result.Outcome, result.UnreadableInputFile).ShouldBe((FileRepoRunOutcome.Failed, null));
        ShouldBeDamage(raised, "journal/0000000002.log");
    }

    [TestMethod]
    public async Task Segment_ThatCannotBeRead_RaisesNothing_AndIsNamedInTheResult()
    {
        await using var h = await CreateAsync();

        await h.CommittedAsync(adds: 0, h.CreateFile());
        h.Time.Advance(2 * Second);

        var segment = JournalSegment.GetFile(h.Directory.Directory, 1);
        string aside = segment.PathExport + ".aside";

        // The segment that the cut closed is gone when it is read.
        h.At(RepoHousekeepingStep.WaitingListed, () => File.Move(segment.PathExport, aside));

        var raised = Subscribe(h);
        var result = await h.Run.RunAsync(h.Due);

        (result.Outcome, result.UnreadableInputFile).ShouldBe((FileRepoRunOutcome.Failed, "journal/0000000001.log"));
        (raised.Count, h.Owner.NoticeCount).ShouldBe((0, 0));

        File.Move(aside, segment.PathExport);
    }

    private static List<RepoCorruptionInfo> Subscribe(RepoHousekeepingTestHarness h)
    {
        var raised = new List<RepoCorruptionInfo>();
        h.Owner.Events.CorruptionDetected = raised.Add;

        return raised;
    }

    private static void ShouldBeDamage(List<RepoCorruptionInfo> raised, string path)
    {
        var info = raised.ShouldHaveSingleItem();

        (info.Kind, info.JournalFilePath, info.FileId, info.VariantId).ShouldBe((RepoCorruptionKind.DamagedJournalFile, path, null, null));
        info.Message.ShouldContain($"'{path}'");
    }

    private static Exception NewFailure(string failure) => failure is IOFailure
        ? new IOException("Something holds the file without sharing reads.")
        : new UnauthorizedAccessException("The file may not be read.");

    private static void ShouldBeFailure(Exception? error, string failure)
    {
        if (failure is IOFailure)
            error.ShouldBeOfType<IOException>();
        else
            error.ShouldBeOfType<UnauthorizedAccessException>();
    }
}
