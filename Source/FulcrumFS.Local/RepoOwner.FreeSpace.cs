namespace FulcrumFS;

/// <content>
/// The floor of free space: an add is refused while the volume of the repository is short of space.
/// </content>
internal sealed partial class RepoOwner
{
    /// <summary>
    /// The longest time a reading of the free space is used for: it is asked for at most this often, and shared between adds.
    /// </summary>
    public static readonly TimeSpan FreeSpaceReadingAge = TimeSpan.FromSeconds(1);

    // Guards the reading below it. Held for a few instructions, never across the reading itself.
    private readonly Lock _freeSpaceSync = new();

    // The last reading of the free space of the repository's volume, and the monotonic time at which it was asked for. A reading that failed is
    // kept as the largest value: nothing is known, and an add goes on.
    private long _freeSpace = long.MaxValue;
    private long _freeSpaceTimestamp;
    private bool _hasFreeSpaceReading;

    /// <summary>
    /// Gets or sets the test hook that gives the free space of the repository's volume in place of a reading, and that may throw an
    /// <see cref="IOException"/> for a reading that fails. <see langword="null"/> in all production use.
    /// </summary>
    internal Func<long>? FreeSpaceHook { get; set; }

    /// <summary>
    /// Refuses an add while the free space of the repository's volume is below the floor
    /// (<see cref="RepoOwnerOptions.MinimumFreeSpace"/>). It is the first thing an add does, before its pipeline writes anything to the working
    /// directory. A variant that is written is an add in this.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why.</b> The floor keeps room for what the journal itself has to write: a segment, a carry, waiting files and lost files. So commits,
    /// deletions and runs go on when adds have used the volume up, and deleting through the repository frees space. It protects against steady
    /// growth and not against a burst: one add that is larger than the room above the floor, several adds admitted on the same reading, and
    /// another writer can each still fill the volume, and then an append to the journal fails and the session ends, as at any fault. No reserve
    /// is kept against that.</para>
    /// <para>
    /// <b>The reading</b> is asked for the repository's own directory through the path library, so that a volume mounted in a folder is the one
    /// that is measured. It is asked for at most once in <see cref="FreeSpaceReadingAge"/>, by the instance's clock, and shared between adds: an
    /// add that comes while another is asking goes by the reading before. It costs no disk access. <b>A reading that fails lets the add go
    /// on:</b> nothing is known, and a volume that is away fails the add where it takes the lock or writes. A floor of zero turns the check off,
    /// and nothing is read.</para>
    /// <para>
    /// It takes no lock of the repository, starts no take and writes nothing, so it can be made before the instance holds the lock. When the
    /// last reading stands it allocates nothing.</para>
    /// </remarks>
    /// <exception cref="RepoInsufficientFreeSpaceException">The free space is below the floor. Nothing was written.</exception>
    public void EnsureFreeSpaceForAdd()
    {
        long floor = _options.MinimumFreeSpace;

        if (floor <= 0)
            return;

        long available = GetFreeSpace();

        if (available < floor)
            throw new RepoInsufficientFreeSpaceException(available, floor);
    }

    // The free space of the repository's volume by a reading that is no older than the age above, or the largest value if the last reading
    // failed or none has finished yet.
    private long GetFreeSpace()
    {
        long now = _time.GetTimestamp();

        lock (_freeSpaceSync)
        {
            if (_hasFreeSpaceReading && _time.GetElapsedTime(_freeSpaceTimestamp, now) < FreeSpaceReadingAge)
                return _freeSpace;

            // This caller asks. Until it has an answer, the others go by the reading before.
            _hasFreeSpaceReading = true;
            _freeSpaceTimestamp = now;
        }

        long available;

        try
        {
            available = FreeSpaceHook is { } hook ? hook() : Layout.BaseDirectory.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            available = long.MaxValue;
        }

        lock (_freeSpaceSync)
            _freeSpace = available;

        return available;
    }
}
