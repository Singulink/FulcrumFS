namespace FulcrumFS.Journal;

/// <summary>
/// What the first pass of a <see cref="JournalReader"/> keeps of one transaction: its state, the time of the line that gave it, and whether it was
/// lost before it committed. It is the one small entry per transaction that a reading holds in memory.
/// </summary>
/// <remarks>
/// <para>
/// <b>The legal changes</b> are: not staged to <c>S</c>, <c>U</c> or <c>L</c>; <c>S</c> to <c>C</c>, <c>U</c>, <c>B</c> or <c>L</c>; <c>U</c> to
/// <c>E</c>; and <c>L</c> to <c>C</c>. A state line that is not a legal change from the state before it is ignored, and so is a repeated one. An
/// <c>L</c> with no <c>S</c> before it is legal: it is written for a transaction whose <c>S</c> damage may have hidden.</para>
/// <para>
/// <b>One case is not a change of state:</b> a <c>C</c> for a transaction that has no other line in the input, which is a late commit
/// (<see cref="JournalReadState.LateCommit"/>). A <c>C</c> that comes first and is followed by another line of its transaction was not a
/// legal change, and is ignored like any other.</para>
/// <para>
/// This type applies those rules and decides nothing about the repository: what a state means for a session start or a run is theirs.</para>
/// <para>
/// <b>It is eight bytes,</b> since a reading holds one for each transaction of an input that can have millions: the time is held in seconds, which is all
/// that a line has of it, and what is left has room for the state and for a number that the caller of the reader notes for the transaction
/// (<see cref="Note"/>), so that the caller needs no table of its own beside the reader's.</para>
/// </remarks>
internal readonly struct JournalReadStatus : IEquatable<JournalReadStatus>
{
    private const int StateMask = 0xF;
    private const int WasLostBit = 0x10;
    private const int NoteShift = 8;
    private const int SecondsShift = 16;

    // From the lowest bit up: the state in four bits, whether the transaction was lost in one, three that are not used, the note in eight, and the time in
    // whole seconds from the first instant that a DateTime can hold in the 48 above them, of which the last instant takes 39.
    private readonly ulong _value;

    private JournalReadStatus(JournalReadState state, DateTime time, bool wasLost)
    {
        _value = (ulong)state | (wasLost ? WasLostBit : 0UL) | ((ulong)(time.Ticks / TimeSpan.TicksPerSecond) << SecondsShift);
    }

    private JournalReadStatus(ulong value)
    {
        _value = value;
    }

    /// <summary>
    /// Gets the state of the transaction.
    /// </summary>
    public JournalReadState State => (JournalReadState)(_value & StateMask);

    /// <summary>
    /// Gets the time in the line that gave the state, in UTC to the second: the <c>C</c> of a committed transaction and of a late commit, the
    /// <c>B</c> of one rolled back after a report, and the <c>L</c> of a lost one. The default value in every other state.
    /// </summary>
    public DateTime Time => new((long)(_value >> SecondsShift) * TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    /// <summary>
    /// Gets a value indicating whether a committed transaction has an <c>L</c> among its lines: it was lost, and its commit arrived while its
    /// lines were still in the journal. A run may have written a lost file for it.
    /// </summary>
    public bool WasLost => (_value & WasLostBit) is not 0;

    /// <summary>
    /// Gets the number that the caller of the reader noted for the transaction (see <see cref="JournalReader.SetNote"/>), or zero if it noted none. No line
    /// gives it: it is noted once every state has been read.
    /// </summary>
    public byte Note => (byte)(_value >> NoteShift);

    public static bool operator ==(JournalReadStatus left, JournalReadStatus right) => left.Equals(right);

    public static bool operator !=(JournalReadStatus left, JournalReadStatus right) => !left.Equals(right);

    /// <summary>
    /// Gets the status that the first line of a transaction in the input gives.
    /// </summary>
    /// <param name="line">A line that belongs to a transaction.</param>
    public static JournalReadStatus Start(in JournalSegmentLine line)
    {
        // A commit with no line before it is a late commit, for as long as no other line of its transaction follows.
        if (line.Kind is JournalSegmentLineKind.Committed)
            return new JournalReadStatus(JournalReadState.LateCommit, line.Time, false);

        return default(JournalReadStatus).Apply(line);
    }

    /// <summary>
    /// Gets the status that a further line of the transaction gives, which is this one unless the line is a state line and a legal change.
    /// </summary>
    /// <param name="line">A line that belongs to the transaction.</param>
    public JournalReadStatus Apply(in JournalSegmentLine line)
    {
        var state = State;

        if (state is JournalReadState.LateCommit)
        {
            // A repeated one.
            if (line.Kind is JournalSegmentLineKind.Committed)
                return this;

            // The transaction has another line after all, so its commit was a state line where none was legal, and what it has is no state line.
            state = JournalReadState.NotStaged;
        }

        bool isNotStaged = state is JournalReadState.NotStaged;
        bool isStaged = state is JournalReadState.Staged;

        return line.Kind switch
        {
            JournalSegmentLineKind.Staged when isNotStaged => new(JournalReadState.Staged, default, false),
            JournalSegmentLineKind.Committed when isStaged => new(JournalReadState.Committed, line.Time, false),
            JournalSegmentLineKind.Committed when state is JournalReadState.Lost => new(JournalReadState.Committed, line.Time, true),
            JournalSegmentLineKind.RollingBack when isNotStaged || isStaged => new(JournalReadState.RollingBack, default, false),
            JournalSegmentLineKind.RolledBackAfterReport when isStaged => new(JournalReadState.RolledBackAfterReport, line.Time, false),
            JournalSegmentLineKind.Ended when state is JournalReadState.RollingBack => new(JournalReadState.Ended, default, false),
            JournalSegmentLineKind.Lost when isNotStaged || isStaged => new(JournalReadState.Lost, line.Time, false),

            // An add, a deletion, and a state line that is not a legal change or is repeated.
            _ => state == State ? this : new(state, default, false),
        };
    }

    /// <summary>
    /// Gets this status with a number that the caller of the reader notes for the transaction (see <see cref="Note"/>).
    /// </summary>
    public JournalReadStatus WithNote(byte note) => new((_value & ~((ulong)byte.MaxValue << NoteShift)) | ((ulong)note << NoteShift));

    /// <inheritdoc/>
    public bool Equals(JournalReadStatus other) => _value == other._value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is JournalReadStatus other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => _value.GetHashCode();

    /// <inheritdoc/>
    public override string ToString()
    {
        return Time.Ticks is 0 ? State.ToString() : $"{State} at {Time:yyyy-MM-ddTHH:mm:ssZ}{(WasLost ? ", was lost" : string.Empty)}";
    }
}

/// <summary>
/// The state of a transaction as its state lines in the journal give it, in the order they appear.
/// </summary>
internal enum JournalReadState : byte
{
    /// <summary>
    /// <c>A</c> and <c>D</c> lines and no state line: no database references the files it added, and its deletions are not in force.
    /// </summary>
    NotStaged,

    /// <summary>
    /// <c>S</c>: the database commit may have happened.
    /// </summary>
    Staged,

    /// <summary>
    /// <c>C</c>: its adds are files, and its deletions are in force from the time in the line.
    /// </summary>
    Committed,

    /// <summary>
    /// <c>U</c>: its added groups are being removed.
    /// </summary>
    RollingBack,

    /// <summary>
    /// <c>B</c>: rolled back after a run had reported it. Its adds are deletions recorded at the time of the line, and its deletions are kept.
    /// </summary>
    RolledBackAfterReport,

    /// <summary>
    /// <c>E</c>: nothing of it is left.
    /// </summary>
    Ended,

    /// <summary>
    /// <c>L</c>: nobody knows whether its database commit happened.
    /// </summary>
    Lost,

    /// <summary>
    /// A <c>C</c> and no other line in the input: a commit that arrived late, for a transaction whose lines are in a lost file. It is not a change
    /// of state.
    /// </summary>
    LateCommit,
}
