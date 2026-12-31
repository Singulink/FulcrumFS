using System.Collections.Immutable;
using System.Text;
using System.Text.Unicode;
using Singulink.Collections;

namespace FulcrumFS.Backup;

/// <summary>
/// Reads the lines of a <c>key=value</c> file of the backup: the policy, the last number, a cursor, a base file and a chain's <c>chain.info</c>.
/// </summary>
/// <remarks>
/// <para>
/// The rules are those of the info file (see the remarks of <see cref="InfoFile"/>), tolerant in form and strict in meaning. Accepted: either line ending, a
/// byte order mark, blank lines, <c>#</c> comments, spaces and tabs around keys and values, known keys in any case, a known key that is repeated with the same
/// meaning, and keys that are not known, which are kept (<see cref="GetUnknownLines"/>). Refused, with the line named: a line that is none of those, and a
/// known key with a value that cannot be right or that is repeated with another meaning.</para>
/// <para>
/// <b>Every file has a <see cref="VersionKey"/> key.</b> A file of a newer version than its reader supports is not interpreted beyond that, so it is reported
/// as one whatever the form of its other lines.</para>
/// <para>
/// <b>The policy and <c>chain.info</c> can have a <see cref="RequiresKey"/> key as well,</b> a list of names of keys separated by commas (decision 82). A
/// library that does not know one of them refuses the file. Every other key that it does not know is harmless to it. No version writes the key yet.</para>
/// <para>
/// <b>What a later version has to know before it adds something:</b></para>
/// <list type="bullet">
/// <item>In the cursor, the base file and the last number a <see cref="RequiresKey"/> key means nothing: it is carried over like any key that is not known. A
/// key that changes what the others mean needs a new version of the file there.</item>
/// <item>The key names keys and not values. A new value of a key that is known already (another <c>content</c>) is reported as damage by the versions before
/// it, unless its writer also makes up a key and lists that one in <see cref="RequiresKey"/>.</item>
/// </list>
/// <para>
/// <b><c>chain.info</c> ends with a <see cref="ChecksumKey"/> key,</b> which must be the last line and there once. Its value is the CRC-32C of every byte
/// before that line, a byte order mark included, as eight lowercase hex digits: the same as in the trailer of a change set (see
/// <see cref="BackupLineFormat"/>). The line has exactly the form in which it is written, its line feed included, and nothing follows it, so no part of a file
/// reads as a whole one. The tolerance in form above is of no use to a person who changes such a file by hand, who would have to compute the checksum
/// too. In a file whose reader does not ask for the checksum the key is one that is not known.</para>
/// <para>
/// The first problem is the one that is kept. A caller asks for every value that it needs and looks at <see cref="IsRefused"/> once, before it uses them: a
/// value that could not be read is the default value.</para>
/// </remarks>
internal sealed class BackupKeyReader
{
    /// <summary>
    /// The largest file that is read. No file of this kind comes near it.
    /// </summary>
    public const int MaxFileLength = 64 * 1024;

    /// <summary>
    /// The key of the version of the file's format.
    /// </summary>
    public const string VersionKey = "version";

    /// <summary>
    /// The key that lists the keys a library must know to read the file.
    /// </summary>
    public const string RequiresKey = "requires";

    /// <summary>
    /// The key of the checksum of everything before it, which is the last line of a file that has one.
    /// </summary>
    public const string ChecksumKey = "crc32c";

    // What is trimmed around a line, a key and a value, and what starts a comment.
    private const string Blanks = " \t";
    private const char CommentChar = '#';

    private readonly Dictionary<string, List<Entry>> _known = new(StringComparer.Ordinal);
    private readonly ImmutableArray<string>.Builder _unknownLines = ImmutableArray.CreateBuilder<string>();
    private readonly string[] _knownKeys;

