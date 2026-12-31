using Singulink.Collections;
using Singulink.Enums;

namespace FulcrumFS.Backup;

/// <summary>
/// The content of the file <c>chain.info</c> of a chain: its identity, what it holds and can be restored to, and the values of the policy that a trim goes by
/// (the plan's 10.2 and 10.5).
/// </summary>
/// <remarks>
/// <code>
/// version=1
/// chain=c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8
/// repository=0f8fad5b-d9cb-469f-a165-70867728950e
/// content=all-files                     or: deleted-files-only
/// write-id=3f0c9d5e-7a41-4c88-b2d6-1e9f5a7b3c20
/// first-restorable-run=0000000012
/// as-of=0000000042 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73
/// trimmed-through=0000000020 2026-08-11T02:00:00Z
/// sealed-before=0000000042 2026-11-12T02:00:00Z
/// closed=true
/// closed-run=0000000042
/// closed-at=2026-11-13T02:00:00Z
/// deleting=true
/// bytes=183421177
/// retention=90.00:00:00
/// time-validation=reference-source      or: system-clock
/// allowed-clock-offset=00:05:00
/// crc32c=f06eebcc
/// </code>
/// <para>
/// <c>version</c>, <c>chain</c>, <c>repository</c>, <c>content</c>, <c>write-id</c>, <c>bytes</c>, the three keys of the policy and <c>crc32c</c> are required.
/// The others are there only once they have a value:</para>
/// <list type="bullet">
/// <item><c>first-restorable-run</c> and <c>as-of</c> come together, when the base completes.</item>
/// <item><c>trimmed-through</c> comes with the first trim that removes something. Its run is not after that of <c>as-of</c>.</item>
/// <item><c>sealed-before</c> is there once a trim has found that the newest runs have no validated time. Its run is the newest run of the chain, whose
/// manifest an apply or a base commits before it writes this file: so it can be after that of <c>as-of</c>, and a chain whose base was interrupted between
/// its manifest and this file has one with no <c>as-of</c> at all.</item>
/// <item><c>closed</c> is a flag. <c>closed-run</c> and <c>closed-at</c> are only there with it, and each only if there is one to record. The run is never after
/// that of <c>as-of</c>, which is the one that a close records.</item>
/// <item><c>deleting</c> is a flag as well: the removal of the chain has begun, and some of what it held may be gone. Only a closed chain can have it.</item>
/// </list>
/// <para>
/// <b><c>write-id</c> is a random value that is new for every write</b> (the plan's 10.1). The file is replaced by a commit under its tag, and a writer whose
/// commit lost its answer knows by the ID whether what is there is its own. So <see cref="GetContent"/> asks for it, and the value that was read is only for
/// that comparison.</para>
/// <para>
/// <b><c>crc32c</c> is the last line,</b> after the lines that are not known, and holds the CRC-32C of everything before it (see
/// <see cref="BackupKeyReader.ChecksumKey"/>). Without it a damaged key would be one that is not known, and the record that it named, such as the run the chain
/// is trimmed through, would be gone with nothing to tell.</para>
/// <para>
/// <b>A new value of a key,</b> such as another <c>content</c>, is damage to the versions that do not know it, unless its writer lists a made-up key in
/// <c>requires</c>, which makes them say that the file is of a newer version.</para>
/// <para>
/// <see cref="BackupKeyReader"/> says how the file is read, what a <c>requires</c> key does, and what becomes of keys that are not known. The file is
/// changed as a value: <c>file with { AsOf = reference, Bytes = bytes }</c>. What has to hold between the values is checked when the file is read and when
/// it is written.</para>
/// </remarks>
internal sealed record BackupChainInfoFile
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
    /// The key of the ID of the repository.
    /// </summary>
    public const string RepositoryKey = "repository";

    /// <summary>
    /// The key of what the chain holds.
    /// </summary>
    public const string ContentKey = "content";

    /// <summary>
    /// The key of the ID of the write that put the file there.
    /// </summary>
    public const string WriteIdKey = "write-id";

    /// <summary>
    /// The key of the first run the chain can be restored to.
    /// </summary>
    public const string FirstRestorableRunKey = "first-restorable-run";

    /// <summary>
    /// The key of the last change set the chain has.
    /// </summary>
    public const string AsOfKey = "as-of";

    /// <summary>
    /// The key of the run the chain is trimmed through, with the time by which it had finished reading.
    /// </summary>
    public const string TrimmedThroughKey = "trimmed-through";

    /// <summary>
    /// The key of the record that the runs up to one were sealed before a time.
    /// </summary>
    public const string SealedBeforeKey = "sealed-before";

    /// <summary>
    /// The flag that says the chain is closed.
    /// </summary>
    public const string ClosedKey = "closed";

    /// <summary>
    /// The key of the run at which the chain was closed.
    /// </summary>
    public const string ClosedRunKey = "closed-run";

    /// <summary>
    /// The key of the validated time of the close.
    /// </summary>
    public const string ClosedAtKey = "closed-at";

    /// <summary>
    /// The flag that says the chain is being deleted.
    /// </summary>
    public const string DeletingKey = "deleting";

    /// <summary>
    /// The key of the byte total.
    /// </summary>
    public const string BytesKey = "bytes";

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupChainInfoFile"/> class for a new chain, which is as of no run and holds nothing.
    /// </summary>
    /// <param name="chainId">The ID of the chain.</param>
    /// <param name="repositoryId">The ID of the repository it belongs to.</param>
    /// <param name="content">What the chain holds, which is what its target says.</param>
    /// <param name="policy">The policy, whose values the chain records.</param>
    /// <exception cref="ArgumentException">An ID is the empty GUID, or <paramref name="content"/> is not a defined value.</exception>
    public BackupChainInfoFile(Guid chainId, Guid repositoryId, BackupTargetContent content, BackupPolicy policy)
        : this(chainId, repositoryId, content, policy.Retention, policy.TimeValidation, policy.AllowedClockOffset)
    {
    }

    private BackupChainInfoFile(
        Guid chainId, Guid repositoryId, BackupTargetContent content, TimeSpan retention, BackupTimeValidation timeValidation, TimeSpan allowedClockOffset)
    {
        if (chainId == Guid.Empty)
            throw new ArgumentException("The ID of a chain cannot be empty.", nameof(chainId));

        if (repositoryId == Guid.Empty)
            throw new ArgumentException("The ID of a repository cannot be empty.", nameof(repositoryId));

        if (!content.IsDefined())
            throw new ArgumentOutOfRangeException(nameof(content), content, "The value is not a defined target content.");

        ChainId = chainId;
        RepositoryId = repositoryId;
        Content = content;
        Retention = retention;
        TimeValidation = timeValidation;
        AllowedClockOffset = allowedClockOffset;
    }

    /// <summary>
    /// Gets the ID of the chain.
    /// </summary>
    public Guid ChainId { get; }

    /// <summary>
    /// Gets the ID of the repository the chain belongs to.
    /// </summary>
    public Guid RepositoryId { get; }

    /// <summary>
    /// Gets what the chain holds, which it keeps for as long as it exists.
    /// </summary>
    public BackupTargetContent Content { get; }

    /// <summary>
    /// Gets or initializes the ID of the write that put the file there, or the empty GUID if the content was not read from a file. A write is given an ID of
    /// its own (see <see cref="GetContent"/>).
    /// </summary>
    public Guid WriteId { get; init; }

    /// <summary>
    /// Gets or initializes the first run the chain can be restored to, or <see langword="null"/> until its base completes.
    /// </summary>
    public long? FirstRestorableRun { get; init; }

    /// <summary>
    /// Gets or initializes the last change set the chain has, or <see langword="null"/> until its base completes. The newest committed manifest can be one
    /// ahead of it.
    /// </summary>
    public ChangeSetReference? AsOf { get; init; }

    /// <summary>
    /// Gets or initializes the run the chain has been trimmed through and the time by which that run had certainly finished reading, or
    /// <see langword="null"/> if nothing was trimmed yet.
    /// </summary>
    public BackupRunBound? TrimmedThrough { get; init; }

    /// <summary>
    /// Gets or initializes the record that the runs up to one were sealed before a validated time, for runs whose own times were not validated, or
    /// <see langword="null"/> if there is none.
    /// </summary>
    public BackupRunBound? SealedBefore { get; init; }

    /// <summary>
    /// Gets or initializes at which run and when the chain was closed, or <see langword="null"/> while it is open.
    /// </summary>
    public BackupChainClosing? Closing { get; init; }

    /// <summary>
    /// Gets or initializes a value indicating whether the chain is being deleted. It is neither restored from nor written any more, and its removal goes on
    /// until nothing is left.
    /// </summary>
    public bool IsBeingDeleted { get; init; }

    /// <summary>
    /// Gets or initializes the sum of the lengths of the chain's data files, in bytes.
    /// </summary>
    public long Bytes { get; init; }

    /// <summary>
    /// Gets the retention of the policy, as a run last wrote it to the chain.
    /// </summary>
    public TimeSpan Retention { get; private init; }

    /// <summary>
    /// Gets the time validation of the policy, as a run last wrote it to the chain.
    /// </summary>
    public BackupTimeValidation TimeValidation { get; private init; }

    /// <summary>
    /// Gets the allowed clock offset of the policy, as a run last wrote it to the chain.
    /// </summary>
    public TimeSpan AllowedClockOffset { get; private init; }

    /// <summary>
    /// Gets the keys that the file says a library must know, all of which this one does.
    /// </summary>
    public EquatableArray<string> RequiredKeys { get; private init; } = [];

    /// <summary>
    /// Gets the lines that this library does not know, which a rewrite carries over.
    /// </summary>
    public EquatableArray<string> UnknownLines { get; private init; } = [];

    /// <summary>
    /// Reads the content of the file.
    /// </summary>
    public static BackupFileReadResult<BackupChainInfoFile> Parse(ReadOnlySpan<byte> content)
    {
        const string ExpectedFlag = $"'{BackupKeyValues.FlagValue}'";
        const string ExpectedRun = "a run number of ten digits";
        const string ExpectedBound = "a run number of ten digits and a time as yyyy-MM-ddTHH:mm:ssZ";

        var reader = new BackupKeyReader(
            content, Version, BackupKeyReader.RequiresKey, ChainKey, RepositoryKey, ContentKey, WriteIdKey, FirstRestorableRunKey, AsOfKey,
            TrimmedThroughKey, SealedBeforeKey, ClosedKey, ClosedRunKey, ClosedAtKey, DeletingKey, BytesKey, BackupPolicyFile.RetentionKey,
            BackupPolicyFile.TimeValidationKey, BackupPolicyFile.AllowedClockOffsetKey, BackupKeyReader.ChecksumKey);

        var chainId = reader.GetRequired<Guid>(ChainKey, BackupKeyValues.TryParseId, "a GUID");
        var repositoryId = reader.GetRequired<Guid>(RepositoryKey, BackupKeyValues.TryParseId, "a GUID");
        var chainContent = reader.GetRequired<BackupTargetContent>(ContentKey, BackupKeyValues.TryParseContent, BackupKeyValues.ExpectedContent);
        var writeId = reader.GetRequired<Guid>(WriteIdKey, BackupKeyValues.TryParseId, "a GUID");
        long? firstRestorableRun = reader.GetOptional<long>(FirstRestorableRunKey, BackupKeyValues.TryParseRun, ExpectedRun);
        var asOf = reader.GetOptional<ChangeSetReference>(AsOfKey, BackupKeyValues.TryParseReference, BackupKeyValues.ExpectedReference);
        var trimmedThrough = reader.GetOptional<BackupRunBound>(TrimmedThroughKey, BackupKeyValues.TryParseBound, ExpectedBound);
        var sealedBefore = reader.GetOptional<BackupRunBound>(SealedBeforeKey, BackupKeyValues.TryParseBound, ExpectedBound);
        bool isClosed = reader.GetOptional<bool>(ClosedKey, BackupKeyValues.TryParseFlag, ExpectedFlag) ?? false;
        long? closedRun = reader.GetOptional<long>(ClosedRunKey, BackupKeyValues.TryParseRun, ExpectedRun);
        var closedAt = reader.GetOptional<DateTime>(ClosedAtKey, BackupKeyValues.TryParseTime, "a time as yyyy-MM-ddTHH:mm:ssZ");
        bool isBeingDeleted = reader.GetOptional<bool>(DeletingKey, BackupKeyValues.TryParseFlag, ExpectedFlag) ?? false;
        long bytes = reader.GetRequired<long>(BytesKey, BackupKeyValues.TryParseBytes, "a number of bytes");
        var retention = reader.GetRequired<TimeSpan>(BackupPolicyFile.RetentionKey, BackupKeyValues.TryParseRetention, BackupPolicyFile.ExpectedRetention);
        var validation = reader.GetRequired<BackupTimeValidation>(
            BackupPolicyFile.TimeValidationKey, BackupKeyValues.TryParseTimeValidation, BackupPolicyFile.ExpectedTimeValidation);
        var offset = reader.GetRequired<TimeSpan>(
            BackupPolicyFile.AllowedClockOffsetKey, BackupKeyValues.TryParseAllowedClockOffset, BackupPolicyFile.ExpectedAllowedClockOffset);

        if (!isClosed && (closedRun is not null || closedAt is not null))
            reader.Refuse($"The file has a '{ClosedRunKey}' or a '{ClosedAtKey}' key without the '{ClosedKey}' key.");

        if (reader.IsRefused)
            return reader.GetRefusal<BackupChainInfoFile>();

        var file = new BackupChainInfoFile(chainId, repositoryId, chainContent, retention, validation, offset)
        {
            WriteId = writeId,
            FirstRestorableRun = firstRestorableRun,
            AsOf = asOf,
            TrimmedThrough = trimmedThrough,
            SealedBefore = sealedBefore,
            Closing = isClosed ? new BackupChainClosing(closedRun, closedAt) : null,
            IsBeingDeleted = isBeingDeleted,
            Bytes = bytes,
            RequiredKeys = reader.RequiredKeys,
            UnknownLines = reader.GetUnknownLines(),
        };

        return file.GetProblem() is { } problem
            ? BackupFileReadResult<BackupChainInfoFile>.Refused(BackupFileReadStatus.Malformed, problem)
            : BackupFileReadResult<BackupChainInfoFile>.Valid(file);
    }

    /// <summary>
    /// Returns the content with the three values of a policy. It is equal to this one if they are the same, and then nothing has to be written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A change from the system clock to a reference source</b> removes <see cref="SealedBefore"/> and the time of <see cref="Closing"/>, which do not say
    /// which clock they are from. If the system clock was behind, runs or the whole chain would expire too early by them. The next trim records new ones where
    /// they are needed.</para>
    /// <para>
    /// <b>For whoever closes a chain:</b> the values of the policy are written before the close or with it. A chain that still said that it goes by the system
    /// clock would otherwise be closed by that clock after the policy has moved on. They are never written to a chain that is closed already.</para>
    /// </remarks>
    public BackupChainInfoFile WithPolicyValues(BackupPolicy policy)
    {
        bool isNewlyValidated = TimeValidation is BackupTimeValidation.SystemClock && policy.TimeValidation is BackupTimeValidation.ReferenceSource;

        return this with
        {
            Retention = policy.Retention,
            TimeValidation = policy.TimeValidation,
            AllowedClockOffset = policy.AllowedClockOffset,
            SealedBefore = isNewlyValidated ? null : SealedBefore,
            Closing = isNewlyValidated && Closing is { } closing ? new BackupChainClosing(closing.Run, null) : Closing,
        };
    }

    /// <summary>
    /// Returns the content of the file as it is written.
    /// </summary>
    /// <param name="writeId">A random ID that is new for this write. <see cref="WriteId"/> is not used: it is that of an earlier one. An attempt to make the
    /// same write again can use its ID again.</param>
    /// <exception cref="ArgumentException"><paramref name="writeId"/> is the empty GUID.</exception>
    /// <exception cref="InvalidOperationException">The values do not go together (see the remarks of the type), or one is out of its range.</exception>
    public byte[] GetContent(Guid writeId)
    {
        if (writeId == Guid.Empty)
            throw new ArgumentException("The ID of a write cannot be empty.", nameof(writeId));

        if (GetProblem() is { } problem)
            throw new InvalidOperationException(problem);

        var writer = new BackupKeyWriter(Version, RequiredKeys);

        writer.Write(ChainKey, BackupKeyValues.ToText(ChainId));
        writer.Write(RepositoryKey, BackupKeyValues.ToText(RepositoryId));
        writer.Write(ContentKey, BackupKeyValues.ToText(Content));
        writer.Write(WriteIdKey, BackupKeyValues.ToText(writeId));

        if (FirstRestorableRun is { } firstRestorableRun)
            writer.Write(FirstRestorableRunKey, BackupKeyValues.ToRunText(firstRestorableRun));

        if (AsOf is { } asOf)
            writer.Write(AsOfKey, asOf.ToString());

        if (TrimmedThrough is { } trimmedThrough)
            writer.Write(TrimmedThroughKey, trimmedThrough.ToString());

        if (SealedBefore is { } sealedBefore)
            writer.Write(SealedBeforeKey, sealedBefore.ToString());

        if (Closing is { } closing)
        {
            writer.Write(ClosedKey, BackupKeyValues.FlagValue);

            if (closing.Run is { } closedRun)
                writer.Write(ClosedRunKey, BackupKeyValues.ToRunText(closedRun));

            if (closing.Time is { } closedAt)
                writer.Write(ClosedAtKey, BackupTime.ToText(closedAt));
        }

        if (IsBeingDeleted)
            writer.Write(DeletingKey, BackupKeyValues.FlagValue);

        writer.Write(BytesKey, BackupKeyValues.ToText(Bytes));
        writer.Write(BackupPolicyFile.RetentionKey, BackupKeyValues.ToText(Retention));
        writer.Write(BackupPolicyFile.TimeValidationKey, BackupKeyValues.ToText(TimeValidation));
        writer.Write(BackupPolicyFile.AllowedClockOffsetKey, BackupKeyValues.ToText(AllowedClockOffset));

        return writer.Complete(UnknownLines, hasChecksum: true);
    }

    // What has to hold between the values, whichever way they were set, and what a value that was read has passed already.
    private string? GetProblem()
    {
        if (Bytes < 0)
            return $"The byte total of the chain, {BackupKeyValues.ToText(Bytes)}, is negative.";

        if (FirstRestorableRun is < 1 or > BackupText.MaxRun)
            return "The first restorable run is not a run number.";

        if (AsOf == default(ChangeSetReference) || TrimmedThrough == default(BackupRunBound) || SealedBefore == default(BackupRunBound))
            return "A run of the chain is the default value, which is no run.";

        if ((AsOf is null) != (FirstRestorableRun is null))
            return $"The chain has only one of '{AsOfKey}' and '{FirstRestorableRunKey}', which come together when its base completes.";

        if (IsBeingDeleted && Closing is null)
            return $"The chain is being deleted ('{DeletingKey}') and is not closed ('{ClosedKey}').";

        if (TrimmedThrough is { } trimmed && (AsOf is not { } asOf || trimmed.Run > asOf.Run))
            return $"The chain is trimmed through a run after the one it is as of ('{TrimmedThroughKey}', '{AsOfKey}').";

        if (Closing?.Run is { } closedRun && (AsOf is not { } last || closedRun > last.Run))
            return $"The chain was closed at a run after the one it is as of ('{ClosedRunKey}', '{AsOfKey}').";

        // SealedBefore is not held to AsOf: its run can be after that of as-of, and there can be none (see the remarks of the type).
        return null;
    }
}
