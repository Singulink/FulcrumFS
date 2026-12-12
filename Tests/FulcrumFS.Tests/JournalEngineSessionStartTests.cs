using FulcrumFS.Journal;
using static FulcrumFS.JournalEngineTestHarness;

namespace FulcrumFS;

// The session start of the journal, steps 3 to 6 of the plan's 5.5: the transactions in memory ended, the input listed and read, the
// carry with the start's decisions, the ownership check that begins after the input was read, the move, the deletion of the input, the next
// segment, and then the acting: the rollbacks and the lost transactions of the carry in memory, the groups removed, and what the start hands on.
[PrefixTestClass]
public sealed class JournalEngineSessionStartTests
{
    private static readonly DateTime _earlier = StartTime.UtcDateTime.AddHours(-1);

    [TestMethod]
    public async Task Start_OnAJournalWithNoSegmentAndNoCarry_WritesNoCarry_AndItsFirstSegmentTakesTheNumberOne()
    {
        var h = new JournalEngineTestHarness();
        int checks = 0;

        h.Main.At(JournalStep.SessionInputDeleted, () => checks = h.Main.Hold!.Checks);

        var result = await h.Main.TakeAsync();

        // Nothing to read and nothing to carry. The ownership check is made all the same, before the segment is created.
        result.ShouldBe(default(JournalSessionStartResult) with { WaitingDays = result.WaitingDays });
        result.WaitingDays.ShouldBeEmpty();
        checks.ShouldBe(1);

        h.FileNames().ShouldBe(["0000000001.log"]);
        (h.Main.ActiveSegmentNumber, h.Main.Session!.IsEnded, h.Engine.Session).ShouldBe((1, false, h.Main.Session));
        (h.Engine.TransactionCount, h.Engine.FileCount).ShouldBe((0, 0));
    }

    [TestMethod]
    public async Task Start_DecidesEveryUnfinishedTransactionOfItsInput_AndCarriesTheFinishedOnesAsTheyAre()
    {
        var h = new JournalEngineTestHarness();
        Guid a1 = h.NewAddedFile(), a2 = h.NewAddedFile(hasGroup: false), b = h.NewAddedFile(), c = h.NewAddedFile(), d = h.CreateExistingFile();
        Guid e = h.NewAddedFile(), f = h.NewAddedFile(), g = h.NewAddedFile(), p = h.CreateExistingFile();

        // What a session left that ended at a fault, after a run had cut once: the carry of that run and two segments.
        //   1 not staged, with a file whose add never created its group
        //   2 staged
        //   3 committed, with a deletion, and no run has acted on it
        //   4 being rolled back: a U and no E
        //   5 rolled back completely
        //   6 lost already, by a rollback of the session before
        //   7 a late commit: a C and no other line
        //   8 rolled back after a report
        h.WriteCarry(4, JournalSegmentLine.ReleasedDeletion(p), JournalSegmentLine.Add(Tx(1), a1), JournalSegmentLine.Add(Tx(4), e));

        h.WriteSegment(
            5,
            JournalSegmentLine.Add(Tx(1), a2),
            JournalSegmentLine.Add(Tx(2), b),
            JournalSegmentLine.Staged(Tx(2)),
            JournalSegmentLine.Add(Tx(3), c),
            JournalSegmentLine.Delete(Tx(3), d),
            JournalSegmentLine.Staged(Tx(3)),
            JournalSegmentLine.RollingBack(Tx(4)),
            JournalSegmentLine.Add(Tx(5), NewFile()),
            JournalSegmentLine.RollingBack(Tx(5)));

        h.WriteSegment(
            6,
            JournalSegmentLine.Committed(Tx(3), _earlier),
            JournalSegmentLine.Ended(Tx(5)),
            JournalSegmentLine.Add(Tx(6), f),
            JournalSegmentLine.Staged(Tx(6)),
            JournalSegmentLine.Lost(Tx(6), _earlier),
            JournalSegmentLine.Committed(Tx(7), _earlier),
            JournalSegmentLine.Add(Tx(8), g),
            JournalSegmentLine.Staged(Tx(8)),
            JournalSegmentLine.RolledBackAfterReport(Tx(8), _earlier));

        // Left over from before, and a temporary file that an interrupted start left.
        h.WriteSegment(3, JournalSegmentLine.Add(Tx(9), NewFile()));
        h.WriteCarry(2);
        h.WriteFile("00000000000000aa.tmp", [1, 2, 3]);

        long inputLength = new[] { "0000000004.carry", "0000000005.log", "0000000006.log" }
            .Sum(name => new FileInfo(h.Directory.CombineFile(name, PathOptions.None).PathExport).Length);

        var result = await h.Main.TakeAsync();

        // The carry takes the highest number of the listing, the input and what was left over are gone, and the next segment is the active one.
        h.FileNames().ShouldBe(["0000000006.carry", "0000000007.log"]);
        h.Main.ActiveSegmentNumber.ShouldBe(7);

        // The carry holds everything that is not finished, with the start's decisions after the lines it copied: U for the transaction that was
        // not staged and L with the current time for the staged one. The finished ones that no run has acted on are copied as they are, and the
        // one that had ended is dropped. The active segment holds the E of each rollback that the start finished.
        var reading = h.Read();

        reading.Lines.ShouldBe(
        [
            JournalSegmentLine.ReleasedDeletion(p),
            JournalSegmentLine.Add(Tx(1), a1),
            JournalSegmentLine.Add(Tx(4), e),
            JournalSegmentLine.Add(Tx(1), a2),
            JournalSegmentLine.Add(Tx(2), b),
            JournalSegmentLine.Staged(Tx(2)),
            JournalSegmentLine.Add(Tx(3), c),
            JournalSegmentLine.Delete(Tx(3), d),
            JournalSegmentLine.Staged(Tx(3)),
            JournalSegmentLine.RollingBack(Tx(4)),
            JournalSegmentLine.Committed(Tx(3), _earlier),
            JournalSegmentLine.Add(Tx(6), f),
            JournalSegmentLine.Staged(Tx(6)),
            JournalSegmentLine.Lost(Tx(6), _earlier),
            JournalSegmentLine.Committed(Tx(7), _earlier),
            JournalSegmentLine.Add(Tx(8), g),
            JournalSegmentLine.Staged(Tx(8)),
            JournalSegmentLine.RolledBackAfterReport(Tx(8), _earlier),
            JournalSegmentLine.RollingBack(Tx(1)),
            JournalSegmentLine.Lost(Tx(2), h.UtcNow),
            JournalSegmentLine.Ended(Tx(1)),
            JournalSegmentLine.Ended(Tx(4)),
        ]);

        reading.Transactions.ToDictionary(t => t.Key, t => t.Value.State).ShouldBe(
            new Dictionary<JournalTransactionId, JournalReadState>
            {
                [Tx(1)] = JournalReadState.Ended,
                [Tx(2)] = JournalReadState.Lost,
                [Tx(3)] = JournalReadState.Committed,
                [Tx(4)] = JournalReadState.Ended,
                [Tx(6)] = JournalReadState.Lost,
                [Tx(7)] = JournalReadState.LateCommit,
                [Tx(8)] = JournalReadState.RolledBackAfterReport,
            },
            ignoreOrder: true);

        // The groups of the rollbacks are gone, the one that never existed counting as gone. Nothing else was touched: not the file of the
        // staged transaction, of the committed one or of the lost one, not the file that the committed one deleted, which is a run's, and not
        // the files of the transaction that was rolled back after a report, which leave through a run.
        (h.HasGroup(a1), h.HasGroup(e)).ShouldBe((false, false));
        new[] { b, c, d, f, g, p }.ShouldAllBe(file => h.HasGroup(file));

        // In memory: the lost transactions, with their files in the set, marked lost. The rollbacks are finished and forgotten.
        h.Engine.TransactionCount.ShouldBe(2);

        h.Main.Files().ToDictionary(file => file.Key, file => (file.Value.TransactionId, file.Value.Phase, file.Value.IsReported)).ShouldBe(
            new Dictionary<Guid, (JournalTransactionId, JournalFilePhase, bool)>
            {
                [b] = (Tx(2), JournalFilePhase.Lost, false),
                [f] = (Tx(6), JournalFilePhase.Lost, false),
            },
            ignoreOrder: true);

        // A monotonic reading for the one that this start made lost. The one that was lost already is measured from the time of its line.
        h.Engine.TryGetLostTimestamp(Tx(2), out long lostAt).ShouldBeTrue();
        lostAt.ShouldBe(h.Time.GetTimestamp());
        h.Engine.TryGetLostTimestamp(Tx(6), out _).ShouldBeFalse();

        (result.TransactionsRolledBack, result.TransactionsMadeLost, result.RollbacksFinished, result.RollbacksUnfinished).ShouldBe((1, 1, 2, 0));
        (result.Abandoned, result.Lost, result.IsDamaged, result.TemporaryFilesRemoved).ShouldBe((0, 0, false, 1));
        result.InputLength.ShouldBe(inputLength);
    }