    private BackupFileReadStatus _status;
    private string? _problem;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupKeyReader"/> class and reads the lines and the version of a file.
    /// </summary>
    /// <param name="content">The content of the file.</param>
    /// <param name="supportedVersion">The newest version of the file's format that the caller reads.</param>
    /// <param name="knownKeys">The keys the caller knows, in lower case, without <see cref="VersionKey"/>. With <see cref="RequiresKey"/> among them, the
    /// file can list keys that must be known. With <see cref="ChecksumKey"/> among them, the file must end with its checksum.</param>
    public BackupKeyReader(ReadOnlySpan<byte> content, int supportedVersion, params string[] knownKeys)
    {
        _knownKeys = knownKeys;

        if (content.Length > MaxFileLength)
        {
            Refuse($"The file is larger than {MaxFileLength} bytes.");
            return;
        }

        var text = content.StartsWith("\uFEFF"u8) ? content["\uFEFF"u8.Length..] : content;

        // Text that is not valid is decoded with replacement characters, for the version to be judged before anything else is.
        string? problem = ReadLines(Encoding.UTF8.GetString(text));

        if (!Utf8.IsValid(text))
            problem = "The file is not valid UTF-8 text.";

        if (TryGet<int>(VersionKey, BackupKeyValues.TryParseVersion, "a version", out int version) && version > supportedVersion)
            Refuse($"The file has version {version}, which is newer than this version of FulcrumFS supports ({supportedVersion}).", isSupported: false);

        if (problem is not null)
            Refuse(problem);

        if (!HasKey(VersionKey))
            Refuse($"The file has no '{VersionKey}' key.");

        if (IsKnownKey(ChecksumKey))
            CheckChecksum(content);

        RequiredKeys = GetRequiredKeys();
    }

    /// <summary>
    /// A parser of the value of a key.
    /// </summary>
    public delegate bool TryParseValue<T>(string s, out T value);

    /// <summary>
    /// Gets a value indicating whether the file is refused.
    /// </summary>
    public bool IsRefused => _problem is not null;

    /// <summary>
    /// Gets the names in the <see cref="RequiresKey"/> key, in lower case, all of which are known. Empty if the file does not have the key.
    /// </summary>
    public EquatableArray<string> RequiredKeys { get; } = [];

    /// <summary>
    /// Returns <see langword="true"/> if the file has the key.
    /// </summary>
    public bool HasKey(string key) => _known.ContainsKey(key);

    /// <summary>
    /// Returns the value of a key that the file must have.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="parse">The parser of the value.</param>
    /// <param name="expected">What the value has to be, for the problem: "a GUID".</param>
    public T GetRequired<T>(string key, TryParseValue<T> parse, string expected)
    {
        if (!TryGet(key, parse, expected, out var value) && !IsRefused)
            Refuse($"The file has no '{key}' key.");

        return value;
    }

    /// <summary>
    /// Returns the value of a key that the file can have, or <see langword="null"/> if it does not.
    /// </summary>
    public T? GetOptional<T>(string key, TryParseValue<T> parse, string expected) where T : struct
    {
        return TryGet(key, parse, expected, out var value) ? value : null;
    }

    /// <summary>
    /// Returns the values of a key that the file can have and that lists some, or none if it does not have it.
    /// </summary>
    public EquatableArray<T> GetOptionalList<T>(string key, TryParseValue<EquatableArray<T>> parse, string expected)
    {
        return TryGet(key, parse, expected, out var values) ? values : [];
    }

    /// <summary>
    /// Returns the lines that are not known, in the order they were read, as a rewrite writes them: a key and its value trimmed, and a comment trimmed.
    /// </summary>
    public EquatableArray<string> GetUnknownLines() => EquatableArray.Create(_unknownLines.ToImmutable());

    /// <summary>
    /// Refuses the file as malformed, unless it is refused already.
    /// </summary>
    public void Refuse(string problem) => Refuse(problem, isSupported: true);

    /// <summary>
    /// Creates the result of a file that is refused.
    /// </summary>
    public BackupFileReadResult<T> GetRefusal<T>() where T : class => BackupFileReadResult<T>.Refused(_status, _problem!);

    // "Line 4 ('id=xyz')", with a long line cut short, for the problems that a line causes.
    private static string DescribeLine(int lineNumber, ReadOnlySpan<char> text)
    {
        const int MaxQuoted = 80;
        return text.Length <= MaxQuoted ? $"Line {lineNumber} ('{text}')" : $"Line {lineNumber} ('{text[..MaxQuoted]}...')";
    }

