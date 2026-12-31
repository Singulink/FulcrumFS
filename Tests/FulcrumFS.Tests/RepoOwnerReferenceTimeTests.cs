using FulcrumFS.Backup;
using static FulcrumFS.BackupPolicyTestSupport;

namespace FulcrumFS;

// The reference time source of an instance (the plan's 10.5): when a repository has it asked, what the owner says of the time under a policy, and that a source which
// hangs holds nothing up. ReferenceTimeValidationTests has the validation itself.
[PrefixTestClass]
public sealed class RepoOwnerReferenceTimeTests
{
    private static readonly TimeSpan _timeout = RepoOwnerTestHarness.Timeout;
    private static readonly TimeSpan _allowed = TimeSpan.FromMinutes(5);
    private static readonly BackupPolicy _policy = new(Month, "local");

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task SessionStart_AsksTheSource_IfThePolicyGoesByIt()
    {
        var h = await CreateAsync(_policy);
        var source = new ScriptedTimeSource();
        await using var owner = await OpenAsync(h, source);

        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
        await RepoOwnerTestHarness.WaitUntilAsync(() => h.Time.ManualTimersSet is 0);
        owner.LookAtTime(_policy).ShouldBe(new(h.Time.UtcNow.UtcDateTime, h.Time.GetTimestamp(), BackupTimeValidation.ReferenceSource));
        source.Calls.ShouldBe(1);

        // A later session asks once the answer no longer counts, and not before.
        await TakeAgainAsync(owner);
        source.Calls.ShouldBe(1);
        h.Time.UtcNow += TimeSpan.FromHours(1);
        await TakeAgainAsync(owner);
        await RepoOwnerTestHarness.WaitUntilAsync(() => source.Calls is 2);
    }

    // The time between questions that fail grows, but not for a repository that is opened: a host that has mended its source and starts again finds that out.
    [TestMethod]
    public async Task SessionStart_AndAChangeOfPolicy_AskAMinuteAfterAFailure_HoweverManyThereWere()
    {
        var h = await CreateAsync(_policy);
        var source = new ScriptedTimeSource { Offset = null };
        await using var owner = await OpenAsync(h, source);

        for (int calls = 1; calls <= 5; calls++)
        {
            await WaitForCallsAsync(calls);
            h.Time.Advance(SourceTimeValidation.GetRetryDelay(calls));
            owner.LookAtTime(_policy);
        }

        await WaitForCallsAsync(6);
        h.Time.Advance(SourceTimeValidation.RetryDelay - TimeSpan.FromTicks(1));
        await TakeAgainAsync(owner);
        h.Time.ManualTimersSet.ShouldBe(0);

        h.Time.Advance(TimeSpan.FromTicks(1));
        owner.LookAtTime(_policy);
        h.Time.ManualTimersSet.ShouldBe(0);
        source.Calls.ShouldBe(6);
        await TakeAgainAsync(owner);
        await WaitForCallsAsync(7);

        h.Time.Advance(SourceTimeValidation.RetryDelay);
        source.Offset = TimeSpan.Zero;
        var longer = new BackupPolicy(Month * 2, "local");
        await owner.SetBackupPolicyAsync(longer, BackupPolicyChanges.None, TestContext.CancellationToken);
        await WaitForCallsAsync(8);
        owner.LookAtTime(longer).IsValidated.ShouldBeTrue();

        async Task WaitForCallsAsync(int calls)
        {
            await RepoOwnerTestHarness.WaitUntilAsync(() => source.Calls == calls && h.Time.ManualTimersSet is 0);
        }
    }

    [TestMethod]
    public async Task SessionStart_AsksNothing_IfThePolicyGoesByTheSystemClock_OrThereIsNone()
    {
        var source = new ScriptedTimeSource();
        await using var none = await OpenAsync(await CreateAsync(null), source);
        var h = await CreateAsync(NewPolicy("local"));
        await using var owner = await OpenAsync(h, source);

        owner.LookAtTime(NewPolicy("local")).ShouldBe(new(h.Time.UtcNow.UtcDateTime, h.Time.GetTimestamp(), BackupTimeValidation.SystemClock));
        (await owner.LookAtTimeAsync(BackupTimeValidation.SystemClock, _allowed, SourceTimeValidation.MaxAge, TestContext.CancellationToken)).ValidatedBy.ShouldBe(BackupTimeValidation.SystemClock);
        source.Calls.ShouldBe(0);
    }