    [TestMethod]
    public async Task Start_WhoseInputHoldsDamage_MakesEveryUnfinishedTransactionLost_NeverRolledBack_ButForOneWithAReadableU()
    {
        var h = new JournalEngineTestHarness();
        Guid a = h.NewAddedFile(), b = h.NewAddedFile(), c = h.NewAddedFile(), d = h.NewAddedFile();

        // Transaction 1 was not staged as far as its lines can be read, 2 was staged, 3 has a readable U, and 4 committed. Something that is
        // no line stands in the first segment: it can hide a state line of any of them.
        h.WriteFile(
            "0000000001.log",
            [
                .. Content(JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.Staged(Tx(2))),
                .. "not a line\n"u8,
                .. JournalReaderTestHarness.Bytes(JournalSegmentLine.Add(Tx(3), c), JournalSegmentLine.RollingBack(Tx(3))),
            ]);

        h.WriteSegment(2, JournalSegmentLine.Add(Tx(4), d), JournalSegmentLine.Staged(Tx(4)), JournalSegmentLine.Committed(Tx(4), _earlier));

        var result = await h.Main.TakeAsync();

        (result.IsDamaged, result.TransactionsRolledBack, result.TransactionsMadeLost, result.RollbacksFinished).ShouldBe((true, 0, 2, 1));
        h.Host.DamagedFiles.ShouldBe([JournalFileName.Segment(1)]);

        // Rolling the first back could remove the files of a commit whose line the damage hid: it gets an L, which is legal with no S before it.
        var reading = h.Read();

        reading.IsDamaged.ShouldBeFalse();
        (reading.StateOf(Tx(1)), reading.StateOf(Tx(2)), reading.StateOf(Tx(3)), reading.StateOf(Tx(4)))
            .ShouldBe((JournalReadState.Lost, JournalReadState.Lost, JournalReadState.Ended, JournalReadState.Committed));

        reading.Lines.Where(l => l.Kind is JournalSegmentLineKind.Lost)
            .ShouldBe([JournalSegmentLine.Lost(Tx(1), h.UtcNow), JournalSegmentLine.Lost(Tx(2), h.UtcNow)], ignoreOrder: true);

        // The one with a readable U is finished as the rollback it is. The others keep their files.
        (h.HasGroup(a), h.HasGroup(b), h.HasGroup(c), h.HasGroup(d)).ShouldBe((true, true, false, true));
        h.Main.Files().ToDictionary(file => file.Key, file => (file.Value.TransactionId, file.Value.Phase)).ShouldBe(
            new Dictionary<Guid, (JournalTransactionId, JournalFilePhase)> { [a] = (Tx(1), JournalFilePhase.Lost), [b] = (Tx(2), JournalFilePhase.Lost) },
            ignoreOrder: true);

        h.Engine.TryGetLostTimestamp(Tx(1), out _).ShouldBeTrue();
    }

