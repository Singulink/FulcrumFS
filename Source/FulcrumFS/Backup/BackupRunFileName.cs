using System.Globalization;

namespace FulcrumFS.Backup;

/// <summary>
/// The name of a file of the backup that is named by a run: its number as ten decimal digits and its extension, such as <c>0000000042.changes</c>.
/// </summary>
/// <remarks>
/// <para>
/// A manifest that covers several runs is named by the last of them, so the names alone say which run is the newest of a chain.</para>
/// <para>
/// Names are parsed strictly: a name the repository did not write is not acted on.</para>
/// </remarks>
internal readonly record struct BackupRunFileName
{
    private const string ChangeSetExtension = ".changes";
    private const string ManifestExtension = ".manifest";
    private const string PlanExtension = ".plan";

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupRunFileName"/> struct.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="run"/> is not a run number.</exception>
    public BackupRunFileName(BackupRunFileKind kind, long run)
    {
        BackupText.ThrowIfNotRun(run);

        Kind = kind;
        Run = run;
    }

    /// <summary>
    /// Gets what the file is.
    /// </summary>
    public BackupRunFileKind Kind { get; }

    /// <summary>
    /// Gets the number of the run. Zero in the default value, which is not a name.
    /// </summary>
    public long Run { get; }

    /// <summary>
    /// Parses a name strictly: exactly a form that <see cref="ToString"/> returns.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> fileName, out BackupRunFileName name)
    {
        name = default;

        if (fileName.Length <= BackupText.RunLength || !BackupText.TryParseRun(fileName[..BackupText.RunLength], out long run))
            return false;

        BackupRunFileKind kind;

        switch (fileName[BackupText.RunLength..])
        {
            case ChangeSetExtension:
                kind = BackupRunFileKind.ChangeSet;
                break;

            case ManifestExtension:
                kind = BackupRunFileKind.Manifest;
                break;

            case PlanExtension:
                kind = BackupRunFileKind.ManifestPlan;
                break;

            default:
                return false;
        }

        name = new BackupRunFileName(kind, run);
        return true;
    }

    /// <summary>
    /// Returns the name.
    /// </summary>
    public override string ToString()
    {
        string extension = Kind switch
        {
            BackupRunFileKind.ChangeSet => ChangeSetExtension,
            BackupRunFileKind.Manifest => ManifestExtension,
            _ => PlanExtension,
        };

        return string.Create(CultureInfo.InvariantCulture, $"{Run:D10}{extension}");
    }
}

/// <summary>
/// The kind of a file of the backup that is named by a run, which is the extension of its name.
/// </summary>
internal enum BackupRunFileKind : byte
{
    /// <summary>
    /// A change set of the repository, <c>backup/changes/{run}.changes</c>.
    /// </summary>
    ChangeSet,

    /// <summary>
    /// A committed manifest of a chain, <c>backups/{run}.manifest</c>.
    /// </summary>
    Manifest,

    /// <summary>
    /// The plan of an apply that is under way in a chain, <c>backups/{run}.plan</c>.
    /// </summary>
    ManifestPlan,
}
