namespace FulcrumFS;

/// <content>
/// What the variant operations share on the owner: the lock of each variant, and the test hook of the tidy of a group.
/// </content>
internal sealed partial class RepoOwner
{
    /// <summary>
    /// Gets the in-process lock of each variant, keyed by the <see cref="FileId.Guid"/> of the file and the normalized variant ID.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A variant operation holds the locks of the variants it creates, retires or reads from for the whole operation, its pipeline included (see
    /// <see cref="RepoVariants"/>). They are taken in ordinal order of the variant IDs, so two operations on the same file cannot deadlock.</para>
    /// <para>
    /// <b>The order is always variant locks first, then the file's lock</b> (<see cref="FileLocks"/>; the plan's section 6). A run and every whole-file
    /// operation take only the file's lock and never a variant lock, so the two kinds cannot deadlock either.</para>
    /// </remarks>
    public KeyLocker<(Guid File, string Variant)> VariantLocks { get; } = new();

    /// <summary>
    /// Gets or sets the test hook that the tidy of a group calls with the file's GUID and the name of each leftover just before it removes it (see
    /// <see cref="RepoGroupTidy"/>). An <see cref="IOException"/> thrown from it is taken for a leftover that could not be removed, as one that
    /// something holds open. <see langword="null"/> in all production use.
    /// </summary>
    internal Action<Guid, string>? LeftoverRemovingHook { get; set; }
}
