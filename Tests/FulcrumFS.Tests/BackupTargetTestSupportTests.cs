using FulcrumFS.Backup;

namespace FulcrumFS;

// The test support of the backup targets itself: the marks of what is not kept yet (see BackupTargetTestGap), and what the fake holds a client of the remote
// backup service to beside the rules that FakeBackupTargetTests has.
[PrefixTestClass]
public sealed class BackupTargetTestSupportTests
{
    // Whoever adds a mark or takes one away changes this, so that it is seen in the change.
    private const int KnownGapCount = 1;

    // One of this class only, which is not in force: an AccessDenied where there is to be an Unreachable.
    private static readonly BackupTargetTestGap _gap = new(
        typeof(BackupTargetTestSupportTests),
        nameof(KnownGap_IsInconclusiveForTheFailureThatItNames_AndFailsOnceThereIsNone),
        null,
        "should be BackupTargetErrorKind.Unreachable but was BackupTargetErrorKind.AccessDenied",
        "nothing: it is an example");

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public void KnownGaps_AreAsManyAsThisTestSays()
    {
        string marks = string.Join(Environment.NewLine, BackupTargetTestGap.All);
        TestContext.WriteLine(marks);

        BackupTargetTestGap.All.Count.ShouldBe(KnownGapCount, $"The marks in force:{Environment.NewLine}{marks}");
        BackupTargetTestGap.All.Where(g => !g.HasTest).ShouldBeEmpty();
    }

    // The mark of a gap is for one thing that is known to go wrong. Whatever else goes wrong in the same test is a failure like any other, or it stays unseen
    // for as long as the mark is there.
    [TestMethod]
    [DataRow("another kind")]
    [DataRow("the kind itself, not compared")]
    [DataRow("another assertion")]
    [DataRow("another exception")]
    public async Task KnownGap_DoesNotCoverAFailureOfAnotherKind(string what)
    {
        var exception = await GetExceptionAsync(() =>
        {
            switch (what)
            {
                case "another kind":
                    throw new BackupTargetException(BackupTargetErrorKind.Refused, "The target refuses the call.");
                case "the kind itself, not compared":
                    throw new BackupTargetException(BackupTargetErrorKind.AccessDenied, "The target refuses the access.");
                case "another assertion":
                    BackupTargetErrorKind.Refused.ShouldBe(BackupTargetErrorKind.Unreachable);
                    return Task.CompletedTask;
                default:
                    throw new NullReferenceException();
            }
        });

        exception.ShouldNotBeNull().ShouldNotBeOfType<AssertInconclusiveException>();
        exception.Message.ShouldNotContain("This passes now");
    }

    [TestMethod]
    public async Task KnownGap_IsInconclusiveForTheFailureThatItNames_AndFailsOnceThereIsNone()
    {
        var exception = await CompareAsync(BackupTargetErrorKind.AccessDenied);
        exception.ShouldBeOfType<AssertInconclusiveException>().Message.ShouldContain(_gap.ToString());

        exception = await CompareAsync(BackupTargetErrorKind.Unreachable);
        exception.ShouldBeOfType<ShouldAssertException>().Message.ShouldContain("This passes now");

        static Task<Exception?> CompareAsync(BackupTargetErrorKind kind) => GetExceptionAsync(() =>
        {
            kind.ShouldBe(BackupTargetErrorKind.Unreachable);
            return Task.CompletedTask;
        });
    }

    // What a test with a mark throws. An assertion of Shouldly does not take the exceptions of assertions for those that it is to look at.
    private static async Task<Exception?> GetExceptionAsync(Func<Task> test)
    {
        try
        {
            await BackupTargetTestGap.RunAsync(_gap, test);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    // The service refuses a client's commit of chain.info that changes the run the chain is trimmed through or the record of sealed runs, or that marks the
    // chain as being deleted (the plan's 10.10).
    [TestMethod]
    [DataRow("trimmed through")]
    [DataRow("sealed before")]
    [DataRow("being deleted")]
    public async Task WriteOnce_RefusesAChainInfoThatOnlyTheServiceMayWrite(string what)
    {
        var chain = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());
        var target = new FakeBackupTarget(1) { IsWriteOnce = true };
        var time = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);

        var info = new BackupChainInfoFile(chain.ChainId, chain.RepositoryId, BackupTargetContent.AllFiles, new BackupPolicy(TimeSpan.FromDays(90), "target"))
        {
            FirstRestorableRun = 1, AsOf = new ChangeSetReference(5, Guid.NewGuid()),
        };

        await using var writer = await target.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token);
        string tag = await CommitAsync(info, BackupCondition.MustNotExist);

