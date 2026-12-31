using Singulink.Collections;

namespace FulcrumFS.Backup;

/// <summary>
/// The content of the file <c>backup/policy</c>: the backup policy of the repository (the plan's 9.1). The info file says whether a policy is attached.
/// </summary>
/// <remarks>
/// <code>
/// version=1
/// targets=local,offsite
/// retention=90.00:00:00
/// time-validation=reference-source      or: system-clock
/// allowed-clock-offset=00:05:00
/// </code>
/// <para>
/// A target whose chain does not hold all files has what it does hold after its ID: <c>targets=local,offsite:deleted-files-only</c>. The ID by itself
/// stands for <c>offsite:all-files</c>, which is read as well and never written.</para>
/// <para>
/// All five keys are required. <see cref="BackupKeyReader"/> says how the file is read, what a <c>requires</c> key does, and what becomes of keys that are not
/// known, which a changed policy keeps: <c>file with { Policy = policy }</c>.</para>
/// </remarks>
internal sealed record BackupPolicyFile
{
    /// <summary>
    /// The version of the format that this library writes and the newest it reads.
    /// </summary>
    public const int Version = 1;

    /// <summary>
    /// The key of the targets, separated by commas and ordered by ID: the ID of each, and what its chain holds unless that is all files.
    /// </summary>
    public const string TargetsKey = "targets";

    /// <summary>
    /// The key of the retention.
    /// </summary>
    public const string RetentionKey = "retention";

    /// <summary>
    /// The key of what times are validated against.
    /// </summary>
    public const string TimeValidationKey = "time-validation";

    /// <summary>
    /// The key of the allowed clock offset.
    /// </summary>
    public const string AllowedClockOffsetKey = "allowed-clock-offset";

    private const string ExpectedTargets = "a list of different target IDs separated by commas, each alone or with ':deleted-files-only'";

    // What a retention and an offset have to be, for the problems. A chain records the same values.
    internal const string ExpectedRetention = "a time of at least one day as d.hh:mm:ss";
    internal const string ExpectedTimeValidation = "'reference-source' or 'system-clock'";
    internal const string ExpectedAllowedClockOffset = "a time between one second and one hour as hh:mm:ss";

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupPolicyFile"/> class for a repository that has no such file.
    /// </summary>
    public BackupPolicyFile(BackupPolicy policy)
    {
        Policy = policy;
    }

    /// <summary>
    /// Gets or initializes the policy.
    /// </summary>
    public BackupPolicy Policy { get; init; }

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
    public static BackupFileReadResult<BackupPolicyFile> Parse(ReadOnlySpan<byte> content)
    {
        var reader = new BackupKeyReader(content, Version, BackupKeyReader.RequiresKey, TargetsKey, RetentionKey, TimeValidationKey, AllowedClockOffsetKey);

        var targets = reader.GetRequired<EquatableArray<BackupPolicyTarget>>(
            TargetsKey, BackupKeyValues.TryParseTargets, ExpectedTargets);
        var retention = reader.GetRequired<TimeSpan>(RetentionKey, BackupKeyValues.TryParseRetention, ExpectedRetention);
        var validation = reader.GetRequired<BackupTimeValidation>(TimeValidationKey, BackupKeyValues.TryParseTimeValidation, ExpectedTimeValidation);
        var offset = reader.GetRequired<TimeSpan>(AllowedClockOffsetKey, BackupKeyValues.TryParseAllowedClockOffset, ExpectedAllowedClockOffset);

        if (reader.IsRefused)
            return reader.GetRefusal<BackupPolicyFile>();

        var policy = new BackupPolicy(retention, targets[0], [.. targets.Skip(1)]) { TimeValidation = validation, AllowedClockOffset = offset };

        return BackupFileReadResult<BackupPolicyFile>.Valid(
            new(policy) { RequiredKeys = reader.RequiredKeys, UnknownLines = reader.GetUnknownLines() });
    }

    /// <summary>
    /// Returns the content of the file as it is written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The policy has more targets than a file can hold, which is at least several hundred.</exception>
    public byte[] GetContent()
    {
        var writer = new BackupKeyWriter(Version, RequiredKeys);

        writer.Write(TargetsKey, BackupKeyValues.ToText(Policy.Targets));
        writer.Write(RetentionKey, BackupKeyValues.ToText(Policy.Retention));
        writer.Write(TimeValidationKey, BackupKeyValues.ToText(Policy.TimeValidation));
        writer.Write(AllowedClockOffsetKey, BackupKeyValues.ToText(Policy.AllowedClockOffset));

        return writer.Complete(UnknownLines);
    }
}
