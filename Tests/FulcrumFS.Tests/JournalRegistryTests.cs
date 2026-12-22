using System.Runtime.CompilerServices;
using FulcrumFS.Journal;
using Singulink.Threading;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class JournalRegistryTests
{
    // The journal lock

    [TestMethod]
    public void Lock_IsHeldOnlyInsideItsScope()
    {
        var journalLock = new LeafLock();

        journalLock.IsHeldByCurrentThread.ShouldBeFalse();
        journalLock.EnsureNotHeld();
        Should.Throw<InvalidOperationException>(journalLock.EnsureHeld);

        using (journalLock.EnterGuard())
        {
            journalLock.IsHeldByCurrentThread.ShouldBeTrue();
            journalLock.EnsureHeld();
            Should.Throw<InvalidOperationException>(journalLock.EnsureNotHeld);
        }

        journalLock.IsHeldByCurrentThread.ShouldBeFalse();
    }

    [TestMethod]
    public void Lock_EnteredTwiceByOneThread_Throws()
    {
        var journalLock = new LeafLock();

        using (journalLock.EnterGuard())
        {
            // It is a leaf: a hold never contains another.
            Should.Throw<LockRecursionException>(() =>
            {
                using (journalLock.EnterGuard())
                {
                }
            });

            journalLock.IsHeldByCurrentThread.ShouldBeTrue();
        }

        journalLock.IsHeldByCurrentThread.ShouldBeFalse();
    }

    [TestMethod]
    public void Lock_HeldByAnotherThread_IsNotHeldByThisOne()
    {
        var journalLock = new LeafLock();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();

        var holder = Task.Run(() =>
        {
            using (journalLock.EnterGuard())
            {
                entered.Set();
                release.Wait();
            }
        });

        entered.Wait();
        journalLock.IsHeldByCurrentThread.ShouldBeFalse();
        journalLock.EnsureNotHeld();

        release.Set();
        holder.Wait();
    }

    // The registry

    [TestMethod]
    public void Registry_UsedWithoutTheLock_Throws()
    {
        var journalLock = new LeafLock();
        var registry = new JournalRegistry(journalLock);
        var record = NewRecord();

        Should.Throw<InvalidOperationException>(() => registry.Add(record));
        Should.Throw<InvalidOperationException>(() => registry.Contains(record.TransactionId));
        Should.Throw<InvalidOperationException>(() => registry.TryAddFile(record, NewFile()));
        Should.Throw<InvalidOperationException>(() => registry.RemoveFiles(record));
        Should.Throw<InvalidOperationException>(() => registry.GetFileCount(record));
        Should.Throw<InvalidOperationException>(() => registry.TryGetFile(NewFile(), out _));
        Should.Throw<InvalidOperationException>(() => _ = registry.TransactionCount);
        Should.Throw<InvalidOperationException>(() => _ = registry.FileCount);
    }

    [TestMethod]
    public void Registry_Transactions_AreEnteredFoundAndForgotten()
    {
        var journalLock = new LeafLock();
        var registry = new JournalRegistry(journalLock);
        var first = NewRecord();
        var second = NewRecord();

        using (journalLock.EnterGuard())
        {
            registry.Add(first);
            registry.Add(second);

            registry.TransactionCount.ShouldBe(2);
            registry.Contains(first.TransactionId).ShouldBeTrue();
            registry.TryGet(second.TransactionId, out var found).ShouldBeTrue();
            found.ShouldBeSameAs(second);
            registry.Transactions.ShouldBe([first, second], ignoreOrder: true);

            registry.Remove(first).ShouldBeTrue();
            registry.Remove(first).ShouldBeFalse();

            registry.Contains(first.TransactionId).ShouldBeFalse();
            registry.TryGet(first.TransactionId, out _).ShouldBeFalse();
            registry.TransactionCount.ShouldBe(1);

            // An entry is forgotten only by the object that is entered, not by another with the same ID.
            registry.Remove(new JournalTransaction(second.TransactionId, _session, JournalTransactionState.Open, beganTimestamp: 0)).ShouldBeFalse();
            registry.Contains(second.TransactionId).ShouldBeTrue();
        }
    }

    [TestMethod]
    public void Registry_Files_AreHeldOnceWithTheirTransaction()
    {
        var journalLock = new LeafLock();
        var registry = new JournalRegistry(journalLock);
        var record = NewRecord();
        var other = NewRecord();
        var file = NewFile();

        using (journalLock.EnterGuard())
        {
            registry.TryAddFile(record, file).ShouldBeTrue();

            // A file is in the set once: the ID of a new file is never taken.
            registry.TryAddFile(record, file).ShouldBeFalse();
            registry.TryAddFile(other, file).ShouldBeFalse();

            registry.FileCount.ShouldBe(1);
            registry.GetFileCount(record).ShouldBe(1);
            registry.GetFileCount(other).ShouldBe(0);

            registry.TryGetFile(file, out var owner).ShouldBeTrue();
            owner.ShouldBeSameAs(record);
            registry.TryGetFile(NewFile(), out _).ShouldBeFalse();

            // Only the record that entered a file takes it out.
            registry.RemoveFile(other, file).ShouldBeFalse();
            registry.RemoveFile(record, file).ShouldBeTrue();
            registry.RemoveFile(record, file).ShouldBeFalse();

            registry.FileCount.ShouldBe(0);
            registry.GetFileCount(record).ShouldBe(0);
        }
    }

    [TestMethod]
    public void Registry_RemoveFiles_TakesOutTheFilesOfOneTransactionOnly()
    {
        var journalLock = new LeafLock();
        var registry = new JournalRegistry(journalLock);
        var first = NewRecord();
        var second = NewRecord();
        var firstFiles = Enumerable.Range(0, 50).Select(_ => NewFile()).ToList();
        var secondFiles = Enumerable.Range(0, 50).Select(_ => NewFile()).ToList();

        using (journalLock.EnterGuard())
        {
            // Entered in turn, as the adds of two transactions that run side by side are.
            for (int i = 0; i < 50; i++)
            {
                registry.TryAddFile(first, firstFiles[i]).ShouldBeTrue();
                registry.TryAddFile(second, secondFiles[i]).ShouldBeTrue();
            }

            registry.FileCount.ShouldBe(100);

            registry.RemoveFiles(first);

            registry.FileCount.ShouldBe(50);
            registry.GetFileCount(first).ShouldBe(0);
            registry.GetFileCount(second).ShouldBe(50);
            firstFiles.ShouldAllBe(file => !Contains(registry, file));
            secondFiles.ShouldAllBe(file => Contains(registry, file));

            // A record with no files left can add again.
            registry.TryAddFile(first, firstFiles[0]).ShouldBeTrue();
            registry.RemoveFiles(first);
            registry.RemoveFiles(second);
            registry.RemoveFiles(second);

            registry.FileCount.ShouldBe(0);
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public void Registry_RemoveFile_AtAnyPlace_KeepsTheOtherFilesOfTheTransaction(int removed)
    {
        var journalLock = new LeafLock();
        var registry = new JournalRegistry(journalLock);
        var record = NewRecord();
        var files = Enumerable.Range(0, 5).Select(_ => NewFile()).ToList();

        using (journalLock.EnterGuard())
        {
            foreach (var file in files)
                registry.TryAddFile(record, file).ShouldBeTrue();

            registry.RemoveFile(record, files[removed]).ShouldBeTrue();

            registry.GetFileCount(record).ShouldBe(4);
            Contains(registry, files[removed]).ShouldBeFalse();

            // The rest are still reached through the record, which is what its finishing depends on.
            registry.RemoveFiles(record);
            registry.FileCount.ShouldBe(0);
        }
    }

    [TestMethod]
    public void Registry_TrimmedAfterAPeak_KeepsWhatItHolds()
    {
        const int Count = 10_000;

        var journalLock = new LeafLock();
        var registry = new JournalRegistry(journalLock);
        var records = Enumerable.Range(0, Count).Select(_ => NewRecord()).ToList();
        var files = Enumerable.Range(0, Count).Select(_ => NewFile()).ToList();

        using (journalLock.EnterGuard())
        {
            for (int i = 0; i < Count; i++)
            {
                registry.Add(records[i]);
                registry.TryAddFile(records[i], files[i]).ShouldBeTrue();
                registry.CountDeletion(records[i]);
            }

            for (int i = 1; i < Count; i++)
            {
                registry.RemoveFiles(records[i]);
                registry.ReleaseDeletions(records[i]);
                registry.Remove(records[i]).ShouldBeTrue();
            }

            registry.TrimAfterPeak();

            registry.TransactionCount.ShouldBe(1);
            registry.FileCount.ShouldBe(1);
            registry.HeldDeletionCount.ShouldBe(1);
            registry.TryGet(records[0].TransactionId, out var found).ShouldBeTrue();
            found.ShouldBeSameAs(records[0]);
            registry.TryGetFile(files[0], out var owner).ShouldBeTrue();
            owner.ShouldBeSameAs(records[0]);

            // It takes what comes after the peak as before.
            registry.Add(records[1]);
            registry.TryAddFile(records[1], files[1]).ShouldBeTrue();
            registry.GetFileCount(records[1]).ShouldBe(1);
        }
    }

    [TestMethod]
    public void Registry_CopyFilesTo_GivesEachFileTheStateOfItsTransaction()
    {
        var journalLock = new LeafLock();
        var registry = new JournalRegistry(journalLock);
        var files = new Dictionary<Guid, JournalFileStatus>();

        // A deletion of the file waits for a transaction that no run has reported: one that is not staged, or staged and not marked.
        (JournalTransactionState State, bool Reported, JournalFilePhase Phase, bool HoldsDeletions, bool CanBeReferenced)[] cases =
        [
            (JournalTransactionState.Open, false, JournalFilePhase.Open, true, true),
            (JournalTransactionState.Staged, false, JournalFilePhase.Staged, true, true),
            (JournalTransactionState.Staged, true, JournalFilePhase.Staged, false, true),
            (JournalTransactionState.RollingBack, false, JournalFilePhase.RollingBack, false, false),

            // Lost, with no lost file yet: a commit that was in flight can still land, and nothing but a resolution is held up.
            (JournalTransactionState.Lost, false, JournalFilePhase.Lost, false, true),
        ];

        var entered = new List<(Guid File, JournalTransaction Transaction)>();

        using (journalLock.EnterGuard())
        {
            foreach (var (state, reported, _, _, _) in cases)
            {
                var transaction = new JournalTransaction(NewId(), _session, state, beganTimestamp: 0) { IsReported = reported };
                var file = NewFile();

                registry.Add(transaction);
                registry.TryAddFile(transaction, file).ShouldBeTrue();
                entered.Add((file, transaction));
            }

            registry.CopyFilesTo(files);
        }

        files.Count.ShouldBe(cases.Length);

        for (int i = 0; i < cases.Length; i++)
        {
            var status = files[entered[i].File];
            string because = cases[i].State + (cases[i].Reported ? ", reported" : string.Empty);

            status.TransactionId.ShouldBe(entered[i].Transaction.TransactionId, because);
            status.Phase.ShouldBe(cases[i].Phase, because);
            status.IsReported.ShouldBe(cases[i].Reported, because);
            status.HoldsDeletions.ShouldBe(cases[i].HoldsDeletions, because);
            status.CanStillBeReferenced.ShouldBe(cases[i].CanBeReferenced, because);
        }
    }

    [TestMethod]
    public void Registry_AddFlagsTo_MakesEveryFileOfTheSetIndeterminate_WhateverTheStateOfItsTransaction()
    {
        var journalLock = new LeafLock();
        var registry = new JournalRegistry(journalLock);
        var flags = new JournalFileFlagsTable();
        var files = new List<Guid>();
        JournalTransactionState[] states =
            [JournalTransactionState.Open, JournalTransactionState.Staged, JournalTransactionState.RollingBack, JournalTransactionState.Lost];

        using (journalLock.EnterGuard())
        {
            foreach (var state in states)
            {
                var transaction = new JournalTransaction(NewId(), _session, state, beganTimestamp: 0);
                registry.Add(transaction);

                for (int i = 0; i < 3; i++)
                {
                    files.Add(NewFile());
                    registry.TryAddFile(transaction, files[^1]).ShouldBeTrue();
                }
            }

            registry.AddFlagsTo(flags);
        }

        flags.Complete();

        flags.Files.ToArray().ShouldBe(files, ignoreOrder: true);
        files.ShouldAllBe(f => flags.Get(f) == JournalFileFlags.Indeterminate);
    }

    private static bool Contains(JournalRegistry registry, Guid file) => registry.TryGetFile(file, out _);

    private static JournalTransactionId NewId() => JournalTransactionId.Create();

    // The registry asks nothing of the session of a transaction, so these share one that was never started.
    private static readonly JournalSession _session = (JournalSession)RuntimeHelpers.GetUninitializedObject(typeof(JournalSession));

    private static JournalTransaction NewRecord() => new(NewId(), _session, JournalTransactionState.Open, beganTimestamp: 0);

    private static Guid NewFile() => FileId.CreateSequential().Guid;
}
