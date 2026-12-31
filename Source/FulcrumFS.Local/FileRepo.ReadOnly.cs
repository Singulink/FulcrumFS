using System.Runtime.CompilerServices;

namespace FulcrumFS;

/// <content>
/// The read-only instance (see <see cref="FileRepoOptions.ReadOnly"/>; the plan's section 13 and decisions 79, 132 and 139): its entry point, the
/// refusal of what it does not do, and what it does in the place of an owner.
/// </content>
public sealed partial class FileRepo
{
    // The one rule of a refusal: a member that writes, or that is the owner's, refuses a read-only instance before it looks at anything else, its
    // arguments, its token and a dispose included, and an asynchronous one reports it through the task that it returns, as every asynchronous operation
    // reports its failures (see ThrowIfDisposed).

    /// <summary>
    /// Creates an instance that reads the repository in the specified directory read-only: without the repository's lock, without writing anything to it,
    /// and without upgrading it.
    /// </summary>
    /// <param name="baseDirectory">The base directory of the repository (see <see cref="FileRepoOptions.BaseDirectory"/>).</param>
    /// <returns>The read-only instance, whose <see cref="Options"/> have <see cref="FileRepoOptions.BaseDirectory"/> and
    /// <see cref="FileRepoOptions.ReadOnly"/> set and nothing else.</returns>
    /// <remarks>
    /// <para>
    /// A read-only instance reads a repository that another process may own at the same time, such as a service that serves the files of an
    /// application's repository. It takes no lock and cannot take it, so it never competes with the instance that owns the repository, and it runs no
    /// health checks and no housekeeping. It needs neither a minimum format version nor a removal of deleted files.</para>
    /// <para>
    /// Nothing is read here. The first operation, or <see cref="EnsureInitializedAsync(CancellationToken)"/>, reads the repository's info file, at once
    /// and without waiting for anything; an open that fails is made again by the next operation. The instance fetches and opens the files of a repository
    /// of format version 3, also while its upgrade is under way, and of format version 2, which it reads as it stands. Beside a FulcrumFS 2.x library
    /// that is deleting a file, a fetch or an open of that file can fail on Windows with an <see cref="IOException"/> at that instant instead of
    /// reporting it not found, and trying again reports it not found. It refuses a repository of format version 1, which has to be upgraded first (see
    /// <see cref="DryRunUpgrade"/>), and a directory that is a backup chain, which has the layout of a repository and holds files that the repository has
    /// deleted (see <see cref="FileRepoBackup.OpenChainReadOnly"/> for those). It enumerates only a repository of format version 3 whose upgrade is done, with flags that are its best reading of
    /// the owner's records (see <see cref="EnumerateFilesAsync"/>).</para>
    /// <para>
    /// Every member that writes, or that is the owner's, throws an <see cref="InvalidOperationException"/> on the instance, or returns a task that fails
    /// with one, before it looks at anything else, a dispose included: <see cref="EnsureCreatedAsync(CancellationToken)"/>,
    /// <see cref="BeginTransactionAsync"/>, the variant operations, <see cref="GetOrAddVariantAsync(FileId, string, IFileProcessingPipelineSelector,
    /// CancellationToken)"/> included even where every variant exists, <see cref="DeleteVariantsAsync"/>,
    /// <see cref="RunHousekeepingAsync(CancellationToken)"/>, <see cref="BackupPolicy"/> and <see cref="SetBackupPolicyAsync"/>.
    /// <see cref="CorruptionDetected"/> is the one event that the instance raises, for damage
    /// that a fetch or an open of a file found, at the end of that call; what a handler throws comes out of the call, unless the call fails, and is then
    /// dropped. Disposing the instance gives nothing up, since it holds nothing.</para>
    /// <para>
    /// The instance makes no health checks, so it does not notice by itself that the repository was moved or deleted, or that its volume is away.
    /// A fetch or an open of a file that finds no file therefore looks for the repository's files directory, and fails with a
    /// <see cref="DirectoryNotFoundException"/> where that is gone, rather than report every file as not found. Once the repository is back, the
    /// next operation opens it again.</para>
    /// <para>
    /// For a container of services, see <see cref="FileRepoServiceCollectionExtensions.AddReadOnlyFileRepo"/>.</para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="baseDirectory"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="baseDirectory"/> has a name that is not friendly (see <see cref="FileRepoOptions.BaseDirectory"/>).
    /// </exception>
    public static FileRepo OpenReadOnly(IAbsoluteDirectoryPath baseDirectory)
    {
        return new FileRepo(FileRepoOptions.CreateReadOnly(baseDirectory));
    }

