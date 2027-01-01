using System.Runtime.CompilerServices;

namespace FulcrumFS.Backup;

/// <summary>
/// The validation of the system clock that every repository in the process (strictly, in the assembly load context) shares (the plan's 10.5 and decision 77): it
/// says whether the time is validated, and asks the reference time sources of the instances rarely, however many repositories there are.
/// </summary>
/// <remarks>
/// <para>
/// <b>There is one validation for each source</b> (see <see cref="SourceTimeValidation"/>, which says when a source is asked and how long an answer holds). A source
/// that says what it is equal to (see <see cref="IReferenceTimeSourceKey"/>) shares it with every source that is equal, and any other source is a source of its
/// own. A source is held weakly, and its validation lasts for as long as a source that has it.</para>
/// <para>
/// <b>There are two looks.</b> <see cref="Look"/> never waits and is for a seal. <see cref="LookAsync"/> waits for an answer that is on its way and is for a trim,
/// which must not act on a time that is not validated. Both ask the source if it is time to, and <see cref="Ask"/> does where a repository begins to need it.
/// Nothing else does: a source that nobody looks at is not asked, and <b>no answer is renewed unless somebody looks.</b> A repository that looks once a day, at its
/// seal, finds the answer of the day before just ended each time: in a test of ten days no look was validated. A look at the start of the run as well, whose answer is
/// not used, is enough to have an answer by the seal, so whoever seals makes both.</para>
/// <para>
/// <b>The clock</b> is the engine's internal one (decision 75): <see cref="Shared"/> runs on the system clock. The library's own tests make a validation of their
/// own on a clock they move.</para>
/// </remarks>
internal sealed class ReferenceTimeValidation
{
    // The greatest age of an answer that the trim of a chain accepts.
    private static readonly TimeSpan _greatestAgeForTrim = TimeSpan.FromHours(1);

    private static ReferenceTimeValidation? _shared;

    private readonly TimeProvider _clock;
    private readonly TimeProvider _timers;

    // Guards the two below where something is added. Held for a few instructions.
    private readonly Lock _sync = new();

    // By the source itself, which this does not keep alive, and by the key of those that have one. A validation is kept by the sources that share it alone.
    private readonly ConditionalWeakTable<IReferenceTimeSource, SourceTimeValidation> _bySource = [];
    private readonly Dictionary<object, WeakReference<SourceTimeValidation>> _byKey = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="ReferenceTimeValidation"/> class.
    /// </summary>
    /// <param name="clock">The clock that is validated, with the monotonic readings that show that it was set.</param>
    /// <param name="timers">What creates the timers, or <see langword="null"/> for <paramref name="clock"/>.</param>
    public ReferenceTimeValidation(TimeProvider clock, TimeProvider? timers = null)
    {
        _clock = clock;
        _timers = timers ?? clock;
    }

    /// <summary>
    /// Gets the validation of the process, on the system clock.
    /// </summary>
    public static ReferenceTimeValidation Shared => LazyInitializer.EnsureInitialized(ref _shared, static () => new(TimeProvider.System));

    /// <summary>
    /// Reads the system clock and says whether it is validated, from what is known, and never waits. If it is time to ask the source, that is started and goes on
    /// by itself. It never throws, whatever the source does.
    /// </summary>
    /// <param name="validation">What times are validated against, from the policy or from the chain. The system clock is validated as it is.</param>
    /// <param name="allowedClockOffset">How far the system clock may be from the reference, from the policy or from the chain.</param>
    /// <param name="source">The reference time source, or <see langword="null"/> if there is none: no time is validated against a reference then.</param>
    public CheckedTime Look(BackupTimeValidation validation, TimeSpan allowedClockOffset, IReferenceTimeSource? source)
    {
        return validation is BackupTimeValidation.ReferenceSource && source is not null
            ? GetValidation(source).Look(source, allowedClockOffset)
            : LookWithoutSource(validation);
    }

    /// <summary>
    /// Has the source asked, if a question is due, where a repository begins to need it: at a session start and where a policy is set. It is a look whose answer
    /// is not used, but one that does not wait for longer than <see cref="SourceTimeValidation.RetryDelay"/> after a question that failed, however many failed
    /// before, so that a restart after a fault was fixed finds that out.
    /// </summary>
    /// <param name="validation">What times are validated against. The system clock asks nothing.</param>
    /// <param name="allowedClockOffset">How far the system clock may be from the reference.</param>
    /// <param name="source">The reference time source, or <see langword="null"/> if there is none.</param>
    public void Ask(BackupTimeValidation validation, TimeSpan allowedClockOffset, IReferenceTimeSource? source)
    {
        if (validation is BackupTimeValidation.ReferenceSource && source is not null)
            GetValidation(source).Ask(source, allowedClockOffset);
    }