    [TestMethod]
    public async Task Attach_AsksTheSource()
    {
        var source = new ScriptedTimeSource();
        await using var owner = await OpenAsync(await CreateAsync(null), source);

        await owner.SetBackupPolicyAsync(_policy, BackupPolicyChanges.None, TestContext.CancellationToken);
        await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task Instance_WithoutASource_ValidatesNothingUnderAPolicyThatGoesByOne()
    {
        var h = await CreateAsync(_policy);
        await using var noSource = await OpenAsync(h, null);
        noSource.LookAtTime(_policy).NotValidated.ShouldBe(new TimeNotValidated(TimeNotValidatedReason.NoSource));
        (await noSource.LookAtTimeAsync(BackupTimeValidation.ReferenceSource, _allowed, SourceTimeValidation.MaxAge, TestContext.CancellationToken)).IsValidated.ShouldBeFalse();
        noSource.IsInsideTimeSourceCall.ShouldBeFalse();
    }

    [TestMethod]
    public async Task ManyRepositories_WithOneSource_AskOnce_AndEachGoesByItsAllowedOffset()
    {
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromMinutes(2) };
        var first = new RepoOwnerTestHarness();
        var owners = new List<RepoOwner>();

        try
        {
            for (int i = 0; i < 10; i++)
                owners.Add(await OpenAsync(await CreateAsync(_policy, first), source));

            foreach (var owner in owners)
                (await owner.LookAtTimeAsync(BackupTimeValidation.ReferenceSource, _allowed, SourceTimeValidation.MaxAge, TestContext.CancellationToken)).IsValidated.ShouldBeTrue();

            owners[0].LookAtTime(new BackupPolicy(Month, "local") { AllowedClockOffset = TimeSpan.FromMinutes(1) }).IsValidated.ShouldBeFalse();
            source.Calls.ShouldBe(1);
        }
        finally
        {
            foreach (var owner in owners)
                await owner.DisposeAsync();
        }
    }

    // A trim goes by what the chain records, which can be behind the policy.
    [TestMethod]
    public async Task LookForATrim_GoesByTheValuesThatItIsGiven_AndNotByThePolicy()
    {
        var h = await CreateAsync(_policy);
        var source = new ScriptedTimeSource { Offset = TimeSpan.FromMinutes(2) };
        await using var owner = await OpenAsync(h, source);
        var hour = TimeSpan.FromHours(1);

        (await LookAsync(BackupTimeValidation.ReferenceSource, _allowed)).ValidatedBy.ShouldBe(BackupTimeValidation.ReferenceSource);
        var refused = (await LookAsync(BackupTimeValidation.ReferenceSource, TimeSpan.FromMinutes(1))).NotValidated.ShouldNotBeNull();
        (refused.Reason, refused.LastOffset).ShouldBe((TimeNotValidatedReason.OffsetNotAllowed, source.Offset));
        (await LookAsync(BackupTimeValidation.SystemClock, _allowed)).ValidatedBy.ShouldBe(BackupTimeValidation.SystemClock);

        // An answer that is too old for it, and a pass that ends while another is waited for.
        source.Hold();
        h.Time.Advance(hour + TimeSpan.FromTicks(1));
        using var cancellation = new CancellationTokenSource();
        var look = owner.LookAtTimeAsync(BackupTimeValidation.ReferenceSource, _allowed, hour, cancellation.Token).AsTask();
        look.IsCompleted.ShouldBeFalse();
        await cancellation.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => look);