    [TestMethod]
    public async Task Start_WhoseCarryHoldsDamage_UnderASegment_MakesEveryUnfinishedTransactionLost_AndWritesACarryThatHoldsNone()
    {
        var h = new JournalEngineTestHarness();
        Guid a = h.NewAddedFile(), b = h.NewAddedFile(), c = h.NewAddedFile();

        // A run's carry, in which transaction 1 was copied as it was, and something that is no line; and the segment above it, in which
        // transaction 2 is not staged and transaction 3 has a readable U. The damage can hide a state line of any of them.
        h.WriteFile(
            "0000000003.carry",
            [.. Content(JournalSegmentLine.Add(Tx(1), a)), 0, 0, 0, 0, .. JournalReaderTestHarness.Bytes(JournalSegmentLine.ReleasedDeletion(c))]);

        h.WriteSegment(4, JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.Add(Tx(3), c), JournalSegmentLine.RollingBack(Tx(3)));

        var result = await h.Main.TakeAsync();

        (result.IsDamaged, result.TransactionsMadeLost, result.TransactionsRolledBack, result.RollbacksFinished).ShouldBe((true, 2, 0, 1));
        h.Host.DamagedFiles.ShouldBe([JournalFileName.Carry(3)]);
        h.FileNames().ShouldBe(["0000000004.carry", "0000000005.log"]);

        // The carry that the start wrote holds the well-formed lines and its decisions, and no damage: the next reading finds none.
        var reading = h.Read();

        reading.IsDamaged.ShouldBeFalse();
        (reading.StateOf(Tx(1)), reading.StateOf(Tx(2)), reading.StateOf(Tx(3))).ShouldBe((JournalReadState.Lost, JournalReadState.Lost, JournalReadState.Ended));
        reading.Lines.ShouldContain(JournalSegmentLine.ReleasedDeletion(c));
        (h.HasGroup(a), h.HasGroup(b), h.HasGroup(c)).ShouldBe((true, true, false));

        h.Main.Hold!.GiveUp();
        var second = await h.Main.TakeAsync();

        (second.IsDamaged, second.TransactionsMadeLost).ShouldBe((false, 0));
        h.Host.DamagedFiles.Count.ShouldBe(1);
    }

    [TestMethod]
    public async Task Start_WhoseInputHoldsDamage_WritesNoLostLine_ForALateCommitOrACommittedTransaction()
    {
        var h = new JournalEngineTestHarness();
        var added = h.NewAddedFile();

        // A late commit of a transaction whose lines are in a lost file, a transaction that was lost and then committed, and damage after them.
        // In the reader a C that is followed by an L reads as lost: an L here would lose a commit that was reported as done.
        h.WriteFile(
            "0000000001.log",
            [
                .. Content(
                    JournalSegmentLine.Committed(Tx(1), _earlier),
                    JournalSegmentLine.Add(Tx(2), added),
                    JournalSegmentLine.Staged(Tx(2)),
                    JournalSegmentLine.Lost(Tx(2), _earlier),
                    JournalSegmentLine.Committed(Tx(2), _earlier)),
                0, 0, 0, (byte)'x', (byte)'\n',
            ]);

        var result = await h.Main.TakeAsync();

        (result.IsDamaged, result.TransactionsMadeLost, result.TransactionsRolledBack).ShouldBe((true, 0, 0));

        var reading = h.Read();

        reading.Lines.ShouldNotContain(l => l.Kind == JournalSegmentLineKind.Lost && l.Time == h.UtcNow);
        (reading.StateOf(Tx(1)), reading.StateOf(Tx(2)), reading.Transactions[Tx(2)].WasLost).ShouldBe((JournalReadState.LateCommit, JournalReadState.Committed, true));
        (h.Engine.TransactionCount, h.HasGroup(added)).ShouldBe((0, true));

        // And a second start, which reads the carry of the first, decides the same.
        h.Main.Hold!.GiveUp();
        await h.Main.TakeAsync();

        h.StateOf(Tx(1)).ShouldBe(JournalReadState.LateCommit);
        h.StateOf(Tx(2)).ShouldBe(JournalReadState.Committed);
    }

