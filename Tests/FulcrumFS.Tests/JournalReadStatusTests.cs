using FulcrumFS.Journal;

namespace FulcrumFS;

// A transaction's state is decided by its state lines in the order they appear. One test for each state, and then every change that is not legal.
[PrefixTestClass]
public sealed class JournalReadStatusTests
{
    private static readonly JournalTransactionId _tx = JournalReaderTestHarness.Tx(7);
    private static readonly Guid _file = Guid.NewGuid();
    private static readonly DateTime _first = JournalReaderTestHarness.Time(1);
    private static readonly DateTime _second = JournalReaderTestHarness.Time(2);

    private static JournalSegmentLine A => JournalSegmentLine.Add(_tx, _file);

    private static JournalSegmentLine D => JournalSegmentLine.Delete(_tx, _file);

    private static JournalSegmentLine S => JournalSegmentLine.Staged(_tx);

    private static JournalSegmentLine U => JournalSegmentLine.RollingBack(_tx);

    private static JournalSegmentLine E => JournalSegmentLine.Ended(_tx);

    [TestMethod]
    public void AddsAndDeletionsAndNoStateLine_IsNotStaged()
    {
        var status = Read(A, D, A);

        status.State.ShouldBe(JournalReadState.NotStaged);
        status.Time.ShouldBe(default);
        status.WasLost.ShouldBeFalse();
        status.ShouldBe(default);
    }

    [TestMethod]
    public void S_IsStaged()
    {
        Read(A, S).State.ShouldBe(JournalReadState.Staged);

        // A transaction that only deletes writes its deletions with its staging, and one with nothing but the line is staged all the same.
        Read(D, S).State.ShouldBe(JournalReadState.Staged);
        Read(S).State.ShouldBe(JournalReadState.Staged);
    }

    [TestMethod]
    public void C_AfterS_IsCommitted_AtTheTimeInTheLine()
    {
        var status = Read(A, S, C(_first));

        status.State.ShouldBe(JournalReadState.Committed);
        status.Time.ShouldBe(_first);
        status.Time.Kind.ShouldBe(DateTimeKind.Utc);
        status.WasLost.ShouldBeFalse();
    }

    [TestMethod]
    public void U_IsBeingRolledBack_WhetherOrNotTheTransactionWasStaged()
    {
        Read(A, U).State.ShouldBe(JournalReadState.RollingBack);
        Read(A, S, U).State.ShouldBe(JournalReadState.RollingBack);
        Read(A, S, U).Time.ShouldBe(default);
    }

    [TestMethod]
    public void B_AfterS_IsRolledBackAfterAReport_AtTheTimeInTheLine()
    {
        var status = Read(A, D, S, B(_first));

        status.State.ShouldBe(JournalReadState.RolledBackAfterReport);
        status.Time.ShouldBe(_first);

        // Only a staged transaction can have been reported.
        Read(A, B(_first)).State.ShouldBe(JournalReadState.NotStaged);
    }

    [TestMethod]
    public void E_AfterU_IsEnded()
    {
        Read(A, U, E).State.ShouldBe(JournalReadState.Ended);
        Read(A, S, U, E).State.ShouldBe(JournalReadState.Ended);

        // Nothing but a rollback ends with the line.
        Read(A, E).State.ShouldBe(JournalReadState.NotStaged);
        Read(A, S, E).State.ShouldBe(JournalReadState.Staged);
    }

    [TestMethod]
    public void L_AfterS_IsLost_AtTheTimeInTheLine()
    {
        var status = Read(A, S, L(_first));

        status.State.ShouldBe(JournalReadState.Lost);
        status.Time.ShouldBe(_first);
        status.WasLost.ShouldBeFalse();
    }

    [TestMethod]
    public void L_WithNoSBeforeIt_IsLost()
    {
        // Written for a transaction whose S damage may have hidden.
        var status = Read(A, D, L(_first));

        status.State.ShouldBe(JournalReadState.Lost);
        status.Time.ShouldBe(_first);

        Read(L(_first)).State.ShouldBe(JournalReadState.Lost);
    }

    [TestMethod]
    public void L_ThenC_IsCommitted_AndSaysThatItWasLost()
    {
        var status = Read(A, S, L(_first), C(_second));

        status.State.ShouldBe(JournalReadState.Committed);
        status.Time.ShouldBe(_second);
        status.WasLost.ShouldBeTrue();

        Read(A, L(_first), C(_second)).ShouldBe(status);
    }

    [TestMethod]
    public void LoneC_IsALateCommit_AndNotAChangeOfState()
    {
        var status = Read(C(_first));

        status.State.ShouldBe(JournalReadState.LateCommit);
        status.Time.ShouldBe(_first);
        status.WasLost.ShouldBeFalse();

        // A repeated one changes nothing, and the first stands.
        Read(C(_first), C(_second)).ShouldBe(status);
    }

    [TestMethod]
    public void C_ThatComesFirstAndIsFollowedByAnotherLine_WasNotALegalChange()
    {
        // The transaction has other lines in the input, so its commit is not a late one, and a commit of a transaction that is not staged is
        // ignored like any other line that is not a legal change.
        Read(C(_first), A).ShouldBe(default);
        Read(C(_first), D).State.ShouldBe(JournalReadState.NotStaged);
        Read(C(_first), A, S).State.ShouldBe(JournalReadState.Staged);
        Read(C(_first), U).State.ShouldBe(JournalReadState.RollingBack);
        Read(C(_first), E).State.ShouldBe(JournalReadState.NotStaged);

        var committed = Read(C(_first), S, C(_second));
        committed.State.ShouldBe(JournalReadState.Committed);
        committed.Time.ShouldBe(_second);

        var lost = Read(C(_first), L(_second));
        lost.State.ShouldBe(JournalReadState.Lost);
        lost.Time.ShouldBe(_second);
    }

