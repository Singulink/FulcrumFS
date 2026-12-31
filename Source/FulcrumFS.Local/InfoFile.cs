using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace FulcrumFS;

/// <summary>
/// The info file of a format version 3 repository, <c>fulcrumfs.info</c>: the format version and the versions needed to read and to clean the repository,
/// a random repository ID, the time the repository was created, whether a backup policy is attached, the keys that say an upgrade or a detach is under way,
/// and the key that marks the directory as a backup chain and not a repository.
/// </summary>
/// <remarks>
/// <para>
/// This type writes the file as UTF-8 text without a byte order mark, one <c>key=value</c> line per key, each ended by a line feed, as follows, with the
/// four flags present only while they are set and the lines it does not know carried over last, in the order they were read:</para>
/// <code>
/// version=3
/// read-compat-version=3
/// clean-compat-version=3
/// backup-chain=true
/// id=0f8fad5b-d9cb-469f-a165-70867728950e
/// created=2026-11-12T10:20:30.1234567Z
/// backup-policy=true
/// upgrading=true
/// detaching=true
/// </code>
/// <para>
/// <c>backup-chain</c> comes before <c>id</c>, which is required, so that no part of the info file of a chain, cut off anywhere, is that of a repository.</para>
/// <para>
/// Reading is tolerant in form and strict in meaning, with the same rules for every format version. Tolerant, so that libraries of different versions keep
/// reading each other's files as the format grows, and so that a file someone has repaired by hand still opens. Strict, so that a damaged line is never
/// taken for something it does not say. Accepted:</para>
/// <list type="bullet">
/// <item><description>line feeds or carriage return and line feed pairs, and a last line with or without one;</description></item>
/// <item><description>a UTF-8 byte order mark at the start;</description></item>
/// <item><description>blank lines, and lines of only spaces and tabs;</description></item>
/// <item><description>comments: lines whose first character other than a space or tab is <c>#</c>;</description></item>
/// <item><description>spaces and tabs around a line, a key and a value, which are trimmed;</description></item>
/// <item><description>keys in any case: a key is matched without regard to case, and a key that is not known is kept with the case it has;
/// </description></item>
/// <item><description>a known key that appears more than once with the same meaning;</description></item>
/// <item><description>versions with a plus sign or leading zeros; a repository ID in any form that the GUID parser reads, in either case; a creation
/// time in any form that the invariant culture parses, as long as it names its time zone (<c>Z</c> or an offset); the flag value in any case;
/// </description></item>
/// <item><description>keys that are not known, which are kept and written back. A key that is not known and appears twice is kept twice.
/// </description></item>
/// </list>
/// <para>
/// Refused, as malformed, with the line number and the text of the line in the problem: a line that is not blank, not a comment and not
/// <c>key=value</c> with a key; a value of a known key that cannot be right (a version that is not a positive whole number, a compatibility version
/// above the format version, a repository ID that is not a GUID or is the empty GUID, a creation time that is not a time or has no time zone, a flag
/// with any other value, <c>false</c> included); a known key that appears twice with different meanings; and a file that is not valid UTF-8. A file
/// that is empty, larger than <see cref="MaxFileLength"/> or has no <c>version</c> key is not an info file.</para>
/// <para>
/// A rewrite writes the canonical text above. Known keys are written in their order and in canonical form whatever form they were read in. A key that is
/// not known is written as <c>key=value</c> with its key and value trimmed and otherwise as they were read; a comment is written trimmed, in its place
/// among the unknown keys; blank lines are dropped.</para>
/// <para>
/// The file is also read when it is of format version 1 or 2, so that the repository can be upgraded (<see cref="StartUpgrade"/>). Version 1 has
/// <c>version=1</c> and <c>created</c>, and version 2 adds <c>read-compat-version=1</c> and <c>clean-compat-version=2</c>. The keys that version 3 adds
/// are not allowed in a file of an earlier version, which no library writes.</para>
/// <para>
/// A backup chain has the layout of a repository, its info file included, with files in it that the repository has deleted. The flag
/// <c>backup-chain</c> tells the two apart, and a directory that has it, or that holds the <c>chain.info</c> of a chain, is refused wherever a repository is
/// opened (see <see cref="RepoLayout.ThrowIfBackupChain"/>).</para>
/// <para>
/// A file of a newer format version is not interpreted beyond its versions: a newer library may have changed what any other key means, and the form of the
/// lines too. So it is of a newer version and not malformed whatever its other lines are, unless its <c>read-compat-version</c> says that this library reads
/// the repository: then its form is one that this library knows, and a line that has another is damage.</para>
/// <para>
/// An instance holds the content of a file and does not change. The members that change something return a new instance, which <see cref="Write"/> puts
/// on disk. The file is rewritten only on an upgrade, an attach and a detach, so nothing here is on a hot path.</para>
/// <para>
/// This type takes no lock. The caller of <see cref="Write"/> holds the repository lock, which keeps out every other writer of the file and of its temporary
/// file.</para>
/// <para>
/// <b>Open (to settle with the owner).</b> The plan names the version keys and the keys <c>upgrading</c> and <c>detaching</c>. The names <c>id</c> and
/// <c>backup-policy</c>, the value <c>true</c> of a flag, its absence for "not set", the form the repository ID is written in (a lowercase GUID with hyphens,
/// as file IDs are written) and the rules for reading are this type's choices, and are fixed once format version 3 ships.</para>
/// </remarks>
internal sealed class InfoFile
{
    /// <summary>
    /// The format version this library writes and the newest one it supports.
    /// </summary>
    public const int SupportedVersion = (int)RepoFormatVersion.Version3;

