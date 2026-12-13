#pragma warning disable SA1649 // File name should match first type name

namespace FulcrumFS;

/// <summary>
/// What a resolver answers for an indeterminate file (the plan's 5.6, decision 73): whether the database references the file now. The public
/// <c>IndeterminateResolution</c> of format version 3 takes these names and values at the change-over of the public types. Version 2's enum has
/// <see cref="Keep"/> as its zero value, and is left as it is until then.
/// </summary>
internal enum RepoIndeterminateResolution
{
    /// <summary>
    /// No answer. A run sets every answer of a block to it before it calls the resolver, and an answer that is still at it afterwards is a failure
    /// of the resolver, handled as a resolver that threw: nothing of the lost file is resolved. So a resolver that returns early, or fills fewer
    /// answers than it was given, does not record "kept" for files that nobody asked about.
    /// </summary>
    Unspecified = 0,

    /// <summary>
    /// The database references the file, which is kept. Without a backup policy nothing is written for it.
    /// </summary>
    Keep = 1,

    /// <summary>
    /// The database does not reference the file, which is deleted as of the resolution: the removal rule counts its deletion from then, so it is
    /// never removed sooner than the rule allows.
    /// </summary>
    Delete = 2,
}

/// <summary>
/// The resolver of indeterminate files, which is set on the instance (the plan's 5.6, decisions 28, 41 and 73): what a housekeeping run asks
/// whether the database references each file that a lost transaction lists. The public <c>IIndeterminateFileResolver</c> takes this shape at the
/// change-over of the public types.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is optional, and the documentation requires one</b> (decision 125). Without it a lost file stays, its files stay indeterminate, and the
/// warning about indeterminate files says that no resolver is set.</para>
/// <para>
/// <b>How a run calls it.</b> A run puts the files of a lost file to it in blocks of at most <see cref="MaxBlockSize"/> files, one call at a time,
/// with a block of answers to fill in the same order, every answer set to <see cref="RepoIndeterminateResolution.Unspecified"/> first. A lost file
/// is resolved as a whole or not at all: if the resolver throws, or leaves an answer unspecified, nothing of that lost file is resolved, and the
/// run asks nothing more until its next run. The call is made through the run's own callout, so a housekeeping call made from inside it throws and
/// a dispose made from inside it returns at once.</para>
/// <para>
/// <b>It is given a cancellation token and must observe it.</b> A session start and a dispose wait for the run, which waits for the resolver.</para>
/// </remarks>
internal interface IRepoIndeterminateFileResolver
{
    /// <summary>
    /// Gets the most files that the resolver accepts in one call, as a resolver that answers a block with one database query has a limit on its
    /// parameters to respect. The default is <see cref="RepoIndeterminateFileResolver.DefaultMaxBlockSize"/>. A size below one is a failure of the
    /// resolver. A run reads it once, and puts no more than <see cref="RepoIndeterminateFileResolver.MaxBlockSizeInMemory"/> files to it in one call
    /// whatever it says, so that no run holds more than that many in memory.
    /// </summary>
    int MaxBlockSize => RepoIndeterminateFileResolver.DefaultMaxBlockSize;

    /// <summary>
    /// Answers for each file of a block whether the database references it now.
    /// </summary>
    /// <param name="fileIds">The files of the block.</param>
    /// <param name="resolutions">The answers, one for each file in the same order, each set to
    /// <see cref="RepoIndeterminateResolution.Unspecified"/>. The resolver writes one answer for each file.</param>
    /// <param name="cancellationToken">The run's token, which the resolver has to observe.</param>
    ValueTask ResolveAsync(ReadOnlyMemory<FileId> fileIds, Memory<RepoIndeterminateResolution> resolutions, CancellationToken cancellationToken);
}

/// <summary>
/// What goes with the resolver of indeterminate files: the size of a block, and the adapter for a delegate that answers for one file at a time.
/// </summary>
internal static class RepoIndeterminateFileResolver
{
    /// <summary>
    /// The number of files that a resolver accepts in one call unless it says otherwise (see <see cref="IRepoIndeterminateFileResolver.MaxBlockSize"/>).
    /// </summary>
    public const int DefaultMaxBlockSize = 1000;

    /// <summary>
    /// The most files that a run puts to a resolver in one call, whatever the resolver says it accepts: a block is held in memory, with its answers.
    /// </summary>
    public const int MaxBlockSizeInMemory = 10_000;

    /// <summary>
    /// Makes a resolver of a delegate that answers for one file at a time, which is called for each file of a block in turn.
    /// </summary>
    /// <param name="resolve">The delegate. An answer of <see cref="RepoIndeterminateResolution.Unspecified"/> is a failure of the resolver.</param>
    public static IRepoIndeterminateFileResolver Create(Func<FileId, CancellationToken, ValueTask<RepoIndeterminateResolution>> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        return new PerFileResolver(resolve);
    }

    private sealed class PerFileResolver(Func<FileId, CancellationToken, ValueTask<RepoIndeterminateResolution>> resolve) : IRepoIndeterminateFileResolver
    {
        public async ValueTask ResolveAsync(ReadOnlyMemory<FileId> fileIds, Memory<RepoIndeterminateResolution> resolutions, CancellationToken cancellationToken)
        {
            for (int i = 0; i < fileIds.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var resolution = await resolve(fileIds.Span[i], cancellationToken).ConfigureAwait(false);
                resolutions.Span[i] = resolution;
            }
        }
    }
}
