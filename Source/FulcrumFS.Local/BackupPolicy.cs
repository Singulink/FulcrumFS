using System.Collections.Immutable;
using Singulink.Collections;
using Singulink.Enums;

namespace FulcrumFS;

/// <summary>
/// Represents the backup policy of a repository: the targets that hold its chains of backups, and how long a deleted file is kept in them. Two policies
/// with the same values are equal, whatever the order their targets were given in.
/// </summary>
public sealed record BackupPolicy
{
    internal static readonly TimeSpan MinRetention = TimeSpan.FromDays(1);
    internal static readonly TimeSpan MinAllowedClockOffset = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxAllowedClockOffset = TimeSpan.FromHours(1);

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupPolicy"/> class.
    /// </summary>
    /// <param name="retention">The time a deleted file is kept in each chain (see <see cref="Retention"/>).</param>
    /// <param name="firstTarget">The first target. The order of the targets means nothing.</param>
    /// <param name="moreTargets">The other targets, if there are any.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retention"/> is less than 1 day.</exception>
    /// <exception cref="ArgumentException">Two targets have the same ID, or a target is <see langword="null"/>.</exception>
    public BackupPolicy(TimeSpan retention, BackupPolicyTarget firstTarget, params IReadOnlyList<BackupPolicyTarget> moreTargets)
    {
        Retention = retention;
        Targets = [firstTarget, .. moreTargets];
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BackupPolicy"/> class with targets that are given by their IDs and hold all files
    /// (<see cref="BackupTargetContent.AllFiles"/>).
    /// </summary>
    /// <param name="retention">The time a deleted file is kept in each chain (see <see cref="Retention"/>).</param>
    /// <param name="firstTargetId">The ID of the first target (see <see cref="BackupPolicyTarget.Id"/>). The order of the targets means nothing.</param>
    /// <param name="moreTargetIds">The IDs of the other targets, if there are any.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="retention"/> is less than 1 day.</exception>
    /// <exception cref="ArgumentException">An ID is not valid, or two are the same without regard to case.</exception>
    public BackupPolicy(TimeSpan retention, string firstTargetId, params IReadOnlyList<string> moreTargetIds)
        : this(retention, new BackupPolicyTarget(firstTargetId), [.. moreTargetIds.Select(id => new BackupPolicyTarget(id))])
    {
    }

    /// <summary>
    /// Gets or initializes the time a deleted file is kept in each chain after the run that reported its deletion. Must be at least 1 day.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It is kept somewhat longer than that, and then until the next trim. The clock can have been wrong when the run recorded its time, by up to an hour,
    /// which is the largest <see cref="AllowedClockOffset"/> that a policy can have, and it can be wrong now by the one that this policy allows. That makes
    /// about an hour more with the default offset, and up to four hours with an offset of an hour.</para>
    /// <para>
    /// A run whose time was not validated counts as no older than the next one that was. If no run after it is validated either, it counts from a later trim
    /// that has a validated time. So where the reference time source never answers while a run is made, files can be kept for about twice the retention.</para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 day.</exception>
    public TimeSpan Retention
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, MinRetention);
            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes the targets, each of which holds one chain. There is at least one, and no two have the same ID. They are ordered by ID, whatever
    /// the order they were given in.
    /// </summary>
    /// <exception cref="ArgumentException">The value is empty, contains <see langword="null"/>, or contains two targets with the same ID.</exception>
    public IReadOnlyList<BackupPolicyTarget> Targets
    {
        get;
        init {
            ImmutableArray<BackupPolicyTarget> targets = [.. value];

            if (targets.Length is 0)
                throw new ArgumentException("A backup policy must have at least one target.", nameof(value));

            if (targets.Any(t => t is null))
                throw new ArgumentException("The value contains null.", nameof(value));

            targets = targets.Sort(static (x, y) => string.CompareOrdinal(x.Id, y.Id));

            for (int i = 1; i < targets.Length; i++)
            {
                if (targets[i].Id == targets[i - 1].Id)
                    throw new ArgumentException($"A backup policy cannot have two targets with the ID '{targets[i].Id}'.", nameof(value));
            }

            field = EquatableArray.Create(targets);
        }
    }

    /// <summary>
    /// Gets or initializes what the times of the backup runs are validated against. Only validated times let a backup expire. Default is
    /// <see cref="BackupTimeValidation.ReferenceSource"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined value.</exception>
    public BackupTimeValidation TimeValidation
    {
        get;
        init {
            if (!value.IsDefined())
                throw new ArgumentOutOfRangeException(nameof(value), value, "The value is not a defined time validation.");

            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes how far the system clock may be from the reference time source and still count as validated. Must be between 1 second and 1 hour.
    /// Default is 5 minutes. Not used under <see cref="BackupTimeValidation.SystemClock"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1 second or more than 1 hour.</exception>
    public TimeSpan AllowedClockOffset
    {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, MinAllowedClockOffset);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxAllowedClockOffset);
            field = value;
        }
    } = TimeSpan.FromMinutes(5);
}