        ValueTask<CheckedTime> LookAsync(BackupTimeValidation validation, TimeSpan allowed)
        {
            return owner.LookAtTimeAsync(validation, allowed, hour, TestContext.CancellationToken);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Source_ThatHangs_HoldsUpNoSessionEndAndNoDispose(bool isBlocking)
    {
        var h = await CreateAsync(_policy);
        var source = new ScriptedTimeSource();
        using var isOver = new ManualResetEventSlim();
        var held = source.Hold();

        if (isBlocking)
        {
            source.Script = _ =>
            {
                isOver.Wait(_timeout, CancellationToken.None);
                return new((TimeSpan?)null);
            };
        }

        try
        {
            var owner = await OpenAsync(h, source);
            await source.Asked.WaitAsync(_timeout, TestContext.CancellationToken);
            var look = owner.LookAtTimeAsync(BackupTimeValidation.ReferenceSource, _allowed, SourceTimeValidation.MaxAge, TestContext.CancellationToken).AsTask();

            // The clock does not move, so the question is not over while the session ends, starts again and is disposed.
            await TakeAgainAsync(owner).WaitAsync(_timeout, TestContext.CancellationToken);
            await owner.DisposeAsync().AsTask().WaitAsync(_timeout / 2, TestContext.CancellationToken);
            (look.IsCompleted, source.Calls).ShouldBe((false, 1));

            h.Time.Advance(SourceTimeValidation.QuestionLimit);
            (await look.WaitAsync(_timeout, TestContext.CancellationToken)).IsValidated.ShouldBeFalse();
        }
        finally
        {
            isOver.Set();
            held.TrySetResult(null);
        }
    }

    [TestMethod]
    public async Task WaitForTargets_FromInsideTheSource_IsRefused_InEveryRepositoryThatUsesIt()
    {
        var h = await CreateAsync(_policy);
        var source = new ScriptedTimeSource();
        await using var other = await OpenAsync(await CreateAsync(NewPolicy("local"), h), source);
        await using var unrelated = await OpenAsync(await CreateAsync(NewPolicy("local"), h), new ScriptedTimeSource());
        var seen = new TaskCompletionSource<(bool, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);

        source.Script = async token =>
        {
            try
            {
                (await Should.ThrowAsync<InvalidOperationException>(() => other.WaitForTargetsAsync(null, null, token)))
                    .Message.ShouldContain("the reference time source");
                (await unrelated.WaitForTargetsAsync(null, null, token)).Count.ShouldBe(1);
                seen.SetResult((other.IsInsideTimeSourceCall, unrelated.IsInsideTimeSourceCall));
            }
            catch (Exception ex)
            {
                seen.SetException(ex);
            }

            return TimeSpan.Zero;
        };

        await using var owner = await OpenAsync(h, source);
        (await seen.Task.WaitAsync(_timeout, TestContext.CancellationToken)).ShouldBe((true, false));
        (await other.WaitForTargetsAsync(null, null, TestContext.CancellationToken)).Count.ShouldBe(1);
    }

    // A repository with the policy, whose owners share the validation of the clock with those of another one if one is given.
    private static async Task<RepoOwnerTestHarness> CreateAsync(BackupPolicy? policy, RepoOwnerTestHarness? sharing = null)
    {
        var h = sharing is null ? new RepoOwnerTestHarness() : new RepoOwnerTestHarness { ReferenceTime = sharing.ReferenceTime };
        await h.CreateRepositoryAsync();

        if (policy is not null)
            h.AttachPolicyOnDisk(policy);

        return h;
    }

    private static async Task<RepoOwner> OpenAsync(RepoOwnerTestHarness h, IReferenceTimeSource? source)
    {
        var owner = h.NewOwner(backupServices: new RecordingProvider().ToServices(source));
        (await owner.TryEnsureLockAsync(_timeout)).Status.ShouldBe(RepoLockStatus.Held);

        return owner;
    }

    private static async Task TakeAgainAsync(RepoOwner owner)
    {
        RepoOwnerTestHarness.FailHealthCheck(owner);
        (await owner.TryEnsureLockAsync(_timeout)).Status.ShouldBe(RepoLockStatus.Held);
    }
}