    [TestMethod]
    public async Task Start_ThatFindsOneCarryWithNothingAboveIt_UsesItAsItIs()
    {
        var h = new JournalEngineTestHarness();
        Guid a = h.NewAddedFile(), b = h.NewAddedFile();

        // An earlier start wrote its carry, with its decisions, and stopped before it had deleted its input and created its segment.
        JournalSegmentLine[] decided =
        [
            JournalSegmentLine.Add(Tx(1), a),
            JournalSegmentLine.Add(Tx(2), b),
            JournalSegmentLine.Staged(Tx(2)),
            JournalSegmentLine.RollingBack(Tx(1)),
            JournalSegmentLine.Lost(Tx(2), _earlier),
        ];

        h.WriteCarry(5, decided);
        h.WriteSegment(5, JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.Staged(Tx(2)));
        h.WriteCarry(3);

        byte[] carry = File.ReadAllBytes(h.Directory.CombineFile("0000000005.carry", PathOptions.None).PathExport);

        var result = await h.Main.TakeAsync();

        // No carry is written from it, whose number it would take. What is left over goes, and the next segment takes the number above.
        h.FileNames().ShouldBe(["0000000005.carry", "0000000006.log"]);
        File.ReadAllBytes(h.Directory.CombineFile("0000000005.carry", PathOptions.None).PathExport).ShouldBe(carry);

        // Its decisions are acted on: the rollback is finished, and the lost transaction is in memory with the time of its line.
        (result.TransactionsRolledBack, result.TransactionsMadeLost, result.RollbacksFinished).ShouldBe((0, 0, 1));
        (h.HasGroup(a), h.HasGroup(b)).ShouldBe((false, true));
        h.Read().Lines.ShouldBe([.. decided, JournalSegmentLine.Ended(Tx(1))]);

        var status = h.Main.Files()[b];
        (status.TransactionId, status.Phase, status.IsReported).ShouldBe((Tx(2), JournalFilePhase.Lost, false));
        h.Engine.TryGetLostTimestamp(Tx(2), out _).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Start_ThatFindsOneCarryWithNothingAboveIt_AndDamageInIt_DecidesWhatItLeavesUndecided_InItsNewSegment()
    {
        var h = new JournalEngineTestHarness();
        Guid a = h.NewAddedFile(), b = h.NewAddedFile();

        // The line that decided the first transaction is not readable any more.
        h.WriteFile(
            "0000000005.carry",
            [
                .. Content(JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.RollingBack(Tx(2))),
                .. "U 00000000000000x1\n"u8,
            ]);

        var result = await h.Main.TakeAsync();

        (result.IsDamaged, result.TransactionsMadeLost, result.TransactionsRolledBack, result.RollbacksFinished).ShouldBe((true, 1, 0, 1));
        h.Host.DamagedFiles.ShouldBe([JournalFileName.Carry(5)]);
        h.FileNames().ShouldBe(["0000000005.carry", "0000000006.log"]);

        // No carry could take the decision, so its line is in the new segment, appended in the hold in which the transaction became lost in
        // memory.
        h.Read().Lines.TakeLast(2).ShouldBe([JournalSegmentLine.Lost(Tx(1), h.UtcNow), JournalSegmentLine.Ended(Tx(2))], ignoreOrder: true);
        (h.StateOf(Tx(1)), h.HasGroup(a), h.HasGroup(b)).ShouldBe((JournalReadState.Lost, true, false));
        h.Engine.TryGetLostTimestamp(Tx(1), out _).ShouldBeTrue();
    }

    [TestMethod]
    public async Task TwoStartsInARow_EachWriteACarryFromTheOneBeforeAndItsSegment()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var open = await h.Main.OpenAsync(adds: 1);
        var staged = await h.Main.StagedAsync(adds: 1);
        var file = h.Main.FilesOf(staged).Single();

        h.Main.Hold!.GiveUp();
        var first = await h.Main.TakeAsync();
        var lostLine = h.LinesOf(staged)[^1];

        h.FileNames().ShouldBe(["0000000001.carry", "0000000002.log"]);
        (first.Abandoned, first.Lost, first.TransactionsRolledBack, first.TransactionsMadeLost).ShouldBe((1, 1, 1, 1));

        h.Time.Advance(TimeSpan.FromMinutes(5));
        h.Main.Hold!.GiveUp();
        var second = await h.Main.TakeAsync();

        // The second start reads the carry of the first and the segment of the session between them. The transaction that the first made lost
        // is lost already: it keeps the time of its line, and has no monotonic reading in the new session.
        h.FileNames().ShouldBe(["0000000002.carry", "0000000003.log"]);
        (second.Abandoned, second.Lost, second.TransactionsRolledBack, second.TransactionsMadeLost, second.RollbacksFinished).ShouldBe((0, 0, 0, 0, 0));

        h.LinesOf(staged)[^1].ShouldBe(lostLine);
        (h.StateOf(open), h.StateOf(staged), h.HasGroup(file)).ShouldBe((null, JournalReadState.Lost, true));
        h.Main.Files()[file].Phase.ShouldBe(JournalFilePhase.Lost);
        h.Engine.TryGetLostTimestamp(staged.TransactionId, out _).ShouldBeFalse();
    }

    [TestMethod]
    [DataRow(nameof(JournalStep.SessionTransactionsEnded))]
    [DataRow(nameof(JournalStep.SessionInputRead))]
    [DataRow(nameof(JournalStep.SessionCarryMoved))]
    [DataRow(nameof(JournalStep.SessionInputDeleted))]
    [DataRow(nameof(JournalStep.SessionSegmentCreated))]
    [DataRow(nameof(JournalStep.SessionEntered))]
    public async Task Start_ThatIsInterrupted_IsMadeAgain_AndComesToTheSameAsOneThatWasNot(string step)
    {
        var where = Enum.Parse<JournalStep>(step);
        var h = new JournalEngineTestHarness();
        Guid a = h.NewAddedFile(), b = h.NewAddedFile(), c = h.NewAddedFile();

        h.WriteCarry(2, JournalSegmentLine.Add(Tx(1), a));
        h.WriteSegment(3, JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.Staged(Tx(2)), JournalSegmentLine.Add(Tx(3), c), JournalSegmentLine.Staged(Tx(3)));
        h.WriteSegment(4, JournalSegmentLine.Committed(Tx(3), _earlier));

        // The take fails at that point: the process stops there, or the volume goes away.
        h.Main.At(where, () => throw new IOException("The volume went away."));

        await Should.ThrowAsync<IOException>(() => h.Main.TakeAsync());

        (h.Main.Session, h.Main.Hold!.IsGivenUp).ShouldBe((null, true));

        // What it leaves, by how far it got. Until its carry is in place nothing has changed but for its temporary file.
        var left = h.FileNames();
        bool hasGroupOfTheRollback = h.HasGroup(a);

        switch (where)
        {
            case JournalStep.SessionTransactionsEnded:
                left.ShouldBe(["0000000002.carry", "0000000003.log", "0000000004.log"]);
                break;

            case JournalStep.SessionInputRead:
                left.Count.ShouldBe(4);
                left.Count(n => n.EndsWith(".tmp", StringComparison.Ordinal)).ShouldBe(1);
                break;

            case JournalStep.SessionCarryMoved:
                left.ShouldBe(["0000000002.carry", "0000000003.log", "0000000004.carry", "0000000004.log"]);
                break;

            case JournalStep.SessionInputDeleted:
                left.ShouldBe(["0000000004.carry"]);
                break;

            default:
                left.ShouldBe(["0000000004.carry", "0000000005.log"]);
                break;
        }

        hasGroupOfTheRollback.ShouldBeTrue();
        h.Time.Advance(TimeSpan.FromMinutes(3));

        // The next take runs the start again from the beginning, and another instance would do the same.
        var result = await h.Main.TakeAsync();
        bool hadCarry = where >= JournalStep.SessionCarryMoved;

        // Not staged is rolled back, staged is lost, committed stands. A start that got as far as its carry had made its decisions, which
        // the next start finds made: the lost transaction keeps the time of that carry's line.
        (h.HasGroup(a), h.HasGroup(b), h.HasGroup(c)).ShouldBe((false, true, true));
        (h.StateOf(Tx(1)), h.StateOf(Tx(2)), h.StateOf(Tx(3))).ShouldBe((JournalReadState.Ended, JournalReadState.Lost, JournalReadState.Committed));
        h.Read().Transactions[Tx(2)].Time.ShouldBe(hadCarry ? h.UtcNow.AddMinutes(-3) : h.UtcNow);

        (result.TransactionsRolledBack, result.TransactionsMadeLost, result.RollbacksFinished).ShouldBe(hadCarry ? (0, 0, 1) : (1, 1, 1));
        h.Engine.TryGetLostTimestamp(Tx(2), out _).ShouldBe(!hadCarry);
        h.Main.Files().Keys.ShouldBe([b]);

        // One carry and one segment, and no temporary file.
        var names = h.FileNames();
        names.Count.ShouldBe(2);
        (names[0].EndsWith(".carry", StringComparison.Ordinal), names[1].EndsWith(".log", StringComparison.Ordinal)).ShouldBe((true, true));
        h.Main.ActiveSegmentNumber.ShouldBe(where >= JournalStep.SessionSegmentCreated ? 6 : 5);
    }

