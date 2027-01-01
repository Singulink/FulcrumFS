namespace FulcrumFS;

/// <content>
/// The calls that reach the code of the host: the provider and the targets. How they are marked, the question for the highest number of a target (the plan's
/// 9.2), and the closing of chains that get no more backups (9.1).
/// </content>
internal sealed partial class RepoBackupTargets
{
    // The call of the host's code that the flow of execution is inside, as RepoOwner notes the callbacks of a run.
    private readonly AsyncLocal<TargetCall?> _call = new();

    /// <summary>
    /// Gets a value indicating whether the caller is inside a call that a worker, a question, a reclaim or the closing of a chain makes to the provider or to a
    /// target. A wait for the targets from there could wait for itself. It follows the flow of execution as <see cref="RepoOwner.IsInsideRunCallback"/> does.
    /// </summary>
    public bool IsInsideTargetCall => _call.Value is { IsRunning: true };

    /// <summary>
    /// Gets a value indicating whether the caller is inside the question that a run asks before its steps (see <see cref="AskHighestRunsAsync"/>). The run has its
    /// turn by then, so a housekeeping call from there would wait for a run that waits for the question.
    /// </summary>
    public bool IsInsideTargetQuestion => _call.Value is { IsRunning: true, Kind: TargetCallKind.Question };

