using Singulink.Collections;
using Singulink.Enums;

namespace FulcrumFS.Backup;

/// <summary>
/// The content of the file <c>backup/targets/{target-id}.base</c>, which is there while the base of a new chain is under way: the ID of the chain, what it
/// holds, and the run at which the base began with the ID of its change set (the plan's 10.3). A base that was interrupted goes on with the same chain and the
/// same run.
/// </summary>
/// <remarks>
/// <code>
/// version=1
/// chain=c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8
/// content=all-files                     or: deleted-files-only
/// run=0000000042 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73
/// </code>
/// <para>
/// All four keys are required, and <c>chain</c> and <c>content</c> mean the same in <c>chain.info</c> (see <see cref="BackupChainInfoFile"/>). A file whose
/// <c>content</c> is not that of the target in the policy is a leftover (the plan's 9.1). The file is written once and then removed, never rewritten.
/// <see cref="BackupKeyReader"/> says how it is read.</para>
/// <para>
/// <b>A <c>requires</c> key is not known here,</b> so it is ignored. A key that changes what the others mean needs a new version.</para>
/// </remarks>
internal sealed record BackupBaseFile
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
    /// The key of the run at which the base began.
    /// </summary>
    public const string RunKey = "run";

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupBaseFile"/> class.
    /// </summary>
    /// <param name="chainId">The ID of the new chain.</param>
    /// <param name="content">What the chain will hold, which is what its target says.</param>
    /// <param name="run">The run at which the base begins, with the ID of its change set.</param>
    /// <exception cref="ArgumentException">The ID of the chain is the empty GUID, or <paramref name="content"/> is not a defined value.</exception>
    public BackupBaseFile(Guid chainId, BackupTargetContent content, ChangeSetReference run)
    {
        if (chainId == Guid.Empty)
            throw new ArgumentException("The ID of a chain cannot be empty.", nameof(chainId));

        if (!content.IsDefined())
            throw new ArgumentOutOfRangeException(nameof(content), content, "The value is not a defined target content.");

        ChainId = chainId;
        Content = content;
        Run = run;
    }

    /// <summary>
    /// Gets the ID of the new chain.
    /// </summary>
    public Guid ChainId { get; }

    /// <summary>
    /// Gets what the chain holds, which it keeps for as long as it exists.
    /// </summary>
    public BackupTargetContent Content { get; }

    /// <summary>
    /// Gets the run at which the base began, with the ID of its change set.
    /// </summary>
    public ChangeSetReference Run { get; }

    /// <summary>
    /// Gets the lines that this library does not know.
    /// </summary>
    public EquatableArray<string> UnknownLines { get; private init; } = [];

    /// <summary>
    /// Reads the content of the file.
    /// </summary>
    public static BackupFileReadResult<BackupBaseFile> Parse(ReadOnlySpan<byte> content)
    {
        var reader = new BackupKeyReader(content, Version, ChainKey, ContentKey, RunKey);
        var chainId = reader.GetRequired<Guid>(ChainKey, BackupKeyValues.TryParseId, "a GUID");
        var chainContent = reader.GetRequired<BackupTargetContent>(ContentKey, BackupKeyValues.TryParseContent, BackupKeyValues.ExpectedContent);
        var run = reader.GetRequired<ChangeSetReference>(RunKey, BackupKeyValues.TryParseReference, BackupKeyValues.ExpectedReference);

        return reader.IsRefused
            ? reader.GetRefusal<BackupBaseFile>()
            : BackupFileReadResult<BackupBaseFile>.Valid(new(chainId, chainContent, run) { UnknownLines = reader.GetUnknownLines() });
    }

    /// <summary>
    /// Returns the content of the file as it is written.
    /// </summary>
    public byte[] GetContent()
    {
        var writer = new BackupKeyWriter(Version, []);
        writer.Write(ChainKey, BackupKeyValues.ToText(ChainId));
        writer.Write(ContentKey, BackupKeyValues.ToText(Content));
        writer.Write(RunKey, Run.ToString());

        return writer.Complete(UnknownLines);
    }
}