        // What an apply and a close write is allowed.
        tag = await CommitAsync(info with { Bytes = 10 }, BackupCondition.MustMatch(tag));
        info = info with { Closing = new BackupChainClosing(5, time) };
        tag = await CommitAsync(info, BackupCondition.MustMatch(tag));

        var changed = what switch
        {
            "trimmed through" => info with { TrimmedThrough = new BackupRunBound(3, time) },
            "sealed before" => info with { SealedBefore = new BackupRunBound(5, time) },
            _ => info with { IsBeingDeleted = true },
        };

        (await Should.ThrowAsync<BackupTargetException>(() => CommitAsync(changed, BackupCondition.MustMatch(tag)))).Kind.ShouldBe(BackupTargetErrorKind.Refused);

        // Nor does one get through whose answer is lost.
        target.Fail(new(FakeBackupOperation.Commit, BackupTargetErrorKind.Unreachable) { IsLate = true });
        (await Should.ThrowAsync<BackupTargetException>(() => CommitAsync(changed, BackupCondition.MustMatch(tag)))).Kind
            .ShouldBe(BackupTargetErrorKind.Unreachable);
        await writer.FlushAsync(Token);
        (await writer.TryGetInfoAsync(BackupChainLayout.ChainInfoFileKey, Token)).ShouldNotBeNull().Tag.ShouldBe(tag);

        async Task<string> CommitAsync(BackupChainInfoFile file, BackupCondition condition)
        {
            return await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, BackupContent.FromBytes(file.GetContent(Guid.NewGuid())), condition, Token);
        }
    }

    // A client that takes the record of the sealed runs away only puts off that something expires, which it does when the policy changes from the system clock to
    // a reference source. It cannot change what is there, and leaves the rest of what the service has written as it is.
    [TestMethod]
    public async Task WriteOnce_LetsAClientTakeTheRecordOfSealedRunsAway_AndNothingElse()
    {
        var chain = new BackupChainAddress(Guid.NewGuid(), Guid.NewGuid());
        var target = new FakeBackupTarget(1) { IsWriteOnce = true };
        var time = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);

        var info = new BackupChainInfoFile(chain.ChainId, chain.RepositoryId, BackupTargetContent.AllFiles, new BackupPolicy(TimeSpan.FromDays(90), "target"))
        {
            FirstRestorableRun = 1,
            AsOf = new ChangeSetReference(5, Guid.NewGuid()),
            TrimmedThrough = new BackupRunBound(3, time),
            SealedBefore = new BackupRunBound(5, time),
        };

        await using (var service = await target.AsService.OpenWriterAsync(chain, BackupChainOpenMode.CreateIfMissing, Token))
            await CommitAsync(service, info);

        await using var client = await target.OpenWriterAsync(chain, BackupChainOpenMode.Existing, Token);
        await CommitAsync(client, info with { Bytes = 10 });

        BackupChainInfoFile[] refused =
        [
            info with { SealedBefore = new BackupRunBound(5, time.AddDays(-1)) },
            info with { SealedBefore = new BackupRunBound(4, time) },
            info with { TrimmedThrough = null },
            info with { TrimmedThrough = new BackupRunBound(2, time) },
            info with { SealedBefore = null, TrimmedThrough = new BackupRunBound(4, time) },
        ];

        foreach (var file in refused)
            (await Should.ThrowAsync<BackupTargetException>(() => CommitAsync(client, file))).Kind.ShouldBe(BackupTargetErrorKind.Refused);

        await CommitAsync(client, info with { SealedBefore = null });

        // Once it is gone it is the service's again to write.
        (await Should.ThrowAsync<BackupTargetException>(() => CommitAsync(client, info))).Kind.ShouldBe(BackupTargetErrorKind.Refused);

        async Task CommitAsync(BackupChainWriter writer, BackupChainInfoFile file)
        {
            await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, BackupContent.FromBytes(file.GetContent(Guid.NewGuid())), BackupCondition.None, Token);
        }
    }
}
