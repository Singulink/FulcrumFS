namespace FulcrumFS;

/// <summary>
/// The settings of the transactions of a format version 3 repository, which the repository takes from its public options (see
/// <see cref="FileRepoOptions.ToRepoTransactionOptions"/>).
/// </summary>
internal sealed class RepoTransactionOptions
{
    /// <summary>
    /// Gets the classifier: a delegate that answers whether an exception thrown by a database commit proves that the database did not commit, or
    /// <see langword="null"/>, the default, in which case nothing is definite.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A constraint violation or a concurrency conflict proves it. A timeout, a dropped connection or a cancellation does not: the commit can have
    /// landed on the server. A staged transaction is rolled back at a rollback or a dispose only if every attempt since its staging ended in an
    /// exception that this delegate called definite; otherwise its files are kept as indeterminate until they are resolved.</para>
    /// <para>
    /// A delegate that answers <see langword="true"/> for an exception that is not definite loses the file, with no copy anywhere. When in doubt it
    /// must answer <see langword="false"/>. It is sound only for a database commit that makes one attempt per call: with a retrying execution
    /// strategy inside the database commit, leave it unset.</para>
    /// <para>
    /// It is not asked about an <see cref="OperationCanceledException"/>, which is never definite. If it throws, the attempt counts as unknown and
    /// the failure is noted (see <see cref="RepoTransactionFactory.LastClassifierFailure"/>).</para>
    /// </remarks>
    public Func<Exception, bool>? IsDefiniteDatabaseCommitFailure { get; init; }

    /// <summary>
    /// Gets how the IDs of new files are made. The repository passes <see cref="FileRepoOptions.FileIdMode"/>, whose default is
    /// <see cref="FileIdMode.Secure"/>; the default here is <see cref="FileIdMode.Sequential"/>, which the tests that build transactions directly rely on.
    /// </summary>
    public FileIdMode FileIdMode { get; init; } = FileIdMode.Sequential;
}
