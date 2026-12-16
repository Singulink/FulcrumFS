#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS;

/// <summary>
/// Specifies a kind of entry of the cleanup directory of a repository of format version 1 or 2, in which FulcrumFS 1.x and 2.x keep the records of
/// their unfinished and deferred work, as an upgrade to format version 3 converts it (see <see cref="RepoUpgradeResult.GetCount"/>).
/// </summary>
/// <remarks>
/// The names are those that FulcrumFS 2.x gives the entries, and that a person finds in the directory <c>cleanup</c> of the repository.
/// </remarks>
public enum RepoUpgradeEntryKind
{
    /// <summary>
    /// An indeterminate marker, <c>{fileId}.ind</c>: a transaction never finished the add or the deletion of its file. The file becomes indeterminate,
    /// listed in a lost file of the repository's journal, until the resolver of indeterminate files decides about it (see
    /// <see cref="FileRepoOptions.IndeterminateFileResolver"/>).
    /// </summary>
    IndeterminateMarker,

    /// <summary>
    /// A staged journal that is complete, <c>{journalId}.staged</c>: the deletions of a staged transaction whose commit is not known. Its files
    /// become indeterminate, as the file of an indeterminate marker does.
    /// </summary>
    StagedJournal,

    /// <summary>
    /// A staged journal that is not complete: a crash cut it short while it was written, so its transaction was never staged and deleted nothing,
    /// which is what FulcrumFS 2.x makes of it too. It is removed, and nothing takes its place.
    /// </summary>
    TornStagedJournal,

    /// <summary>
    /// The delete marker of a file, <c>{fileId}.del</c>: a committed deletion. It waits, in a waiting file of the repository's journal, until
    /// <see cref="FileRepoOptions.DeletedFileRemoval"/> allows the file's removal, counted from the upgrade.
    /// </summary>
    DeleteMarker,

    /// <summary>
    /// A committed journal that is complete, <c>{journalId}.journal</c>: the committed deletions of a transaction. They wait as the deletion of a
    /// delete marker does.
    /// </summary>
    CommittedJournal,

    /// <summary>
    /// A committed journal that is damaged: it fails validation, which a crash does not explain, because a committed journal is complete before its
    /// transaction commits. The files that its readable lines name become indeterminate, so that none of them is lost track of, and the journal is
    /// reported through <see cref="FileRepo.CorruptionDetected"/> and set aside, unchanged, for a person to look at (see
    /// <see cref="RepoUpgradeResult.DamagedJournals"/>).
    /// </summary>
    DamagedJournal,

    /// <summary>
    /// The record of the retirement of a variant, <c>{fileId} {variantId}.del</c>. Housekeeping finishes the retirement as it finishes one that this
    /// version of FulcrumFS made.
    /// </summary>
    VariantHint,

    /// <summary>
    /// The lock file of the cleaner of FulcrumFS 2.x, <c>cleanup.lock</c>. The upgrade holds it while it works, so that no such cleaner runs at the same
    /// time, and then removes it.
    /// </summary>
    CleanupLock,

    /// <summary>
    /// Anything else: a file whose name FulcrumFS 2.x would not act on, or a directory. It is set aside, unchanged (see
    /// <see cref="RepoUpgradeResult.Unrecognized"/>).
    /// </summary>
    Unrecognized,
}

