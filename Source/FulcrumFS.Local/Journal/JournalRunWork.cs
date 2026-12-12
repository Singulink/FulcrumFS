namespace FulcrumFS.Journal;

/// <summary>
/// What the journal holds for a run to consume, as the owner knows it in memory, from the session start or from the last run (see
/// <see cref="JournalEngine.GetRunWork"/>).
/// </summary>
/// <param name="SegmentHoldsLine">Whether the active segment holds a line.</param>
/// <param name="HasClosedInput">Whether a cut has closed a segment that no carry has been written from yet, which a run that stopped after its
/// cut leaves.</param>
/// <param name="CarryHoldsWork">Whether the carry that counts holds a line that a run can act on, whatever its cut-off.</param>
/// <param name="CarryHoldsUnreleasedWork">Whether the carry holds a released deletion of a file that is still readable, which only a run with a
/// cut-off acts on.</param>
/// <param name="UnconsumedLength">The length of the lines that no run has consumed, in bytes: those of the active segment and of the segments
/// that a cut has closed and no carry has been written from yet, past their headers. The carry is not counted: it is what a run left, and no
/// run can make it shorter while what it holds is unfinished.</param>
/// <remarks>
/// A run has something to consume when one of these is so, or when a waiting file is due by its cut-off and the day folders that the owner
/// holds. Every operation that leaves work for a run appends a line, so nothing here is read from disk.
/// </remarks>
internal readonly record struct JournalRunWork(
    bool SegmentHoldsLine, bool HasClosedInput, bool CarryHoldsWork, bool CarryHoldsUnreleasedWork, long UnconsumedLength);

/// <summary>
/// A day folder of the waiting files that the journal holds in memory, from the session start or from the last run: one that holds, or
/// may hold, a waiting file.
/// </summary>
/// <param name="Date">The date of the folder.</param>
/// <param name="NotDueBefore">A time that no waiting file in the folder is named for an earlier time than, if the last run opened the folder and
/// found nothing in it but waiting files that were not due; the default value if that is not known, in which case the folder may hold a file of
/// any time of its date.</param>
/// <remarks>
/// A run decides from these, with its cut-off, whether a waiting file is due, without a look at the disk. A folder that a run opened and left
/// empty is not held, although it is removed only once it is dated before today: it holds nothing that could be due. What is not known is
/// taken for due, so a run never misses a file on account of this.
/// </remarks>
internal readonly record struct JournalWaitingDay(DateTime Date, DateTime NotDueBefore = default);
