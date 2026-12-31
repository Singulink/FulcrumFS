using Singulink.Collections;

namespace FulcrumFS.Backup;

/// <summary>
/// The content of the file <c>backup/seq</c>: the number and the ID of the last change set that the repository sealed (the plan's 9.2). It stays when a policy
/// is detached, so that numbers carry on. A repository that has never sealed a change set has no such file.
/// </summary>
/// <remarks>
/// <code>
/// version=1
/// last=0000000042 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73
/// </code>
/// <para>
/// Both keys are required. <see cref="BackupKeyReader"/> says how the file is read. A rewrite keeps the keys that are not known:
/// <c>file with { Last = reference }</c>.</para>
/// <para>
/// <b>A <c>requires</c> key is not known here,</b> so it is ignored and carried over. A key that changes what the others mean needs a new version.</para>
/// </remarks>
internal sealed record BackupSequenceFile
{
    /// <summary>
    /// The version of the format that this library writes and the newest it reads.
    /// </summary>
    public const int Version = 1;

    /// <summary>
    /// The key of the last change set.
    /// </summary>
    public const string LastKey = "last";

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupSequenceFile"/> class for a repository that has no such file.
    /// </summary>
    public BackupSequenceFile(ChangeSetReference last)
    {
        Last = last;
    }

    /// <summary>
    /// Gets or initializes the number and the ID of the last change set.
    /// </summary>
    public ChangeSetReference Last { get; init; }

    /// <summary>
    /// Gets the lines that this library does not know, which a rewrite carries over.
    /// </summary>
    public EquatableArray<string> UnknownLines { get; private init; } = [];

    /// <summary>
    /// Reads the content of the file.
    /// </summary>
    public static BackupFileReadResult<BackupSequenceFile> Parse(ReadOnlySpan<byte> content)
    {
        var reader = new BackupKeyReader(content, Version, LastKey);
        var last = reader.GetRequired<ChangeSetReference>(LastKey, BackupKeyValues.TryParseReference, BackupKeyValues.ExpectedReference);

        return reader.IsRefused
            ? reader.GetRefusal<BackupSequenceFile>()
            : BackupFileReadResult<BackupSequenceFile>.Valid(new(last) { UnknownLines = reader.GetUnknownLines() });
    }

    /// <summary>
    /// Returns the content of the file as it is written.
    /// </summary>
    public byte[] GetContent()
    {
        var writer = new BackupKeyWriter(Version, []);
        writer.Write(LastKey, Last.ToString());

        return writer.Complete(UnknownLines);
    }
}
