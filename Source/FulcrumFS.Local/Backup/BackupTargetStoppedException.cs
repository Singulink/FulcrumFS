namespace FulcrumFS.Backup;

#pragma warning disable RCS1194 // Implement exception constructors

/// <summary>
/// Thrown by the work for a target when its chain fails the check (the plan's 9.3 and 10.3, step 1): it is not the chain that the cursor names, it is not as of
/// the change set that the cursor names or the one after it, it is closed, it holds other content, or a change set does not follow the one that it has. The
/// target is stopped then, and holds the gate.
/// </summary>
internal sealed class BackupTargetStoppedException : Exception
{
    public BackupTargetStoppedException(string message) : base(message)
    {
    }

    public BackupTargetStoppedException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