    [TestMethod]
    public async Task Start_WhoseOwnershipCheckFails_HasMovedDeletedAndRemovedNothing()
    {
        var h = new JournalEngineTestHarness();
        Guid a = h.NewAddedFile(), b = h.NewAddedFile();

        h.WriteCarry(2, JournalSegmentLine.Add(Tx(1), a));
        h.WriteSegment(3, JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.Staged(Tx(2)));
        h.WriteSegment(1, JournalSegmentLine.Add(Tx(1), a));
        h.WriteFile("00000000000000bb.tmp", [1]);

        // Another instance writes its session ID after this one wrote its own and before this one's check: the lock was lost in between.
        h.Main.At(JournalStep.SessionInputRead, h.LetAnotherInstanceWriteItsId);

        var error = await Should.ThrowAsync<IOException>(() => h.Main.TakeAsync());

        error.Message.ShouldContain("Nothing was moved, deleted or removed");

        // The input, what was left over and the other instance's temporary file are where they were. Only the temporary file of this start's
        // carry is new, under a name that is never used twice.
        var names = h.FileNames();

        names.ShouldContain("0000000001.log");
        names.ShouldContain("0000000002.carry");
        names.ShouldContain("0000000003.log");
        names.ShouldContain("00000000000000bb.tmp");
        (names.Count, names.Count(n => n.EndsWith(".carry", StringComparison.Ordinal))).ShouldBe((5, 1));

        (h.HasGroup(a), h.HasGroup(b), h.Host.Removals.Count).ShouldBe((true, true, 0));
        (h.Engine.TransactionCount, h.Engine.FileCount, h.Engine.Session, h.Main.Hold!.IsGivenUp).ShouldBe((0, 0, null, true));
    }