    private void Refuse(string problem, bool isSupported)
    {
        if (IsRefused)
            return;

        _problem = problem;
        _status = isSupported ? BackupFileReadStatus.Malformed : BackupFileReadStatus.NotSupported;
    }

    // Reads the lines and returns what is wrong with the first that is none of those a file can have, or null if there is no such line.
    private string? ReadLines(ReadOnlySpan<char> text)
    {
        string? problem = null;
        int lineNumber = 0;

        foreach (var range in text.Split('\n'))
        {
            lineNumber++;
            var rawLine = text[range];

            if (rawLine.EndsWith('\r'))
                rawLine = rawLine[..^1];

            var line = rawLine.Trim(Blanks);

            if (line.IsEmpty)
                continue;

            if (line[0] is CommentChar)
            {
                _unknownLines.Add(line.ToString());
                continue;
            }

            int equals = line.IndexOf('=');
            var key = equals < 0 ? default : line[..equals].TrimEnd(Blanks);

            if (key.IsEmpty)
            {
                problem ??= $"{DescribeLine(lineNumber, rawLine)} is not blank, a comment or key=value.";
                continue;
            }

            var value = line[(equals + 1)..].TrimStart(Blanks);
            string knownKey = key.ToString().ToLowerInvariant();

            if (IsKnownKey(knownKey))
            {
                if (!_known.TryGetValue(knownKey, out var entries))
                    _known.Add(knownKey, entries = []);

                entries.Add(new Entry(value.ToString(), lineNumber, rawLine.ToString()));
            }
            else
            {
                _unknownLines.Add(string.Concat(key, "=", value));
            }
        }

        return problem;
    }

    // Makes sure that the file ends with exactly the line of the checksum that a writer gives for what is before it, and has the key nowhere else.
    private void CheckChecksum(ReadOnlySpan<byte> content)
    {
        if (!_known.TryGetValue(ChecksumKey, out var entries))
        {
            Refuse($"The file has no '{ChecksumKey}' key.");
            return;
        }

        if (entries.Count > 1)
        {
            Refuse($"{DescribeLine(entries[1].Line, entries[1].Text)}: the key '{ChecksumKey}' appears again.");
            return;
        }

        int start = content.TrimEnd((byte)'\n').LastIndexOf((byte)'\n') + 1;
        uint checksum = Crc32C.Compute(content[..start]);

        if (!content[start..].SequenceEqual(BackupKeyWriter.GetChecksumLine(checksum)))
        {
            Refuse($"The file does not end with the '{ChecksumKey}' key and the checksum of what is before it, which is {checksum:x8} up to the last line.");
        }
    }

    private EquatableArray<string> GetRequiredKeys()
    {
        if (!TryGet<EquatableArray<string>>(RequiresKey, BackupKeyValues.TryParseNames, "a list of keys", out var names))
            return [];

        foreach (string name in names)
        {
            if (!IsKnownKey(name))
                Refuse($"The file requires the key '{name}', which this version of FulcrumFS does not know.", isSupported: false);
        }

        return names;
    }

    private bool IsKnownKey(string key) => key is VersionKey || _knownKeys.AsSpan().Contains(key);

    // Gets the value of a known key. Every line of the key has to hold a valid value, and all of them the same one: a key that appears twice with the same
    // meaning is accepted, which is what copying a line by hand most often leaves. Returns false if the key is not there or the file is refused.
    private bool TryGet<T>(string key, TryParseValue<T> parse, string expected, out T value)
    {
        value = default!;

        if (IsRefused || !_known.TryGetValue(key, out var entries))
            return false;

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];

            if (!parse(entry.Value, out var parsed))
            {
                Refuse($"{DescribeLine(entry.Line, entry.Text)}: the value of '{key}' is not {expected}.");
                return false;
            }

            if (i is 0)
            {
                value = parsed;
            }
            else if (!EqualityComparer<T>.Default.Equals(parsed, value))
            {
                Refuse($"{DescribeLine(entry.Line, entry.Text)}: the key '{key}' appears again with a different value.");
                return false;
            }
        }

        return true;
    }

    // A line of a known key: its value, trimmed, its number from 1, and its text for a problem to quote.
    private readonly record struct Entry(string Value, int Line, string Text);
}
