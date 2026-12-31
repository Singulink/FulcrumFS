using System.Globalization;
using System.Text;
using Singulink.Collections;

namespace FulcrumFS.Backup;

/// <summary>
/// Builds the canonical content of a <c>key=value</c> file of the backup, which <see cref="BackupKeyReader"/> reads: UTF-8 without a byte order mark, one
/// <c>key=value</c> line for each key, each ended by a line feed, the version first and the lines that are not known last, before the checksum if the file has
/// one (see <see cref="BackupKeyReader.ChecksumKey"/>).
/// </summary>
/// <remarks>
/// This only builds the content. Whoever puts a file on disk replaces the old one in one step, as <see cref="InfoFile.Write"/> does.
/// </remarks>
internal readonly struct BackupKeyWriter
{
    private readonly StringBuilder _text;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupKeyWriter"/> struct and writes the version.
    /// </summary>
    /// <param name="version">The version of the file's format.</param>
    /// <param name="requiredKeys">The keys that a library must know to read the file. Nothing is written if there are none.</param>
    public BackupKeyWriter(int version, EquatableArray<string> requiredKeys)
    {
        _text = new StringBuilder();
        Write(BackupKeyReader.VersionKey, BackupKeyValues.ToText(version));

        if (!requiredKeys.IsEmpty)
            Write(BackupKeyReader.RequiresKey, string.Join(BackupKeyValues.ListSeparator, requiredKeys));
    }

    /// <summary>
    /// Writes a key.
    /// </summary>
    public void Write(string key, string value) => _text.Append(key).Append('=').Append(value).Append('\n');

    /// <summary>
    /// Returns the last line of a file that has a checksum, with its line feed.
    /// </summary>
    /// <param name="checksum">The CRC-32C of every byte before the line.</param>
    public static byte[] GetChecksumLine(uint checksum)
    {
        return Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{BackupKeyReader.ChecksumKey}={checksum:x8}\n"));
    }

    /// <summary>
    /// Writes the lines that are not known and returns the content.
    /// </summary>
    /// <param name="unknownLines">The lines.</param>
    /// <param name="hasChecksum"><see langword="true"/> to end the file with its checksum.</param>
    /// <exception cref="InvalidOperationException">The content is larger than <see cref="BackupKeyReader.MaxFileLength"/>, which no reader accepts.
    /// </exception>
    public byte[] Complete(EquatableArray<string> unknownLines, bool hasChecksum = false)
    {
        foreach (string line in unknownLines)
            _text.Append(line).Append('\n');

        byte[] content = Encoding.UTF8.GetBytes(_text.ToString());

        if (hasChecksum)
            content = [.. content, .. GetChecksumLine(Crc32C.Compute(content))];

        if (content.Length > BackupKeyReader.MaxFileLength)
            throw new InvalidOperationException($"The content of the file is larger than {BackupKeyReader.MaxFileLength} bytes, which no reader accepts.");

        return content;
    }
}
