#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS;

/// <summary>
/// A kind of entry of the cleanup directory of a format version 1 or 2 repository, as an upgrade converts it (the table of the plan's section 12).
/// </summary>
internal enum RepoUpgradeEntryKind
{
    /// <summary>
    /// <c>{fileId}.ind</c>, an indeterminate marker: its file's add or deletion was never finished. Becomes a <c>D</c> line in a lost file.
    /// </summary>
    IndeterminateMarker,

    /// <summary>
    /// <c>{journalId}.staged</c> that is valid: a staged transaction's deletions, whose commit is not known. Becomes <c>D</c> lines in a lost file.
    /// </summary>
    StagedJournal,

    /// <summary>
    /// <c>{journalId}.staged</c> that fails validation: torn, which format version 2 treats as never staged. Becomes nothing, and is removed.
    /// </summary>
    TornStagedJournal,

    /// <summary>
    /// <c>{fileId}.del</c>, the delete marker of a whole file: a committed deletion. Becomes a <c>D</c> line in a waiting file.
    /// </summary>
    DeleteMarker,

    /// <summary>
    /// <c>{journalId}.journal</c> that is valid: the committed deletions of a transaction. Becomes <c>D</c> lines in a waiting file.
    /// </summary>
    CommittedJournal,

    /// <summary>
    /// <c>{journalId}.journal</c> that fails validation. A committed journal is complete and flushed before it is committed, so this is damage and not
    /// a crash: its well-formed lines become <c>D</c> lines in a lost file, so that its files are indeterminate and not unaccounted for, and it is
    /// reported as damaged and then set aside, unchanged, in the leftovers directory (see <see cref="RepoUpgrade.LeftoversDirectoryName"/>).
    /// </summary>
    DamagedJournal,

    /// <summary>
    /// <c>{fileId} {variantId}.del</c>, the hint of a variant retirement. Becomes the touch <c>touched/{fileId} {variantId}</c>.
    /// </summary>
    VariantHint,

    /// <summary>
    /// <c>cleanup.lock</c>, the lock file of a format version 2 cleaner. The upgrade holds it while it works, and removes it.
    /// </summary>
    CleanupLock,

    /// <summary>
    /// Anything else: a name that a cleaner of format version 2 would not act on, or a directory. Becomes nothing, and is set aside, unchanged, in
    /// the leftovers directory (see <see cref="RepoUpgrade.LeftoversDirectoryName"/>).
    /// </summary>
    Unrecognized,
}

/// <summary>
/// What an upgrade of a format version 1 or 2 repository did, or for a dry run what it would do (see <see cref="RepoUpgrade"/>).
/// </summary>
/// <remarks>
/// <para>
/// An upgrade is made by the take of the repository lock, before the session starts, and can be carried on by the takes that follow (see
/// <see cref="IsComplete"/>). The counts are those of one take: what it converted. Over several takes the counts add up.</para>
/// <para>
/// SEAM (the change-over of the public types): this is what the public repository surfaces of an upgrade. The owner hands it on with the session
/// start that followed the upgrade (<see cref="RepoSessionStart.Upgrade"/>), which the events raise (<see cref="RepoEvents.RepositoryUpgraded"/>),
/// and a dry run returns it (<see cref="RepoUpgrade.DryRun"/>). A journal that failed validation is reported as damaged in the way every other
/// damaged file of the journal is (<see cref="RepoOwnerNoticeKind.DamagedCleanupJournal"/>).</para>
/// </remarks>
internal sealed class RepoUpgradeResult
{
    private readonly int[] _counts = new int[Enum.GetValues<RepoUpgradeEntryKind>().Length];
    private readonly List<string> _unrecognized = [];
    private readonly List<string> _damagedJournals = [];
    private readonly List<string> _setAside = [];
    private readonly List<RepoUpgradeLeftEntry> _left = [];
    private readonly List<RepoUpgradeLeftEntry> _notRemoved = [];

    internal RepoUpgradeResult(bool isDryRun, int fromFormatVersion, bool isNeeded, IAbsoluteDirectoryPath leftoversDirectory)
    {
        IsDryRun = isDryRun;
        FromFormatVersion = fromFormatVersion;
        IsNeeded = isNeeded;
        LeftoversDirectory = leftoversDirectory;
    }

    /// <summary>
    /// Gets a value indicating whether this is the result of a dry run, which changed nothing (see <see cref="RepoUpgrade.DryRun"/>).
    /// </summary>
    public bool IsDryRun { get; }

