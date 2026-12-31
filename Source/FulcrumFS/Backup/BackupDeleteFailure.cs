namespace FulcrumFS.Backup;

/// <summary>
/// Says that the deletion of one key among several failed, and why. After <see cref="BackupTargetErrorKind.Unreachable"/> the object may be gone all the same,
/// and after any other kind it is still there.
/// </summary>
internal sealed record BackupDeleteFailure(string Key, BackupTargetException Exception);
