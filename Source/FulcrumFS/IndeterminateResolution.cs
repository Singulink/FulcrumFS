namespace FulcrumFS;

/// <summary>
/// Specifies whether a file whose transaction has an unknown outcome is kept or deleted: the answer that an <see cref="IIndeterminateFileResolver"/>
/// gives for each file it is asked about.
/// </summary>
/// <remarks>
/// <para>
/// The zero value is <see cref="Unspecified"/>, which is not an answer. A resolver that leaves an answer at it, or at a value that is not a member of
/// this enumeration, has failed: none of the files of that transaction is resolved, and the failure is reported. So an answer that a resolver
/// forgot to write is never taken for <see cref="Keep"/> or <see cref="Delete"/>.</para>
/// <para>
/// <see cref="Keep"/> is 1 and <see cref="Delete"/> is 2. In FulcrumFS 2.x <see cref="Keep"/> was 0 and <see cref="Delete"/> was 1. Code that returns
/// <see langword="default"/> now answers <see cref="Unspecified"/>. An assembly that was compiled against 2.x and is not compiled again, and a value
/// that was stored as a number, answer <see cref="Unspecified"/> where they meant <see cref="Keep"/> and <see cref="Keep"/> where they meant
/// <see cref="Delete"/>: compile such code again, and do not store the values as numbers.</para>
/// </remarks>
public enum IndeterminateResolution
{
    /// <summary>
    /// No answer. A resolver that leaves an answer at this value has failed, and nothing of the transaction that lists the file is resolved.
    /// </summary>
    Unspecified = 0,

    /// <summary>
    /// The application's database references the file, which is kept and is no longer indeterminate.
    /// </summary>
    Keep = 1,

    /// <summary>
    /// The application's database does not reference the file, which is deleted. Its deletion counts as recorded at the time of the answer, so it is
    /// removed from the repository as a file that was deleted at that time.
    /// </summary>
    Delete = 2,
}