/// <summary>
/// Describes what an upgrade of a repository of format version 1 or 2 to format version 3 did, or for a dry run what it would do. The repository's
/// <see cref="FileRepo.RepositoryUpgraded"/> event reports an upgrade, and <see cref="FileRepo.DryRunUpgrade"/> returns a dry run.
/// </summary>
/// <remarks>
/// <para>
/// <b>What an upgrade does.</b> FulcrumFS 1.x and 2.x keep the records of their unfinished and deferred work as entries of the repository's cleanup
/// directory, <c>cleanup</c>. The upgrade first rewrites the repository's info file to format version 3, after which FulcrumFS 2.x no longer opens the
/// repository. It then converts each entry into what format version 3 keeps in its place (see <see cref="RepoUpgradeEntryKind"/>): a file whose outcome
/// is not known becomes indeterminate, listed in a lost file of the repository's journal, until the resolver of indeterminate files decides about it,
/// and a committed deletion waits in a waiting file until <see cref="FileRepoOptions.DeletedFileRemoval"/> allows the file's removal, counted from the
/// upgrade. What it does not convert it sets aside, unchanged, in <see cref="LeftoversDirectory"/>. Last, it removes the cleanup directory. The upgrade
/// removes no stored file.</para>
/// <para>
/// <b>An upgrade can take several opens.</b> An entry that the upgrade cannot convert or set aside yet, such as one that a process of FulcrumFS 2.x still
/// holds open, is left where it is (see <see cref="Left"/>), and the upgrade is not complete (see <see cref="IsComplete"/>). Nothing that the entry
/// records is lost, and the repository is opened and can be used all the same. Every later open of the repository carries the upgrade on, until one
/// completes it, and each open that upgraded the repository or carried the upgrade on reports what it did itself: the counts and the lists of a result
/// are those of one open, and add up over several.</para>
/// <para>
/// <b>An open whose upgrade fails part way,</b> for an I/O error, reports nothing of what it did. What it converted stays converted, what it set aside is
/// in <see cref="LeftoversDirectory"/>, and the damaged journals it found were reported through <see cref="FileRepo.CorruptionDetected"/>. The open that
/// carries the upgrade on reports only what it did itself, with <see cref="IsCarriedOn"/> set, so the counts of the reports can then add up to less
/// than the upgrade converted. The same operation can be the one that makes both opens, since it tries again within its wait.</para>
/// </remarks>
public sealed class RepoUpgradeResult
{
    private readonly int[] _counts = new int[Enum.GetValues<RepoUpgradeEntryKind>().Length];
    private readonly List<string> _unrecognized = [];
    private readonly List<string> _damagedJournals = [];
    private readonly List<string> _setAside = [];
    private readonly List<RepoUpgradeLeftEntry> _left = [];
    private readonly List<RepoUpgradeLeftEntry> _notRemoved = [];

    internal RepoUpgradeResult(bool isDryRun, RepoFormatVersion fromFormatVersion, bool isNeeded, IAbsoluteDirectoryPath leftoversDirectory)
    {
        IsDryRun = isDryRun;
        FromFormatVersion = fromFormatVersion;
        IsNeeded = isNeeded;
        LeftoversDirectory = leftoversDirectory;
    }

    /// <summary>
    /// Gets a value indicating whether this is the result of a dry run (see <see cref="FileRepo.DryRunUpgrade"/>), which changed nothing and reports
    /// what an upgrade would do.
    /// </summary>
    public bool IsDryRun { get; }

    /// <summary>
    /// Gets a value indicating whether the repository needs an upgrade. It is <see langword="true"/> for every upgrade. A dry run finds it
    /// <see langword="false"/> for a repository of format version 3 whose upgrade, if it had one, is complete, and reports nothing else.
    /// </summary>
    public bool IsNeeded { get; }

    /// <summary>
    /// Gets the format version that the repository had when the open began: <see cref="RepoFormatVersion.Version1"/> or
    /// <see cref="RepoFormatVersion.Version2"/>; or <see cref="RepoFormatVersion.Version3"/> when the open carried on an upgrade that an earlier open
    /// began (see <see cref="IsCarriedOn"/>), and for a dry run that finds no upgrade needed.
    /// </summary>
    public RepoFormatVersion FromFormatVersion { get; }

    /// <summary>
    /// Gets a value indicating whether the open carried on an upgrade that an earlier open began and did not complete, or for a dry run whether the
    /// repository has such an upgrade under way. The repository has had format version 3 since its upgrade began, and does not record the version it
    /// had before.
    /// </summary>
    public bool IsCarriedOn => IsNeeded && FromFormatVersion is RepoFormatVersion.Version3;

