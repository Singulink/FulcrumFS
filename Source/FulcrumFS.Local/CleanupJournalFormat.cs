using System.Globalization;
using System.Text;

namespace FulcrumFS;

/// <summary>
/// The on-disk format of a delete journal of format version 2: the file of the cleanup directory in which a transaction of that format records the files
/// it deletes, staged as <c>{journalId}.staged</c> and committed as <c>{journalId}.journal</c> (see <see cref="CleanupDirectoryFormat"/>). Format version 3
/// reads it to upgrade a repository (see <see cref="RepoUpgrade"/>); format version 2 writes and reads it.
/// </summary>
/// <remarks>
/// <para>
/// A journal is a text file (ASCII, LF line endings):</para>
/// <code>
/// FULCRUMFS DELETE JOURNAL 1
/// {file ID, 36 characters, lowercase D format}     (N lines, N >= 1)
/// END {N as decimal} {CRC-32 of the N ID lines including their line feeds, as 8 lowercase hex digits}
/// </code>
/// <para>
/// Parsing is strict so that a journal torn by a crash or damaged on disk (truncated, a zeroed block, a changed character) is never taken for a valid
/// one.</para>
/// </remarks>
internal static class CleanupJournalFormat
{
    // 36 characters of the ID plus the line feed.
    private const int IdLineLength = 37;

    private static ReadOnlySpan<byte> HeaderLine => "FULCRUMFS DELETE JOURNAL 1\n"u8;

    private static ReadOnlySpan<byte> EndLinePrefix => "END "u8;

    /// <summary>
    /// Formats the content of a delete journal listing the specified files, in their enumeration order.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="fileIds"/> is empty.</exception>
    public static byte[] Format(IReadOnlyCollection<FileId> fileIds)
    {
        if (fileIds.Count is 0)
            throw new ArgumentException("A delete journal must list at least one file.", nameof(fileIds));

        byte[] idLines = new byte[IdLineLength * fileIds.Count];
        int position = 0;

        foreach (var fileId in fileIds)
        {
            Encoding.ASCII.GetBytes(fileId.ToString(), idLines.AsSpan(position, IdLineLength - 1));
            idLines[position + IdLineLength - 1] = (byte)'\n';
            position += IdLineLength;
        }

        byte[] endLine = Encoding.ASCII.GetBytes(GetEndLine(fileIds.Count, Crc32.Compute(idLines)));
        byte[] content = new byte[HeaderLine.Length + idLines.Length + endLine.Length];

        HeaderLine.CopyTo(content);
        idLines.CopyTo(content, HeaderLine.Length);
        endLine.CopyTo(content, HeaderLine.Length + idLines.Length);

        return content;
    }

    /// <summary>
    /// Parses and strictly validates the content of a delete journal. Returns <see langword="false"/> for anything other than exactly the header line, one
    /// or more ID lines and an END line whose count and checksum match them, with nothing after its line feed. An empty content is torn.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> content, [NotNullWhen(true)] out IReadOnlyList<FileId>? fileIds)
    {
        fileIds = null;

        if (!content.StartsWith(HeaderLine))
            return false;

        var body = content[HeaderLine.Length..];
        var ids = new List<FileId>();
        int idLinesLength = 0;

        // Every ID line has the same length and no file ID starts with "END ", so the ID lines run up to the first line that does. Anything else is torn.
        while (!body[idLinesLength..].StartsWith(EndLinePrefix))
        {
            var line = body[idLinesLength..];

            if (line.Length < IdLineLength || line[IdLineLength - 1] is not (byte)'\n')
                return false;

            if (!TryParseFileId(line[..(IdLineLength - 1)], out var fileId))
                return false;

            ids.Add(fileId);
            idLinesLength += IdLineLength;
        }

        if (ids.Count is 0)
            return false;

        // Comparing the rest with the exact expected END line checks the count, the checksum and the final line feed, and that nothing follows it, which
        // together fix the total length at the header plus 37 bytes per ID plus the END line.
        byte[] expectedEndLine = Encoding.ASCII.GetBytes(GetEndLine(ids.Count, Crc32.Compute(body[..idLinesLength])));

        if (!body[idLinesLength..].SequenceEqual(expectedEndLine))
            return false;

        fileIds = ids;
        return true;
    }

    private static bool TryParseFileId(ReadOnlySpan<byte> idChars, [NotNullWhen(true)] out FileId? fileId)
    {
        // A non-ASCII byte decodes to '?', which fails to parse. Journals are written in lowercase, so an uppercase ID is damage even though it would name the
        // same file; TryParseUnsafe rejects it.
        return FileId.TryParseUnsafe(Encoding.ASCII.GetString(idChars), out fileId);
    }

    private static string GetEndLine(int count, uint crc) => string.Create(CultureInfo.InvariantCulture, $"END {count} {crc:x8}\n");
}
