namespace FulcrumFS;

/// <content>
/// The upgrade of a repository of format version 1 or 2, which a take makes once it has the lock file and before anything else.
/// </content>
internal sealed partial class RepoOwner
{
    // The most results that wait to be handed on. A take that fails again and again after an upgrade that cannot complete adds one each time, and
    // what it would report is the same entries left again: the oldest go.
    private const int MaxUpgradesNotHandedOn = 16;

    // Whether the take that is under way is upgrading the repository. An open waits for such a take past its bound (see OpenAsync).
    private volatile bool _isUpgrading;

    // What the upgrades did that takes made and that no session start has handed on yet, the oldest first. A take that fails before its session
    // start leaves what its upgrade did here for the next take that completes one. Only takes read and write it, and they are made one after the
    // other. Without it a complete upgrade would never be reported, since the next take finds a repository that needs none, and neither would what
    // such a take did of an upgrade that the next take carries on.
    private List<RepoUpgradeResult>? _upgradesNotHandedOn;

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="RepoUpgradeStep"/> of an upgrade that a take makes. <see langword="null"/> in all
    /// production use.
    /// </summary>
    internal Action<RepoUpgradeStep, string?>? UpgradeStepHook { get; set; }

    // MUST BE CALLED BY A TAKE, WITH THE LOCK FILE OPEN AND BEFORE THE TAKE READS THE INFO FILE. Upgrades a repository of format version 1 or 2 if the
    // options allow it, and refuses it with nothing changed if not; carries on an upgrade that is under way whatever the options say (the plan's
    // section 12). Returns what the upgrades did that no session start has handed on yet, this take's last, or null if there is none: the repository
    // needs no upgrade, or the base directory holds none, which the take finds out by itself, and no earlier take left a result.
    //
    // A committed journal of format version 2 that the upgrade finds damaged is queued as a notice the moment it is read, which never throws: the
    // journal is set aside in the leftovers directory once its lines are in a lost file, and nothing reads it there to report it again.
    //
    // ACTS BY PATH: covered by the repository lock, whose file the take has open and which no other instance can have, though no session ID is
    // written yet and nothing has confirmed ownership. The upgrade writes no session ID and does not touch the segments or the carry of the
    // journal, so a take that a dispose cancels stops at its next entry and leaves what the next take carries on.
    private List<RepoUpgradeResult>? Upgrade(CancellationToken cancellationToken)
    {
        if (!Layout.IsRepository)
            return _upgradesNotHandedOn;

        var info = Layout.ReadAnyInfoFile();

        if (!RepoUpgrade.IsNeeded(info))
            return _upgradesNotHandedOn;

        ThrowIfUpgradeRefused(info);

        var upgrade = new RepoUpgrade(Layout, _time)
        {
            DamagedJournalFound = name => EnqueueFileNotice(RepoOwnerNotice.ForDamagedCleanupJournal(name)),
            StepHook = UpgradeStepHook,
        };

        _isUpgrading = true;

        try
        {
            var result = upgrade.Run(info, cancellationToken);
            var notHandedOn = _upgradesNotHandedOn ??= [];

            if (notHandedOn.Count is MaxUpgradesNotHandedOn)
                notHandedOn.RemoveAt(0);

            notHandedOn.Add(result);
            return notHandedOn;
        }
        finally
        {
            _isUpgrading = false;
        }
    }

    // MUST BE CALLED BY A TAKE, BEFORE IT OPENS THE LOCK FILE, which creates it: refuses a backup chain, and refuses a repository of format version 1
    // or 2 if the instance is not allowed to upgrade it, with nothing changed in the directory, not even a lock file left behind. The reading of the
    // info file is what refuses the chain, by its mark or by the chain.info beside it. It is made without the lock, which is safe because
    // the file is only ever replaced as a whole, and both checks are made again under the lock. A file that looks missing here because its owner is
    // replacing it is refused nothing: the lock file is there then, and is held.
    private void RefuseBeforeTheLock()
    {
        if (Layout.IsRepository)
            ThrowIfUpgradeRefused(Layout.ReadAnyInfoFile());
    }

    private void ThrowIfUpgradeRefused(InfoFile info)
    {
        if (!RepoUpgrade.IsNeeded(info) || info.IsUpgrading || _options.AllowUpgrade)
            return;

        throw new NotSupportedException(
            $"The FulcrumFS repository at '{Layout.BaseDirectory.PathDisplay}' has format version {info.Versions.Format}, which this version of " +
            $"FulcrumFS opens only by upgrading it to format version {InfoFile.SupportedVersion} in place. The upgrade cannot be undone: FulcrumFS 2.x " +
            "cannot open the repository afterwards, not even read-only. To upgrade it, stop every process that uses it with FulcrumFS 2.x and set " +
            $"{nameof(FileRepoOptions)}.{nameof(FileRepoOptions.MinimumFormatVersion)} to {nameof(RepoFormatVersion.Version3)} or " +
            $"{nameof(RepoFormatVersion.Latest)}; {nameof(FileRepo)}.{nameof(FileRepo.DryRunUpgrade)} reports what the upgrade would do without " +
            "changing anything. To keep the repository as it is, use FulcrumFS 2.x.");
    }

    // MUST BE CALLED BY A TAKE, once its session start has queued what the upgrades did. The list is the session start's from then on.
    private void NoteUpgradeHandedOn() => _upgradesNotHandedOn = null;

    // MUST BE CALLED WITHIN THE STATE LOCK. The take that is under way if it is upgrading the repository, which an open waits for past its bound: an
    // upgrade converts the whole cleanup directory of format version 2, which can hold more than an access wait allows for.
    private Task? GetUpgradingTakeLocked() => _isUpgrading ? _take : null;
}
