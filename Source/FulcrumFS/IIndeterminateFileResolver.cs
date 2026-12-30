namespace FulcrumFS;

/// <summary>
/// Decides whether files whose transaction has an unknown outcome are kept or deleted, by whether the application's database references them.
/// </summary>
/// <remarks>
/// <para>
/// <b>When a file is indeterminate.</b> A transaction is staged before the application's database commit runs. If the repository cannot learn how
/// that commit ended, because the instance lost its session or the transaction stayed staged for longer than the longest database commit time, the
/// transaction ends as lost and its files are indeterminate: they stay in the repository and can be read, but whether they belong there is not
/// known. Only the application's database can tell, and the resolver asks it. The files that were indeterminate in a repository of an earlier format
/// version when it was upgraded are resolved in the same way, in groups of at most 1,000 files.</para>
/// <para>
/// <b>Without a resolver</b> indeterminate files are never resolved: they stay until a person settles them, and the repository warns when they
/// accumulate. Setting a resolver is part of a reasonable setup.</para>
/// <para>
/// <b>How it is called.</b> Once a lost transaction has been lost for the longest database commit time, so that its database commit can no longer
/// complete, a housekeeping run asks the resolver about its files, in blocks of at most <see cref="MaxBlockSize"/> files and one call at a time.
/// Every answer of a block is <see cref="IndeterminateResolution.Unspecified"/> when the call is made, and the resolver writes
/// <see cref="IndeterminateResolution.Keep"/> or <see cref="IndeterminateResolution.Delete"/> for each file. The files of one lost transaction, or
/// of one group from an upgrade, are resolved together or not at all: if the resolver throws, or leaves an answer unspecified, none of them is
/// resolved, the failure is reported in the result of the run, and a later run asks again.</para>
/// <para>
/// <b>The answer must come from the current committed state of the database.</b> The repository deletes a file on the answer
/// <see cref="IndeterminateResolution.Delete"/>, so the resolver reads what the database holds at the time of the call: from the primary and not from
/// a replica that can lag behind it, and not from a cache or a snapshot that was taken earlier. A resolver that asks a replica which has not received
/// a commit yet answers that nothing references a file that the database does reference, and the file is lost. If the database cannot be asked at
/// that moment, the resolver throws or leaves the answer unspecified, and a later run asks again.</para>
/// <para>
/// <b>It runs in the background.</b> Housekeeping runs on a background thread, at the same time as the application's requests, for as long as the
/// repository is open. A resolver that uses a database context opens its own for each call; one that is scoped to a request does not work. It must
/// observe the cancellation token it is given, since disposing the repository waits for the run, which waits for the resolver. Running the
/// repository's housekeeping from inside the resolver throws, and disposing the repository from inside it returns at once. That holds for the
/// resolver's own flow of execution only: a resolver that waits for other work, such as another thread or a queued job, which runs the housekeeping
/// or disposes the repository, waits forever.</para>
/// <para>
/// <see cref="IndeterminateFileResolver.Create(Func{FileId, CancellationToken, ValueTask{IndeterminateResolution}})"/> makes a resolver of a
/// delegate that answers for one file at a time.</para>
/// </remarks>
public interface IIndeterminateFileResolver
{
    /// <summary>
    /// Gets the largest number of files the resolver accepts in one call. The default is 1,000.
    /// </summary>
    /// <remarks>
    /// Implement it when the resolver answers a block with one database query whose number of parameters is limited. It is read once in a
    /// housekeeping run, and a call may be given fewer files. A value below 1, or a getter that throws, is a failure of the resolver, which is then
    /// asked about nothing in that run.
    /// </remarks>
    int MaxBlockSize => IndeterminateFileResolver.DefaultMaxBlockSize;

    /// <summary>
    /// Writes the resolution of each file of a block, in the order of the file IDs.
    /// </summary>
    /// <param name="fileIds">The files to resolve.</param>
    /// <param name="resolutions">The answers, as many as there are files and each set to <see cref="IndeterminateResolution.Unspecified"/>. The
    /// resolver writes <see cref="IndeterminateResolution.Keep"/> or <see cref="IndeterminateResolution.Delete"/> for every file, at the index of its
    /// ID.</param>
    /// <param name="cancellationToken">The token of the housekeeping run, which the resolver must observe.</param>
    ValueTask ResolveAsync(ReadOnlyMemory<FileId> fileIds, Memory<IndeterminateResolution> resolutions, CancellationToken cancellationToken);
}
