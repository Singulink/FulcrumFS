namespace FulcrumFS;

/// <content>
/// The upgrade of a repository of format version 1 or 2, which a take makes once it has the lock file and before anything else.
/// </content>
internal sealed partial class RepoOwner
{
    // Whether the take that is under way is upgrading the repository. An open waits for such a take past its bound (see OpenAsync).
    private volatile bool _isUpgrading;

    // What an upgrade did in a take that then failed before its session start could hand it on. Only takes read and write it, and they are made one
    // after the other. Without it a complete upgrade would never be reported: the next take finds a repository that needs none.
    private RepoUpgradeResult? _upgradeNotHandedOn;

    /// <summary>
    /// Gets or sets the test hook that is called at each <see cref="RepoUpgradeStep"/> of an upgrade that a take makes. <see langword="null"/> in all
    /// production use.
    /// </summary>
    internal Action<RepoUpgradeStep, string?>? UpgradeStepHook { get; set; }

    // MUST BE CALLED BY A TAKE, WITH THE LOCK FILE OPEN AND BEFORE THE TAKE READS THE INFO FILE. Upgrades a repository of format version 1 or 2 if the
    // options allow it, and refuses it with nothing changed if not; carries on an upgrade that is under way whatever the options say (the plan's
    // section 12). Returns null if the repository needs no upgrade, or if the base directory holds none: the take finds out what it is by itself.
    //
    // A committed journal of format version 2 that the upgrade finds damaged is queued as a notice the moment it is read, which never throws: the
    // journal is removed once its lines are in a lost file, and nothing would report it again.
    //
    // ACTS BY PATH: covered by the repository lock, whose file the take has open and which no other instance can have, though no session ID is
    // written yet and nothing has confirmed ownership. The upgrade writes no session ID and does not touch the segments or the carry of the
    // journal, so a take that a dispose cancels stops at its next entry and leaves what the next take carries on.
    private RepoUpgradeResult? Upgrade(CancellationToken cancellationToken)
    {
        if (!Layout.IsRepository)
            return _upgradeNotHandedOn;

        var info = Layout.ReadAnyInfoFile();

        if (!RepoUpgrade.IsNeeded(info))
            return _upgradeNotHandedOn;

        ThrowIfUpgradeRefused(info);

        var upgrade = new RepoUpgrade(Layout, _time)
        {
            DamagedJournalFound = name => EnqueueFileNotice(RepoOwnerNotice.ForDamagedCleanupJournal(name)),
            StepHook = UpgradeStepHook,
        };

        _isUpgrading = true;

        try
        {
            return _upgradeNotHandedOn = upgrade.Run(info, cancellationToken);
        }
        finally
        {
            _isUpgrading = false;
        }
    }

    // MUST BE CALLED BY A TAKE, BEFORE IT OPENS THE LOCK FILE, which creates it: an instance that is not allowed to upgrade refuses a repository of
    // format version 1 or 2 with nothing changed in it, not even a lock file left behind. The info file is read without the lock, which is safe
    // because it is only ever replaced as a whole, and the check is made again under the lock.
    private void RefuseUpgradeBeforeTheLock()
    {
        if (!_options.AllowUpgrade && Layout.IsRepository)
            ThrowIfUpgradeRefused(Layout.ReadAnyInfoFile());
    }

    private void ThrowIfUpgradeRefused(InfoFile info)
    {
        if (!RepoUpgrade.IsNeeded(info) || info.IsUpgrading || _options.AllowUpgrade)
            return;

        // SEAM (the change-over of the public types): the option is named as a literal while the version 2 options are LegacyFileRepoOptions. The
        // version 3 FileRepoOptions takes the name back with nameof.
        throw new NotSupportedException(
            $"The FulcrumFS repository at '{Layout.BaseDirectory.PathDisplay}' has format version {info.Versions.Format}, which this version of " +
            $"FulcrumFS opens only by upgrading it to format version {InfoFile.SupportedVersion} in place. FulcrumFS 2.x cannot open it once it is " +
            "upgraded. To upgrade it, set FileRepoOptions.MinimumFormatVersion to Version3 or Latest; to keep it as it is, use FulcrumFS 2.x.");
    }

    // MUST BE CALLED BY A TAKE, once its session start has queued what an upgrade did.
    private void NoteUpgradeHandedOn() => _upgradeNotHandedOn = null;

    // MUST BE CALLED WITHIN THE STATE LOCK. The take that is under way if it is upgrading the repository, which an open waits for past its bound: an
    // upgrade converts the whole cleanup directory of format version 2, which can hold more than an access wait allows for.
    private Task? GetUpgradingTakeLocked() => _isUpgrading ? _take : null;
}
