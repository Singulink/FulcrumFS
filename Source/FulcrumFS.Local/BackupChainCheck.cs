namespace FulcrumFS;

/// <inheritdoc cref="IBackupChainCheck"/>
/// <remarks>
/// It goes through the writer of the chain, so nobody else changes the chain meanwhile, and gives that writer up at once.
/// </remarks>
internal sealed class BackupChainCheck : IBackupChainCheck
{
    /// <inheritdoc/>
    public async Task CheckAsync(BackupTarget target, BackupTargetRequest request, BackupChainPosition expected, CancellationToken cancellationToken)
    {
        var address = new BackupChainAddress(request.RepositoryId, expected.ChainId);
        BackupChainWriter writer;

        try
        {
            writer = await target.OpenWriterAsync(address, BackupChainOpenMode.Existing, cancellationToken).ConfigureAwait(false);
        }
        catch (BackupTargetException ex) when (ex.Kind is BackupTargetErrorKind.NotFound)
        {
            throw new BackupTargetStoppedException($"The chain '{expected.ChainId}' is not on the target.", ex);
        }

        await using (writer.ConfigureAwait(false))
        {
            if (await BackupChainInfoObject.TryOpenAsync(writer, address, cancellationToken).ConfigureAwait(false) is not { File: var file })
                throw new BackupTargetStoppedException($"The chain '{expected.ChainId}' has no '{BackupChainLayout.ChainInfoFileKey}'.");

            if (GetProblem(file, expected) is { } problem)
                throw new BackupTargetStoppedException($"The chain '{expected.ChainId}' {problem}");
        }
    }

    private static string? GetProblem(BackupChainInfoFile file, BackupChainPosition expected)
    {
        if (file.IsBeingDeleted)
            return "is being deleted.";

        if (file.Closing is not null)
            return "is closed.";

        if (file.Content != expected.Content)
            return $"holds the content '{file.Content}', and the policy gives the target '{expected.Content}'.";

        if (file.AsOf is not { } asOf)
            return "has no complete base, although the repository has a cursor for it.";

        if (asOf == expected.AsOf || asOf == expected.Next)
            return null;

        return $"is as of the change set '{asOf}', and the repository expects '{expected.AsOf}'" + (expected.Next is { } next ? $" or '{next}'." : ".");
    }
}
