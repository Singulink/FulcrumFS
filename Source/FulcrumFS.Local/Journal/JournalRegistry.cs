using Singulink.Collections;

namespace FulcrumFS.Journal;

/// <summary>
/// What the owner holds in memory about the journal: the transactions that are not finished, and the one set of the files that those transactions
/// added.
/// </summary>
/// <remarks>
/// <para>
/// A transaction is here while it is not staged, staged, being rolled back, or lost and not yet written as a lost file. A transaction of the
/// journal that is unfinished by its lines and is not here was written by an instance that had lost the repository lock, and a run decides it
/// from its lines.</para>
/// <para>
/// The set holds each file once, as the GUID of its ID and not as a <see cref="FileId"/> object, grouped by the transaction that added it, which is
/// compared by reference. A transaction keeps no list of its own adds: the set gives up all the files of one transaction when the transaction is
/// finished, and takes out any one file, such as that of an add that fails, in constant time. What the set reports for a file is derived from its
/// transaction, so a file has nothing of its own to hold.</para>
/// <para>
/// It also counts the deletions that all transactions together hold in memory, which bounds them (see
/// <see cref="JournalEngineOptions.TotalDeletionSpillThreshold"/>). The deletions themselves are the transactions' own.</para>
/// <para>
/// Nothing here is thread-safe: every member is called under the journal lock, and throws if it is not held. No member allocates once the two tables
/// have grown to their working size, but for <see cref="TrimAfterPeak"/>, which gives back what they hold far beyond it.</para>
/// </remarks>
internal sealed class JournalRegistry(LeafLock journalLock)
{
    private readonly Dictionary<JournalTransactionId, JournalTransaction> _transactions = [];
    private readonly GroupedSet<JournalTransaction, Guid> _files = new(ReferenceEqualityComparer.Instance, null);
    private int _heldDeletionCount;

    /// <summary>
    /// Gets the number of files in the set.
    /// </summary>
    public int FileCount
    {
        get {
            journalLock.EnsureHeld();
            return _files.ItemCount;
        }
    }

    /// <summary>
    /// Gets the number of transactions in memory.
    /// </summary>
    public int TransactionCount
    {
        get {
            journalLock.EnsureHeld();
            return _transactions.Count;
        }
    }

    /// <summary>
    /// Gets the number of deletions that the transactions which are open or staged hold in memory, all together.
    /// </summary>
    public int HeldDeletionCount
    {
        get {
            journalLock.EnsureHeld();
            return _heldDeletionCount;
        }
    }

    /// <summary>
    /// Gets the transactions in memory. Enumerating them allocates nothing. The registry must not be changed while they are enumerated.
    /// </summary>
    public Dictionary<JournalTransactionId, JournalTransaction>.ValueCollection Transactions
    {
        get {
            journalLock.EnsureHeld();
            return _transactions.Values;
        }
    }

    /// <summary>
    /// Enters a transaction in memory.
    /// </summary>
    public void Add(JournalTransaction transaction)
    {
        journalLock.EnsureHeld();
        _transactions.Add(transaction.TransactionId, transaction);
    }

    /// <summary>
    /// Forgets a transaction, and returns <see langword="false"/> if it is not the one that is in memory under its ID. Its files are not taken out
    /// of the set by this (see <see cref="RemoveFiles"/>).
    /// </summary>
    public bool Remove(JournalTransaction transaction)
    {
        journalLock.EnsureHeld();

        return _transactions.TryGetValue(transaction.TransactionId, out var existing) && ReferenceEquals(existing, transaction) &&
            _transactions.Remove(transaction.TransactionId);
    }

    /// <summary>
    /// Forgets every transaction and empties the set, and gives back the memory that a peak made them take.
    /// </summary>
    public void Clear()
    {
        journalLock.EnsureHeld();

        foreach (var transaction in _transactions.Values)
            ReleaseDeletions(transaction);

        _transactions.ClearAndTrim();
        _files.ClearAndTrim();
    }

    /// <summary>
    /// Gives back the memory that a peak made the two tables take, if they hold far less now. A run calls this at its end, and nothing that ends a
    /// transaction does: a trim copies what the tables hold.
    /// </summary>
    public void TrimAfterPeak()
    {
        journalLock.EnsureHeld();

        _transactions.TrimAfterPeak();
        _files.TrimAfterPeak();
    }

    /// <summary>
    /// Counts one more deletion that a transaction holds in memory, in the hold in which the transaction gets it.
    /// </summary>
    public void CountDeletion(JournalTransaction transaction)
    {
        journalLock.EnsureHeld();

        transaction.CountedDeletions++;
        _heldDeletionCount++;
    }