    [TestMethod]
    public async Task Start_WhoseInputCannotBeReadToItsEnd_FailsTheTake_DecidesNothing_AndIsMadeAgain()
    {
        var h = new JournalEngineTestHarness();
        var a = h.NewAddedFile();

        h.WriteSegment(1, JournalSegmentLine.Add(Tx(1), a));
        h.WriteSegment(2, JournalSegmentLine.Add(Tx(2), NewFile()));

        var segment = h.Directory.CombineFile("0000000002.log", PathOptions.None);

        // A scanner holds a segment without sharing reads.
        using (segment.OpenStream(FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Should.ThrowAsync<IOException>(() => h.Main.TakeAsync());

        // Nothing is decided from a reading that did not finish: no carry, no deletion, no removal.
        h.FileNames().ShouldBe(["0000000001.log", "0000000002.log"]);
        (h.HasGroup(a), h.Engine.Session, h.Host.Removals.Count).ShouldBe((true, null, 0));

        // The take is made again once the file can be read, and decides then.
        var result = await h.Main.TakeAsync();

        (result.TransactionsRolledBack, h.HasGroup(a)).ShouldBe((2, false));
        h.FileNames().ShouldBe(["0000000002.carry", "0000000003.log"]);
    }

    [TestMethod]
    public async Task Start_WhoseInputIsGoneWhenItIsRead_FailsTheTake_AndTheNextOneListsAgain()
    {
        var h = new JournalEngineTestHarness();
        Guid a = h.NewAddedFile(), b = h.NewAddedFile();

        h.WriteSegment(1, JournalSegmentLine.Add(Tx(1), a));
        h.WriteSegment(2, JournalSegmentLine.Add(Tx(2), b));

        // Another instance, which read the same files and put its carry in place, deletes a file of the input between this start's listing and
        // its reading.
        h.Main.At(JournalStep.SessionInputListed, () =>
        {
            h.WriteCarry(2, JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.Add(Tx(2), b), JournalSegmentLine.Lost(Tx(1), _earlier));
            h.Directory.CombineFile("0000000001.log", PathOptions.None).Delete();
        });

        await Should.ThrowAsync<FileNotFoundException>(() => h.Main.TakeAsync());

        (h.HasGroup(a), h.HasGroup(b), h.Host.Removals.Count).ShouldBe((true, true, 0));

        // The next take lists again and reads the other instance's carry, whose decisions stand.
        await h.Main.TakeAsync();

        (h.StateOf(Tx(1)), h.StateOf(Tx(2)), h.HasGroup(a), h.HasGroup(b)).ShouldBe((JournalReadState.Lost, JournalReadState.Ended, true, false));
    }

    [TestMethod]
    public async Task Start_WhoseCarryNumberIsTaken_FailsTheTake_AndReplacesNothing()
    {
        var h = new JournalEngineTestHarness();
        var a = h.NewAddedFile();

        h.WriteSegment(4, JournalSegmentLine.Add(Tx(1), a));

        // Another instance puts a carry of that number in place while this one reads.
        byte[] other = Content(JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.Lost(Tx(1), _earlier));
        h.Main.At(JournalStep.SessionInputRead, () => h.WriteFile("0000000004.carry", other));

        await Should.ThrowAsync<IOException>(() => h.Main.TakeAsync());

        File.ReadAllBytes(h.Directory.CombineFile("0000000004.carry", PathOptions.None).PathExport).ShouldBe(other);
        (h.HasGroup(a), h.Engine.Session).ShouldBe((true, null));
    }

    [TestMethod]
    public async Task Start_ThatCannotHaveAFilesLockWithinItsBudget_DoesNotFail_AndLeavesThatRollbackForARun()
    {
        var h = new JournalEngineTestHarness();
        Guid a = h.NewAddedFile(), b = h.NewAddedFile(), c = h.NewAddedFile();

        h.WriteSegment(1, JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.Add(Tx(1), b), JournalSegmentLine.Add(Tx(2), c));

        // An add of the session before, whose line was confirmed just before that session ended, still holds its file's lock.
        var held = await h.Host.FileLocks.LockAsync(b);

        var result = await h.Main.TakeAsync();

        // The start took each lock only if it was free. Every other group is gone, and the rollback that it could not finish is in memory with
        // the file that is left, its U in the carry and no E.
        (result.TransactionsRolledBack, result.RollbacksFinished, result.RollbacksUnfinished, h.Host.BusyRemovals).ShouldBe((2, 1, 1, 1));
        (h.HasGroup(a), h.HasGroup(b), h.HasGroup(c)).ShouldBe((false, true, false));
        (h.StateOf(Tx(1)), h.StateOf(Tx(2))).ShouldBe((JournalReadState.RollingBack, JournalReadState.Ended));

        h.Main.Files().ToDictionary(file => file.Key, file => (file.Value.TransactionId, file.Value.Phase, file.Value.IsReported)).ShouldBe(
            new Dictionary<Guid, (JournalTransactionId, JournalFilePhase, bool)> { [b] = (Tx(1), JournalFilePhase.RollingBack, false) });

        // The add returns, and a run finishes the rollback.
        held.Dispose();

        var finished = await h.Engine.FinishRollbacksAsync();

        (finished.Finished, h.HasGroup(b), h.StateOf(Tx(1)), h.Engine.TransactionCount).ShouldBe((1, false, JournalReadState.Ended, 0));
    }

    [TestMethod]
    public async Task Start_WhoseTokenIsCancelledAlready_ChangesNothing_InMemoryOrOnDisk()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var open = await h.Main.OpenAsync();
        var staged = await h.Main.StagedAsync();
        var names = h.FileNames();

        // An instance that has been disposed ends no transaction and puts no carry in place.
        await Should.ThrowAsync<OperationCanceledException>(
            async () => await h.Engine.StartSessionAsync(new FakeJournalLockHold(), TimeSpan.Zero, new CancellationToken(canceled: true)));

        (open.State, staged.State, h.Engine.TransactionCount, h.Engine.FileCount).ShouldBe((JournalTransactionState.Open, JournalTransactionState.Staged, 2, 2));
        (h.Engine.Session, h.Main.Session!.IsEnded).ShouldBe((h.Main.Session, false));
        h.FileNames().ShouldBe(names);
    }

    [TestMethod]
    public async Task Start_ThatIsCancelledWhileItWaitsForAFilesLock_Stops_AndTheNextStartFinishesTheRollbacksOfItsCarry()
    {
        var h = new JournalEngineTestHarness();
        Guid a = h.NewAddedFile(), b = h.NewAddedFile();
        using var cancellation = new CancellationTokenSource();

        h.WriteSegment(1, JournalSegmentLine.Add(Tx(1), a), JournalSegmentLine.Add(Tx(2), b));
        h.Host.Removing = _ => cancellation.Cancel();

        // The dispose of the instance comes once the journal's part has made its first change: it goes on until one of its waits sees it.
        await Should.ThrowAsync<OperationCanceledException>(() => h.Main.TakeAsync(cancellation.Token));

        h.FileNames().ShouldBe(["0000000001.carry", "0000000002.log"]);
        (h.Main.Session, h.Engine.Session!.IsEnded).ShouldBe((null, true));
        new[] { a, b }.Count(h.HasGroup).ShouldBe(1);

        h.Host.Removing = null;
        var result = await h.NewInstance().TakeAsync();

        // The rollback that it had finished has its E, and the other is finished now.
        (result.TransactionsRolledBack, result.RollbacksFinished, h.HasGroup(a), h.HasGroup(b)).ShouldBe((0, 1, false, false));
        (h.StateOf(Tx(1)), h.StateOf(Tx(2))).ShouldBe((null, JournalReadState.Ended));
    }

    [TestMethod]
    public async Task Start_EndsEveryTransactionInMemory_EmptiesTheSet_AndThenHoldsWhatItsCarryHolds()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var open = await h.Main.OpenAsync(adds: 2);
        var staged = await h.Main.AttemptingAsync(adds: 1, deletions: 1);
        var lost = await h.Main.AttemptingAsync(adds: 1);
        var late = await h.Main.AttemptingAsync(adds: 1);
        var unfinished = await h.Main.OpenAsync(adds: 1);
        var stuck = h.Main.FilesOf(unfinished).Single();
        (int Transactions, int Files, bool HasLostReading, bool HasLateNote)? afterEnding = null;

        (await h.Engine.RollbackAsync(lost)).Outcome.ShouldBe(JournalRollbackOutcome.BecameLost);
        h.Engine.TryMarkReported(staged.TransactionId).ShouldBeTrue();

        h.Time.Advance(h.Options.LongestDatabaseCommit + TimeSpan.FromSeconds(1));
        h.Engine.TryBeginAttempt(staged).ShouldBe(JournalAttemptResult.Started);
        h.Engine.EndOverAgeStaged().ShouldBe(1);
        (await h.Engine.CommitAsync(late)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);

        h.Host.SetStuck(stuck, true);
        (await h.Engine.RollbackAsync(unfinished)).Outcome.ShouldBe(JournalRollbackOutcome.Unfinished);

        (h.Engine.TransactionCount, h.Engine.FileCount).ShouldBe((4, 5));
        var first = h.Main.Session!;

        h.Main.At(JournalStep.SessionTransactionsEnded, () =>
        {
            afterEnding = (
                h.Engine.TransactionCount, h.Engine.FileCount, h.Engine.TryGetLostTimestamp(lost.TransactionId, out _),
                h.Engine.IsLateCommitNoted(late.TransactionId));
        });

        h.Main.Hold!.GiveUp();
        var result = await h.Main.TakeAsync();

        // Step 3, in memory: the one that was not staged is abandoned, and the staged one is lost. The set was emptied, and the readings of the
        // lost transactions went with the session. So did the notes of late commits, until the start had read: the late commit that no run has
        // acted on is in its input, and is noted again.
        afterEnding.ShouldBe((0, 0, false, false));
        (result.Abandoned, result.Lost).ShouldBe((1, 1));
        (open.State, staged.State, lost.State, unfinished.State).ShouldBe(
            (JournalTransactionState.Abandoned, JournalTransactionState.Lost, JournalTransactionState.Lost, JournalTransactionState.RolledBack));

        new[] { open, staged, lost, unfinished }.ShouldAllBe(t => t.IsFinished && ReferenceEquals(t.Session, first));

        // Step 6: what the carry holds. The two rollbacks, of which one is still stuck, and the two lost transactions, each with its files.
        (result.TransactionsRolledBack, result.TransactionsMadeLost, result.RollbacksFinished, result.RollbacksUnfinished).ShouldBe((1, 1, 1, 1));
        (h.StateOf(open), h.StateOf(staged), h.StateOf(lost), h.StateOf(late), h.StateOf(unfinished)).ShouldBe(
            (JournalReadState.Ended, JournalReadState.Lost, JournalReadState.Lost, JournalReadState.Committed, JournalReadState.RollingBack));

        h.Main.Files().ToDictionary(f => f.Key, f => (f.Value.TransactionId, f.Value.Phase, f.Value.IsReported)).ShouldBe(
            new Dictionary<Guid, (JournalTransactionId, JournalFilePhase, bool)>
            {
                [h.LinesOf(staged)[0].FileGuid] = (staged.TransactionId, JournalFilePhase.Lost, false),
                [h.LinesOf(lost)[0].FileGuid] = (lost.TransactionId, JournalFilePhase.Lost, false),
                [stuck] = (unfinished.TransactionId, JournalFilePhase.RollingBack, false),
            },
            ignoreOrder: true);

        h.Engine.IsLateCommitNoted(late.TransactionId).ShouldBeTrue();
        h.Engine.IsLateCommitNoted(staged.TransactionId).ShouldBeFalse();

        // The entries of the new session are objects of its own: the transactions of the session before are in memory nowhere.
        h.Engine.TransactionCount.ShouldBe(3);
        h.Engine.TryGetLostTimestamp(staged.TransactionId, out _).ShouldBeTrue();
        h.Engine.TryGetLostTimestamp(lost.TransactionId, out _).ShouldBeFalse();
    }

