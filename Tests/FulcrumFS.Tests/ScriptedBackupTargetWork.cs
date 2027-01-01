using FulcrumFS.Backup;

namespace FulcrumFS;

// The work on the backup targets as a test scripts it, for the tests of the workers: a pass that nothing was scripted for brings its target to the last change
// set of the pass and does nothing on the target itself. It records every pass, and whether two were ever made for one target at the same time. For a reclaim
// each chain is what its cursor says, unless the test says otherwise.
internal sealed class ScriptedBackupTargetWork : IBackupTargetWork, IBackupChainCheck
{
    private readonly Lock _sync = new();
    private readonly List<BackupTargetPass> _passes = [];
    private readonly List<(string TargetId, Guid ChainId)> _closings = [];
    private readonly List<string> _checks = [];
    private HashSet<string> _running = [];
    private readonly Dictionary<string, Func<BackupTargetPass, Task>> _scripts = [];
    private readonly Dictionary<string, Queue<HeldPass>> _held = [];

    // What a target answers to the question for its highest number.
    public Func<string, CancellationToken, Task<long>> HighestRun { get; set; } = (_, _) => Task.FromResult(0L);

    // What it says of the chains that are open there.
    public Func<string, IReadOnlyList<BackupChainInfo>> OpenChains { get; set; } = _ => [];

    // What the closing of a chain does.
    public Func<string, CancellationToken, Task> Closing { get; set; } = (_, _) => Task.CompletedTask;

    // What a reclaim finds when it looks at the chain of a target: a chain that does not match throws.
    public Func<string, BackupChainPosition, CancellationToken, Task> ChainCheck { get; set; } = (_, _, _) => Task.CompletedTask;

    public bool HasOverlapped { get; private set; }

    // The targets whose chain a reclaim has looked at, in order.
    public List<string> Checks
    {
        get {
            lock (_sync)
                return [.. _checks];
        }
    }

    public List<(string TargetId, Guid ChainId)> Closings
    {
        get {
            lock (_sync)
                return [.. _closings];
        }
    }

    public List<BackupTargetPass> Passes
    {
        get {
            lock (_sync)
                return [.. _passes];
        }
    }

    // Notes that another instance has the repository from here on. What the one before it has begun may still return, and is not at the same time as anything of this
    // one: its passes were cancelled, and get nothing done any more.
    public void NoteNewInstance()
    {
        lock (_sync)
            _running = [];
    }

    public List<BackupTargetPass> PassesOf(string targetId) => Passes.FindAll(p => p.TargetId == targetId);

    // Whether a pass of a target is inside the work.
    public bool IsRunning(string targetId)
    {
        lock (_sync)
            return _running.Contains(targetId);
    }

    // The numbers of the last change sets of the passes of a target, in order.
    public List<long> RunsOf(string targetId) => PassesOf(targetId).ConvertAll(p => p.Through.Run);

    // What every pass of a target does from now on, or null for what a pass does by itself.
    public void Script(string targetId, Func<BackupTargetPass, Task>? script)
    {
        lock (_sync)
        {
            if (script is null)
                _scripts.Remove(targetId);
            else
                _scripts[targetId] = script;
        }
    }

    // Has no reclaim destroy anything, for a test that looks at the change sets which the targets have. Every reclaim finds a chain in use.
    public void KeepEverything()
    {
        ChainCheck = (_, _, _) => throw new BackupTargetException(BackupTargetErrorKind.LeaseHeld, "Another writer holds the chain.");
    }

    // Has the next pass of the target that none is waiting for yet block until it is released.
    public HeldPass HoldNext(string targetId, bool ignoresCancellation = false)
    {
        var held = new HeldPass(ignoresCancellation);

        lock (_sync)
        {
            if (!_held.TryGetValue(targetId, out var queue))
                _held.Add(targetId, queue = []);

            queue.Enqueue(held);
        }

        return held;
    }

    // Brings the target of a pass to its last change set, as far as the repository's files go.
    public static async Task SucceedAsync(BackupTargetPass pass)
    {
        if (pass.StartsBase && pass.Position.HasNoChain)
            await pass.WriteBaseAsync(new BackupBaseFile(Guid.NewGuid(), pass.Target.Content, pass.Through));

        await ApplyAsync(pass, pass.Through);

        if (pass.Position.Base is not null)
            await pass.RemoveBaseAsync();
    }

    // Moves the cursor of the target of a pass to a change set.
    public static async Task ApplyAsync(BackupTargetPass pass, ChangeSetReference through)
    {
        var position = pass.Position;

        if (position.Cursor is not { } cursor)
            await pass.WriteCursorAsync(new BackupCursorFile(position.Base.ShouldNotBeNull().ChainId, pass.Target.Content, through));
        else if (cursor.AsOf.Run < through.Run)
            await pass.WriteCursorAsync(cursor with { AsOf = through });
    }

    public async Task MakePassAsync(BackupTarget target, BackupTargetPass pass, CancellationToken cancellationToken)
    {
        HeldPass? held = null;
        Func<BackupTargetPass, Task>? script;
        HashSet<string> running;

        lock (_sync)
        {
            _passes.Add(pass);
            running = _running;

            if (!running.Add(pass.TargetId))
                HasOverlapped = true;

            if (_held.TryGetValue(pass.TargetId, out var queue))
                queue.TryDequeue(out held);

            _scripts.TryGetValue(pass.TargetId, out script);
        }

        try
        {
            if (held is not null)
                await held.EnterAsync(pass);

            await (script ?? SucceedAsync)(pass);
        }
        finally
        {
            lock (_sync)
                running.Remove(pass.TargetId);
        }
    }

    public async Task<BackupTargetHoldings> GetHoldingsAsync(BackupTarget target, BackupTargetRequest request, CancellationToken cancellationToken)
    {
        return new(await HighestRun(request.TargetId, cancellationToken), OpenChains(request.TargetId));
    }

    // A check holds the writer of the chain, as a pass does.
    public async Task CheckAsync(BackupTarget target, BackupTargetRequest request, BackupChainPosition expected, CancellationToken cancellationToken)
    {
        HashSet<string> running;

        lock (_sync)
        {
            _checks.Add(request.TargetId);
            running = _running;

            if (!running.Add(request.TargetId))
                HasOverlapped = true;
        }

        try
        {
            await ChainCheck(request.TargetId, expected, cancellationToken);
        }
        finally
        {
            lock (_sync)
                running.Remove(request.TargetId);
        }
    }

    public Task CloseChainAsync(BackupTarget target, BackupTargetRequest request, Guid chainId, CancellationToken cancellationToken)
    {
        lock (_sync)
            _closings.Add((request.TargetId, chainId));

        return Closing(request.TargetId, cancellationToken);
    }

    // A pass that blocks. One that ignores its cancellation is like a call to a target that hangs.
    internal sealed class HeldPass(bool ignoresCancellation)
    {
        private readonly TaskCompletionSource<BackupTargetPass> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BackupTargetPass> EnteredAsync() => _entered.Task.WaitAsync(RepoOwnerTestHarness.Timeout);

        public bool IsEntered => _entered.Task.IsCompleted;

        // Lets the pass go on with what it does.
        public void Release() => _released.TrySetResult();

        public void Fail(Exception exception) => _released.TrySetException(exception);

        public async Task EnterAsync(BackupTargetPass pass)
        {
            _entered.TrySetResult(pass);
            await _released.Task.WaitAsync(ignoresCancellation ? CancellationToken.None : pass.CancellationToken);
        }
    }
}
