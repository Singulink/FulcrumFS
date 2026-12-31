namespace FulcrumFS;

/// <summary>
/// Provides resolvers of indeterminate files that are made from a delegate.
/// </summary>
public static class IndeterminateFileResolver
{
    /// <summary>
    /// Gets the number of files that a resolver accepts in one call unless it says otherwise (see <see cref="IIndeterminateFileResolver.MaxBlockSize"/>).
    /// </summary>
    /// <remarks>
    /// No constant: whoever uses one of those has its value in its own code and no reference to it, so the test that keeps the other packages from using the
    /// internals of this one could not see it (see <c>ImplementationSpiTests</c>).
    /// </remarks>
    internal static int DefaultMaxBlockSize => 1000;

    /// <summary>
    /// Creates a resolver that asks the specified delegate about one file at a time.
    /// </summary>
    /// <param name="resolve">The delegate, which answers <see cref="IndeterminateResolution.Keep"/> or <see cref="IndeterminateResolution.Delete"/>
    /// for the file it is given and observes the cancellation token. It is called for each file of a block in turn, never for two files at once. An
    /// answer of <see cref="IndeterminateResolution.Unspecified"/>, or one that is not a member of the enumeration, is a failure of the resolver, as
    /// an exception is, and the delegate is not asked about the rest of the block.</param>
    /// <returns>A resolver that accepts the default number of files in one call (see <see cref="IIndeterminateFileResolver.MaxBlockSize"/>).</returns>
    /// <remarks>
    /// A resolver that can answer a whole block with one database query should implement <see cref="IIndeterminateFileResolver"/> itself instead.
    /// </remarks>
    public static IIndeterminateFileResolver Create(Func<FileId, CancellationToken, ValueTask<IndeterminateResolution>> resolve)
    {
        ArgumentNullException.ThrowIfNull(resolve);
        return new PerFileResolver(resolve);
    }

    private sealed class PerFileResolver(Func<FileId, CancellationToken, ValueTask<IndeterminateResolution>> resolve) : IIndeterminateFileResolver
    {
        public async ValueTask ResolveAsync(ReadOnlyMemory<FileId> fileIds, Memory<IndeterminateResolution> resolutions, CancellationToken cancellationToken)
        {
            for (int i = 0; i < fileIds.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var resolution = await resolve(fileIds.Span[i], cancellationToken).ConfigureAwait(false);
                resolutions.Span[i] = resolution;

                // Not an answer: the block has failed whatever the other files get, so the delegate is asked about no more of them.
                if (resolution is not (IndeterminateResolution.Keep or IndeterminateResolution.Delete))
                    return;
            }
        }
    }
}
