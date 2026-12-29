using System.Security.Cryptography;

namespace FulcrumFS;

/// <summary>
/// The working directory of a format version 3 repository, <c>temp/</c>: the working directories of the operations in progress, and the groups that are on
/// their way out of the repository.
/// </summary>
/// <remarks>
/// <para>
/// An entry is named after what it is for, followed by sixteen random hex digits. A group on its way out and the working directory of a variant that is
/// added to a file are named after the file, <c>{file-id} {16 hex digits}</c>. A working directory of the add of a new file is named after an ID that the
/// add makes for them, <c>{add-id} {16 hex digits}</c>, since the ID of the file is generated only once its pipelines have run. The random part comes
/// from a cryptographic source and takes the place of the per-process number of format version 2, so that a name is never used twice, whichever process
/// or instance made it. That is what lets an operation that ran across a change of session go on using its working directory.</para>
/// <para>
/// The ID of a variant is not part of the name. A variant ID can be as long as the name of a touch allows (218 characters), which with the first ID and
/// the random digits is more than the 255 characters that a file name can have. Nothing reads a name back: an entry is only ever created, used through
/// the path that was handed out, and deleted. The names are not part of the format either, since the directory is cleared at every session start.
/// </para>
/// <para>
/// <b>Nothing in the directory is ever required.</b> Clearing it is best effort: what cannot be deleted because something in it is open is left and
/// tried again at the next session start or run. The instance knows the entries that its own operations are still using, because each is reserved here
/// from before it is created until its operation is done with it, and a clearing skips them.</para>
/// <para>
/// The type is thread-safe.</para>
/// </remarks>
internal sealed class RepoTempDirectory
{
    private const int RandomDigits = 16;

    private readonly Lock _sync = new();
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="RepoTempDirectory"/> class.
    /// </summary>
    public RepoTempDirectory(IAbsoluteDirectoryPath directory) => Directory = directory;

    /// <summary>
    /// Gets the working directory.
    /// </summary>
    public IAbsoluteDirectoryPath Directory { get; }

    /// <summary>
    /// Gets the number of entries that operations of this instance have reserved and not released yet.
    /// </summary>
    public int ReservedCount
    {
        get {
            lock (_sync)
                return _reserved.Count;
        }
    }

    /// <summary>
    /// Reserves a name that has never been used for an entry, and returns the entry. Nothing is created: the caller creates the directory, or moves
    /// something to the path.
    /// </summary>
    /// <param name="id">What the name begins with, which only helps a person to tell the entries apart: the <see cref="FileId.Guid"/> of the file whose
    /// group or variant the entry is for, or the ID that the add of a new file makes for its working directories.</param>
    /// <returns>The reserved entry, which the caller disposes once nothing of the operation uses the path any more. Until then no clearing touches it.
    /// Disposing it deletes nothing.</returns>
    public Entry Reserve(Guid id)
    {
        Span<byte> random = stackalloc byte[RandomDigits / 2];
        RandomNumberGenerator.Fill(random);

        string name = string.Create(null, stackalloc char[64], $"{id:D} {BitConverter.ToUInt64(random):x16}");

        lock (_sync)
            _reserved.Add(name);

        return new Entry(this, name, Directory.CombineDirectory(name, PathOptions.None));
    }

    /// <summary>
    /// Deletes what it can of the entries that no operation of this instance has reserved, and creates the directory if it is missing.
    /// </summary>
    /// <returns>The number of entries that could not be deleted, because something in them is open or the directory could not be listed to its end. They
    /// are tried again at the next clearing.</returns>
    /// <remarks>
    /// Each run calls this, and deletes what a session start left because its time for that was up (see
    /// <see cref="Clear(TimeProvider, long, out bool)"/>). It never throws for the file system: clearing is never required to succeed.
    /// </remarks>
    public int Clear() => Clear(null, long.MaxValue, out _);

    /// <summary>
    /// Deletes what it can of the entries that no operation of this instance has reserved until a point in time, and creates the directory if it is
    /// missing.
    /// </summary>
    /// <param name="time">The clock that the point in time is read on.</param>
    /// <param name="deadline">The reading of <see cref="TimeProvider.GetTimestamp"/> from which nothing more is deleted.</param>
    /// <param name="isCutShort">Whether entries were left because the time was up. They are counted in the result.</param>
    /// <returns>The number of entries that are left: those that could not be deleted, and those that were not tried because the time was up.</returns>
    /// <remarks>
    /// A session start calls this, so that a working directory that a crash left full does not keep the first operation after an open waiting.
    /// The time is looked at before each entry, and not inside one: an entry is a working directory or a group, with a handful of files. Nothing
    /// depends on the directory being empty afterwards: every new entry gets a name that has never been used.
    /// </remarks>
    public int Clear(TimeProvider? time, long deadline, out bool isCutShort)
    {
        int left = 0;
        isCutShort = false;

        lock (_sync)
            _reserved.TrimAfterPeak();

        try
        {
            Directory.Create();

            foreach (var entry in Directory.GetChildEntries())
            {
                lock (_sync)
                {
                    if (_reserved.Contains(entry.Name))
                        continue;
                }

                // Once the time is up, the rest is only counted.
                if (isCutShort || (time is not null && time.GetTimestamp() >= deadline))
                {
                    isCutShort = true;
                    left++;
                    continue;
                }

                try
                {
                    if (entry is IAbsoluteDirectoryPath directory)
                        directory.Delete(recursive: true);
                    else
                        ((IAbsoluteFilePath)entry).Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    left++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            left++;
        }

        return left;
    }

    private void Release(string name)
    {
        lock (_sync)
            _reserved.Remove(name);
    }

    /// <summary>
    /// An entry of the working directory that an operation has reserved.
    /// </summary>
    internal readonly struct Entry : IDisposable
    {
        private readonly RepoTempDirectory? _owner;
        private readonly string? _name;

        internal Entry(RepoTempDirectory owner, string name, IAbsoluteDirectoryPath path)
        {
            _owner = owner;
            _name = name;
            Path = path;
        }

        /// <summary>
        /// Gets the path of the entry.
        /// </summary>
        public IAbsoluteDirectoryPath Path { get; }

        /// <summary>
        /// Releases the reservation, so that a later clearing removes whatever is left at the path.
        /// </summary>
        public void Dispose()
        {
            if (_name is not null)
                _owner!.Release(_name);
        }
    }
}