    /// <summary>
    /// Gets a value indicating whether the upgrade is complete: every entry of the cleanup directory was converted and taken out of it or set aside,
    /// and the cleanup directory was removed. For a dry run: whether an upgrade made now would complete, as far as a look that opens nothing
    /// exclusively can tell, and <see langword="true"/> when no upgrade is needed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An upgrade that is not complete keeps the cleanup directory, with what <see cref="Left"/> and <see cref="ConvertedNotRemoved"/> list, or with an
    /// entry that a process of FulcrumFS 2.x wrote after the upgrade had looked at the directory for the last time. The repository is opened all the same
    /// and can be used, and every later open carries the upgrade on, which takes as long as what is left calls for.</para>
    /// <para>
    /// While an upgrade is not complete, the repository has format version 3 and FulcrumFS 2.x does not open it.</para>
    /// </remarks>
    public bool IsComplete { get; internal set; }

    /// <summary>
    /// Gets the leftovers directory, <c>upgrade-leftovers</c> in the base directory of the repository, where the upgrade sets aside, unchanged, what it
    /// does not convert (see <see cref="SetAside"/>).
    /// </summary>
    /// <remarks>
    /// The upgrade creates it when it first sets something aside. Nothing of FulcrumFS reads what it holds, and nothing removes it: a person may look at
    /// what is there and remove it, or the whole directory, whenever they like.
    /// </remarks>
    public IAbsoluteDirectoryPath LeftoversDirectory { get; }

    /// <summary>
    /// Gets the names in <see cref="LeftoversDirectory"/> of the entries that the upgrade set aside: those in <see cref="Unrecognized"/> and in
    /// <see cref="DamagedJournals"/>, and an entry that it converted and could not remove where it was, such as a read-only file on Windows. For a dry
    /// run: the names in the cleanup directory of the entries that an upgrade would set aside.
    /// </summary>
    /// <remarks>
    /// An entry has the name it had in the cleanup directory, or, if that name is taken in the leftovers directory, that name with a number after it
    /// (<c>{name}.1</c>, <c>{name}.2</c> and so on). Nothing there is ever replaced.
    /// </remarks>
    public IReadOnlyList<string> SetAside => _setAside;

    /// <summary>
    /// Gets the number of files that the upgrade made indeterminate, or would make indeterminate: those of the indeterminate markers, of the staged
    /// journals and of the damaged journals, each a line in a lost file of the repository's journal. A file that two entries name is counted twice.
    /// </summary>
    /// <remarks>
    /// The resolver of indeterminate files is asked about them once <see cref="FileRepoOptions.MaxDatabaseCommitTime"/> has passed since the upgrade,
    /// which leaves time for a database commit that a process of FulcrumFS 2.x had in flight when it stopped. Without a resolver they stay
    /// indeterminate (see <see cref="FileRepoOptions.IndeterminateFileResolver"/>).
    /// </remarks>
    public long LostLines { get; internal set; }

    /// <summary>
    /// Gets the number of lost files that the upgrade wrote, or would write, each with up to 1,000 of the lines of <see cref="LostLines"/>.
    /// </summary>
    /// <remarks>
    /// The lost files of an upgrade are resolved one by one. They count towards the warning of <see cref="FileRepo.IndeterminateFilesUnresolved"/>, which
    /// an upgrade that writes many of them can raise.
    /// </remarks>
    public int LostFiles { get; internal set; }

    /// <summary>
    /// Gets the number of committed deletions that the upgrade carried over, or would carry over: those of the delete markers and of the committed
    /// journals, each a line in a waiting file of the repository's journal. Their files are removed once
    /// <see cref="FileRepoOptions.DeletedFileRemoval"/> allows it, counted from the upgrade.
    /// </summary>
    public long WaitingLines { get; internal set; }

    /// <summary>
    /// Gets the number of waiting files that the upgrade wrote, or would write, each with up to 1,000 of the lines of <see cref="WaitingLines"/>.
    /// </summary>
    public int WaitingFiles { get; internal set; }

