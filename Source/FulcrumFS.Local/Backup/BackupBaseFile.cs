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
/// write-id=3f0c9d5e-7a41-4c88-b2d6-1e9f5a7b3c20
/// previous-write-id=b8d1f2a6-05c3-4e97-9a7b-6c2e8d4f1035,5e3a7c10-92d4-4f6b-8b1e-0d7c6a95f428
/// run=0000000042 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73
/// </code>
/// <para>
/// All keys but those of the write IDs are required, and <c>chain</c> and <c>content</c> mean the same in <c>chain.info</c> (see
/// <see cref="BackupChainInfoFile"/>). A file whose <c>content</c> is not that of the target in the policy is a leftover (the plan's 9.1).
/// <see cref="BackupKeyReader"/> says how the file is read.</para>
/// <para>
/// <b>The write IDs tie the base to its chain.</b> Each attempt at the base begins with a write of <c>chain.info</c>, whose <c>write-id</c> is the ID of the
/// attempt, and the last attempt ends with another. The file is rewritten before each of these writes: <c>write-id</c> is the ID that the write is to have, and
/// <c>previous-write-id</c> has the IDs that <c>chain.info</c> can have if that write has not arrived. An attempt that finds any other ID there does not go on:
/// it was written after the repository was set back to an earlier state, and what the chain holds is of another history.</para>
/// <para>
/// <b>A write without an answer can still arrive,</b> also after later attempts have begun others. So <c>previous-write-id</c> has first the ID that was found in
/// <c>chain.info</c>, and then that of every write that was begun since, oldest first. Each of them is made on the condition that <c>chain.info</c> is still what
/// was found, so once it is anything else none of the others can arrive, and the list begins again with the ID that is there. Where the chain has no
/// <c>chain.info</c> the list has the writes that were to create it, and before the first attempt the file has neither key.</para>
/// <para>
/// <b>The list has no more than <see cref="MaxPreviousWriteIds"/> IDs,</b> so that a target on which writes fail for weeks does not outgrow the file. The ID that
/// was found stays, and the oldest of the writes begun since is dropped. If that very write arrives after all, after that many later attempts, the target is
/// stopped, which is safe and costs a new chain.</para>
/// <para>
/// <b>What the IDs do not tell.</b> If the repository is set back to a state from within an attempt, and the attempt had not ended in the other history either
/// when its volume was lost, the ID in the chain is that of the attempt, as after any interruption. A variant that was copied after that state was taken, and that has the
/// same name and length in both, then stays in the chain with the other content. No main file is concerned, since none changes. Only a new chain is certain to
/// be right after a repository was set back.</para>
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
    /// The key of the ID of the last write of <c>chain.info</c> that the base has begun.
    /// </summary>
    public const string WriteIdKey = "write-id";

    /// <summary>
    /// The key of the IDs that <c>chain.info</c> can have if that write has not arrived.
    /// </summary>
    public const string PreviousWriteIdKey = "previous-write-id";

    /// <summary>
    /// The highest number of <see cref="PreviousWriteIds"/> that a file is given.
    /// </summary>
    public const int MaxPreviousWriteIds = 16;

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
    /// Gets or initializes the ID of the last write of <c>chain.info</c> that the base has begun, which may have arrived or not; or <see langword="null"/> before the
    /// first attempt.
    /// </summary>
    public Guid? WriteId { get; init; }

    /// <summary>
    /// Gets or initializes the IDs that <c>chain.info</c> can have if the write <see cref="WriteId"/> has not arrived: first the one that was found there, if
    /// there was one, and then those of the writes that were begun since, oldest first.
    /// </summary>
    public EquatableArray<Guid> PreviousWriteIds { get; init; } = [];

    /// <summary>
    /// Returns <see langword="true"/> if a <c>chain.info</c> with the specified write ID is as this repository has left it.
    /// </summary>
    public bool IsOwnWrite(Guid writeId) => writeId == WriteId || PreviousWriteIds.Contains(writeId);

    /// <summary>
    /// Returns the file that is to be written before a write of <c>chain.info</c> is begun.
    /// </summary>
    /// <param name="writeId">The ID of the write.</param>
    /// <param name="foundId">The write ID that <c>chain.info</c> has, or <see langword="null"/> if the chain has none.</param>
    public BackupBaseFile WithWrite(Guid writeId, Guid? foundId)
    {
        List<Guid> previous = foundId is { } found && (PreviousWriteIds.Length is 0 || PreviousWriteIds[0] != found)
            ? [found]
            : [.. PreviousWriteIds, .. WriteId is { } last ? [last] : Array.Empty<Guid>()];

        // The oldest that was not found.
        if (previous.Count > MaxPreviousWriteIds)
            previous.RemoveAt(foundId is null ? 0 : 1);

        return this with { WriteId = writeId, PreviousWriteIds = [.. previous] };
    }

    /// <summary>
    /// Gets the lines that this library does not know.
    /// </summary>
    public EquatableArray<string> UnknownLines { get; private init; } = [];

    /// <summary>
    /// Reads the content of the file.
    /// </summary>
    public static BackupFileReadResult<BackupBaseFile> Parse(ReadOnlySpan<byte> content)
    {
        var reader = new BackupKeyReader(content, Version, ChainKey, ContentKey, RunKey, WriteIdKey, PreviousWriteIdKey);
        var chainId = reader.GetRequired<Guid>(ChainKey, BackupKeyValues.TryParseId, "a GUID");
        var chainContent = reader.GetRequired<BackupTargetContent>(ContentKey, BackupKeyValues.TryParseContent, BackupKeyValues.ExpectedContent);
        var run = reader.GetRequired<ChangeSetReference>(RunKey, BackupKeyValues.TryParseReference, BackupKeyValues.ExpectedReference);

        var writeId = reader.GetOptional<Guid>(WriteIdKey, BackupKeyValues.TryParseId, "a GUID");
        var previousWriteIds = reader.GetOptionalList<Guid>(PreviousWriteIdKey, BackupKeyValues.TryParseIds, "a list of GUIDs");

        if (writeId is null && previousWriteIds.Length > 0)
            reader.Refuse($"The file has a '{PreviousWriteIdKey}' key without a '{WriteIdKey}' key.");

        return reader.IsRefused
            ? reader.GetRefusal<BackupBaseFile>()
            : BackupFileReadResult<BackupBaseFile>.Valid(new(chainId, chainContent, run)
            {
                WriteId = writeId,
                PreviousWriteIds = previousWriteIds,
                UnknownLines = reader.GetUnknownLines(),
            });
    }

    /// <summary>
    /// Returns the content of the file as it is written.
    /// </summary>
    public byte[] GetContent()
    {
        var writer = new BackupKeyWriter(Version, []);
        writer.Write(ChainKey, BackupKeyValues.ToText(ChainId));
        writer.Write(ContentKey, BackupKeyValues.ToText(Content));

        if (WriteId is { } writeId)
            writer.Write(WriteIdKey, BackupKeyValues.ToText(writeId));

        if (PreviousWriteIds.Length > 0)
            writer.Write(PreviousWriteIdKey, BackupKeyValues.ToText(PreviousWriteIds));

        // Last, so that nothing which is missing at the end of the file goes unseen: the two before it are optional.
        writer.Write(RunKey, Run.ToString());

        return writer.Complete(UnknownLines);
    }
}