    private static InvalidOperationException ReadOnlyHasNo(string what) => new($"A read-only {nameof(FileRepo)} has no {what}.");

    // A task with progress that fails with a refusal: with no token, since the refusal is reported before the token is looked at.
    private static TaskWithProgress<T> RefusedWithProgress<T>(InvalidOperationException refusal)
    {
        return new TaskWithProgress<T>(CancellationToken.None, (_, _) => ValueTask.FromException<T>(refusal));
    }

    private InvalidOperationException RepositoryNotOpenedYet()
    {
        string opens = _readOnly is null
            ? $"'{nameof(EnsureCreatedAsync)}' or '{nameof(EnsureInitializedAsync)}'"
            : $"'{nameof(EnsureInitializedAsync)}'";

        return new InvalidOperationException($"The ID of the repository is not known until the repository has been opened. Call {opens} first.");
    }

    // The refusal of a member on a read-only instance, named in the message, or null on an instance that is not read-only.
    private InvalidOperationException? RefuseIfReadOnly([CallerMemberName] string member = "")
    {
        if (_readOnly is null)
            return null;

        return new InvalidOperationException(
            $"'{member}' is not allowed because the FulcrumFS repository at '{BaseDirectory.PathDisplay}' was opened read-only: a read-only instance " +
            "fetches, opens and enumerates files, and does nothing else.");
    }

    private Guid GetReadOnlyRepositoryId(RepoReadOnlyAccess access)
    {
        if (!access.IsOpen)
            throw RepositoryNotOpenedYet();

        if (access.RepositoryId is { } id)
            return id;

        if (access.FormatVersion > InfoFile.SupportedVersion)
        {
            throw new InvalidOperationException(
                $"The FulcrumFS repository at '{BaseDirectory.PathDisplay}' had format version {access.FormatVersion} when this read-only instance " +
                $"opened it, which is newer than this version of FulcrumFS supports ({InfoFile.SupportedVersion}): it reads the repository's files, " +
                "and not its ID.");
        }

        throw new InvalidOperationException(
            $"The FulcrumFS repository at '{BaseDirectory.PathDisplay}' had format version {access.FormatVersion} when this read-only instance opened " +
            $"it, and a repository of that format version has no ID: it is given one when it is upgraded. Once it has been upgraded, call " +
            $"'{nameof(EnsureInitializedAsync)}', which reads the repository again.");
    }

    // A read-only instance makes no health checks, so nothing tells it that its repository has gone: moved, deleted, or on a volume that is away.
    // Every fetch would then say that its file was not found, which an application takes for an answer about the file, and a file service passes on
    // as one. So a fetch that finds no file looks for the files directory, on that path alone, and fails for the repository where it is gone.
    private void ThrowIfReadOnlyRepositoryGone(Exception failure)
    {
        if (failure is RepoFileNotFoundException)
            _readOnly?.ThrowIfGone(failure);
    }

    // The corruption that an operation of a read-only instance found itself, raised as its own event (the plan's 15.1 rule 4): every subscriber is
    // called for every damage, and what they threw comes out of a call that succeeded, and is dropped for one that fails (decision 146), since a
    // read-only instance has no run to list it in.
    private void RaiseOwnCorruptionReadOnly(IReadOnlyList<RepoGroupDamage> found, bool isFailing)
    {
        if (found.Count is 0 || CorruptionDetected is not { } handler)
            return;

        List<Exception>? thrown = null;

        for (int i = 0; i < found.Count; i++)
            RepoEventInvoker.InvokeEach(handler, this, found[i].ToCorruptionInfo(), ref thrown);

        if (!isFailing)
            RepoEventInvoker.ThrowIfAny(thrown);
    }
}