    /// <summary>
    /// The version a library must support to read files from a repository of format version 3.
    /// </summary>
    public const int ReadCompatVersion = 3;

    /// <summary>
    /// The version a library must support to clean a repository of format version 3.
    /// </summary>
    public const int CleanCompatVersion = 3;

    /// <summary>
    /// The name of the temporary file in the base directory that a rewrite writes before it renames it over the info file. Format version 2 used the same
    /// name for the same purpose, so a file it left behind is simply overwritten.
    /// </summary>
    public const string TempFileName = FileRepoPaths.InfoFileName + ".tmp";

    /// <summary>
    /// The largest info file that is read. No info file comes near it, and a larger file is not one.
    /// </summary>
    public const int MaxFileLength = 64 * 1024;

    /// <summary>
    /// The key of the format version. Every format version has it.
    /// </summary>
    public const string VersionKey = "version";

    /// <summary>
    /// The key of the version a library must support to read files from the repository. Missing, it is the format version.
    /// </summary>
    public const string ReadCompatVersionKey = "read-compat-version";

    /// <summary>
    /// The key of the version a library must support to clean the repository. Missing, it is the format version.
    /// </summary>
    public const string CleanCompatVersionKey = "clean-compat-version";

    /// <summary>
    /// The key of the time the repository was created, in UTC in the round-trip format (<c>O</c>). Every format version writes it; it is optional when read.
    /// </summary>
    public const string CreatedKey = "created";

    /// <summary>
    /// The key of the repository ID. New in format version 3, where it is required.
    /// </summary>
    public const string RepositoryIdKey = "id";

    /// <summary>
    /// The flag that says a backup policy is attached. New in format version 3.
    /// </summary>
    public const string BackupPolicyKey = "backup-policy";

    /// <summary>
    /// The flag that says an upgrade from format version 1 or 2 is under way. New in format version 3.
    /// </summary>
    public const string UpgradingKey = "upgrading";

    /// <summary>
    /// The flag that says a detach of the backup policy is under way. New in format version 3.
    /// </summary>
    public const string DetachingKey = "detaching";

    /// <summary>
    /// The flag that marks the directory as a backup chain, which is not opened as a repository. New in format version 3.
    /// </summary>
    public const string BackupChainKey = "backup-chain";

