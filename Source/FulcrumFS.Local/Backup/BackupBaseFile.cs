using Singulink.Collections;

namespace FulcrumFS.Backup;

/// <summary>
/// The content of the file <c>backup/targets/{target-id}.base</c>, which is there while the base of a new chain is under way: the ID of the chain, and the run
/// at which the base began with the ID of its change set (the plan's 10.3). A base that was interrupted goes on with the same chain and the same run.
/// </summary>
/// <remarks>
/// <code>
/// version=1
/// chain=c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8
/// run=0000000042 7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73
/// </code>
/// <para>
/// All three keys are required. The file is written once and then removed, never rewritten. <see cref="BackupKeyReader"/> says how it is read.</para>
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
    /// The key of the run at which the base began.
    /// </summary>
    public const string RunKey = "run";

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupBaseFile"/> class.
    /// </summary>
    /// <param name="chainId">The ID of the new chain.</param>
    /// <param name="run">The run at which the base begins, with the ID of its change set.</param>
    /// <exception cref="ArgumentException">The ID of the chain is the empty GUID.</exception>
    public BackupBaseFile(Guid chainId, ChangeSetReference run)
    {
        if (chainId == Guid.Empty)
            throw new ArgumentException("The ID of a chain cannot be empty.", nameof(chainId));

        ChainId = chainId;
        Run = run;
    }

    /// <summary>
    /// Gets the ID of the new chain.
    /// </summary>
    public Guid ChainId { get; }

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
        var reader = new BackupKeyReader(content, Version, ChainKey, RunKey);
        var chainId = reader.GetRequired<Guid>(ChainKey, BackupKeyValues.TryParseId, "a GUID");
        var run = reader.GetRequired<ChangeSetReference>(RunKey, BackupKeyValues.TryParseReference, "a run number and a GUID");

        return reader.IsRefused
            ? reader.GetRefusal<BackupBaseFile>()
            : BackupFileReadResult<BackupBaseFile>.Valid(new(chainId, run) { UnknownLines = reader.GetUnknownLines() });
    }

    /// <summary>
    /// Returns the content of the file as it is written.
    /// </summary>
    public byte[] GetContent()
    {
        var writer = new BackupKeyWriter(Version, []);
        writer.Write(ChainKey, BackupKeyValues.ToText(ChainId));
        writer.Write(RunKey, Run.ToString());

        return writer.Complete(UnknownLines);
    }
}
