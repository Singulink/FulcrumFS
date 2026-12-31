using System.IO.Enumeration;

namespace FulcrumFS;

/// <summary>
/// What a reader finds where the group of a file would be.
/// </summary>
internal enum RepoGroupState
{
    /// <summary>
    /// There is no group for the file: the file does not exist. A group that has the whole-file delete marker is reported as
    /// <see cref="PendingDeletion"/> instead, and every reader treats the two alike.
    /// </summary>
    NotFound,

    /// <summary>
    /// The group is there and has no whole-file delete marker.
    /// </summary>
    Live,

    /// <summary>
    /// The group is there and has the whole-file delete marker: the file is deleted and only the removal of its group is pending. To every reader the
    /// file does not exist. Only an enumeration tells it apart from <see cref="NotFound"/>, to report the file as pending deletion.
    /// </summary>
    PendingDeletion,
}

/// <summary>
/// What the move of a group out of the files directory found (see <see cref="RepoGroups.MoveOut"/>).
/// </summary>
internal enum RepoGroupMove
{
    /// <summary>
    /// The group is out of the files directory, whole, at the destination.
    /// </summary>
    Moved,

    /// <summary>
    /// There is no group for the file in the files directory, and the files directory itself is there.
    /// </summary>
    NotFound,

    /// <summary>
    /// Nothing could be found out: the files directory cannot be reached, as when the volume has stopped answering, or the group could not be looked
    /// at. Nothing was written. It must not be taken for a group that is gone.
    /// </summary>
    Unreachable,

    /// <summary>
    /// The group is there and was not moved, and has the whole-file delete marker if it could be written.
    /// </summary>
    Stuck,

    /// <summary>
    /// The group is there and was not moved because something is at the destination. Nothing was written: the caller knows what can be there.
    /// </summary>
    DestinationExists,
}

/// <summary>
/// What the move of a group out of the retained directory found (see <see cref="RepoGroups.MoveRetainedOut"/>).
/// </summary>
internal enum RepoRetainedMove
{
    /// <summary>
    /// The group is out of the retained directory, whole, at the destination.
    /// </summary>
    Moved,

    /// <summary>
    /// There is no group for the file in the retained directory, and the retained directory itself is there.
    /// </summary>
    NotFound,

    /// <summary>
    /// The group is in the retained directory, as whole as it was, or nothing could be found out. It must not be taken for a group that is gone.
    /// </summary>
    NotMoved,
}

/// <summary>
/// Where the listing for a copy found the group of a file (see <see cref="RepoGroups.ListForCopyLocked"/>).
/// </summary>
internal enum RepoGroupPlace
{
    /// <summary>
    /// The group is in neither the files directory nor the retained directory, and both of those are there.
    /// </summary>
    None,

    /// <summary>
    /// The group is in the files directory and has no whole-file delete marker.
    /// </summary>
    Files,

    /// <summary>
    /// The group is in the files directory and has the whole-file delete marker: it is stuck, and the file is deleted.
    /// </summary>
    FilesPendingDeletion,

    /// <summary>
    /// The group is in the retained directory, where a run moved it to carry out the deletion of the file.
    /// </summary>
    Retained,
}

/// <summary>
/// A file of a group: its name in the group and its length.
/// </summary>
/// <param name="Name">The name.</param>
/// <param name="Length">The length.</param>
/// <param name="WriteTimeUtc">The write time, read from the file itself, where the listing asks for it (see <see cref="Backup.BackupGroupListing"/>);
/// <see langword="null"/> otherwise.</param>
internal readonly record struct RepoGroupFile(string Name, long Length, DateTime? WriteTimeUtc = null);

