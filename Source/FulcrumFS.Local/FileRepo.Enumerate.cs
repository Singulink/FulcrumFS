using System.Runtime.CompilerServices;

namespace FulcrumFS;

/// <content>
/// Enumerating the repository (the plan's section 13).
/// </content>
public sealed partial class FileRepo
{
    /// <summary>
    /// Gets or sets an action that the tests run each time an enumeration has found a directory missing, before it looks for the files directory.
    /// </summary>
    internal Action? MissingDirectoryHook { get; set; }

    /// <summary>
    /// Enumerates every file group in the repository. Intended for recovery and audit tooling.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token that cancels the enumeration: its wait for the repository to be opened and for a housekeeping
    /// run that is under way, its reading of the journal, and its walk of the groups, at the next directory.</param>
    /// <remarks>
    /// <para>
    /// This is for rare, deliberate operations such as reconciling the repository with an application database that was restored to an earlier point in
    /// time, or auditing that the repository and the application agree. It lists every shard directory of the repository, which on a large repository is a
    /// long operation, so it is not meant for routine use.</para>
    /// <para>
    /// <b>The flags</b> (<see cref="RepoFileEntry.IsPendingDeletion"/> and <see cref="RepoFileEntry.IsIndeterminate"/>) are read from the repository's
    /// records of its transactions once, at the first move, and each file group is checked for the mark of a removal that could not be finished when
    /// it is listed. Every flag of an entry was true at some moment between the start of the enumeration and the moment the entry was given. A file
    /// that is added while the enumeration is under way may or may not appear, and is indeterminate if it does. A file that is committed, deleted,
    /// rolled back, resolved or removed meanwhile may or may not appear, and if it does, it has the flags that it had when the enumeration started.
    /// <see cref="RepoFileEntry"/> says what an application may do with an entry of each kind: above all, it compares an entry with its database as
    /// the database is after the entry was given, never with what it read from the database before.</para>
    /// <para>
    /// The reading keeps one small record in memory for each file that those records name, until the enumeration ends. In a repository that keeps
    /// deleted files for a long time and deletes many, that can be millions of files.</para>
    /// <para>
    /// <b>If the instance's session ends while the enumeration is under way,</b> as it does when the repository's volume is away for a moment, the
    /// enumeration throws an <see cref="IOException"/> at its next move: another instance may own the repository by then, and what this one read no
    /// longer says which files are being added. Enumerate again.</para>
    /// <para>
    /// <b>If the repository or its volume goes away while the enumeration is under way,</b> the enumeration throws, at the latest after the last file that it can
    /// give, and does not end as if the files that it gave were all. If the repository is back before the enumeration comes to a directory that was away, it goes
    /// on, and gives what it finds then. What it cannot notice is that something else took single directories out of the repository, or put other content in its
    /// place, meanwhile: a directory that is missing while the files directory is there counts as one that the repository has removed.</para>
    /// <para>
    /// <b>Housekeeping waits for the reading of the journal, and for nothing else.</b> The journal is read in one piece while housekeeping runs are held
    /// off, and the groups are listed afterwards with nothing held between two moves. A housekeeping call or a scheduled run that comes during the
    /// reading waits for it, and the reading waits for a run that is under way.</para>
    /// <para>
    /// <b>What is listed.</b> The order of the results is unspecified. Only file groups that are where the repository itself looks for them are
    /// reported: anything else under the files directory, such as a directory that a person put there, is skipped. The contents of a group are not
    /// inspected.</para>
    /// <para>
    /// <b>Events.</b> Like every operation, the enumeration opens the repository itself, at its first move, and raises what is queued, the corruption
    /// that it found in the journal included, when it ends: when its last entry has been given, when it throws, or when its enumerator is disposed
    /// before then, as an <see langword="await"/> <see langword="foreach"/> that is left early does. An enumerator that is dropped without being
    /// disposed leaves those events to the next operation. What a handler throws never comes out of the enumeration.</para>
    /// <para>
    /// The enumeration cannot be made from inside the removal rule's callback for an external backup or the resolver, which a housekeeping run waits
    /// for.</para>
    /// <para>
    /// <b>On a read-only instance</b> (see <see cref="OpenReadOnly"/>) <b>the flags are its best reading, and nothing more.</b> It reads the owner's
    /// records without the lock, while the owner's housekeeping may be changing them, and reads them again, up to three times in all, until they stayed
    /// as they were during a reading; if they changed during each, it throws an <see cref="IOException"/>. Housekeeping does not wait for it. A record
    /// that is cut short or looks damaged while it is read is read as the owner reads it, and is not reported. What the owner has not written down yet
    /// is not in the records, so <b>the promise about files that are added does not hold:</b> a file that a transaction of the owner adds may appear
    /// with neither flag, before it is committed or rolled back. So an entry of a read-only instance with neither flag is never grounds for deleting
    /// a file, and never makes a file an orphan: reconciling the repository with the database is the owner's work, through an enumeration of the
    /// instance that owns the repository. A read-only instance enumerates only a repository of format version 3 whose upgrade is done, and throws a
    /// <see cref="NotSupportedException"/> for any other at the first move. A session does not concern it.</para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The instance has been disposed: at the first move, or at the next move if it is disposed while the
    /// enumeration is under way.</exception>
    /// <exception cref="InvalidOperationException">The enumeration is made from inside a callback of a housekeeping run.</exception>
    /// <exception cref="TimeoutException">The repository's lock could not be had within
    /// <see cref="FileRepoOptions.MaxAccessWaitOrRetryTime"/>.</exception>
    /// <exception cref="NotSupportedException">The instance is read-only, and the repository is of format version 1 or 2, is being upgraded, or has a
    /// newer format version.</exception>
    /// <exception cref="DirectoryNotFoundException">The files directory of the repository is missing, or went away while the enumeration was under way.
    /// </exception>
    /// <exception cref="InvalidDataException">The repository's info file is malformed.</exception>
    /// <exception cref="IOException">A file of the repository's records or a directory of the repository could not be read; or the instance's session
    /// ended while the enumeration was under way; or, on a read-only instance, the repository's records changed during each reading.</exception>
    /// <exception cref="UnauthorizedAccessException">A file of the journal or a directory of the repository could not be read for want of access.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async IAsyncEnumerable<RepoFileEntry> EnumerateFilesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        RepoFileFlags? flags = null;

