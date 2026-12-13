namespace FulcrumFS;

/// <summary>
/// Specifies a version of the on-disk format of a FulcrumFS repository.
/// </summary>
/// <remarks>
/// The format version is recorded in the repository's info file. This library creates repositories of format version 3, and opens a repository of format
/// version 1 or 2 with full access only by upgrading it to format version 3 in place. See <see cref="FileRepoOptions.MinimumFormatVersion"/> for when a
/// repository is upgraded.
/// </remarks>
public enum RepoFormatVersion
{
    /// <summary>
    /// Not a format version: the value of <see cref="FileRepoOptions.MinimumFormatVersion"/> while it is not set. Passing it to a constructor, or setting it
    /// once a version is set, throws; setting it while no version is set leaves the version not set.
    /// </summary>
    Unspecified = 0,

    /// <summary>
    /// The newest format this library supports, whichever version that is: format version 3 for this version of the library. New repositories are created
    /// at it and older repositories are upgraded to it when they are opened, including after the library is updated to a version with a newer format.
    /// </summary>
    /// <remarks>
    /// Updating the library to a version with a newer format upgrades the repositories when they are next opened, without asking, which locks out any
    /// process that runs an older version of FulcrumFS and uses them, such as a job deployed separately from the application.
    /// </remarks>
    Latest = int.MaxValue,

    /// <summary>
    /// The original format, which FulcrumFS 1.0.x reads and writes. This library does not create a repository of this version, and upgrades one to format
    /// version 3 when it opens it with full access.
    /// </summary>
    Version1 = 1,

    /// <summary>
    /// The format of FulcrumFS 2.x, which adds delete journals to version 1. This library does not create a repository of this version, and upgrades one to
    /// format version 3 when it opens it with full access.
    /// </summary>
    Version2 = 2,

    /// <summary>
    /// The format of FulcrumFS 3.0 and later, which records the transactions of the repository in a journal that housekeeping runs consume. Reading files
    /// and full access both need FulcrumFS 3.0 or later: FulcrumFS 2.x cannot open a repository of this version, not even read-only.
    /// </summary>
    Version3 = 3,
}
