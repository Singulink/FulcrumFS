namespace FulcrumFS;

/// <summary>
/// Where the group of a file is when a run merges its report, as far as the rules of the report ask (see <see cref="RepoReport"/>).
/// </summary>
internal enum RepoReportGroup
{
    /// <summary>
    /// The group is in neither the files directory nor the retained directory, and both could be read. Never the answer to a look that failed.
    /// </summary>
    NotFound,

    /// <summary>
    /// The group is in the files directory and has a main file. A whole-file delete marker in it makes no difference.
    /// </summary>
    InFiles,

    /// <summary>
    /// The group is in the files directory and has no main file.
    /// </summary>
    InFilesWithoutMainFile,

    /// <summary>
    /// The group is in the retained directory.
    /// </summary>
    Retained,
}