        try
        {
            flags = await ReadFileFlagsAsync(cancellationToken).ConfigureAwait(false);

            // A missing files directory throws rather than yielding nothing: a recovery tool would otherwise conclude that every file is gone. Each
            // listing is materialized before anything is yielded, so that no directory handle stays open while the caller processes entries.
            var firstLevelShards = _layout.FilesDirectory.GetChildDirectories().Where(d => IsShardName(d.Name)).ToList();
            var groups = new List<(FileId FileId, DateTime CreationTimeUtc, IAbsoluteDirectoryPath Path)>();

            foreach (var shard1 in firstLevelShards)
            {
                cancellationToken.ThrowIfCancellationRequested();

                foreach (var shard2 in GetChildShardDirectories(shard1))
                {
                    ThrowIfDisposed();
                    cancellationToken.ThrowIfCancellationRequested();

                    // The walk is synchronous I/O over up to 65,536 shard directories, so it yields once per shard so as not to hold a thread for long.
                    // ForceYielding without ContinueOnCapturedContext is Task.Yield without capturing the caller's synchronization context.
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

                    ListGroups(shard1.Name, shard2, groups);

                    foreach (var (fileId, creationTimeUtc, path) in groups)
                    {
                        // The flags hold only while the session under which they were read goes on: once it has ended, another instance may own
                        // the repository, and a file that it is adding would be given with no flag. Looked at after the listing, so a group that
                        // is given was listed while the session went on.
                        flags.ThrowIfSessionEnded();

                        var fileFlags = flags.Get(fileId.Guid);

                        // A group whose removal is stuck has the whole-file delete marker: the journal may say nothing of it any more.
                        if ((fileFlags & JournalFileFlags.PendingDeletion) is 0 && RepoLayout.GetDeletedMarker(path).Exists)
                            fileFlags |= JournalFileFlags.PendingDeletion;

                        yield return new RepoFileEntry(
                            fileId,
                            creationTimeUtc,
                            isPendingDeletion: (fileFlags & JournalFileFlags.PendingDeletion) is not 0,
                            isIndeterminate: (fileFlags & JournalFileFlags.Indeterminate) is not 0);

                        // A dispose or a cancellation made while the caller held the entry is reported at the next move.
                        ThrowIfDisposed();
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            }

            // The files directory is looked for wherever the walk finds a directory missing (see IsRemoved). This look is for a repository that has gone since the
            // last of those, and for a chain that is being deleted.
            flags.ThrowIfSessionEnded();
            await ThrowIfGoneAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            flags?.Dispose();
            EndOperation();
        }
    }

    private async ValueTask ThrowIfGoneAsync(CancellationToken cancellationToken)
    {
        if (_readOnly is not null)
            await _readOnly.ThrowIfGoneAsync(cancellationToken).ConfigureAwait(false);
        else
            ThrowIfFilesDirectoryGone();
    }

    private void ThrowIfFilesDirectoryGone()
    {
        if (_readOnly is not null)
        {
            _readOnly.ThrowIfGone(null);
        }
        else if (!_layout.FilesDirectory.Exists)
        {
            throw new DirectoryNotFoundException(
                $"The files directory of the FulcrumFS repository at '{BaseDirectory.PathDisplay}' went away while its files were being enumerated, so " +
                "some of them may not have been given. Enumerate again once it is back.");
        }
    }

    private static bool IsShardName(string name) => name.Length is 2 && char.IsAsciiHexDigitLower(name[0]) && char.IsAsciiHexDigitLower(name[1]);

    private List<IAbsoluteDirectoryPath> GetChildShardDirectories(IAbsoluteDirectoryPath shard1)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return shard1.GetChildDirectories().Where(d => IsShardName(d.Name)).ToList();
            }
            catch (DirectoryNotFoundException)
            {
                if (IsRemoved(attempt))
                    return [];
            }
        }
    }

    // Whether a directory that was found missing was removed while the walk was in progress, so that nothing in it can be reported. The files directory can have
    // been gone as well and be back by the time it is looked for here, so the directory is listed once more, now that the files directory is there.
    private bool IsRemoved(int attempt)
    {
        MissingDirectoryHook?.Invoke();
        ThrowIfFilesDirectoryGone();
        return attempt is 2;
    }

    // Lists the group directories of a second-level shard that are exactly where the repository looks for their file IDs: a lowercase file ID in the
    // shards its ID maps to. A group directory anywhere else is unreachable by every other operation, so reporting it would hand the caller a file ID
    // that the repository then reports as not found.
    private void ListGroups(
        string shard1Name, IAbsoluteDirectoryPath shard2, List<(FileId FileId, DateTime CreationTimeUtc, IAbsoluteDirectoryPath Path)> groups)
    {
        string shard2Name = shard2.Name;

        for (int attempt = 1; ; attempt++)
        {
            groups.Clear();

            try
            {
                foreach (var info in shard2.GetChildDirectoriesInfo())
                {
                    string name = info.Path.Name;

                    if (FileId.TryParseUnsafe(name, out var fileId) && name.AsSpan(9, 2).SequenceEqual(shard1Name.AsSpan()) &&
                        name.AsSpan(11, 2).SequenceEqual(shard2Name.AsSpan()))
                    {
                        groups.Add((fileId, info.CreationTimeUtc, info.Path));
                    }
                }

                return;
            }
            catch (DirectoryNotFoundException)
            {
                groups.Clear();

                if (IsRemoved(attempt))
                    return;
            }
        }
    }

    // The start of an enumeration: the implicit open, made before runs are held off and never inside, and the reading of the flags. A session start or a
    // failed ownership check that stops the reading sends it back to the open, which takes the lock again, once: a session that ends in the second
    // reading too is a fault that the caller hears of, as the caller of any other operation whose session ends does. A read-only instance opens and
    // reads the flags as well as it can without the lock (decision 132; see RepoReadOnlyAccess), and refuses a repository of format version 2 and
    // one whose upgrade is under way (decision 139).
    private async ValueTask<RepoFileFlags> ReadFileFlagsAsync(CancellationToken cancellationToken)
    {
        if (_readOnly is not null)
        {
            await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            return await _readOnly.ReadFileFlagsAsync(cancellationToken).ConfigureAwait(false);
        }

        var owner = Owner;

        // Looked at before the open: from inside a callback of a run, a take that starts a session would wait for the run, which waits for the callback.
        if (owner.IsInsideRunCallback)
        {
            throw new InvalidOperationException(
                "The repository cannot be enumerated from inside a callback of a housekeeping run, such as the callback of the removal rule or the " +
                "resolver: the run waits for the callback, and the enumeration would wait for the run.");
        }

        for (int reading = 1; ; reading++)
        {
            await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);

            if (await owner.TryReadFileFlagsAsync(cancellationToken).ConfigureAwait(false) is { } flags)
                return flags;

            if (reading is 2)
            {
                throw new IOException(
                    "The repository's session ended twice while the enumeration read the repository's records. Nothing was enumerated.");
            }
        }
    }
}