    /// <summary>
    /// Gets the names in the cleanup directory of the entries that FulcrumFS 2.x would not act on (see <see cref="RepoUpgradeEntryKind.Unrecognized"/>),
    /// which the upgrade set aside, or, where it could not, left where they are (see <see cref="Left"/>).
    /// </summary>
    public IReadOnlyList<string> Unrecognized => _unrecognized;

    /// <summary>
    /// Gets the names in the cleanup directory of the committed journals that are damaged (see <see cref="RepoUpgradeEntryKind.DamagedJournal"/>), whose
    /// files the upgrade made indeterminate and which it then set aside, unchanged, for a person to look at. Each is reported through
    /// <see cref="FileRepo.CorruptionDetected"/> as well, unless more reports wait to be raised than the instance keeps: this list is the complete one.
    /// </summary>
    public IReadOnlyList<string> DamagedJournals => _damagedJournals;

    /// <summary>
    /// Gets the entries that the upgrade could not convert or set aside yet, and left where they are for a later open (see
    /// <see cref="RepoUpgradeLeftEntry"/>). Each keeps the upgrade from completing. Nothing that they record is lost.
    /// </summary>
    /// <remarks>
    /// <para>
    /// They are the entries that the upgrade found held open, could not read or could not move into <see cref="LeftoversDirectory"/>, the last time it
    /// looked at the cleanup directory, and an entry that it found in the directory and then not under its name, such as one whose name is not valid
    /// UTF-8 on Linux. What to do depends on the failure of each:</para>
    /// <list type="bullet">
    /// <item>An entry held open belongs, as a rule, to a transaction of FulcrumFS 2.x that is still running, which can still finish it: stop every
    /// process that uses the repository with FulcrumFS 2.x. Another program that has the entry open, such as a virus scanner or a backup program, has
    /// the same effect until it closes it.</item>
    /// <item>An entry that could not be read for another reason, such as its permissions: correct what the failure names.</item>
    /// <item>An entry that could not be set aside, because a file is in the place of the leftovers directory or every name it could take there is taken:
    /// move that file, or what is in the leftovers directory, away.</item>
    /// <item>An entry whose name cannot be addressed stays until a person renames or removes it.</item>
    /// </list>
    /// <para>
    /// The next open of the repository carries the upgrade on and tries them again. For a dry run, which opens nothing exclusively: the journals that it
    /// could not read, and what it could not set aside for a file in the place of the leftovers directory.</para>
    /// </remarks>
    public IReadOnlyList<RepoUpgradeLeftEntry> Left => _left;

    /// <summary>
    /// Gets the entries that the upgrade converted and could not take out of the cleanup directory: it could neither remove them nor set them aside.
    /// What they record is in place. Each keeps the upgrade from completing.
    /// </summary>
    /// <remarks>
    /// Nothing else can say that such an entry was converted, so the next open of the repository converts it again, which records its files a second
    /// time and does no harm, and takes it out. An entry that no open can take out, as in a cleanup directory that the process may not write to, is
    /// converted again at every open: the process needs the right to remove the entries of the cleanup directory and to create the leftovers directory.
    /// </remarks>
    public IReadOnlyList<RepoUpgradeLeftEntry> ConvertedNotRemoved => _notRemoved;

    /// <summary>
    /// Gets or sets the number of touches that the upgrade created for the variant hints it converted. A touch that was there already, as after an upgrade that
    /// stopped part way, is not counted. For a dry run: the number of variant hints.
    /// </summary>
    /// <remarks>
    /// Internal: a touch is a marker of the format that an application does not see. How many retirements of variants the upgrade carried over is
    /// <see cref="GetCount"/> of <see cref="RepoUpgradeEntryKind.VariantHint"/>.
    /// </remarks>
    internal int TouchesCreated { get; set; }

