namespace FulcrumFS;

/// <summary>
/// The format version of a repository and the versions a library must support to read and to clean it.
/// </summary>
/// <param name="Format">The format version: the version a library must support for full access.</param>
/// <param name="ReadCompat">The version a library must support to read files from the repository. It is never greater than <paramref name="Format"/>.
/// </param>
/// <param name="CleanCompat">The version a library must support to clean the repository. It is never greater than <paramref name="Format"/>.</param>
internal readonly record struct InfoFileVersions(int Format, int ReadCompat, int CleanCompat);
