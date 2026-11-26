using FulcrumFS.Journal;

namespace FulcrumFS;

// Stands in for one hold of the repository lock: it answers "am I still the owner by this hold", and is given up as the owner gives a hold up, by
// telling the session that was started under it first.
internal sealed class FakeJournalLockHold : IJournalLockHold
{
    private int _checks;
    private int _giveUps;
    private volatile bool _isGivenUp;

    // The session that was started under this hold, which a give-up ends first, as the owner does.
    public JournalSession? Session { get; set; }

    // Asked at each ownership check, with the number of the check, starting at one.
    public Func<int, bool> IsOwner { get; set; } = _ => true;

    // Called at the start of each ownership check, before anything is answered: a test can hold the check up, note where it falls, or throw.
    public Action? Checking { get; set; }

    // Whether a check that fails gives the hold up before it answers, as the owner's hold does. A test turns it off to show that the session
    // does not rely on it.
    public bool GivesItselfUp { get; set; } = true;

    // Called at the start of each give-up, before anything is done: a test can hold a give-up up.
    public Action? GivingUp { get; set; }

    public int Checks => Volatile.Read(ref _checks);

    // The number of times the hold was asked to give itself up, by anybody.
    public int GiveUps => Volatile.Read(ref _giveUps);

    public bool IsGivenUp => _isGivenUp;

    public bool ConfirmOwnership()
    {
        int number = Interlocked.Increment(ref _checks);
        Checking?.Invoke();

        if (!_isGivenUp && IsOwner(number))
            return true;

        if (GivesItselfUp)
            GiveUp();

        return false;
    }

    public void GiveUp()
    {
        GivingUp?.Invoke();
        Session?.NoteLockGivenUp();

        Interlocked.Increment(ref _giveUps);
        _isGivenUp = true;
    }
}