    [TestMethod]
    public void RepeatedStateLine_IsIgnored()
    {
        Read(A, S, S).State.ShouldBe(JournalReadState.Staged);
        Read(A, U, U).State.ShouldBe(JournalReadState.RollingBack);
        Read(A, U, E, E).State.ShouldBe(JournalReadState.Ended);

        // The time of the first line stands.
        Read(A, S, C(_first), C(_second)).ShouldBe(Read(A, S, C(_first)));
        Read(A, S, B(_first), B(_second)).ShouldBe(Read(A, S, B(_first)));
        Read(A, S, L(_first), L(_second)).ShouldBe(Read(A, S, L(_first)));
        Read(A, S, L(_first), C(_second), C(_first)).ShouldBe(Read(A, S, L(_first), C(_second)));
    }

    [TestMethod]
    public void AddsAndDeletions_ChangeNoState_WhereverTheyStand()
    {
        foreach (var lines in new JournalSegmentLine[][] { [S], [S, C(_first)], [U], [U, E], [S, B(_first)], [S, L(_first)], [L(_first), C(_second)] })
        {
            var status = Read(lines);

            status.Apply(A).ShouldBe(status);
            status.Apply(D).ShouldBe(status);
        }
    }

    [TestMethod]
    public void EveryStateLine_FromEveryState_IsALegalChangeOrIsIgnored()
    {
        // The legal changes: not staged to S, U or L; S to C, U, B or L; U to E; L to C.
        (JournalSegmentLine[] Lines, JournalReadState State, string Legal)[] states =
        [
            ([A], JournalReadState.NotStaged, "SUL"),
            ([A, S], JournalReadState.Staged, "CUBL"),
            ([A, S, C(_first)], JournalReadState.Committed, string.Empty),
            ([A, U], JournalReadState.RollingBack, "E"),
            ([A, S, B(_first)], JournalReadState.RolledBackAfterReport, string.Empty),
            ([A, U, E], JournalReadState.Ended, string.Empty),
            ([A, S, L(_first)], JournalReadState.Lost, "C"),
            ([A, L(_first), C(_first)], JournalReadState.Committed, string.Empty),
        ];

        JournalSegmentLine[] stateLines = [S, C(_second), U, B(_second), E, L(_second)];

        foreach (var (lines, state, legal) in states)
        {
            var before = Read(lines);
            before.State.ShouldBe(state);

            foreach (var line in stateLines)
            {
                var after = before.Apply(line);
                string what = $"{(char)line.Kind} from {state}";

                if (!legal.Contains((char)line.Kind))
                {
                    after.ShouldBe(before, what);
                    continue;
                }

                after.State.ShouldBe(
                    line.Kind switch
                    {
                        JournalSegmentLineKind.Staged => JournalReadState.Staged,
                        JournalSegmentLineKind.Committed => JournalReadState.Committed,
                        JournalSegmentLineKind.RollingBack => JournalReadState.RollingBack,
                        JournalSegmentLineKind.RolledBackAfterReport => JournalReadState.RolledBackAfterReport,
                        JournalSegmentLineKind.Ended => JournalReadState.Ended,
                        _ => JournalReadState.Lost,
                    },
                    what);

                after.Time.ShouldBe(line.Time, what);
                after.WasLost.ShouldBe(state is JournalReadState.Lost, what);
            }
        }
    }

    [TestMethod]
    [DataRow((byte)1)]
    [DataRow((byte)0x5A)]
    [DataRow(byte.MaxValue)]
    public void Note_IsHeldBesideTheRest_AndTakesThePlaceOfTheOneBefore(byte note)
    {
        // The last second that a line can hold, and one of every state.
        var last = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc);
        JournalReadStatus[] statuses =
            [Read(A), Read(S), Read(S, C(last)), Read(U), Read(S, B(last)), Read(U, E), Read(L(last)), Read(L(_first), C(last)), Read(C(last))];

        foreach (var status in statuses)
        {
            status.Note.ShouldBe((byte)0);

            var noted = status.WithNote(note);
            string what = status.ToString();

            noted.Note.ShouldBe(note, what);
            (noted.State, noted.Time, noted.WasLost).ShouldBe((status.State, status.Time, status.WasLost), what);
            noted.ShouldNotBe(status, what);

            noted.WithNote(0).ShouldBe(status, what);
            noted.WithNote(0x81).Note.ShouldBe((byte)0x81, what);
        }

        Read(S, C(last)).Time.ShouldBe(last);
    }

    private static JournalSegmentLine C(DateTime time) => JournalSegmentLine.Committed(_tx, time);

    private static JournalSegmentLine B(DateTime time) => JournalSegmentLine.RolledBackAfterReport(_tx, time);

    private static JournalSegmentLine L(DateTime time) => JournalSegmentLine.Lost(_tx, time);

    // The status that the lines of one transaction give it, in the order they stand.
    private static JournalReadStatus Read(params JournalSegmentLine[] lines)
    {
        var status = JournalReadStatus.Start(lines[0]);

        foreach (var line in lines.AsSpan(1))
            status = status.Apply(line);

        return status;
    }
}