    /// <summary>
    /// The value of a flag that is set. A flag that is not set is not written.
    /// </summary>
    public const string FlagValue = "true";

    // The round-trip format, which is what format version 1 and 2 wrote for the creation time.
    private const string CreatedFormat = "O";

    // The format of a repository ID: a lowercase GUID with hyphens, as file IDs are written.
    private const string RepositoryIdFormat = "D";

    // What is trimmed around a line, a key and a value, and what starts a comment.
    private const string Blanks = " 	";
    private const char CommentChar = '#';

    private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(20);
    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly TryParseValue<int> _parseVersion = ParseVersion;
    private static readonly TryParseValue<DateTime> _parseCreated = ParseCreated;
    private static readonly TryParseValue<Guid> _parseRepositoryId = ParseRepositoryId;
    private static readonly TryParseValue<bool> _parseFlag = ParseFlag;

    private InfoFile(InfoFileVersions versions, Guid? repositoryId, DateTime? created, bool isBackupPolicyAttached, bool isUpgrading, bool isDetaching,
        bool isBackupChain, ImmutableArray<string> unknownLines)
    {
        Versions = versions;
        RepositoryId = repositoryId;
        Created = created;
        IsBackupPolicyAttached = isBackupPolicyAttached;
        IsUpgrading = isUpgrading;
        IsDetaching = isDetaching;
        IsBackupChain = isBackupChain;
        UnknownLines = unknownLines;
    }

    /// <summary>
    /// Gets the versions of the repository.
    /// </summary>
    public InfoFileVersions Versions { get; }

    /// <summary>
    /// Gets the repository ID, which is random and stays with the repository, including through a restore. It is <see langword="null"/> only in a file of
    /// format version 1 or 2, which has none.
    /// </summary>
    public Guid? RepositoryId { get; }

    /// <summary>
    /// Gets the time the repository was created, in UTC, or <see langword="null"/> if the file does not say.
    /// </summary>
    public DateTime? Created { get; }

    /// <summary>
    /// Gets a value indicating whether a backup policy is attached.
    /// </summary>
    public bool IsBackupPolicyAttached { get; }

    /// <summary>
    /// Gets a value indicating whether an upgrade from format version 1 or 2 is under way.
    /// </summary>
    public bool IsUpgrading { get; }

    /// <summary>
    /// Gets a value indicating whether a detach of the backup policy is under way.
    /// </summary>
    public bool IsDetaching { get; }

    /// <summary>
    /// Gets a value indicating whether the directory is a backup chain and not a repository.
    /// </summary>
    public bool IsBackupChain { get; }

    /// <summary>
    /// Gets the lines that this library does not know, in the order they were read, as a rewrite writes them: each key that is not known as
    /// <c>key=value</c> with its key and value trimmed, and each comment trimmed. Blank lines are not kept.
    /// </summary>
    public ImmutableArray<string> UnknownLines { get; }

    /// <summary>
    /// Creates the content of the info file of a new repository: format version 3, a new random repository ID, and the specified creation time.
    /// </summary>
    /// <param name="created">The time the repository is created, in UTC.</param>
    /// <exception cref="ArgumentException"><paramref name="created"/> is not in UTC.</exception>
    public static InfoFile CreateNew(DateTime created)
    {
        if (created.Kind is not DateTimeKind.Utc)
            throw new ArgumentException("The creation time must be in UTC.", nameof(created));

        return new InfoFile(CurrentVersions, Guid.NewGuid(), created, false, false, false, false, []);
    }

    /// <summary>
    /// Creates the content of the info file of a new backup chain on a file-system target: that of a repository of format version 3, with the flag that marks
    /// it as a chain and the ID of the repository that the chain belongs to.
    /// </summary>
    /// <param name="repositoryId">The ID of the repository.</param>
    /// <param name="created">The time the chain is created, in UTC.</param>
    /// <exception cref="ArgumentException"><paramref name="repositoryId"/> is empty, or <paramref name="created"/> is not in UTC.</exception>
    public static InfoFile CreateNewForBackupChain(Guid repositoryId, DateTime created)
    {
        if (repositoryId == Guid.Empty)
            throw new ArgumentException("The repository ID must not be empty.", nameof(repositoryId));

        if (created.Kind is not DateTimeKind.Utc)
            throw new ArgumentException("The creation time must be in UTC.", nameof(created));

        return new InfoFile(CurrentVersions, repositoryId, created, false, false, false, true, []);
    }

