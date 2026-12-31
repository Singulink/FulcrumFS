using System.Globalization;

namespace FulcrumFS.Backup;

/// <summary>
/// Names a change set by the number of its run and its random ID, written as <c>0000000042 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73</c>.
/// </summary>
/// <remarks>
/// The two always go together: a repository that was set back can seal a number again under another ID, and only the ID shows that (the plan's 9.2). The
/// default value is not a reference.
/// </remarks>
internal readonly record struct ChangeSetReference
{
    /// <summary>
    /// The number of characters of the text.
    /// </summary>
    public const int Length = BackupText.RunLength + 1 + BackupText.IdLength;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChangeSetReference"/> struct.
    /// </summary>
    /// <param name="run">The number of the change set, which is the number of its run.</param>
    /// <param name="id">The ID of the change set.</param>
    /// <exception cref="ArgumentException"><paramref name="run"/> is not a run number, or <paramref name="id"/> is the empty GUID.</exception>
    public ChangeSetReference(long run, Guid id)
    {
        BackupText.ThrowIfNotRun(run);

        if (id == Guid.Empty)
            throw new ArgumentException("The ID of a change set cannot be empty.", nameof(id));

        Run = run;
        Id = id;
    }

    /// <summary>
    /// Gets the number of the change set, which is the number of its run. Zero in the default value.
    /// </summary>
    public long Run { get; }

    /// <summary>
    /// Gets the ID of the change set.
    /// </summary>
    public Guid Id { get; }

    /// <summary>
    /// Parses the text of a reference strictly: exactly what <see cref="ToString"/> returns.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<char> s, out ChangeSetReference reference)
    {
        reference = default;

        if (s.Length is not Length || s[BackupText.RunLength] is not ' ' || !BackupText.TryParseRun(s[..BackupText.RunLength], out long run) ||
            !BackupText.TryParseId(s[(BackupText.RunLength + 1)..], out var id))
        {
            return false;
        }

        reference = new ChangeSetReference(run, id);
        return true;
    }

    /// <summary>
    /// Returns the text of the reference.
    /// </summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Run:D10} {Id:D}");
}