    /// <summary>
    /// Takes the deletions of a transaction out of the count, once: in the hold in which it writes them out, or in which it is no longer open or
    /// staged. A transaction that has none counted changes nothing.
    /// </summary>
    public void ReleaseDeletions(JournalTransaction transaction)
    {
        journalLock.EnsureHeld();

        _heldDeletionCount -= transaction.CountedDeletions;
        transaction.CountedDeletions = 0;
    }

    /// <summary>
    /// Returns <see langword="true"/> if a transaction with the specified ID is in memory.
    /// </summary>
    public bool Contains(JournalTransactionId id)
    {
        journalLock.EnsureHeld();
        return _transactions.ContainsKey(id);
    }

    /// <summary>
    /// Gets the transaction with the specified ID if it is in memory.
    /// </summary>
    public bool TryGet(JournalTransactionId id, [MaybeNullWhen(false)] out JournalTransaction transaction)
    {
        journalLock.EnsureHeld();
        return _transactions.TryGetValue(id, out transaction);
    }

    /// <summary>
    /// Enters a file in the set as added by a transaction, and returns <see langword="false"/> if the set already holds the file.
    /// </summary>
    public bool TryAddFile(JournalTransaction transaction, Guid fileGuid)
    {
        journalLock.EnsureHeld();
        return _files.TryAdd(transaction, fileGuid);
    }

    /// <summary>
    /// Takes one file of a transaction out of the set, and returns <see langword="false"/> if the set does not hold the file for that
    /// transaction. A file that another transaction has entered since is left alone.
    /// </summary>
    public bool RemoveFile(JournalTransaction transaction, Guid fileGuid)
    {
        journalLock.EnsureHeld();
        return _files.Remove(transaction, fileGuid);
    }

    /// <summary>
    /// Takes every file of a transaction out of the set.
    /// </summary>
    public void RemoveFiles(JournalTransaction transaction)
    {
        journalLock.EnsureHeld();
        _files.RemoveGroup(transaction);
    }

    /// <summary>
    /// Gets the number of files that a transaction has in the set.
    /// </summary>
    public int GetFileCount(JournalTransaction transaction)
    {
        journalLock.EnsureHeld();
        return _files.GetItemCount(transaction);
    }

    /// <summary>
    /// Copies the files that a transaction has in the set to an array that is large enough for them (see <see cref="GetFileCount"/>), and returns
    /// their number.
    /// </summary>
    public int CopyFiles(JournalTransaction transaction, Guid[] destination)
    {
        journalLock.EnsureHeld();

        if (!_files.TryGetGroup(transaction, out var files))
            return 0;

        files.CopyTo(destination);
        return files.Count;
    }

    /// <summary>
    /// Gets the transaction that added a file, if the set holds the file.
    /// </summary>
    public bool TryGetFile(Guid fileGuid, [MaybeNullWhen(false)] out JournalTransaction transaction)
    {
        journalLock.EnsureHeld();
        return _files.TryGetGroupKey(fileGuid, out transaction);
    }

    /// <summary>
    /// Copies the set to a dictionary: each file with the state of the transaction that added it, as it is at this moment.
    /// </summary>
    public void CopyFilesTo(Dictionary<Guid, JournalFileStatus> destination)
    {
        journalLock.EnsureHeld();
        destination.EnsureCapacity(destination.Count + _files.ItemCount);

        // Each transaction's status is worked out once, and its files are walked after a single lookup of the transaction.
        foreach (var files in _files.Groups)
        {
            var status = GetStatus(files.Key);

            foreach (var fileGuid in files)
                destination[fileGuid] = status;
        }
    }

    /// <summary>
    /// Adds the files of the set to the flags of an enumeration. Every file in it is <see cref="JournalFileFlags.Indeterminate"/>, since the transaction
    /// that adds it has not finished, whether it is not staged, staged, lost with no lost file yet, or being rolled back.
    /// </summary>
    public void AddFlagsTo(JournalFileFlagsTable flags)
    {
        journalLock.EnsureHeld();
        flags.EnsureRoom(_files.ItemCount);

        foreach (var fileGuid in _files.Items)
            flags.Add(fileGuid, JournalFileFlags.Indeterminate);
    }

    /// <summary>
    /// Gets what the set reports for the files of a transaction.
    /// </summary>
    public static JournalFileStatus GetStatus(JournalTransaction transaction)
    {
        var phase = transaction.State switch
        {
            JournalTransactionState.Open => JournalFilePhase.Open,
            JournalTransactionState.RollingBack => JournalFilePhase.RollingBack,
            JournalTransactionState.Lost => JournalFilePhase.Lost,
            _ => JournalFilePhase.Staged,
        };

        return new JournalFileStatus(transaction.TransactionId, phase, transaction.IsReported, transaction.BeganTimestamp);
    }
}