    /// <summary>
    /// Asks every target that has no chain yet for the highest run number that it holds for the repository (the plan's 9.2 and decision 184), all at the same
    /// time and for no longer than the usual access wait. A run asks before it enters its steps, since nothing inside them calls a target.
    /// </summary>
    /// <param name="cancellationToken">A token that ends the wait and cancels the questions.</param>
    /// <returns>The targets that answered, whose base the run can start: it seals under a number above every one of theirs. Empty if no target needs a base or
    /// the instance has no session.</returns>
    /// <remarks>
    /// <para>
    /// A target that holds a number above <see cref="MaxHighestRun"/> counts as one that did not answer: it gets no base, and its status says why.</para>
    /// <para>
    /// A target that does not answer in time gets no base from the run, and its status says why. It is cancelled and not waited for, and it is not asked again
    /// before that question has returned, so that no number of calls piles up on a target that hangs.</para>
    /// </remarks>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<IReadOnlyList<BackupTargetHighestRun>> AskHighestRunsAsync(CancellationToken cancellationToken)
    {
        var questions = new List<Question>();

        lock (_sync)
        {
            if (!CanWorkLocked)
                return [];

            foreach (var worker in _workers)
            {
                if (worker.NeedsBase && worker.Slot.Question is null)
                {
                    var question = new Question(worker);
                    worker.Slot.Question = question;
                    questions.Add(question);
                }
            }
        }

        if (questions.Count is 0)
            return [];

        foreach (var question in questions)
            _ = RunDetachedAsync(() => AskAsync(question));

        _owner.StepHook?.Invoke(RepoOwnerStep.BackupTargetsCalled);

        try
        {
            await Task.WhenAll(questions.Select(q => q.Ended)).WaitAsync(AccessWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        finally
        {
            lock (_sync)
            {
                foreach (var question in questions.Where(q => !q.IsOver))
                {
                    question.Abandon();

                    if (!cancellationToken.IsCancellationRequested)
                    {
                        question.Worker.End(PassEnd.Failed, new TimeoutException("The backup target did not answer within the access wait."));
                        question.Worker.IsNumberRefused = false;
                    }
                }
            }
        }

        lock (_sync)
            return [.. questions.Where(q => q.Answer is not null).Select(q => new BackupTargetHighestRun(q.Worker.Target.Id, q.Answer!.Value))];
    }

    /// <summary>
    /// The highest number that a target can hold for the repository's numbers to go on above it: half of those there are. No repository comes near it, at a run
    /// every second for a century, so a number above it was not sealed by one, and the repository would have too few left after it.
    /// </summary>
    public const long MaxHighestRun = BackupText.MaxRun / 2;

    /// <summary>
    /// Returns the targets whose base a run starts, of those that answered it before it entered its steps (see <see cref="AskHighestRunsAsync"/>): the policy
    /// still names the target, and it still has no chain. The run calls this inside its entry, in which no policy is changed.
    /// </summary>
    public IReadOnlyList<string> GetBasesToStart(IReadOnlyList<BackupTargetHighestRun> highestRuns)
    {
        lock (_sync)
        {
            return
            [
                .. _workers
                    .Where(w => w.NeedsBase && highestRuns.Any(h => h.TargetId == w.Target.Id))
                    .Select(w => w.Target.Id),
            ];
        }
    }

    // One question, up to its return. It never throws.
    private async Task AskAsync(Question question)
    {
        string targetId = question.Worker.Target.Id;
        BackupTargetHoldings? holdings = null;
        var end = PassEnd.None;
        Exception? failure = null;

        try
        {
            bool isProvided = await CallAsync(
                targetId,
                TargetCallKind.Question,
                async (target, request) => holdings = await _work!.GetHoldingsAsync(target, request, question.CancellationToken).ConfigureAwait(false),
                question.CancellationToken).ConfigureAwait(false);

            if (!isProvided)
                end = PassEnd.NotProvided;
        }
        catch (Exception ex)
        {
            (end, failure) = (PassEnd.Failed, ex);
        }

        long? answer = holdings?.HighestRun;
        bool isRefused = failure is null && answer > MaxHighestRun;

        if (isRefused)
        {
            (end, failure) = (PassEnd.Failed, new InvalidOperationException(
                $"The backup target gets no first backup, because it holds a backup of this repository with the run number {answer}. The numbers of the " +
                $"repository would have to go on above it, and a number above {MaxHighestRun} is refused, since no run comes to it by itself. Remove the chain " +
                "with that number from the target, or name another target in the backup policy. The next housekeeping run asks the target again."));

            answer = null;
        }

        lock (_sync)
        {
            question.Worker.Slot.Question = null;

            if (!question.IsOver)
            {
                question.Worker.End(end, failure);
                question.Worker.IsNumberRefused = isRefused;

                if (holdings is not null)
                    question.Worker.OtherOpenChains = [.. holdings.OpenChains.Where(c => !question.ClosedMeanwhile.Contains(c.ChainId))];

                question.Complete(answer);
            }

            NotifyLocked();
        }
    }

    /// <summary>
    /// Gets the chains that get no more backups and are still to be closed, in the order in which they were noted.
    /// </summary>
    public IReadOnlyList<BackupChainLeftOpen> GetChainsToClose()
    {
        lock (_sync)
            return _chainsToClose.ConvertAll(c => c.Chain);
    }

    /// <summary>
    /// Keeps chains that get no more backups for the next run to close (see <see cref="StartWork"/>): a session start calls no target. One that cannot be
    /// closed is tried again at each later run, for as long as the instance lives. One that is not known by its ID is left out, since nothing can close it.
    /// </summary>
    public void CloseAtNextRun(IReadOnlyCollection<BackupChainLeftOpen> chains)
    {
        lock (_sync)
            KeepToCloseLocked(chains);
    }

    /// <summary>
    /// Tries to close chains that get no more backups, all at the same time and for no longer than the usual access wait, and returns those that are not closed
    /// by then. These are kept for the next run as in <see cref="CloseAtNextRun"/>, but for those that are not known by their ID, which come last. It is called with
    /// nothing held.
    /// </summary>
    /// <param name="chains">The chains.</param>
    /// <param name="cancellationToken">A token that ends the attempt. It does not throw for it: what is not closed by then is left open.</param>
    public async Task<IReadOnlyList<BackupChainLeftOpen>> CloseChainsAsync(IReadOnlyList<BackupChainLeftOpen> chains, CancellationToken cancellationToken)
    {
        if (chains.Count is 0)
            return chains;

        List<ChainToClose> kept;

        lock (_sync)
            kept = KeepToCloseLocked(chains);

        if (_work is not null && _owner.BackupServices is not null)
            await TryCloseAsync(kept, cancellationToken).ConfigureAwait(false);

        lock (_sync)
            return [.. kept.Where(_chainsToClose.Contains).Select(c => c.Chain), .. chains.Where(c => c.ChainId is null)];
    }

    /// <summary>
    /// Tries to close the chains that are still to be closed, for a run in a repository without a policy, which has no target to work on (see
    /// <see cref="StartWork"/>). It waits for nothing.
    /// </summary>
    public void StartClosingChains()
    {
        lock (_sync)
        {
            if (CanWorkLocked)
                StartClosingLocked();
        }
    }

    // MUST BE CALLED WITHIN THE LOCK, in a session.
    private void StartClosingLocked()
    {
        if (!_chainsToClose.Exists(c => c.Attempt is null))
            return;

        var session = _session!;
        _ = RunDetachedAsync(() => CloseChainsOfRunAsync(session));
    }

    // Tries to close every chain that is still to be closed, as a part of step 8 of a run.
    private async Task CloseChainsOfRunAsync(Session session)
    {
        // A chain is only closed by the owner of the repository. If the check fails, the session has ended, and a run of a later one closes them.
        if (!_owner.ConfirmOwnership())
            return;

        List<ChainToClose> chains;

        lock (_sync)
            chains = _chainsToClose.FindAll(c => c.Attempt is null);

        await TryCloseAsync(chains, session.CancellationToken).ConfigureAwait(false);
    }

    // Makes an attempt for each of the chains that has none under way, and waits for those of all of them for no longer than the access wait. Closing a chain
    // never holds anything up (decision 183), so what has not returned by then is cancelled and not waited for: its callbacks are code of the host.
    private async Task TryCloseAsync(List<ChainToClose> chains, CancellationToken cancellationToken)
    {
        using var cancellation = new HostCancellation(cancellationToken);
        var token = cancellation.Token;
        List<Task> attempts;

        lock (_sync)
            attempts = chains.ConvertAll(c => c.Attempt ??= RunDetachedAsync(() => AttemptToCloseAsync(c, token)));

        _owner.StepHook?.Invoke(RepoOwnerStep.BackupTargetsCalled);

        try
        {
            await Task.WhenAll(attempts).WaitAsync(AccessWait, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (TimeoutException ex)
        {
            lock (_sync)
            {
                foreach (var chain in chains.Where(c => c.Attempt is not null))
                    chain.NoteFailure(new TimeoutException("The backup target did not close the chain within the access wait.", ex));
            }
        }

        cancellation.Cancel();
    }

    // One attempt to close a chain, up to its return. It never throws.
    private async Task AttemptToCloseAsync(ChainToClose chain, CancellationToken cancellationToken)
    {
        var (targetId, chainId) = (chain.Chain.TargetId, chain.Chain.ChainId!.Value);
        bool isClosed = false;
        Exception? failure = null;

        try
        {
            await WaitForCancelledCallsAsync(targetId, cancellationToken).ConfigureAwait(false);

            isClosed = await CallAsync(
                targetId,
                TargetCallKind.Closing,
                (target, request) => _work!.CloseChainAsync(target, request, chainId, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (!isClosed)
                failure = new InvalidOperationException($"The backup target provider of the instance knows no target with the ID '{targetId}'.");
        }
        catch (Exception ex)
        {
            // The target is away, or something else holds the lease of the chain. A later run tries again. What comes of an attempt that was cancelled says
            // nothing more than that.
            if (!cancellationToken.IsCancellationRequested)
                failure = ex;
        }

        lock (_sync)
        {
            chain.Attempt = null;

            if (isClosed)
            {
                _chainsToClose.Remove(chain);

                foreach (var worker in _workers.Where(w => w.Target.Id == targetId))
                    worker.OtherOpenChains = [.. worker.OtherOpenChains.Where(c => c.ChainId != chainId)];

                // The target can have listed its chains before this one was closed, and the answer be on its way.
                if (_slots.TryGetValue(targetId, out var slot))
                    slot.Question?.ClosedMeanwhile.Add(chainId);
            }
            else if (failure is not null)
            {
                chain.NoteFailure(failure);
            }
        }
    }

    // Waits until no pass that was cancelled, and no look of a reclaim, is under way on a target. Either can have the writer of the chain that is to be closed. And
    // a pass that makes a base can be creating the chain at this moment: a closing that found nothing to close would leave it open for good, with nobody who knows.
    private async Task WaitForCancelledCallsAsync(string targetId, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task changed;

            lock (_sync)
            {
                if (!_slots.TryGetValue(targetId, out var slot) || (slot is { Check: null } && slot.Pass is not { IsRevoked: true }))
                    return;

                changed = GetChangedLocked();
            }

            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // Returns what stands for each of the chains, which is there already for one that was noted before.
    private List<ChainToClose> KeepToCloseLocked(IReadOnlyCollection<BackupChainLeftOpen> chains)
    {
        var kept = new List<ChainToClose>(chains.Count);

        foreach (var chain in chains.Where(c => c.ChainId is not null))
        {
            var known = _chainsToClose.Find(c => c.Chain.TargetId == chain.TargetId && c.Chain.ChainId == chain.ChainId);

            if (known is null)
                _chainsToClose.Add(known = new ChainToClose(chain));

            kept.Add(known);
        }

        return kept;
    }

    // Asks the provider for a target and makes a call on it, both marked as calls of the host's code. Returns false if the provider does not know the target.
    private async Task<bool> CallAsync(
        string targetId, TargetCallKind kind, Func<BackupTarget, BackupTargetRequest, Task> action, CancellationToken cancellationToken)
    {
        // Noted in the flow of this method, which the code of the host is called in and which ends with it.
        var call = new TargetCall(kind);
        _call.Value = call;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = new BackupTargetRequest(targetId, RepositoryId);

            if (await _owner.BackupServices!.TargetProvider.GetTargetAsync(request, cancellationToken).ConfigureAwait(false) is not { } target)
                return false;

            cancellationToken.ThrowIfCancellationRequested();
            await action(target, request).ConfigureAwait(false);

            return true;
        }
        finally
        {
            call.End();
        }
    }

    internal enum TargetCallKind
    {
        Pass,
        Question,
        Closing,
        Check,
    }

    // One call of the host's code, which the flow of execution of that code carries. What it started and that goes on is no longer inside it.
    private sealed class TargetCall(TargetCallKind kind)
    {
        private volatile bool _isRunning = true;

        public TargetCallKind Kind { get; } = kind;

        public bool IsRunning => _isRunning;

        public void End() => _isRunning = false;
    }

    // One question to one target. Its state is read and written under the lock.
    internal sealed class Question(Worker worker)
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Worker Worker { get; } = worker;

        public CancellationToken CancellationToken => _cancellation.Token;

        // Completes once the question was answered or failed, or nobody waits for the answer any more.
        public Task Ended => _ended.Task;

        public long? Answer { get; private set; }

        // The chains on the target that the instance has closed since it asked, which the answer can still name as open.
        public HashSet<Guid> ClosedMeanwhile { get; } = [];

        public bool IsOver { get; private set; }

        public void Complete(long? answer)
        {
            IsOver = true;
            Answer = answer;
            _ended.TrySetResult();
        }

        // Cancels the question. An answer that still comes is not used.
        public void Abandon()
        {
            if (IsOver)
                return;

            Complete(null);
            _cancellation.CancelAsync().ObserveFailure();
        }
    }
}

/// <summary>
/// What a target without a chain answered to the question for its highest number (see <see cref="RepoBackupTargets.AskHighestRunsAsync"/>).
/// </summary>
/// <param name="TargetId">The ID of the target.</param>
/// <param name="HighestRun">The highest run number that the target holds for the repository, in any chain, or zero if it holds none.</param>
internal readonly record struct BackupTargetHighestRun(string TargetId, long HighestRun);