    /// <summary>
    /// Reads the system clock and says whether it is validated by an answer that is not too old for the caller, and waits for an answer of the source if it is not.
    /// An answer is waited for no longer than a question may take (see <see cref="SourceTimeValidation.QuestionLimit"/>), or twice that if the clock was set
    /// meanwhile. If the source cannot be asked yet there is nothing to wait for, and the look says so at once.
    /// </summary>
    /// <param name="validation">What times are validated against, from the policy or from the chain.</param>
    /// <param name="allowedClockOffset">How far the system clock may be from the reference, from the policy or from the chain.</param>
    /// <param name="source">The reference time source, or <see langword="null"/> if there is none.</param>
    /// <param name="greatestAge">The greatest age of an answer that the caller accepts: with an older one the look asks and waits, as it does with none. Less than
    /// <see cref="SourceTimeValidation.RetryDelay"/> counts as that, and no answer counts for longer than <see cref="SourceTimeValidation.MaxAge"/> whatever this is.
    /// After questions that did not help, also those of others, the source is not asked for up to <see cref="SourceTimeValidation.MaxRetryDelay"/>, in which there is
    /// no newer answer to be had: a caller that accepts less than that can find the time not validated for as long, though the last answer still counts for others.
    /// </param>
    /// <param name="cancellationToken">A token that ends the wait, and not the question, which others may wait for.</param>
    /// <returns>The time of the clock when the wait was over. It is not validated if the source did not answer, cannot be asked again yet, or disagrees with the
    /// clock.</returns>
    /// <remarks>
    /// <para>
    /// <b>Why a caller that deletes something asks for a recent answer.</b> That the clock is no longer right is seen where the system clock moves against the monotonic
    /// clock, and in two cases it does not. The clocks of a virtual machine that is paused both stop, so it goes on with a clock that is behind and an answer that
    /// still counts. And on Linux the monotonic clock follows the corrections of the system clock's rate, so a slow drift towards a time server that is wrong moves both.
    /// Only another question to the source finds that.</para>
    /// <para>
    /// <b>The limit of the wait is kept by a timer, whose callback needs a thread of the pool,</b> and so does what goes on after the wait. While the pool has no
    /// thread to spare, the wait takes for as long as that lasts. A caller holds nothing that others wait for.</para>
    /// <para>
    /// A look that the source itself makes, while it is asked, would wait for itself. It does not wait.</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public ValueTask<CheckedTime> LookAsync(
        BackupTimeValidation validation, TimeSpan allowedClockOffset, IReferenceTimeSource? source, TimeSpan greatestAge,
        CancellationToken cancellationToken)
    {
        return validation is BackupTimeValidation.ReferenceSource && source is not null
            ? GetValidation(source).LookAsync(source, allowedClockOffset, greatestAge, cancellationToken)
            : new(LookWithoutSource(validation));
    }

    /// <summary>
    /// Reads the system clock and says whether it is validated as a chain asks for, for the trim of that chain (see
    /// <see cref="LookAsync"/>). What is trimmed is decided by the values of the
    /// chain, so they are what the time is validated by, and not those of a policy. No answer older than an hour is accepted.
    /// </summary>
    /// <param name="chain">The content of the <c>chain.info</c>.</param>
    /// <param name="source">The reference time source, or <see langword="null"/> if there is none.</param>
    /// <param name="cancellationToken">A token that ends the wait.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public ValueTask<CheckedTime> LookForTrimAsync(BackupChainInfoFile chain, IReferenceTimeSource? source, CancellationToken cancellationToken)
    {
        return LookAsync(
            validation: chain.TimeValidation, allowedClockOffset: chain.AllowedClockOffset, source, greatestAge: _greatestAgeForTrim, cancellationToken);
    }

    /// <summary>
    /// Returns whether the caller is inside a call that asks the source, or one that shares its validation, whichever repository the question was asked for. A
    /// wait for something that waits for the answer would wait for itself there. It follows the flow of execution as <see cref="RepoOwner.IsInsideRunCallback"/>
    /// does.
    /// </summary>
    public bool IsInsideQuestion(IReferenceTimeSource source) => GetValidation(source).IsInsideQuestion;

    private CheckedTime LookWithoutSource(BackupTimeValidation validation)
    {
        var now = ClockReading.Read(_clock);

        if (validation is not BackupTimeValidation.SystemClock)
            return new(now, new TimeNotValidated(TimeNotValidatedReason.NoSource));

        // A caller could not work out another time from a reading whose two parts do not belong together.
        return now.IsTogether ? new(now.UtcNow, now.Timestamp, validation) : new(now, new TimeNotValidated(TimeNotValidatedReason.ClockStepped));
    }

    private SourceTimeValidation GetValidation(IReferenceTimeSource source)
    {
        if (_bySource.TryGetValue(source, out var validation))
            return validation;

        lock (_sync)
        {
            if (_bySource.TryGetValue(source, out validation))
                return validation;

            object? key = (source as IReferenceTimeSourceKey)?.ValidationKey;

            if (key is null || !_byKey.TryGetValue(key, out var shared) || !shared.TryGetTarget(out validation))
            {
                validation = new SourceTimeValidation(_clock, _timers);

                if (key is not null)
                {
                    // The keys whose sources have all been collected go with the next one that is added.
                    foreach (var (other, reference) in _byKey)
                    {
                        if (!reference.TryGetTarget(out _))
                            _byKey.Remove(other);
                    }

                    _byKey[key] = new(validation);
                }
            }

            _bySource.Add(source, validation);
            return validation;
        }
    }
}