    /// <summary>
    /// Gets the format version that the info file had when the upgrade began: 1 or 2, or 3 when an upgrade that was under way was carried on.
    /// </summary>
    public int FromFormatVersion { get; }

    /// <summary>
    /// Gets a value indicating whether the upgrade carried on one that was under way: the info file already had format version 3 with the flag
    /// that says an upgrade is under way.
    /// </summary>
    public bool IsCarriedOn => FromFormatVersion is InfoFile.SupportedVersion;

    /// <summary>
    /// Gets a value indicating whether the repository needs an upgrade at all. Only a dry run can find that it does not: a repository of format
    /// version 3 with no upgrade under way.
    /// </summary>
    public bool IsNeeded { get; }

    /// <summary>
    /// Gets or sets a value indicating whether the upgrade is complete: every entry of the cleanup directory was converted and taken out of it or set
    /// aside, the cleanup directory was removed, and the flag that says an upgrade is under way was cleared. For a dry run: whether an upgrade would be
    /// complete, as far as a listing that probes nothing can tell.
    /// </summary>
    /// <remarks>
    /// An upgrade that is not complete keeps the flag, and the cleanup directory with what it could not take out (see <see cref="Left"/> and
    /// <see cref="ConvertedNotRemoved"/>), or what came into it after its last listing. The session starts all the same, and every later take carries
    /// the upgrade on.
    /// </remarks>
    public bool IsComplete { get; internal set; }

    /// <summary>
    /// Gets the leftovers directory: where the upgrade sets aside, unchanged, what it does not convert (see <see cref="SetAside"/>). Nothing reads
    /// what it holds, which a person may look at and remove. An upgrade creates it when it first sets something aside.
    /// </summary>
    public IAbsoluteDirectoryPath LeftoversDirectory { get; }

    /// <summary>
    /// Gets the names in the leftovers directory of the entries that the upgrade set aside: those in <see cref="Unrecognized"/> and in
    /// <see cref="DamagedJournals"/>, and an entry that it converted and could not remove where it was, as a read-only file on Windows. An entry has
    /// the name it had in the cleanup directory, or that name with a number after it (<c>{name}.1</c>, <c>{name}.2</c>, ...) if it was taken there.
    /// For a dry run: the names in the cleanup directory of the entries that it would set aside.
    /// </summary>
    public IReadOnlyList<string> SetAside => _setAside;

    /// <summary>
    /// Gets or sets the number of <c>D</c> lines that the upgrade wrote into lost files, or would write.
    /// </summary>
    public long LostLines { get; internal set; }

    /// <summary>
    /// Gets or sets the number of lost files that the upgrade wrote, or would write.
    /// </summary>
    public int LostFiles { get; internal set; }

    /// <summary>
    /// Gets or sets the number of <c>D</c> lines that the upgrade wrote into waiting files, or would write.
    /// </summary>
    public long WaitingLines { get; internal set; }

    /// <summary>
    /// Gets or sets the number of waiting files that the upgrade wrote, or would write.
    /// </summary>
    public int WaitingFiles { get; internal set; }

    /// <summary>
    /// Gets or sets the number of touches that the upgrade created. A touch that was there already is not counted. For a dry run: the number of
    /// variant hints.
    /// </summary>
    public int TouchesCreated { get; internal set; }

    /// <summary>
    /// Gets the names in the cleanup directory of the entries that are not recognized (see <see cref="RepoUpgradeEntryKind.Unrecognized"/>), which the
    /// upgrade set aside, unconverted, or left where they are if it could not (see <see cref="Left"/>).
    /// </summary>
    public IReadOnlyList<string> Unrecognized => _unrecognized;

    /// <summary>
    /// Gets the names in the cleanup directory of the committed journals that failed validation, whose well-formed lines the upgrade wrote as a lost
    /// file and which it then set aside (see <see cref="RepoUpgradeEntryKind.DamagedJournal"/>).
    /// </summary>
    public IReadOnlyList<string> DamagedJournals => _damagedJournals;

