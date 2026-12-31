namespace FulcrumFS;

/// <summary>
/// The bounds on what a <see cref="RepoReport"/> holds in memory and has open at once. No public option sets them: a run uses the defaults, and tests set
/// them.
/// </summary>
internal sealed class RepoReportOptions
{
    /// <summary>
    /// Gets the number of candidates that are held in memory. Past it they are sorted and written to a temporary file, a piece. The default holds about half
    /// a megabyte of them, and the variant IDs of those that name a variant.
    /// </summary>
    public int MaxBufferedCandidates { get; init; } = 16 * 1024;

    /// <summary>
    /// Gets the largest number of pieces that are merged, and are therefore open, at once. While there are more, some are first merged into one.
    /// </summary>
    public int MaxOpenPieces { get; init; } = 16;

    /// <summary>
    /// Gets the number of bytes of each open piece that are held in memory.
    /// </summary>
    public int PieceBufferSize { get; init; } = 64 * 1024;

    /// <summary>
    /// Throws if a setting is out of range.
    /// </summary>
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBufferedCandidates, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxOpenPieces, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(PieceBufferSize, RepoReportPiece.MaxRecordLength);
    }
}