    /// <summary>
    /// Gets a value indicating whether the upgrade converted something that a housekeeping run acts on: deletions, indeterminate files or the variant
    /// hints of retired variants. Such an upgrade brings the first run forward (see <see cref="RepoSessionStart.LeftUnfinishedWork"/>).
    /// </summary>
    internal bool LeftWorkForRun => LostFiles > 0 || WaitingFiles > 0 || GetCount(RepoUpgradeEntryKind.VariantHint) > 0;

    /// <summary>
    /// Gets the number of entries of a kind that the upgrade converted or took out of the cleanup directory, or that a dry run found.
    /// </summary>
    /// <param name="kind">The kind of entry.</param>
    /// <remarks>
    /// An entry is counted by the open that converted it. One that something held open, and which is in <see cref="Left"/>, is counted by the open that
    /// converts it later. <see cref="RepoUpgradeEntryKind.Unrecognized"/> counts the entries that were set aside, and
    /// <see cref="RepoUpgradeEntryKind.CleanupLock"/> the lock file of a cleaner that the upgrade found there.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is not a kind of entry.</exception>
    public int GetCount(RepoUpgradeEntryKind kind)
    {
        if ((uint)kind >= (uint)_counts.Length)
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The value is not a kind of entry.");

        return _counts[(int)kind];
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        string counts = string.Join(", ", Enum.GetValues<RepoUpgradeEntryKind>().Select(kind => $"{kind} {GetCount(kind)}"));

        return $"{(IsDryRun ? "Dry run" : "Upgrade")} from {FromFormatVersion}: {counts}; lost {LostLines} lines in {LostFiles} files, waiting " +
            $"{WaitingLines} lines in {WaitingFiles} files; {_unrecognized.Count} unrecognized, {_damagedJournals.Count} " +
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
    internal void SetLeft(string name, RepoUpgradeEntryKind kind, Exception failure)
    {
        int index = _left.FindIndex(entry => entry.Name == name);
        var entry = new RepoUpgradeLeftEntry(name, kind, failure);

        if (index < 0)
            _left.Add(entry);
        else
            _left[index] = entry;
    }

    internal void RemoveLeft(string name) => _left.RemoveAll(entry => entry.Name == name);

    // What is left is what the last listing left: an entry that a transaction of format version 2 has since finished or renamed is not listed again.
    internal void ClearLeft() => _left.Clear();

    // An entry is listed once, with the failure of its last removal.
    internal void SetNotRemoved(string name, RepoUpgradeEntryKind kind, Exception failure)
    {
        _notRemoved.RemoveAll(entry => entry.Name == name);
        _notRemoved.Add(new RepoUpgradeLeftEntry(name, kind, failure));
    }

    internal void RemoveNotRemoved(string name) => _notRemoved.RemoveAll(entry => entry.Name == name);
}

/// <summary>
/// Describes an entry of the cleanup directory of a repository of format version 1 or 2 that an upgrade left where it is, in
/// <see cref="RepoUpgradeResult.Left"/> or <see cref="RepoUpgradeResult.ConvertedNotRemoved"/>. The next open of the repository carries the upgrade on and
/// tries it again.
/// </summary>
/// <remarks>
/// A transaction of FulcrumFS 2.x that is still running holds its indeterminate markers and its staged journal open, and that is what an upgrade made
/// while a process of FulcrumFS 2.x still uses the repository finds. Nothing is converted from an entry that something holds: it belongs to that
/// transaction, which can still finish it.
/// </remarks>
public sealed class RepoUpgradeLeftEntry
{
    internal RepoUpgradeLeftEntry(string name, RepoUpgradeEntryKind kind, Exception failure)
    {
        Name = name;
        Kind = kind;
        Failure = failure;
    }

    /// <summary>
    /// Gets the name of the entry in the cleanup directory, <c>cleanup</c> in the base directory of the repository.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the kind of the entry, by its name.
    /// </summary>
    public RepoUpgradeEntryKind Kind { get; }

    /// <summary>
    /// Gets the failure of the upgrade's last try to read, remove or set aside the entry, which says why it was left.
    /// </summary>
    public Exception Failure { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{Name} ({Kind}): {Failure.Message}";
}