    /// <summary>
    /// Creates the content of the info file of a repository that was restored from a backup chain: that of a new repository, with the specified ID.
    /// </summary>
    /// <param name="repositoryId">The ID of the repository, which is that of the one that the chain belongs to if the restored one takes its place.</param>
    /// <param name="created">The time of the restore, in UTC.</param>
    /// <exception cref="ArgumentException"><paramref name="repositoryId"/> is empty, or <paramref name="created"/> is not in UTC.</exception>
    public static InfoFile CreateNewForRestore(Guid repositoryId, DateTime created)
    {
        return CreateNewForBackupChain(repositoryId, created).WithBackupChain(false);
    }

    /// <summary>
    /// Reads the info file of the repository with the specified base directory (see the remarks of <see cref="InfoFile"/> for what is accepted).
    /// </summary>
    /// <remarks>
    /// The file is read in one call and closed at once, because on Windows a rewrite cannot replace it while any handle is open on it (see
    /// <see cref="Write"/>). A temporary file that a rewrite left behind is not looked at.
    /// </remarks>
    /// <exception cref="FileNotFoundException">There is no info file.</exception>
    /// <exception cref="IOException">The file could not be read.</exception>
    public static InfoFileReadResult Read(IAbsoluteDirectoryPath baseDirectory)
    {
        var file = baseDirectory.CombineFile(FileRepoPaths.InfoFileName, PathOptions.None);
        using var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, bufferSize: 0);

        long length = stream.Length;

        if (length > MaxFileLength)
            return InfoFileReadResult.NotAnInfoFile($"The file is larger than {MaxFileLength} bytes.");

        byte[] content = new byte[length];
        stream.ReadExactly(content);

