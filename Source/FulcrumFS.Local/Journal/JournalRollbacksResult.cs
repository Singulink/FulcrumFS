namespace FulcrumFS.Journal;

/// <summary>
/// What the finishing of the unfinished rollbacks did, which is part of the first step of a run (see
/// <see cref="JournalEngine.FinishRollbacksAsync"/>).
/// </summary>
/// <param name="IsOwner">Whether the instance confirmed that it owns the repository every time the step asked, and its session has not ended. If
/// not, the step stopped there, the counts say what it had done until then, and the run must not go on.</param>
/// <param name="Finished">The rollbacks that were finished: every group is gone, and the line that says so is appended.</param>
/// <param name="Unfinished">The rollbacks that are still unfinished, whose files are in the set of files: a group could not be removed, or the step
/// did not get to them.</param>
internal readonly record struct JournalRollbacksResult(bool IsOwner, int Finished, int Unfinished);
