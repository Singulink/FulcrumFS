using Singulink.Collections;
using Singulink.Enums;

namespace FulcrumFS.Backup;

/// <summary>
/// The content of the file <c>backup/targets/{target-id}</c>, the cursor of a target: the chain that the repository writes on it, what that chain holds,
/// and the last change set that it has (the plan's 9.3). It is written after the chain, so it can only lag behind it. A target whose base has not completed has
/// no cursor.
/// </summary>
/// <remarks>
/// <code>
/// version=1
/// chain=c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8
/// content=all-files                     or: deleted-files-only
/// as-of=0000000042 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73
/// </code>
/// <para>
/// All four keys are required. The keys <c>chain</c>, <c>content</c> and <c>as-of</c> mean the same in <c>chain.info</c> (see
/// <see cref="BackupChainInfoFile"/>), with which the cursor is compared. A cursor whose <c>content</c> is not that of the target in the policy is a leftover
/// (the plan's 9.1). <see cref="BackupKeyReader"/> says how the file is read. A rewrite keeps the keys that are not known:
/// <c>file with { AsOf = reference }</c>.</para>
/// <para>
/// <b>A <c>requires</c> key is not known here,</b> so it is ignored and carried over. A key that changes what the others mean needs a new version.</para>
/// </remarks>
internal sealed record BackupCursorFile
{
    /// <summary>
    /// The version of the format that this library writes and the newest it reads.
    /// </summary>
    public const int Version = 1;

    /// <summary>
    /// The key of the ID of the chain.
    /// </summary>
    public const string ChainKey = "chain";

    /// <summary>
    /// The key of what the chain holds.
    /// </summary>
    public const string ContentKey = "content";

    /// <summary>
    /// The key of the last change set that the chain has.
    /// </summary>
    public const string AsOfKey = "as-of";

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupCursorFile"/> class for a target that has no cursor.
    /// </summary>
    /// <exception cref="ArgumentException">The ID of the chain is the empty GUID, or <paramref name="content"/> is not a defined value.</exception>
    public BackupCursorFile(Guid chainId, BackupTargetContent content, ChangeSetReference asOf)
    {
        if (chainId == Guid.Empty)
            throw new ArgumentException("The ID of a chain cannot be empty.", nameof(chainId));

        if (!content.IsDefined())
            throw new ArgumentOutOfRangeException(nameof(content), content, "The value is not a defined target content.");

        ChainId = chainId;
        Content = content;
        AsOf = asOf;
    }

    /// <summary>
    /// Gets the ID of the chain.
    /// </summary>
    public Guid ChainId { get; }

    /// <summary>
    /// Gets what the chain holds, which it keeps for as long as it exists.
    /// </summary>
    public BackupTargetContent Content { get; }

    /// <summary>
    /// Gets or initializes the last change set that the chain has.
    /// </summary>
    public ChangeSetReference AsOf { get; init; }

    /// <summary>
    /// Gets the lines that this library does not know, which a rewrite carries over.
    /// </summary>
    public EquatableArray<string> UnknownLines { get; private init; } = [];

    /// <summary>
    /// Reads the content of the file.
    /// </summary>
    public static BackupFileReadResult<BackupCursorFile> Parse(ReadOnlySpan<byte> content)
    {
        var reader = new BackupKeyReader(content, Version, ChainKey, ContentKey, AsOfKey);
        var chainId = reader.GetRequired<Guid>(ChainKey, BackupKeyValues.TryParseId, "a GUID");
        var chainContent = reader.GetRequired<BackupTargetContent>(ContentKey, BackupKeyValues.TryParseContent, BackupKeyValues.ExpectedContent);
        var asOf = reader.GetRequired<ChangeSetReference>(AsOfKey, BackupKeyValues.TryParseReference, BackupKeyValues.ExpectedReference);

        return reader.IsRefused
            ? reader.GetRefusal<BackupCursorFile>()
            : BackupFileReadResult<BackupCursorFile>.Valid(new(chainId, chainContent, asOf) { UnknownLines = reader.GetUnknownLines() });
    }

    /// <summary>
    /// Returns the content of the file as it is written.
    /// </summary>
    public byte[] GetContent()
    {
        var writer = new BackupKeyWriter(Version, []);
        writer.Write(ChainKey, BackupKeyValues.ToText(ChainId));
        writer.Write(ContentKey, BackupKeyValues.ToText(Content));
        writer.Write(AsOfKey, AsOf.ToString());

        return writer.Complete(UnknownLines);
    }
}
