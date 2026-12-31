using System.Reflection;
using FulcrumFS.Backup;
using FulcrumFS.Journal;
using Microsoft.Win32.SafeHandles;

namespace FulcrumFS;

// A journal directory of its own for the report of a run, with a group and the lost files that list it for each file that a test names, and the lines that
// candidates come to.
internal sealed class RepoReportTestHarness
{
    // Hardly anything is held in memory, no more than two pieces are open at once, and the buffer of a piece is as small as it can be.
    public static readonly RepoReportOptions Smallest =
        new() { MaxBufferedCandidates = 1, MaxOpenPieces = 2, PieceBufferSize = RepoReportPiece.MaxRecordLength };

    private readonly JournalReaderTestHarness _journal = new();
    private readonly Dictionary<Guid, RepoReportGroup> _groups = [];

    public IAbsoluteDirectoryPath Directory => _journal.Directory;

    public RepoUnresolvedFiles UnresolvedFiles { get; } = new();

    // The files whose group was asked for, in the order in which they were.
    public List<Guid> Asked { get; } = [];

    public static RepoReportCandidate BeingAdded(Guid file) => RepoReportCandidate.ForFile(RepoReportCandidateKind.BeingAdded, file);

    public static RepoReportCandidate Deleted(Guid file) => RepoReportCandidate.ForFile(RepoReportCandidateKind.Deleted, file);

    public static RepoReportCandidate DeletionReported(Guid file) => RepoReportCandidate.ForFile(RepoReportCandidateKind.DeletionReported, file);

    public static RepoReportCandidate Indeterminate(Guid file) => RepoReportCandidate.ForFile(RepoReportCandidateKind.Indeterminate, file);

    public static RepoReportCandidate Kept(Guid file) => RepoReportCandidate.ForFile(RepoReportCandidateKind.Kept, file);

    public static RepoReportCandidate Added(Guid file) => RepoReportCandidate.ForFile(RepoReportCandidateKind.Added, file);

    public static RepoReportCandidate Variant(Guid file, string variantId) => RepoReportCandidate.ForVariant(file, variantId);

    // The report of the run that is inside its steps, or null if it has none yet.
    public static RepoReport? GetReport(RepoHousekeeping run)
    {
        return (RepoReport?)GetFieldInfo(run, "_report").GetValue(run);
    }

    // From here on every write of the carry of the run that is inside its steps is refused by the operating system.
    public static void MakeCarryReadOnly(RepoHousekeeping run)
    {
        var carry = GetField<JournalCarryWriter>(run, "_carry");
        var field = GetFieldInfo(carry, "_handle");
        var writing = (SafeFileHandle)field.GetValue(carry).ShouldNotBeNull();

        field.SetValue(carry, File.OpenHandle(carry.TemporaryFile.PathExport, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        writing.Dispose();
    }

    public static T GetField<T>(object owner, string name) where T : class => (T)GetFieldInfo(owner, name).GetValue(owner).ShouldNotBeNull();

    // A new file whose group is where it is said to be.
    public Guid NewFile(RepoReportGroup group = RepoReportGroup.InFiles)
    {
        var file = Guid.NewGuid();
        _groups.Add(file, group);

        return file;
    }

    // Has a lost file of its own list the file, and returns its index in the map.
    public int ListInLostFile(Guid file)
    {
        int index = UnresolvedFiles.AddLostFile(new JournalLostFileName(JournalTransactionId.Create(), JournalReaderTestHarness.Time(0)));
        UnresolvedFiles.Add(file, index);

        return index;
    }

    public RepoReportGroup FindGroup(Guid file)
    {
        Asked.Add(file);
        return _groups[file];
    }

    // The lines that the candidates come to. Nothing is left in the directory afterwards.
    public List<ChangeSetLine> Report(IEnumerable<RepoReportCandidate> candidates, RepoReportOptions? options = null)
    {
        using var report = new RepoReport(Directory, options ?? new RepoReportOptions(), CancellationToken.None);

        foreach (var candidate in candidates)
            report.Add(candidate);

        report.Complete(UnresolvedFiles, FindGroup);

        var lines = new List<ChangeSetLine>();

        while (report.TryRead(out var line))
            lines.Add(line);

        report.TryRead(out _).ShouldBeFalse();
        FileNames().ShouldBeEmpty();

        return lines;
    }

    // The letters of the lines that the candidates of one file come to.
    public string Letters(params RepoReportCandidate[] candidates)
    {
        var lines = Report(candidates);
        lines.ShouldAllBe(l => l.FileGuid == candidates[0].FileGuid);

        return string.Concat(lines.Select(l => (char)l.Kind));
    }

    public List<string> FileNames() => _journal.FileNames();

    public JournalListing List() => _journal.List();

    private static FieldInfo GetFieldInfo(object owner, string name)
    {
        return owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).ShouldNotBeNull();
    }
}