/// <summary>
/// The groups in the files directory of a format version 3 repository: how a reader finds one, what the whole-file delete marker does to it, and how a group
/// leaves the files directory: when the journal rolls its transaction back, and when a run carries out its deletion. And how a deleted group leaves the
/// retained directory under a backup policy, once every target has it.
/// </summary>
/// <remarks>
/// <para>
/// <b>The whole-file delete marker</b> is an empty file named <c>$deleted</c> in a group. It means that the file is deleted and that only the removal
/// of its group is pending, because the group could not be moved out: on Windows the rename of a directory fails while any file in it is open. Every
/// reader treats a group that has the marker as not found, and that is what stops a reader that holds a deleted file open from going on serving it. The
/// marker takes the place of any list of stuck groups in memory, so a read-only instance in another process sees it too.</para>
/// <para>
/// <b>Readers go through this type,</b> so that the marker is honoured in one place: <see cref="GetState(Guid)"/> for "is the file there", and
/// <see cref="List(Guid, List{string})"/> for the entries of a group, which lists the group once and gives the marker without a second look. Both need
/// only the layout, and have static forms for a reader that has nothing else (see <see cref="RepoGroupReader"/>). The rule that picks a variant out of
/// a listing is not here but in <see cref="RepoGroupListing"/>.</para>
/// <para>
/// The marker is not flushed. Whoever writes it keeps the line that lists the file, and the removal is tried again at each run: after a power loss that
/// drops the marker, the next run writes it again. Nothing is ever decided from a marker that is absent.</para>
/// <para>
/// This type takes no lock. <see cref="Remove"/>, <see cref="MoveOut"/>, <see cref="MoveRetainedOut"/> and <see cref="TryWriteDeletedMarker(Guid)"/> are called
/// with the in-process lock of the file held, which is what orders them against an add, a variant operation and the listing for a backup of the same file. The
/// readers take none.</para>
/// </remarks>
internal sealed class RepoGroups
{
    // How the name of the marker is compared in a listing: as the file system compares names by default on the platform, so that a listing and a
    // look at the marker's path (see GetState) answer alike. Nothing writes the name in any other case, so this matters only for a file that
    // something else put there. A directory or a volume that is set up against its platform's default is not allowed for.
    private static readonly StringComparison _markerNameComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // The buffer is what one call of the file system fills on Windows, where the default of 4 KB holds some thirty entries: a group that is listed in
    // one call is read as it was at one moment, which the readers lean on (see RepoGroupReader). Other platforms take no size here.
    private static readonly EnumerationOptions _listOptions = new()
    {
        BufferSize = 16 * 1024,
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    private readonly RepoLayout _layout;
    private readonly RepoTempDirectory _temp;

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoGroups"/> class.
    /// </summary>
    public RepoGroups(RepoLayout layout, RepoTempDirectory temp)
    {
        _layout = layout;
        _temp = temp;
    }

    /// <summary>
    /// Gets or sets the test hook that is called with the file's GUID before each attempt to move a group out of the files directory, whether or
    /// not the group is there: the move itself finds that out. An <see cref="IOException"/> thrown from it is taken for a failure of the move.
    /// <see langword="null"/> in all production use.
    /// </summary>
    internal Action<Guid>? MovingHook { get; set; }

    /// <summary>
    /// Gets or sets the test hook that is called with the file's GUID before each attempt to move a group out of the retained directory into the working
    /// directory, as <see cref="MovingHook"/> is for the files directory. <see langword="null"/> in all production use.
    /// </summary>
    internal Action<Guid>? MovingRetainedHook { get; set; }

    /// <summary>
    /// Returns what is there for a file, with two looks at the file system and no listing.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <remarks>
    /// A volume that has stopped answering gives <see cref="RepoGroupState.NotFound"/>, as it does for every reader. What removes groups must not take
    /// that for an answer: see <see cref="Remove"/>.
    /// </remarks>
    public RepoGroupState GetState(Guid fileGuid) => GetState(_layout, fileGuid);

    /// <summary>
    /// Returns what is there for a file in the repository with the specified layout, as <see cref="GetState(Guid)"/> does.
    /// </summary>
    public static RepoGroupState GetState(RepoLayout layout, Guid fileGuid)
    {
        var group = layout.GetGroupDirectory(fileGuid);

        if (RepoLayout.GetDeletedMarker(group).Exists)
            return RepoGroupState.PendingDeletion;

        return group.Exists ? RepoGroupState.Live : RepoGroupState.NotFound;
    }

    /// <summary>
    /// Lists the group of a file once and adds the names of its files to a list, unless the group has the whole-file delete marker, in which case nothing
    /// is added: such a group does not exist to a reader.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="fileNames">The list that the names of the files in the group are added to. Directories are left out, and so is the marker.</param>
    /// <returns><see cref="RepoGroupState.Live"/> if the names were added; any other value if there is nothing to read.</returns>
    /// <remarks>
    /// One listing answers both questions, so no reader can see the entries of a group without having seen whether it is deleted. A marker that is
    /// written just after the listing belongs to a deletion that is concurrent with the read, which may be served either way.
    /// </remarks>
    /// <exception cref="IOException">The group is there and could not be listed, which includes access that is denied
    /// (<see cref="UnauthorizedIOAccessException"/>, as the path library reports it).</exception>
    public RepoGroupState List(Guid fileGuid, List<string> fileNames) => List(_layout, fileGuid, fileNames);

    /// <summary>
    /// Lists the group of a file in the repository with the specified layout, as <see cref="List(Guid, List{string})"/> does.
    /// </summary>
    /// <exception cref="IOException">The group is there and could not be listed.</exception>
    public static RepoGroupState List(RepoLayout layout, Guid fileGuid, List<string> fileNames)
    {
        var group = layout.GetGroupDirectory(fileGuid);
        int start = fileNames.Count;

        try
        {
            var names = new FileSystemEnumerable<string>(group.PathExport, static (ref entry) => entry.FileName.ToString(), _listOptions)
            {
                ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory,
            };

            bool deleted = false;

            foreach (string name in names)
            {
                if (name.Equals(RepoLayout.DeletedMarkerName, _markerNameComparison))
                    deleted = true;
                else if (!deleted)
                    fileNames.Add(name);
            }

            if (!deleted)
                return RepoGroupState.Live;
        }
        catch (DirectoryNotFoundException)
        {
            fileNames.RemoveRange(start, fileNames.Count - start);
            return RepoGroupState.NotFound;
        }
        catch (UnauthorizedAccessException ex)
        {
            // The enumeration is the runtime's own, which reports a denied access with an exception that is not an I/O exception. Callers of this
            // library's file operations catch the I/O exception that the path library has for it.
            fileNames.RemoveRange(start, fileNames.Count - start);
            throw new UnauthorizedIOAccessException(ex.Message, ex);
        }

        fileNames.RemoveRange(start, fileNames.Count - start);
        return RepoGroupState.PendingDeletion;
    }

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD. Lists the group of a file for a copy to a backup, wherever it is: in the files directory, with or without
    /// the whole-file delete marker, or else in the retained directory.
    /// </summary>
    /// <param name="layout">The layout of the repository.</param>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="files">The list that every file of the group is added to with its length. Directories are left out, and so is the marker.</param>
    /// <remarks>
    /// This is not a reader's view: a reader finds no file where there is a marker or where the group is retained (see
    /// <see cref="List(RepoLayout, Guid, List{string})"/>). Everything that changes a group, moves it or removes it takes the file's lock, so the listing is
    /// an exact picture of the group at one moment.
    /// </remarks>
    /// <inheritdoc cref="ListWhereverItIs" path="/exception"/>
    public static RepoGroupPlace ListForCopyLocked(RepoLayout layout, Guid fileGuid, List<RepoGroupFile> files) => ListWhereverItIs(layout, fileGuid, files);

    /// <summary>
    /// Lists the group of a file wherever it is, as <see cref="ListForCopyLocked"/> does, without the file's lock.
    /// </summary>
    /// <param name="layout">The layout of the repository.</param>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="files">The list that every file of the group is added to with its length. Directories are left out, and so is the marker.</param>
    /// <remarks>
    /// Without the lock a variant operation can change the group while it is listed, so the caller goes by what no such operation changes: the place of the
    /// group and its main file. The report of a run asks for those two. While a backup policy is attached, only the run itself moves the group of a file that no
    /// transaction is adding out of the files directory; one that a reclaim takes out of the retained directory meanwhile was reported before and is with every
    /// target, so it does not matter which of the two the run finds.
    /// </remarks>
    /// <exception cref="IOException">The group is there and could not be listed, or it was not found and the files directory or the retained directory is not
    /// there either, as when the volume has stopped answering: nothing is known of the group then, and it must not be taken for one that is gone.</exception>
    public static RepoGroupPlace ListWhereverItIs(RepoLayout layout, Guid fileGuid, List<RepoGroupFile> files)
    {
        if (TryListAll(layout.GetGroupDirectory(fileGuid), files, out bool isDeleted))
            return isDeleted ? RepoGroupPlace.FilesPendingDeletion : RepoGroupPlace.Files;

        if (TryListAll(layout.GetRetainedGroupDirectory(fileGuid), files, out _))
            return RepoGroupPlace.Retained;

        if (!layout.FilesDirectory.Exists || !layout.RetainedDirectory.Exists)
        {
            throw new DirectoryNotFoundException(
                $"The group of file ID '{fileGuid}' could not be looked for: the repository at '{layout.BaseDirectory.PathDisplay}' cannot be read.");
        }

        return RepoGroupPlace.None;
    }

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD. Writes the whole-file delete marker into a group if it is not there, and returns
    /// <see langword="true"/> if the group has the marker when the call returns.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <remarks>
    /// It never throws for the file system: a marker that cannot be written, because the group has gone or cannot be reached, is written by the next
    /// attempt at removing the group.
    /// </remarks>
    public bool TryWriteDeletedMarker(Guid fileGuid) => TryWriteDeletedMarker(_layout.GetGroupDirectory(fileGuid));

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD. Removes the group of a file from the files directory by one rename into the working directory, and
    /// deletes what was moved. A group that cannot be moved gets the whole-file delete marker.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="deleteMoved">Whether to delete the group once it has been moved. A session start whose time for deleting is up passes
    /// <see langword="false"/>: the group is then left in the working directory, with no reservation, for the next clearing of that directory.
    /// </param>
    /// <returns>
    /// <list type="bullet">
    /// <item><see cref="JournalGroupRemoval.Removed"/>: the group has left the files directory. Whatever of it was not deleted from the working
    /// directory is removed when that directory is cleared.</item>
    /// <item><see cref="JournalGroupRemoval.NotFound"/>: there is no group, and the files directory itself is there.</item>
    /// <item><see cref="JournalGroupRemoval.Stuck"/>: the group is still in the files directory, with the marker if it could be written, or nothing
    /// could be found out because the files directory cannot be reached.</item>
    /// </list></returns>
    /// <remarks>
    /// <para>
    /// This is the removal of a group that nothing references: the group of a transaction that is rolled back, of an add that failed after its line,
    /// or of a file that a transaction deletes after its own unstaged batch added it. A committed deletion does not come here: it moves the group to
    /// the retained directory, in a run.</para>
    /// <para>
    /// Removal is one rename, so a group is never half removed, and the rename itself says what was found: nothing is looked at before it. A
    /// group that is there and was not moved counts as stuck and gets the marker, whatever kept it: on Windows a file in it that is open, or a
    /// deletion of the directory that is pending, and on any platform a failure that is no outcome of a move, such as access that is denied. All
    /// of them are treated alike, so nothing is decided from which of them it was. It never throws for the file system.</para>
    /// </remarks>
    public JournalGroupRemoval Remove(Guid fileGuid, bool deleteMoved = true)
    {
        try
        {
            using var destination = _temp.Reserve(fileGuid);

            switch (MoveOut(fileGuid, destination.Path))
            {
                case RepoGroupMove.Moved:
                    break;

                case RepoGroupMove.NotFound:
                    return JournalGroupRemoval.NotFound;

                case RepoGroupMove.DestinationExists:
                    // A name of the working directory is never used twice, so nothing is expected there. Whatever it is, the group is there
                    // and was not moved.
                    TryWriteDeletedMarker(_layout.GetGroupDirectory(fileGuid));
                    return JournalGroupRemoval.Stuck;

                default:
                    // Stuck, with the marker, or nothing could be found out, with nothing written.
                    return JournalGroupRemoval.Stuck;
            }

            // The group is out of the files directory, which is all that a removal has to do: it is gone for every reader. Deleting it is tidying.
            if (!deleteMoved)
                return JournalGroupRemoval.Removed;

            DeleteMoved(destination.Path);
            return JournalGroupRemoval.Removed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return JournalGroupRemoval.Stuck;
        }
    }

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD. Moves the group of a file out of the files directory to a destination by one rename, and says what
    /// the rename found. This is the one place that decides what each result of a group's move means: <see cref="Remove"/> moves into the working
    /// directory with it, and a run moves into the retained directory with it.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="destination">The path that the group gets, on the same volume. The directory that holds it is created if it is missing: the
    /// working directory, of which nothing is ever required, or one of the directories that the retained directory spreads its groups over.</param>
    /// <returns>
    /// <list type="table">
    /// <listheader><term>What the move reports</term><description>The answer</description></listheader>
    /// <item><term>Moved</term><description><see cref="RepoGroupMove.Moved"/>.</description></item>
    /// <item><term>The group is not there, in a directory that is</term><description><see cref="RepoGroupMove.NotFound"/>.</description></item>
    /// <item><term>The directory that would hold the group is not there</term><description><see cref="RepoGroupMove.NotFound"/> if the files
    /// directory itself is there, since such a directory is created with the first group in it; <see cref="RepoGroupMove.Unreachable"/> otherwise,
    /// since a volume that has stopped answering looks the same.</description></item>
    /// <item><term>The directory that the destination is in is not there</term><description>It is created and the move is made once more.
    /// </description></item>
    /// <item><term>Something is at the destination</term><description><see cref="RepoGroupMove.DestinationExists"/>, with nothing written.
    /// </description></item>
    /// <item><term>Anything else: a file of the group is in use or the directory's deletion is pending, which only Windows reports, the move
    /// could only be made by copying, or the destination could not be moved into even after its directory was created</term><description>The
    /// marker is written, and the answer is <see cref="RepoGroupMove.Stuck"/>. Nothing is decided from which of them it was.</description></item>
    /// <item><term>A failure that is no outcome of a move, such as access that is denied</term><description>What a look at the group says: stuck,
    /// with the marker, if the group is there; as above if it is not; and <see cref="RepoGroupMove.Unreachable"/> if the look fails too, because
    /// a group that could not be looked at is not thereby gone.</description></item>
    /// </list></returns>
    /// <remarks>
    /// Nothing is looked at before the rename: the rename itself says what was found. It never throws for the file system. A move that reports one
    /// of its outcomes allocates nothing here.
    /// </remarks>
    public RepoGroupMove MoveOut(Guid fileGuid, IAbsoluteDirectoryPath destination)
    {
        var group = _layout.GetGroupDirectory(fileGuid);

        try
        {
            DirectoryMoveResult result;

            try
            {
                MovingHook?.Invoke(fileGuid);
                result = group.TryMoveToExclusive(destination);

                if (result.Status is DirectoryMoveStatus.DestinationParentNotFound)
                {
                    // The group is there and the directory it was to go into is missing.
                    destination.ParentDirectory!.Create();
                    result = group.TryMoveToExclusive(destination);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A failure that is not one of the outcomes of a move, such as access that is denied. The move also throws for a path that leads
                // to something other than a directory, and then there is no group to be stuck: nothing here puts a file at the path of a group,
                // and no reader finds a group in one.
                //
                // The look is one that tells "not there" from "could not be looked at", which throws out of here: a look that answers "no" to
                // both would take a group that access was denied to for one that is gone.
                switch (group.State)
                {
                    case EntryState.Exists:
                        TryWriteDeletedMarker(group);
                        return RepoGroupMove.Stuck;

                    case EntryState.ParentDoesNotExist:
                        return NotFoundIfFilesDirectoryIsThere();

                    default:
                        return RepoGroupMove.NotFound;
                }
            }

            switch (result.Status)
            {
                case DirectoryMoveStatus.Moved:
                    return RepoGroupMove.Moved;

                case DirectoryMoveStatus.SourceNotFound:
                    // The directory that would hold the group is there, and the group is not in it.
                    return RepoGroupMove.NotFound;

                case DirectoryMoveStatus.SourceParentNotFound:
                    // The directory that would hold the group is not there. That is one of the directories that groups are spread over, which is
                    // created with the first group in it, so for a group that was never created it is the usual answer.
                    return NotFoundIfFilesDirectoryIsThere();

                case DirectoryMoveStatus.DestinationExists:
                    return RepoGroupMove.DestinationExists;

                default:
                    // The group is there and was not moved: something has a file of it open or its deletion is pending, which only Windows
                    // reports (SourceInUse, SourceDeletePending), the move could only be made by copying, as to a destination on another
                    // volume (RequiresCopy), or the destination could not be moved into even after its directory was created.
                    TryWriteDeletedMarker(group);
                    return RepoGroupMove.Stuck;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The group could not be looked at, or the files directory could not.
            return RepoGroupMove.Unreachable;
        }
    }

    /// <summary>
    /// MUST BE CALLED WITH THE FILE'S LOCK HELD. Moves the group of a deleted file out of the retained directory to a destination in the working directory by one
    /// rename, and says what the rename found. So a group in the retained directory is always whole: a copy that a backup makes of it later never takes one of
    /// which a part was destroyed for what the file was (the plan's 7.3).
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file.</param>
    /// <param name="destination">The path that the group gets, which is reserved in the working directory. That directory is created if it is missing.</param>
    /// <remarks>
    /// The results are read as those of <see cref="MoveOut"/> are, but that no marker is written: no reader looks for a file here. It never throws for the file
    /// system. Without a backup policy a run destroys a group where it is instead (see <see cref="RepoDeletions"/>).
    /// </remarks>
    public RepoRetainedMove MoveRetainedOut(Guid fileGuid, IAbsoluteDirectoryPath destination)
    {
        var group = _layout.GetRetainedGroupDirectory(fileGuid);

        try
        {
            try
            {
                MovingRetainedHook?.Invoke(fileGuid);
                var status = group.TryMoveToExclusive(destination).Status;

                if (status is DirectoryMoveStatus.DestinationParentNotFound)
                {
                    destination.ParentDirectory!.Create();
                    status = group.TryMoveToExclusive(destination).Status;
                }

                return status switch
                {
                    DirectoryMoveStatus.Moved => RepoRetainedMove.Moved,
                    DirectoryMoveStatus.SourceNotFound => RepoRetainedMove.NotFound,
                    DirectoryMoveStatus.SourceParentNotFound => NotFoundIfRetainedDirectoryIsThere(),
                    _ => RepoRetainedMove.NotMoved,
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not an outcome of a move, such as access that is denied. The look tells "not there" from "could not be looked at", which throws.
                return group.State switch
                {
                    EntryState.ParentExists => RepoRetainedMove.NotFound,
                    EntryState.ParentDoesNotExist => NotFoundIfRetainedDirectoryIsThere(),
                    _ => RepoRetainedMove.NotMoved,
                };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return RepoRetainedMove.NotMoved;
        }

        // As for the files directory, below.
        RepoRetainedMove NotFoundIfRetainedDirectoryIsThere() => _layout.RetainedDirectory.Exists ? RepoRetainedMove.NotFound : RepoRetainedMove.NotMoved;
    }

    /// <summary>
    /// Deletes a group that was moved into the working directory, as far as it can be. What is left of it goes with the next clearing of that directory, which a
    /// session start and every run make, once its name is not reserved any more.
    /// </summary>
    public static void DeleteMoved(IAbsoluteDirectoryPath moved)
    {
        try
        {
            moved.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    // What a move answers when no group was found without the files directory having been seen. A volume that has stopped answering reports
    // every directory as missing, and that must not make the journal or a run take the file for dealt with. The files directory tells the two
    // apart: it is always there in a repository that can be reached, and a look at it that fails says that it is not.
    private RepoGroupMove NotFoundIfFilesDirectoryIsThere()
    {
        return _layout.FilesDirectory.Exists ? RepoGroupMove.NotFound : RepoGroupMove.Unreachable;
    }

    // Adds the files of a group to a list with their lengths, but for the whole-file delete marker, and returns false if the group is not there.
    private static bool TryListAll(IAbsoluteDirectoryPath group, List<RepoGroupFile> files, out bool isDeleted)
    {
        int start = files.Count;
        isDeleted = false;

        try
        {
            var found = new FileSystemEnumerable<RepoGroupFile>(
                group.PathExport, static (ref entry) => new RepoGroupFile(entry.FileName.ToString(), entry.Length), _listOptions)
            {
                ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory,
            };

            foreach (var file in found)
            {
                if (file.Name.Equals(RepoLayout.DeletedMarkerName, _markerNameComparison))
                    isDeleted = true;
                else
                    files.Add(file);
            }

            return true;
        }
        catch (DirectoryNotFoundException)
        {
            files.RemoveRange(start, files.Count - start);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            // As in List.
            files.RemoveRange(start, files.Count - start);
            throw new UnauthorizedIOAccessException(ex.Message, ex);
        }
    }

    private static bool TryWriteDeletedMarker(IAbsoluteDirectoryPath group)
    {
        var marker = RepoLayout.GetDeletedMarker(group);

        try
        {
            return marker.TryCreateNew().Status switch
            {
                FileCreateStatus.Created => true,

                // Something has the name, and the result does not say what. Only a file is a marker to a reader (see GetState and List), so a
                // directory that something else put there under the name is not one.
                FileCreateStatus.AlreadyExists => marker.Exists,

                // The group has gone, which includes one whose deletion is pending on Windows, or a marker that was deleted still has the name
                // there and goes by itself.
                _ => false,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not an outcome of a creation, such as access that is denied. No marker was written.
            return false;
        }
    }
}