    [TestMethod]
    public async Task Start_NotesEveryLateCommitThatItsInputHolds_UntilARunHasActedOnIt()
    {
        var h = await StartedAsync();
        var lost = await h.Main.AttemptingAsync();
        var forgotten = await h.Main.AttemptingAsync();
        var committed = await h.Main.AttemptingAsync();

        // Two transactions become lost while their database commits are in flight. A run writes the lost file of the second and, with its
        // carry in place, drops its lines: from then on the lost file is the transaction.
        h.Time.Advance(h.Options.LongestDatabaseCommit + TimeSpan.FromSeconds(1));
        h.Engine.TryBeginAttempt(committed).ShouldBe(JournalAttemptResult.Started);
        h.Engine.EndOverAgeStaged().ShouldBe(2);
        h.Engine.ForgetLost([forgotten.TransactionId]).ShouldBe(1);

        // Both database commits return, and each is written as a late commit. A third transaction commits in the ordinary way.
        (await h.Engine.CommitAsync(lost)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        (await h.Engine.CommitAsync(forgotten)).Outcome.ShouldBe(JournalCommitOutcome.CommittedLate);
        (await h.Engine.CommitAsync(committed)).Outcome.ShouldBe(JournalCommitOutcome.Committed);

        // What a run that had dropped the lines of the second leaves of it in the journal is its lone C. The test stands in for that run.
        h.Main.Hold!.GiveUp();
        h.WriteSegment(
            1,
            [.. h.Read().Lines.Where(l => l.Transaction != forgotten.TransactionId || l.Kind is JournalSegmentLineKind.Committed)]);

        (h.StateOf(lost), h.StateOf(forgotten)).ShouldBe((JournalReadState.Committed, JournalReadState.LateCommit));

        // The session ends before a run has acted on either line, and a new one starts: in the same process, and in another.
        foreach (var owner in new[] { h.Main, h.NewInstance() })
        {
            await owner.TakeAsync();

            // The note is what the journal says. A run that resolves before it reads, as a run does, still finds both noted, and puts
            // neither lost transaction to the database: the commit stands.
            owner.Engine.IsLateCommitNoted(lost.TransactionId).ShouldBeTrue();
            owner.Engine.IsLateCommitNoted(forgotten.TransactionId).ShouldBeTrue();
            owner.Engine.IsLateCommitNoted(committed.TransactionId).ShouldBeFalse();

            // Both lines are carried as they are, for the run that acts on them.
            (h.StateOf(lost), h.Read().Transactions[lost.TransactionId].WasLost, h.StateOf(forgotten))
                .ShouldBe((JournalReadState.Committed, true, JournalReadState.LateCommit));

            owner.Hold!.GiveUp();
        }

        // Once a run has acted on a line, its note is forgotten.
        await h.Main.TakeAsync();

        h.Engine.ForgetLateCommit(forgotten.TransactionId).ShouldBeTrue();
        (h.Engine.IsLateCommitNoted(forgotten.TransactionId), h.Engine.IsLateCommitNoted(lost.TransactionId)).ShouldBe((false, true));
    }

    [TestMethod]
    public async Task Start_WhileARollbackOfTheSessionBeforeIsRemovingGroups_KeepsItsFilesInTheSet_AndFinishesTheSameRollback()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var transaction = await h.Main.OpenAsync(adds: 2);
        var files = h.Main.FilesOf(transaction);
        var removing = new RepoOwnerTestHarness.Gate();
        int? filesAfterEnding = null;
        int removals = 0;

        h.Host.Removing = _ =>
        {
            if (Interlocked.Increment(ref removals) is 1)
                removing.Enter();
        };

        // The rollback is inside the removal of its first group, under that file's lock, when the session ends and a new one starts.
        var rollback = Task.Run(() => h.Engine.RollbackAsync(transaction).AsTask());
        removing.WaitUntilReached();

        h.Main.At(JournalStep.SessionTransactionsEnded, () => filesAfterEnding = h.Main.FilesOf(transaction).Count);
        h.Main.Hold!.GiveUp();

        var result = await h.Main.TakeAsync();

        // The files of the rollback in progress were kept until the carry's entry took their place. The start read the U, finished what it
        // could, and left the file whose lock the old rollback holds for a run.
        filesAfterEnding.ShouldBe(2);
        (result.TransactionsRolledBack, result.RollbacksFinished, result.RollbacksUnfinished).ShouldBe((0, 0, 1));
        h.Main.FilesOf(transaction).Count.ShouldBe(1);

        removing.Open();

        // The old rollback finds its session ended: it removes nothing more and changes nothing in the set.
        (await rollback.WaitAsync(RepoOwnerTestHarness.Timeout)).Outcome.ShouldBe(JournalRollbackOutcome.SessionEnded);
        h.Main.FilesOf(transaction).Count.ShouldBe(1);

        (await h.Engine.FinishRollbacksAsync()).Finished.ShouldBe(1);

        files.ShouldAllBe(f => !h.HasGroup(f));
        (h.Engine.FileCount, h.Engine.TransactionCount, h.StateOf(transaction)).ShouldBe((0, 0, JournalReadState.Ended));
    }

