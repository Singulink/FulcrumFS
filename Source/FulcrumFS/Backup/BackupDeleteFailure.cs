namespace FulcrumFS.Backup;

/// <summary>
/// Says that one key among several could not be deleted, and why.
/// </summary>
internal sealed record BackupDeleteFailure(string Key, BackupTargetException Exception);