        return Parse(content);
    }

    /// <summary>
    /// Parses the content of an info file (see the remarks of <see cref="InfoFile"/> for what is accepted and what is refused).
    /// </summary>
    public static InfoFileReadResult Parse(ReadOnlySpan<byte> content)
    {
        if (content.Length > MaxFileLength)
            return InfoFileReadResult.NotAnInfoFile($"The file is larger than {MaxFileLength} bytes.");

        if (content.StartsWith(Utf8ByteOrderMark))
            content = content[Utf8ByteOrderMark.Length..];

        if (content.IsEmpty)
            return InfoFileReadResult.NotAnInfoFile("The file is empty.");

        // Text that is not valid UTF-8 is decoded with replacement characters first, so that a file that is not an info file at all is reported as such
        // and not as a malformed one.
        bool isValidUtf8 = Utf8.IsValid(content);
        string text = Encoding.UTF8.GetString(content);

        var known = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
        var unknownLines = ImmutableArray.CreateBuilder<string>();
        string? lineProblem = null;
        int lineNumber = 0;

        foreach (var range in text.AsSpan().Split('\n'))
        {
            lineNumber++;
            var rawLine = text.AsSpan(range);

            if (rawLine.EndsWith('\r'))
                rawLine = rawLine[..^1];

            var line = rawLine.Trim(Blanks);

            if (line.IsEmpty)
                continue;

            if (line[0] is CommentChar)
            {
                unknownLines.Add(line.ToString());
                continue;
            }

            int equals = line.IndexOf('=');
            var key = equals < 0 ? default : line[..equals].TrimEnd(Blanks);

            if (key.IsEmpty)
            {
                lineProblem ??= $"{DescribeLine(lineNumber, rawLine)} is not blank, a comment or key=value.";
                continue;
            }

            var value = line[(equals + 1)..].TrimStart(Blanks);
            string knownKey = key.ToString().ToLowerInvariant();

            if (IsKnownKey(knownKey))
            {
                if (!known.TryGetValue(knownKey, out var entries))
                    known.Add(knownKey, entries = []);

                entries.Add(new Entry(value.ToString(), lineNumber, rawLine.ToString()));
            }
            else
            {
                unknownLines.Add(string.Concat(key, "=", value));
            }
        }

        if (!known.ContainsKey(VersionKey))
            return InfoFileReadResult.NotAnInfoFile($"The file has no '{VersionKey}' key.");

        // Reported only once the versions have been judged.
        string? formProblem = isValidUtf8 ? lineProblem : "The file is not valid UTF-8 text.";
        string? problem;

        if (!TryGetValue(known, VersionKey, _parseVersion, "a version", out int format, out _, out problem) ||
            !TryGetCompatVersion(known, ReadCompatVersionKey, format, out int readCompat, out problem) ||
            !TryGetCompatVersion(known, CleanCompatVersionKey, format, out int cleanCompat, out problem))
        {
            return InfoFileReadResult.Malformed(formProblem ?? problem);
        }

        var versions = new InfoFileVersions(format, readCompat, cleanCompat);

        // A damaged file is never passed on as one of a newer format whose repository this library reads.
        if (format > SupportedVersion && (formProblem is null || readCompat > SupportedVersion))
            return InfoFileReadResult.NewerFormat(versions);

        if (formProblem is not null)
            return InfoFileReadResult.Malformed(formProblem);

        if (!TryGetValue(known, CreatedKey, _parseCreated, "a time with a time zone", out var created, out bool hasCreated, out problem))
            return InfoFileReadResult.Malformed(problem);

        Guid? repositoryId = null;
        bool isBackupPolicyAttached = false, isUpgrading = false, isDetaching = false, isBackupChain = false;

        if (format < SupportedVersion)
        {
            foreach (string key in (ReadOnlySpan<string>)[RepositoryIdKey, BackupPolicyKey, UpgradingKey, DetachingKey, BackupChainKey])
            {
                if (known.TryGetValue(key, out var entries))
                {
                    var entry = entries[0];
                    return InfoFileReadResult.Malformed($"{DescribeLine(entry.Line, entry.Text)}: the key '{key}' is not part of format version {format}.");
                }
            }
        }
        else
        {
            if (!TryGetValue(known, RepositoryIdKey, _parseRepositoryId, "a GUID", out var id, out bool hasId, out problem) ||
                !TryGetValue(known, BackupPolicyKey, _parseFlag, $"'{FlagValue}'", out isBackupPolicyAttached, out _, out problem) ||
                !TryGetValue(known, UpgradingKey, _parseFlag, $"'{FlagValue}'", out isUpgrading, out _, out problem) ||
                !TryGetValue(known, DetachingKey, _parseFlag, $"'{FlagValue}'", out isDetaching, out _, out problem) ||
                !TryGetValue(known, BackupChainKey, _parseFlag, $"'{FlagValue}'", out isBackupChain, out _, out problem))
            {
                return InfoFileReadResult.Malformed(problem);
            }

            if (!hasId)
                return InfoFileReadResult.Malformed($"The file has no '{RepositoryIdKey}' key.");

            repositoryId = id;
        }

        return InfoFileReadResult.Valid(new InfoFile(versions, repositoryId, hasCreated ? created : null, isBackupPolicyAttached, isUpgrading, isDetaching,
            isBackupChain, unknownLines.DrainToImmutable()));
    }

    /// <summary>
    /// Returns the content of the info file of format version 3 that an upgrade writes first: a new random repository ID, the <see cref="IsUpgrading"/>
    /// flag, and the creation time and every key not known carried over from this file of format version 1 or 2.
    /// </summary>
    /// <remarks>
    /// Once the file it returns is written, no library of format version 2 opens the repository. Clearing the flag with
    /// <see cref="WithUpgrading(bool)"/> ends the upgrade.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The file is already of format version 3.</exception>
    public InfoFile StartUpgrade()
    {
        if (Versions.Format >= SupportedVersion)
            throw new InvalidOperationException($"The info file is already of format version {Versions.Format}.");

        return new InfoFile(CurrentVersions, Guid.NewGuid(), Created, false, true, false, false, UnknownLines);
    }

    /// <summary>
    /// Returns the content with the flag that says an upgrade is under way set or cleared.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file is not of format version 3.</exception>
    public InfoFile WithUpgrading(bool value)
    {
        ThrowIfNotCurrent();
        return new InfoFile(Versions, RepositoryId, Created, IsBackupPolicyAttached, value, IsDetaching, IsBackupChain, UnknownLines);
    }

    /// <summary>
    /// Returns the content with the flag that says a detach is under way set or cleared.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file is not of format version 3.</exception>
    public InfoFile WithDetaching(bool value)
    {
        ThrowIfNotCurrent();
        return new InfoFile(Versions, RepositoryId, Created, IsBackupPolicyAttached, IsUpgrading, value, IsBackupChain, UnknownLines);
    }

    /// <summary>
    /// Returns the content with the flag that says a backup policy is attached set or cleared.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file is not of format version 3.</exception>
    public InfoFile WithBackupPolicyAttached(bool value)
    {
        ThrowIfNotCurrent();
        return new InfoFile(Versions, RepositoryId, Created, value, IsUpgrading, IsDetaching, IsBackupChain, UnknownLines);
    }

    /// <summary>
    /// Returns the content with the flag that marks the directory as a backup chain set or cleared.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file is not of format version 3.</exception>
    public InfoFile WithBackupChain(bool value)
    {
        ThrowIfNotCurrent();
        return new InfoFile(Versions, RepositoryId, Created, IsBackupPolicyAttached, IsUpgrading, IsDetaching, value, UnknownLines);
    }

    /// <summary>
    /// Returns the text of the file as <see cref="Write"/> writes it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file is not of format version 3. A file of an earlier version is never written by this type.
    /// </exception>
    public string GetText()
    {
        ThrowIfNotCurrent();

        var text = new StringBuilder();

        AppendLine(text, VersionKey, Versions.Format.ToString(CultureInfo.InvariantCulture));
        AppendLine(text, ReadCompatVersionKey, Versions.ReadCompat.ToString(CultureInfo.InvariantCulture));
        AppendLine(text, CleanCompatVersionKey, Versions.CleanCompat.ToString(CultureInfo.InvariantCulture));

        // Before the ID, without which the file is none (see the remarks of the type).
        if (IsBackupChain)
            AppendLine(text, BackupChainKey, FlagValue);

        AppendLine(text, RepositoryIdKey, RepositoryId.GetValueOrDefault().ToString(RepositoryIdFormat));

        if (Created is { } created)
            AppendLine(text, CreatedKey, created.ToString(CreatedFormat, CultureInfo.InvariantCulture));

        if (IsBackupPolicyAttached)
            AppendLine(text, BackupPolicyKey, FlagValue);

        if (IsUpgrading)
            AppendLine(text, UpgradingKey, FlagValue);

        if (IsDetaching)
            AppendLine(text, DetachingKey, FlagValue);

        foreach (string line in UnknownLines)
            text.Append(line).Append('\n');

        return text.ToString();
    }

    /// <summary>
    /// MUST BE CALLED WHILE HOLDING THE REPOSITORY LOCK. Writes the file into the base directory of a repository, durably and in one step: a crash leaves
    /// either the old file or the new one, never a part of one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The content is written to <see cref="TempFileName"/>, which is created or truncated, and flushed. The temporary file is then renamed over the info
    /// file and the base directory is flushed, so that the rename is durable when this returns. The same call creates the info file of a new repository.</para>
    /// <para>
    /// A crash before the rename leaves the old info file and a temporary file. Reading never looks at the temporary file, and the next rewrite overwrites
    /// it.</para>
    /// <para>
    /// On Windows the rename fails with an access error while any other handle is open on the info file, even one that shares deletion, such as that of a
    /// read-only instance reading it as it opens. The info file is then unchanged, and the caller tries again for as long as it waits for access to the
    /// repository.</para>
    /// <para>
    /// A caller that has to confirm ownership between the two steps makes them itself (see <see cref="WriteTemporary"/> and <see cref="MoveIntoPlace"/>).</para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The file is not of format version 3.</exception>
    /// <exception cref="IOException">The file could not be written, flushed or renamed (including <see cref="UnauthorizedIOAccessException"/> on Windows
    /// while a reader has the info file open). The info file is then the old one or the new one; the temporary file is deleted if it can be.</exception>
    public void Write(IAbsoluteDirectoryPath baseDirectory)
    {
        WriteTemporary(baseDirectory);
        MoveIntoPlace(baseDirectory);
    }

    /// <summary>
    /// MUST BE CALLED WHILE HOLDING THE REPOSITORY LOCK. Makes the first step of <see cref="Write"/>: writes the content to the temporary file and flushes
    /// it. The info file is as it was.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file is not of format version 3.</exception>
    /// <exception cref="IOException">The temporary file could not be written or flushed. It is deleted if it can be.</exception>
    public void WriteTemporary(IAbsoluteDirectoryPath baseDirectory)
    {
        byte[] content = _utf8.GetBytes(GetText());
        var tempFile = baseDirectory.CombineFile(TempFileName, PathOptions.None);

        try
        {
            using var stream = tempFile.OpenStream(FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0);
            stream.Write(content);

            // Flushed before the rename, so that a power loss cannot leave the info file renamed but empty.
            DurableIO.FlushFile(stream);
        }
        catch
        {
            tempFile.TryDelete(out _);
            throw;
        }
    }

    /// <summary>
    /// MUST BE CALLED WHILE HOLDING THE REPOSITORY LOCK. Makes the second step of <see cref="Write"/>: renames the temporary file that
    /// <see cref="WriteTemporary"/> has written over the info file, and flushes the base directory.
    /// </summary>
    /// <param name="baseDirectory">The base directory of the repository.</param>
    /// <param name="movedHook">The test hook that is called after the rename, before the directory is flushed; <see langword="null"/> in all production
    /// use.</param>
    /// <param name="accessWait">How long the rename alone is tried again, which fails on Windows while somebody has one of the two files open, such as a virus
    /// scanner. By default it is not.</param>
    /// <exception cref="IOException">The file could not be renamed, and the info file is the old one; or the directory could not be flushed, and it is the new
    /// one. The temporary file is deleted if it can be.</exception>
    public static void MoveIntoPlace(IAbsoluteDirectoryPath baseDirectory, Action? movedHook = null, TimeSpan accessWait = default)
    {
        var file = baseDirectory.CombineFile(FileRepoPaths.InfoFileName, PathOptions.None);
        var tempFile = baseDirectory.CombineFile(TempFileName, PathOptions.None);

        try
        {
            var retry = RetryTimer.Start(accessWait, MoveRetryDelay);

            while (true)
            {
                try
                {
                    tempFile.MoveTo(file, overwrite: true);
                    break;
                }
                catch (IOException)
                {
                    if (!retry.TryWait(CancellationToken.None))
                        throw;
                }
            }

            movedHook?.Invoke();
            DurableIO.FlushDirectory(baseDirectory);
        }
        catch
        {
            tempFile.TryDelete(out _);
            throw;
        }
    }

    private static ReadOnlySpan<byte> Utf8ByteOrderMark => [0xEF, 0xBB, 0xBF];

    private static InfoFileVersions CurrentVersions => new(SupportedVersion, ReadCompatVersion, CleanCompatVersion);

    private static void AppendLine(StringBuilder text, string key, string value) => text.Append(key).Append('=').Append(value).Append('\n');

    private static bool IsKnownKey(string key) => key is VersionKey or ReadCompatVersionKey or CleanCompatVersionKey or CreatedKey or RepositoryIdKey
        or BackupPolicyKey or UpgradingKey or DetachingKey or BackupChainKey;

    // "Line 4 ('id=xyz')", with a long line cut short, for the problems that a line causes.
    private static string DescribeLine(int lineNumber, ReadOnlySpan<char> text)
    {
        const int MaxQuoted = 80;
        return text.Length <= MaxQuoted ? $"Line {lineNumber} ('{text}')" : $"Line {lineNumber} ('{text[..MaxQuoted]}...')";
    }

    // Gets the value of a known key. Every line of the key has to hold a valid value, and all of them the same one: a key that appears twice with the same
    // meaning is accepted, which is what copying a line by hand most often leaves.
    private static bool TryGetValue<T>(Dictionary<string, List<Entry>> known, string key, TryParseValue<T> parse, string expected, out T value, out bool isPresent,
        [NotNullWhen(false)] out string? problem)
    {
        value = default!;
        problem = null;
        isPresent = known.TryGetValue(key, out var entries);

        if (!isPresent)
            return true;

        for (int i = 0; i < entries!.Count; i++)
        {
            var entry = entries[i];

            if (!parse(entry.Value, out var parsed))
            {
                problem = $"{DescribeLine(entry.Line, entry.Text)}: the value of '{key}' is not {expected}.";
                return false;
            }

            if (i is 0)
            {
                value = parsed;
            }
            else if (!EqualityComparer<T>.Default.Equals(parsed, value))
            {
                problem = $"{DescribeLine(entry.Line, entry.Text)}: the key '{key}' appears again with a different value.";
                return false;
            }
        }

        return true;
    }

    // A compatibility version that is missing is the format version, as in every earlier format, and is never greater than it.
    private static bool TryGetCompatVersion(Dictionary<string, List<Entry>> known, string key, int format, out int version, [NotNullWhen(false)] out string? problem)
    {
        if (!TryGetValue(known, key, _parseVersion, "a version", out version, out bool isPresent, out problem))
            return false;

        if (!isPresent)
        {
            version = format;
            return true;
        }

        if (version > format)
        {
            var entry = known[key][0];
            problem = $"{DescribeLine(entry.Line, entry.Text)}: the value of '{key}' is greater than the format version {format}.";
            return false;
        }

        return true;
    }

    // A positive whole number in decimal. A sign and leading zeros are accepted: "+03" can only mean 3.
    private static bool ParseVersion(string value, out int version)
    {
        return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out version) && version > 0;
    }

    // Any time that names its time zone, either as Z or as an offset, so that it is one instant whatever the machine's zone: the round-trip format and other
    // ISO 8601 forms with any number of decimals, and the other forms the invariant culture parses. A time without a zone could be any of 24 hours and is
    // refused. The time is kept in UTC and written back in the round-trip format.
    private static bool ParseCreated(string value, out DateTime created)
    {
        created = default;

        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) || parsed.Kind is DateTimeKind.Unspecified ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
        {
            return false;
        }

        created = instant.UtcDateTime;
        return true;
    }

    // Any form of GUID that the GUID parser reads, in either case, except the empty GUID. It is written back as a lowercase GUID with hyphens.
    private static bool ParseRepositoryId(string value, out Guid id) => Guid.TryParse(value, CultureInfo.InvariantCulture, out id) && id != Guid.Empty;

    // The flag value in any case. Any other value, "false" included, is refused: a flag that is not set has no line.
    private static bool ParseFlag(string value, out bool isSet)
    {
        isSet = string.Equals(value, FlagValue, StringComparison.OrdinalIgnoreCase);
        return isSet;
    }

    private void ThrowIfNotCurrent()
    {
        if (Versions.Format is not SupportedVersion)
            throw new InvalidOperationException($"The info file is of format version {Versions.Format}, which this library does not write.");
    }

    private delegate bool TryParseValue<T>(string value, out T result);

    // A line of a known key: its value, trimmed, its number from 1, and its text for a problem to quote.
    private readonly record struct Entry(string Value, int Line, string Text);
}
