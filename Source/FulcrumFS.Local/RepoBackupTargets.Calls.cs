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
    /// Gets a value indicating whether the caller is inside a call that a worker, a question or the closing of a chain makes to the provider or to a target. A
    /// wait for the targets from there could wait for itself. It follows the flow of execution as <see cref="RepoOwner.IsInsideRunCallback"/> does.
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
    /// A target that does not answer in time gets no base from the run, and its status says why. It is cancelled and not waited for, and it is not asked again
    /// before that question has returned, so that no number of calls piles up on a target that hangs.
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
                        question.Worker.End(PassEnd.Failed, new TimeoutException("The backup target did not answer within the access wait."));
                }
            }
        }

        lock (_sync)
            return [.. questions.Where(q => q.Answer is not null).Select(q => new BackupTargetHighestRun(q.Worker.Target.Id, q.Answer!.Value))];
    }

    // One question, up to its return. It never throws.
    private async Task AskAsync(Question question)
    {
        string targetId = question.Worker.Target.Id;
        long? answer = null;
        var end = PassEnd.None;
        Exception? failure = null;

        try
        {
            bool isProvided = await CallAsync(
                targetId,
                TargetCallKind.Question,
                async (target, request) => answer = await _work!.GetHighestRunAsync(target, request, question.CancellationToken).ConfigureAwait(false),
                question.CancellationToken).ConfigureAwait(false);

            if (!isProvided)
                end = PassEnd.NotProvided;
        }
        catch (Exception ex)
        {
            (end, failure) = (PassEnd.Failed, ex);
        }

        lock (_sync)
        {
            question.Worker.Slot.Question = null;

            if (!question.IsOver)
            {
                question.Worker.End(end, failure);
                question.Complete(answer);
            }

            NotifyLocked();
        }
    }

    /// <summary>
    /// Keeps chains that get no more backups for the next run to close (see <see cref="StartWork"/>): a session start calls no target.
    /// </summary>
    public void CloseAtNextRun(IReadOnlyCollection<BackupChainLeftOpen> chains)
    {
        lock (_sync)
            _chainsToClose.AddRange(chains);
    }

    /// <summary>
    /// Tries to close chains that get no more backups, all at the same time and for no longer than the usual access wait, and returns those that it could not
    /// close, in their order. It is called with nothing held.
    /// </summary>
    /// <param name="chains">The chains.</param>
    /// <param name="cancellationToken">A token that ends the attempt. It does not throw for it: what is not closed by then is left open.</param>
    public async Task<IReadOnlyList<BackupChainLeftOpen>> CloseChainsAsync(IReadOnlyList<BackupChainLeftOpen> chains, CancellationToken cancellationToken)
    {
        if (chains.Count is 0 || _work is null || _owner.BackupServices is null)
            return chains;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = cancellation.Token;
        bool[] isClosed = new bool[chains.Count];

        var attempts = chains.Select((chain, i) => RunDetachedAsync(async () =>
        {
            try
            {
                bool isProvided = await CallAsync(
                    chain.TargetId, TargetCallKind.Closing, (target, request) => _work.CloseChainAsync(target, request, chain.ChainId, token), token)
                    .ConfigureAwait(false);

                Volatile.Write(ref isClosed[i], isProvided);
            }
            catch
            {
                // Closing a chain never holds anything up (decision 183): it stays open, and can be closed by itself.
            }
        })).ToList();

        _owner.StepHook?.Invoke(RepoOwnerStep.BackupTargetsCalled);

        try
        {
            await Task.WhenAll(attempts).WaitAsync(AccessWait, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }

        await cancellation.CancelAsync().ConfigureAwait(false);
        return [.. chains.Where((_, i) => !Volatile.Read(ref isClosed[i]))];
    }

    // Closes the chains that leftovers named, as a part of step 8 of a run. Each is tried once: what cannot be closed stays open until it is closed by itself. An
    // attempt that the end of the session cut short is made again after the next session's first run.
    private async Task CloseLeftoversAsync(List<BackupChainLeftOpen> chains, Session session)
    {
        // A chain is only closed by the owner of the repository. Made on the thread pool, since the check is I/O.
        IReadOnlyList<BackupChainLeftOpen> left = chains;
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        if (_owner.ConfirmOwnership())
            left = await CloseChainsAsync(chains, session.CancellationToken).ConfigureAwait(false);

        lock (_sync)
        {
            if (_session != session)
                _chainsToClose.AddRange(left);
        }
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
            _ = _cancellation.CancelAsync();
        }
    }
}

/// <summary>
/// What a target without a chain answered to the question for its highest number (see <see cref="RepoBackupTargets.AskHighestRunsAsync"/>).
/// </summary>
/// <param name="TargetId">The ID of the target.</param>
/// <param name="HighestRun">The highest run number that the target holds for the repository, in any chain, or zero if it holds none.</param>
internal readonly record struct BackupTargetHighestRun(string TargetId, long HighestRun);
