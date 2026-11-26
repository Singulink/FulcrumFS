namespace FulcrumFS.Journal;

/// <summary>
/// Reads the lines of a record, which is the content of a lost file or a waiting file, without allocating.
/// </summary>
/// <remarks>
/// <para>
/// Creating the reader inspects the whole content once, so that <see cref="IsDamaged"/>, <see cref="HasTornTail"/>, <see cref="CompleteLength"/> and
/// <see cref="LineCount"/> are known before any line is acted on. The lines are then read with <see cref="MoveNext"/>, or in a <see langword="foreach"/>.
/// </para>
/// <para>
/// Bytes after the last complete line are a torn tail and are ignored when they are what a write cut short by a crash leaves: the start of a header or a
/// line with no line feed, zero bytes, or both. The operation that was writing them never returned to its caller. Any other malformed content makes the
/// record damaged, and its well-formed lines are then salvaged one by one, wherever they are.</para>
/// </remarks>
internal ref struct JournalRecordReader
{
    private readonly ReadOnlySpan<byte> _content;
    private int _position;
    private JournalLine _current;

    /// <summary>
    /// Initializes a new instance of the <see cref="JournalRecordReader"/> struct and inspects the content.
    /// </summary>
    public JournalRecordReader(ReadOnlySpan<byte> content)
    {
        _content = content;

        var header = JournalRecordFormat.Header;

        if (!content.StartsWith(header))
        {
            // A record with an incomplete header and no complete line is empty.
            if (JournalRecordFormat.IsTornTail(content, header))
                HasTornTail = content.Length > 0;
            else
                IsDamaged = true;
        }
        else
        {
            int offset = header.Length;

            while (offset < content.Length)
            {
                var remaining = content[offset..];
                int lineLength = GetLineLength(remaining[0]);

                if (remaining.Length >= lineLength && JournalRecordFormat.TryParseLine(remaining[..lineLength], out _))
                {
                    LineCount++;
                    offset += lineLength;
                    continue;
                }

                if (JournalRecordFormat.IsTornTail(remaining, default))
                    HasTornTail = true;
                else
                    IsDamaged = true;

                break;
            }

            CompleteLength = offset;
        }

        if (IsDamaged)
        {
            // The framing cannot be trusted, so the lines are whatever is well formed between two line feeds.
            HasTornTail = false;
            CompleteLength = 0;
            LineCount = 0;

            while (MoveNext())
                LineCount++;
        }

        _position = IsDamaged ? 0 : Math.Min(header.Length, content.Length);
    }

    /// <summary>
    /// Gets a value indicating whether the record holds malformed content that a write cut short by a crash cannot explain. A damaged record that is still
    /// open is rolled back from its well-formed lines, and the well-formed lines of any other damaged record are treated as those of a lost record.
    /// </summary>
    public bool IsDamaged { get; }

    /// <summary>
    /// Gets a value indicating whether bytes follow the last complete line: an incomplete header or line, or zero bytes. They are ignored.
    /// </summary>
    public bool HasTornTail { get; }

    /// <summary>
    /// Gets the length of the content up to and including its last complete line, or zero if the header is not complete. Zero for a damaged record.
    /// </summary>
    public int CompleteLength { get; }

    /// <summary>
    /// Gets the number of lines the reader returns: the complete lines, or for a damaged record the lines that can be salvaged.
    /// </summary>
    public int LineCount { get; }

    /// <summary>
    /// Gets the line that the last call to <see cref="MoveNext"/> read.
    /// </summary>
    public readonly JournalLine Current => _current;

    /// <summary>
    /// Returns the reader itself, so that it can be used in a <see langword="foreach"/>.
    /// </summary>
    public readonly JournalRecordReader GetEnumerator() => this;

    /// <summary>
    /// Reads the next line.
    /// </summary>
    public bool MoveNext()
    {
        if (IsDamaged)
            return MoveNextSalvaged();

        if (_position >= CompleteLength)
            return false;

        int lineLength = GetLineLength(_content[_position]);

        // The inspection found every line up to the complete length well formed.
        JournalRecordFormat.TryParseLine(_content.Slice(_position, lineLength), out _current);
        _position += lineLength;
        return true;
    }

    private static int GetLineLength(byte kind)
    {
        return JournalRecordFormat.IsKind(kind) ? JournalRecordFormat.GetLineLength((JournalLineKind)kind) : JournalRecordFormat.ShortLineLength;
    }

    private bool MoveNextSalvaged()
    {
        while (_position < _content.Length)
        {
            var remaining = _content[_position..];
            int lineFeedIndex = remaining.IndexOf(JournalRecordFormat.LineFeed);

            if (lineFeedIndex < 0)
            {
                _position = _content.Length;
                return false;
            }

            _position += lineFeedIndex + 1;

            if (JournalRecordFormat.TryParseLine(remaining[..(lineFeedIndex + 1)], out _current))
                return true;
        }

        return false;
    }
}
