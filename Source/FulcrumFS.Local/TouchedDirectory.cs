using System.IO.Enumeration;

namespace FulcrumFS;

/// <summary>
/// The touched directory of a repository, <c>touched/</c>, which holds the touches: empty markers that say a variant of a file changed, or that a run has to
/// tidy a file's group again (see <see cref="TouchMarker"/>). Only a marker's existence means anything.
/// </summary>
/// <remarks>
/// <para>
/// Nothing here is flushed. A touch is created before the change it covers is made in the group, and the file system keeps metadata operations in order
/// across a power loss, so the touch is on disk whenever the change is. A touch whose change never landed costs a run one look at an unchanged group.</para>
/// <para>
/// This class does the file system work only and takes no lock. Each member says which lock its caller holds. A marker is created and removed under the
/// in-process lock of its file, which is what keeps a run from removing a touch that a variant operation has just written for a change the run has not
/// seen.</para>
/// <para>
/// A marker's path is built once per call, from its name formatted in a stack buffer. Nothing is cached: a run touches each file once.</para>
/// </remarks>
internal sealed class TouchedDirectory
{
    /// <summary>
    /// The name of the touched directory in the base directory of a repository.
    /// </summary>
    public const string DirectoryName = "touched";

    private static readonly EnumerationOptions _listOptions = new()
    {
        AttributesToSkip = FileAttributes.None,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="TouchedDirectory"/> class for the repository with the specified base directory.
    /// </summary>
    public TouchedDirectory(IAbsoluteDirectoryPath baseDirectory)
    {
        Directory = baseDirectory.CombineDirectory(DirectoryName, PathOptions.None);
    }

    /// <summary>
    /// Gets the touched directory.
    /// </summary>
    public IAbsoluteDirectoryPath Directory { get; }

    /// <summary>
    /// Creates the touched directory if it does not exist, and flushes its creation to disk. Called when a repository is created or upgraded, under the
    /// repository lock.
    /// </summary>
    public void Create()
    {
        Directory.Create();

        DurableIO.FlushDirectory(Directory);
        DurableIO.FlushDirectory(Directory.ParentDirectory!);
    }

    /// <summary>
    /// Gets the path of a marker.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="marker"/> is the default value.</exception>
    public IAbsoluteFilePath GetMarkerFile(TouchMarker marker)
    {
        Span<char> name = stackalloc char[TouchMarker.MaxLength];

        if (!marker.TryFormat(name, out int length))
            throw new ArgumentException("The marker is not set.", nameof(marker));

        return Directory.CombineFile(name[..length], PathOptions.None);
    }

    /// <summary>
    /// Creates a marker if it is not there, and returns <see langword="true"/> if this call created it. Nothing is flushed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Lock.</b> A variant operation creates the marker of each variant it changes while it holds its variant locks and the file's lock, from before the
    /// touch until its change is in place. A run creates the marker of a group with no variant while it holds the file's lock. An upgrade creates markers
    /// under the repository lock before any operation runs.</para>
    /// <para>
    /// The marker is created by one operation that fails if something has its name, with no look at the path before it, so a marker that is not
    /// there costs that one operation. A marker that is there costs it and one look-up of the name, and nothing is created or thrown. Two calls that
    /// race to create the same marker both succeed, and one of them returns <see langword="true"/>.</para>
    /// <para>
    /// The touched directory is not created here. If it is missing, the volume is away or the repository is damaged, and creating it would hide that.</para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="marker"/> is the default value.</exception>
    /// <exception cref="DirectoryNotFoundException">The touched directory does not exist.</exception>
    /// <exception cref="IOException">The marker could not be created, which includes a directory that has its name, and on Windows a marker that
    /// was removed and still has its name because something has it open.</exception>
    public bool TryCreate(TouchMarker marker)
    {
        var file = GetMarkerFile(marker);
        var result = file.TryCreateNew();

        switch (result)
        {
            case FileCreateResult.Created:
                return true;

            // Something has the name, and the result does not say what. Only a file is a marker to whatever lists the directory (see List and
            // HasAny), so anything else in its place is a marker that could not be created.
            case FileCreateResult.AlreadyExists when file.Exists:
                return false;

            default:
                throw result.GetException(file)!;
        }
    }

    /// <summary>
    /// Removes a marker, and returns <see langword="false"/> if it was not there. Nothing is flushed.
    /// </summary>
    /// <remarks>
    /// <b>Lock.</b> A run removes the markers of a file while it holds the file's lock, and only those it listed before it took the lock, so that a marker
    /// written since then is left for the next run.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="marker"/> is the default value.</exception>
    /// <exception cref="IOException">The marker could not be removed, for example because something has it open without sharing deletion on Windows.
    /// </exception>
    public bool TryRemove(TouchMarker marker)
    {
        var file = GetMarkerFile(marker);

        try
        {
            file.Delete(ignoreNotFound: false);
            return true;
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Adds the markers in the touched directory to a list, and returns the number of entries that were left out because they are not markers.
    /// </summary>
    /// <returns>The number of entries whose name is not exactly one the repository writes, and of directories. They are never removed here; the caller
    /// can report them.</returns>
    /// <remarks>
    /// <para>
    /// <b>Lock.</b> None: a run lists the markers once, as its step 3, while it owns the repository. A marker written after the listing is for the next
    /// run.</para>
    /// <para>
    /// Names are parsed as they are enumerated. The variant ID of each variant marker is allocated as a string; nothing else is allocated for an entry.
    /// </para>
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException">The touched directory does not exist.</exception>
    public int List(List<TouchMarker> destination)
    {
        var markers = new FileSystemEnumerable<TouchMarker>(Directory.PathExport, static (ref entry) => Parse(ref entry), _listOptions);
        int skipped = 0;

        foreach (var marker in markers)
        {
            if (marker.IsDefault)
                skipped++;
            else
                destination.Add(marker);
        }

        return skipped;
    }

    /// <summary>
    /// Returns <see langword="true"/> if any marker exists for the specified file: the marker of a variant or the marker of its group.
    /// </summary>
    /// <param name="fileGuid">The <see cref="FileId.Guid"/> of the file. A <see cref="FileId"/> converts to it implicitly.</param>
    /// <remarks>
    /// <para>
    /// <b>Lock.</b> The answer holds only while the caller holds the file's lock, under which markers of the file are created and removed.</para>
    /// <para>
    /// The touched directory is enumerated until a marker of the file is found, so the cost grows with the number of entries in it; a run that has a listing
    /// looks there instead. Nothing is allocated for each entry.</para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="fileGuid"/> is not the GUID of a file ID.</exception>
    /// <exception cref="DirectoryNotFoundException">The touched directory does not exist.</exception>
    public bool HasAny(Guid fileGuid)
    {
        if (!FileId.IsValidGuid(fileGuid))
            throw new ArgumentException("The value is not the GUID of a file ID.", nameof(fileGuid));

        using var finder = new MarkerFinder(Directory.PathExport, fileGuid);
        return finder.MoveNext();
    }

    private static TouchMarker Parse(ref FileSystemEntry entry)
    {
        return !entry.IsDirectory && TouchMarker.TryParse(entry.FileName, out var marker) ? marker : default;
    }

    // Finds the first marker of a file without allocating for each entry, which a predicate that captured the file's GUID would not avoid either.
    private sealed class MarkerFinder(string directory, Guid fileGuid) : FileSystemEnumerator<bool>(directory, _listOptions)
    {
        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            return !entry.IsDirectory && TouchMarker.TryParse(entry.FileName, out var guid, out _) && guid == fileGuid;
        }

        protected override bool TransformEntry(ref FileSystemEntry entry) => true;
    }
}