    [TestMethod]
    public async Task Start_CountsTheLostFilesByTheirNames_ListsTheDayFoldersOfTheWaitingFiles_AndRemovesTheTemporaryFiles()
    {
        var h = new JournalEngineTestHarness();
        var lost = h.Journal.LostDirectory;
        var waiting = h.Journal.WaitingDirectory;

        // Two lost files, of which one has been reported to the backup, and names that the repository did not write.
        File.WriteAllText(new JournalLostFileName(Tx(1), h.UtcNow.AddHours(-3)).GetFile(lost).PathExport, string.Empty);
        File.WriteAllText(new JournalLostFileName(Tx(2), h.UtcNow.AddHours(-30), isReported: true).GetFile(lost).PathExport, string.Empty);
        File.WriteAllText(lost.CombineFile("0000000000000003.20261111T020000Z.gone", PathOptions.None).PathExport, string.Empty);
        File.WriteAllText(lost.CombineFile("notes.txt", PathOptions.None).PathExport, string.Empty);
        lost.CombineDirectory("0000000000000004.20261111T020000Z.lost", PathOptions.None).Create();

        waiting.CombineDirectory("20261110", PathOptions.None).Create();
        waiting.CombineDirectory("20261108", PathOptions.None).Create();
        waiting.CombineDirectory("2026-11-09", PathOptions.None).Create();
        File.WriteAllText(waiting.CombineFile("20261107", PathOptions.None).PathExport, string.Empty);

        h.WriteFile("00000000000000aa.tmp", [1]);
        h.WriteFile("00000000000000ab.tmp", []);
        h.WriteFile("other.tmp", [1]);

        // A transaction that the start itself makes lost has no lost file until a run writes one, and is not counted.
        h.WriteSegment(1, JournalSegmentLine.Add(Tx(5), h.NewAddedFile()), JournalSegmentLine.Staged(Tx(5)));

        var result = await h.Main.TakeAsync();

        (result.TransactionsMadeLost, result.LostFiles, result.OldestLostFileAge, result.TemporaryFilesRemoved)
            .ShouldBe((1, 2, TimeSpan.FromHours(30), 2));

        result.WaitingDays.ShouldBe([new DateTime(2026, 11, 8, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc)]);
        h.FileNames().ShouldBe(["0000000001.carry", "0000000002.log", "other.tmp"]);
        lost.GetChildFiles().Count().ShouldBe(4);
    }

    [TestMethod]
    public async Task Start_WhoseLostFileIsDatedAheadOfTheClock_ReportsNoAge()
    {
        var h = new JournalEngineTestHarness();

        File.WriteAllText(new JournalLostFileName(Tx(1), h.UtcNow.AddDays(2)).GetFile(h.Journal.LostDirectory).PathExport, string.Empty);

        var result = await h.Main.TakeAsync();

        (result.LostFiles, result.OldestLostFileAge).ShouldBe((1, TimeSpan.Zero));
    }

    [TestMethod]
    public async Task Start_MustNotOverlapAnotherStartOrTheFinishingOfRollbacks()
    {
        var h = await JournalEngineTestHarness.StartedAsync();
        var gate = h.Main.HoldAt(JournalStep.SessionTransactionsEnded);

        h.Main.Hold!.GiveUp();
        var take = Task.Run(() => h.Main.TakeAsync());
        gate.WaitUntilReached();

        await Should.ThrowAsync<InvalidOperationException>(async () => await h.Engine.FinishRollbacksAsync());
        await Should.ThrowAsync<InvalidOperationException>(async () => await h.Engine.StartSessionAsync(new FakeJournalLockHold(), TimeSpan.Zero));

        gate.Open();
        await take.WaitAsync(RepoOwnerTestHarness.Timeout);

        (await h.Engine.FinishRollbacksAsync()).IsOwner.ShouldBeTrue();
    }
}
