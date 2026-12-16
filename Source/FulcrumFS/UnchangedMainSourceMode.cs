namespace FulcrumFS;

/// <summary>
/// Specifies what the add of a new file does when the main pipeline makes no changes to the source, so that the main file would have the content it was given.
/// </summary>
/// <remarks>
/// <para>
/// This setting applies only to the main pipeline of a transactional add, because the main file cannot be left out of a file group. A variant pipeline that
/// makes no changes to its source never stores a copy of it and never throws: the variant is always stored as an alias of its source.</para>
/// <para>
/// A pipeline has made no changes when none of its processors reported a change, which includes a pipeline that has no processors. The content of the result
/// is not compared with the source.</para>
/// </remarks>
public enum UnchangedMainSourceMode
{
    /// <summary>
    /// The main file is stored with the content of the source, under the extension that the pipeline gave its result.
    /// </summary>
    Store,

    /// <summary>
    /// The add throws a <see cref="FileSourceUnchangedException"/> and nothing is stored. Use this to reject content that the pipeline is expected to change,
    /// for example an upload that must be converted to another format.
    /// </summary>
    Throw,
}