    /// <summary>
    /// Gets the entries that the upgrade could not convert or set aside now, which it left for a later take (see <see cref="RepoUpgradeLeftEntry"/>):
    /// those that its last listing found held open, could not read, or could not move into the leftovers directory, and an entry that it listed and
    /// did not find under its name, as one whose name is not valid UTF-8 on Linux, which keeps the upgrade unfinished until a person renames or
    /// removes it. For a dry run, which opens nothing exclusively: the journals that it could not read, and what it could not set aside for a file in
    /// the place of the leftovers directory.
    /// </summary>
    public IReadOnlyList<RepoUpgradeLeftEntry> Left => _left;

    /// <summary>
    /// Gets the entries that the upgrade converted and could not take out of the cleanup directory: neither remove nor set aside. What they recorded
    /// is in place, but nothing else can say so: they keep the cleanup directory, and the flag with it, and the next take converts them again, which
    /// writes their lines a second time, harmlessly, and takes them out. One that no take can take out, as in a cleanup directory that the process may
    /// not write to, is converted again at every take: the process needs the right to remove entries of the cleanup directory.
    /// </summary>
    public IReadOnlyList<RepoUpgradeLeftEntry> ConvertedNotRemoved => _notRemoved;

    /// <summary>
    /// Gets the number of entries of a kind that the upgrade converted, or for a dry run found.
    /// </summary>
    public int GetCount(RepoUpgradeEntryKind kind) => _counts[(int)kind];

    /// <inheritdoc/>
    public override string ToString()
    {
        string counts = string.Join(", ", Enum.GetValues<RepoUpgradeEntryKind>().Select(kind => $"{kind} {GetCount(kind)}"));

        return $"{(IsDryRun ? "Dry run" : "Upgrade")} from {FromFormatVersion}: {counts}; lost {LostLines} lines in {LostFiles} files, waiting " +
            $"{WaitingLines} lines in {WaitingFiles} files, {TouchesCreated} touches; {_unrecognized.Count} unrecognized, {_damagedJournals.Count} " +
            $"damaged, {_setAside.Count} set aside, {_left.Count} left, {_notRemoved.Count} not removed; complete {IsComplete}";
    }

    internal void Count(RepoUpgradeEntryKind kind) => _counts[(int)kind]++;

    internal void AddSetAside(string name) => _setAside.Add(name);

    internal void AddUnrecognized(string name)
    {
        if (!_unrecognized.Contains(name))
            _unrecognized.Add(name);
    }

    internal void AddDamagedJournal(string name)
    {
        if (!_damagedJournals.Contains(name))
            _damagedJournals.Add(name);
    }

    // An entry is left once, with the failure of its last try.
    internal void SetLeft(string name, RepoUpgradeEntryKind kind, Exception error)
    {
        int index = _left.FindIndex(entry => entry.Name == name);
        var entry = new RepoUpgradeLeftEntry(name, kind, error);

        if (index < 0)
            _left.Add(entry);
        else
            _left[index] = entry;
    }

    internal void RemoveLeft(string name) => _left.RemoveAll(entry => entry.Name == name);

    // What is left is what the last listing left: an entry that a transaction of format version 2 has since finished or renamed is not listed again.
    internal void ClearLeft() => _left.Clear();

    // An entry is listed once, with the failure of its last removal.
    internal void SetNotRemoved(string name, RepoUpgradeEntryKind kind, Exception error)
    {
        _notRemoved.RemoveAll(entry => entry.Name == name);
        _notRemoved.Add(new RepoUpgradeLeftEntry(name, kind, error));
    }

    internal void RemoveNotRemoved(string name) => _notRemoved.RemoveAll(entry => entry.Name == name);
}

/// <summary>
/// An entry of the cleanup directory that an upgrade could not convert or set aside now and left for a later take: something held it open, or it
/// could not be read, removed or moved. What it records is not lost, and the repository is not kept from being used.
/// </summary>
/// <param name="Name">The name of the entry in the cleanup directory.</param>
/// <param name="Kind">The kind of the entry.</param>
/// <param name="Error">The failure of the last try.</param>
/// <remarks>
/// A live transaction of format version 2 holds its indeterminate markers and its staged journal open, and that is what an upgrade that meets a
/// version 2 process which is still running finds. Nothing is converted from an entry that something holds: it belongs to that transaction, which
/// can still finish it. An entry whose lines were written and which could not be taken out is listed apart (see
/// <see cref="RepoUpgradeResult.ConvertedNotRemoved"/>, which uses this type for it): the next take converts it again.
/// </remarks>
internal sealed record RepoUpgradeLeftEntry(string Name, RepoUpgradeEntryKind Kind, Exception Error);
