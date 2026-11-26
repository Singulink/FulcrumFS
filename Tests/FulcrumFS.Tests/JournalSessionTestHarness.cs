using System.Globalization;
using System.Text;
using FulcrumFS.Journal;
using Singulink.Threading;

namespace FulcrumFS;

// A journal directory of its own, the journal lock, a hold of the repository lock that a test answers for, and a session over its first segment.
internal sealed class JournalSessionTestHarness
{
    // Every line of a test has this length, so a test can tell a whole line from a part of one.
    public const int LineLength = 12;

    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();
    private static readonly string _run = Guid.NewGuid().ToString("N")[..8];

    private static int _counter;

    private readonly List<string> _events = [];

    public JournalSessionTestHarness()
    {
        string name = "JournalSession_" + _run + "_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture);

        Directory = _appDir.CombineDirectory(name, PathOptions.None).CombineDirectory("journal", PathOptions.None);
        Directory.Create();

        First = JournalSegment.Create(Directory, 1);
        Session = new JournalSession(Lock, Hold, First);
        Hold.Session = Session;

        Hold.Checking = () => Note("check");
        Session.StepHook = OnStep;
    }

    public IAbsoluteDirectoryPath Directory { get; }

    // The journal lock, which the journal owns and the session shares.
    public LeafLock Lock { get; } = new();

    public FakeJournalLockHold Hold { get; } = new();

    public JournalSegment First { get; }

    public JournalSession Session { get; }

    // Called at each step of the session after the step is noted. A test can hold the work up there or throw.
    public Action<JournalSessionStep, JournalSegment>? At { get; set; }

    // What the session did, in order: "append 1", "flush 1" for the flush of segment 1, "flushed", "check" and "checked".
    public List<string> Events
    {
        get {
            lock (_events)
                return [.. _events];
        }
    }

    public int FlushCount => Count("flush ");

    public int Count(string prefix)
    {
        lock (_events)
            return _events.Count(e => e.StartsWith(prefix, StringComparison.Ordinal));
    }

    public void ClearEvents()
    {
        lock (_events)
            _events.Clear();
    }

    // A line of the fixed length: a letter, a number and a line feed.
    public static byte[] Line(char kind, int number)
    {
        byte[] line = Encoding.ASCII.GetBytes(kind + " " + number.ToString("D9", CultureInfo.InvariantCulture) + "\n");
        line.Length.ShouldBe(LineLength);

        return line;
    }

    public static string Text(char kind, int number) => Encoding.ASCII.GetString(Line(kind, number));

    public static string HeaderText => Encoding.ASCII.GetString(JournalSegment.Header);

    // One append in a hold of its own, as an operation makes it.
    public bool TryAppend(byte[] lines, out JournalSession.AppendTicket ticket) => TryAppend(Session, lines, out ticket);

    public static bool TryAppend(JournalSession session, byte[] lines, out JournalSession.AppendTicket ticket)
    {
        using var journal = session.EnterLock();
        return journal.TryAppend(lines, out ticket);
    }

    public JournalSession.AppendTicket Append(char kind, int number)
    {
        TryAppend(Line(kind, number), out var ticket).ShouldBeTrue();
        return ticket;
    }

    // Creates the segment with the next number and makes it the active one, as a run's cut does.
    public JournalSegment Cut()
    {
        long number;

        using (var journal = Session.EnterLock())
            number = journal.ActiveSegment.Number + 1;

        var next = JournalSegment.Create(Directory, number);

        using (var journal = Session.EnterLock())
            journal.TrySwitchSegment(next).ShouldBeTrue();

        return next;
    }

    // What a segment holds, read as every reader of a journal file reads: sharing reads, writes and deletion.
    public string Read(long number)
    {
        using var stream = JournalSegment.GetFile(Directory, number).OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.ASCII);

        return reader.ReadToEnd();
    }

    // Holds the session's work up at a step, for the specified segment if one is given, until the returned gate is opened. Only the first time
    // the step is reached is held up.
    public RepoOwnerTestHarness.Gate HoldAt(JournalSessionStep where, JournalSegment? segment = null)
    {
        var gate = new RepoOwnerTestHarness.Gate();
        var previous = At;
        int reached = 0;

        At = (step, at) =>
        {
            previous?.Invoke(step, at);

            if (step == where && (segment is null || ReferenceEquals(segment, at)) && Interlocked.Increment(ref reached) is 1)
                gate.Enter();
        };

        return gate;
    }

    // Makes the session's work fail at a step, once, for the specified segment if one is given.
    public IOException FailAt(JournalSessionStep where, JournalSegment? segment = null)
    {
        var failure = new IOException("The volume has gone.");
        var previous = At;
        int reached = 0;

        At = (step, at) =>
        {
            previous?.Invoke(step, at);

            if (step == where && (segment is null || ReferenceEquals(segment, at)) && Interlocked.Increment(ref reached) is 1)
                throw failure;
        };

        return failure;
    }

    // A flush that a caller makes on a thread of its own, as an operation that is inside its flush.
    public Task<JournalFlushResult> FlushOnAnotherThread(JournalSession.AppendTicket ticket) => Task.Run(() => ticket.FlushAsync().AsTask());

    public static async Task<JournalFlushResult> ResultAsync(Task<JournalFlushResult> flush) => await flush.WaitAsync(RepoOwnerTestHarness.Timeout);

    public static async Task<JournalFlushResult> ResultAsync(ValueTask<JournalFlushResult> flush) => await flush.AsTask().WaitAsync(RepoOwnerTestHarness.Timeout);

    private void OnStep(JournalSessionStep step, JournalSegment segment)
    {
        string number = segment.Number.ToString(CultureInfo.InvariantCulture);

        // The closing of a handle is not noted: it is not something a caller pays for, and a test that needs it looks at the handle.
        if (step is not JournalSessionStep.Closing)
        {
            Note(step switch
            {
                JournalSessionStep.Appending => "append " + number,
                JournalSessionStep.Flushing => "flush " + number,
                JournalSessionStep.Flushed => "flushed",
                _ => "checked",
            });
        }

        At?.Invoke(step, segment);
    }

    private void Note(string what)
    {
        lock (_events)
            _events.Add(what);
    }
}
