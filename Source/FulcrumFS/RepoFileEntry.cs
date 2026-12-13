namespace FulcrumFS;

/// <summary>
/// Describes a file group found by <see cref="IReadOnlyFileRepo.EnumerateFilesAsync(CancellationToken)"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>What an application does with an entry</b> when it reconciles the repository with its database depends on the flags:</para>
/// <list type="bullet">
/// <item><b>Neither flag:</b> the file is stored, and nothing is pending for it. Look the file up in the database <i>after</i> the entry was given. A
/// file that the database does not reference then is an orphan, which the application can delete. What was read from the database before the
/// entry was given, such as a list of the referenced files made before the enumeration started, must not be used for this: a file whose add
/// committed in between has no flag and is not in that list.</item>
/// <item><b><see cref="IsIndeterminate"/>:</b> it is not settled whether the database references the file. Leave the file alone, and report it
/// neither as an orphan nor as missing from the database: the repository settles it.</item>
/// <item><b><see cref="IsPendingDeletion"/>:</b> the file is deleted and only its removal is pending. There is nothing to do, and its content
/// must not be counted on.</item>
/// </list>
/// <para>
/// An entry with both flags is treated as indeterminate.</para>
/// <para>
/// <b>An entry of a read-only instance</b> of the local <c>FileRepo</c> carries flags that are only its best reading of the records of the instance
/// that owns the repository, which it reads without the repository's lock while the owner may be changing them. What is said above of a file that is
/// added does not hold there: a file that the owner is adding can have neither flag. So an entry of a read-only instance is never grounds for
/// deleting a file, and never makes a file an orphan. Reconciling the repository with the database is the work of the instance that owns the
/// repository, through its own enumeration.</para>
/// </remarks>
public sealed class RepoFileEntry
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RepoFileEntry"/> class.
    /// </summary>
    /// <param name="fileId">The file ID of the file group.</param>
    /// <param name="creationTimeUtc">The creation time of the file group, with <see cref="DateTimeKind.Utc"/> as its <see cref="DateTime.Kind"/>.</param>
    /// <param name="isPendingDeletion">The value of <see cref="IsPendingDeletion"/>.</param>
    /// <param name="isIndeterminate">The value of <see cref="IsIndeterminate"/>.</param>
    /// <remarks>
    /// This constructor exists for <see cref="IReadOnlyFileRepo"/> implementations and is not meant for application code.
    /// </remarks>
    /// <exception cref="ArgumentException">The <see cref="DateTime.Kind"/> of <paramref name="creationTimeUtc"/> is not <see cref="DateTimeKind.Utc"/>.
    /// </exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public RepoFileEntry(FileId fileId, DateTime creationTimeUtc, bool isPendingDeletion, bool isIndeterminate)
    {
        if (creationTimeUtc.Kind is not DateTimeKind.Utc)
            throw new ArgumentException("Creation time must be in UTC.", nameof(creationTimeUtc));

        FileId = fileId;
        CreationTimeUtc = creationTimeUtc;
        IsPendingDeletion = isPendingDeletion;
        IsIndeterminate = isIndeterminate;
    }

    /// <summary>
    /// Gets the file ID of the file group.
    /// </summary>
    public FileId FileId { get; }

    /// <summary>
    /// Gets the creation time of the file group's directory in Coordinated Universal Time (UTC).
    /// </summary>
    public DateTime CreationTimeUtc { get; }

    /// <summary>
    /// Gets a value indicating whether the file was deleted, or its add was rolled back, and only the removal of its group was pending.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A committed deletion leaves the group on disk until housekeeping removes it, as the repository's rule for the removal of deleted files allows,
    /// and a group whose removal could not be finished stays marked for it until a later run finishes it.</para>
    /// <para>
    /// A deletion that has not committed does not make a file pending deletion: a deletion that a transaction has staged makes it indeterminate
    /// until the transaction commits (see <see cref="IsIndeterminate"/>), and one that has not been staged shows nothing. A file can be both pending
    /// deletion and indeterminate.</para>
    /// <para>
    /// The flags describe the file as the enumeration found it: each was true at some moment between the start of the enumeration and the moment
    /// the entry was given.</para>
    /// </remarks>
    public bool IsPendingDeletion { get; }

    /// <summary>
    /// Gets a value indicating whether it was not known whether the application's database references the file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A file is indeterminate while a transaction that adds it has not finished: from the add until the transaction has committed, or until its
    /// rollback has removed the file. It is indeterminate while a transaction that deletes it is staged and has not committed, since the database
    /// commit may have happened (see <see cref="IFileRepoTransaction.StageAsync(CancellationToken)"/>). A deletion that has not been staged does not
    /// make a file indeterminate.</para>
    /// <para>
    /// A transaction whose outcome cannot be learned ends as lost, and the files that it added or deleted stay indeterminate until a housekeeping run
    /// resolves them by asking the application's database (see <see cref="IIndeterminateFileResolver"/>), or until its commit arrives late. A file
    /// that is added while the enumeration is under way, and that the enumeration reports, is indeterminate.</para>
    /// </remarks>
    public bool IsIndeterminate { get; }
}
