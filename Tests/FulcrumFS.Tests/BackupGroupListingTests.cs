using FulcrumFS.Backup;

namespace FulcrumFS;

// The listing of a group for a copy to a backup, from the disk: where the group is looked for, what of it is listed and under which lock, and how a source file
// that has gone since is told.
[PrefixTestClass]
public sealed class BackupGroupListingTests
{
    private static readonly TimeSpan NoWait = TimeSpan.Zero;

    [TestMethod]
    public async Task Read_ListsEveryFileWithItsLength_WhereverTheGroupIs()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = CreateGroup(h);
        long mainLength = h.ReadEntry(file, "$main.txt").Length;
        var listing = new BackupGroupListing();

        RepoGroupFile[] expected = [new("$main.txt", mainLength), new("Thumbs.db", 1), new("big.del", 0), new("big.png", 5), new("thumb.big.png.alias", 0)];

        (await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default)).ShouldBe(RepoGroupPlace.Files);
        (listing.Place, listing.FileGuid).ShouldBe((RepoGroupPlace.Files, file.Guid));
        Listed().ShouldBe(expected);

        // The time is that of the file, and is there for each one that can be copied.
        listing.Files.Select(f => f.WriteTimeUtc).ShouldBe([TimeOf("$main.txt"), null, null, TimeOf("big.png"), null]);

        listing.Entries.Entries.Select(e => e.Kind).ShouldBe([
            RepoGroupEntryKind.Main, RepoGroupEntryKind.Other, RepoGroupEntryKind.DeleteMarker, RepoGroupEntryKind.Data, RepoGroupEntryKind.Alias,
        ]);
        listing.Entries.GetSlot("thumb").Exists.ShouldBeTrue();

        // Stuck: to a reader there is no file, and to a copy there is all of it but the marker.
        h.MarkDeleted(file);
        (await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default)).ShouldBe(RepoGroupPlace.FilesPendingDeletion);
        Listed().ShouldBe(expected);

        // Retained, with the marker in it from before.
        h.MoveToRetained(file);
        (await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default)).ShouldBe(RepoGroupPlace.Retained);
        Listed().ShouldBe(expected);

        // Nowhere. Nothing of the last listing is left.
        h.Layout.GetRetainedGroupDirectory(file.Guid).Delete(recursive: true);
        (await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default)).ShouldBe(RepoGroupPlace.None);
        (listing.Files.Count, listing.Entries.Count, listing.Place).ShouldBe((0, 0, RepoGroupPlace.None));
        (await listing.ReadSourceAsync(h.Owner, FileId.CreateSequential().Guid, NoWait, default)).ShouldBe(RepoGroupPlace.None);

        DateTime? TimeOf(string name) => File.GetLastWriteTimeUtc(h.Group(file).CombineFile(name, PathOptions.None).PathExport);
        RepoGroupFile[] Listed() => [.. listing.Files.Select(f => f with { WriteTimeUtc = null })];
    }

    [TestMethod]
    public async Task Read_DecidesTheSameCopy_WhereverTheGroupIs()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = CreateGroup(h);
        string[] expected = ["M+ big.del", "D+ $main.txt", "D+ big.png", "A+ thumb.big.png.alias"];

        (await DecideAsync(h, file)).ShouldBe(expected);

        h.MarkDeleted(file);
        (await DecideAsync(h, file)).ShouldBe(expected);

        h.MoveToRetained(file);
        (await DecideAsync(h, file)).ShouldBe(expected);

        static async Task<string[]> DecideAsync(RepoVariantsTestHarness h, FileId file)
        {
            var (source, chain) = (new BackupGroupListing(), new BackupGroupListing());

            await source.ReadSourceAsync(h.Owner, file.Guid, NoWait, default);
            chain.Load(file.Guid, []);
            return BackupGroupCopyCheck.Describe(BackupGroupCopyPlan.Create(source, chain));
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Read_AGroupThatIsNotFoundInARepositoryThatCannotBeRead_IsNotTakenForOneThatIsGone(bool isFilesDirectoryMissing)
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var directory = isFilesDirectoryMissing ? h.Layout.FilesDirectory : h.Layout.RetainedDirectory;
        var moved = h.Layout.BaseDirectory.CombineDirectory("moved");
        var listing = new BackupGroupListing();

        directory.MoveTo(moved);

        try
        {
            await Should.ThrowAsync<IOException>(async () => await listing.ReadSourceAsync(h.Owner, FileId.CreateSequential().Guid, NoWait, default));
        }
        finally
        {
            moved.MoveTo(directory);
        }
    }

    [TestMethod]
    public async Task Read_IsMadeUnderTheLockOfTheFile()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = CreateGroup(h);
        var listing = new BackupGroupListing();

        using (await h.Owner.FileLocks.LockAsync(file.Guid, default(CancellationToken)))
        {
            await Should.ThrowAsync<TimeoutException>(async () => await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default));

            using var cancellation = new CancellationTokenSource();
            var waiting = listing.ReadSourceAsync(h.Owner, file.Guid, Timeout.InfiniteTimeSpan, cancellation.Token);

            waiting.IsCompleted.ShouldBeFalse();
            await cancellation.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(async () => await waiting);
        }

        // The lock is given back by a listing.
        (await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default)).ShouldBe(RepoGroupPlace.Files);
        (await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default)).ShouldBe(RepoGroupPlace.Files);
    }

    // The group is listed, and then something fails: nothing of it is left, neither in the names nor in the entries.
    [TestMethod]
    public async Task Read_ThatFailsPartWay_LeavesNothingOfTheListing()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = CreateGroup(h);
        var listing = new BackupGroupListing();
        await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default);
        listing.Files.Count.ShouldBeGreaterThan(0);

        listing.NamesListedHook = () =>
        {
            listing.Files.Count.ShouldBeGreaterThan(0);
            throw new IOException("The volume is gone.");
        };

        await Should.ThrowAsync<IOException>(async () => await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default));
        (listing.Files.Count, listing.Entries.Count, listing.Place).ShouldBe((0, 0, RepoGroupPlace.None));

        // The lock was given back.
        listing.NamesListedHook = null;
        (await listing.ReadSourceAsync(h.Owner, file.Guid, NoWait, default)).ShouldBe(RepoGroupPlace.Files);
    }

    // A source file that has gone since the listing

    [TestMethod]
    public async Task Open_GivesTheSourceFile_OrNothingIfTheGroupHasChanged_AndANewListingDecidesAgain()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = h.CreateFile();
        var source = new BackupGroupListing();
        var chain = new BackupGroupListing();

        await h.AddAsync(file, "thumb", RepoVariantsTestHarness.Data("first"));
        await source.ReadSourceAsync(h.Owner, file.Guid, NoWait, default);
        chain.Load(file.Guid, []);

        var plan = BackupGroupCopyPlan.Create(source, chain);
        var main = plan.Operations.Single(o => o.Name is "$main.txt");
        var thumb = plan.Operations.Single(o => o.Name.StartsWith("thumb", StringComparison.Ordinal));

        Read(plan, h, thumb).ShouldBe("first");

        // A replacement, whose tidy removes what was listed.
        await h.ReplaceAsync(file, "thumb", RepoVariantsTestHarness.Data("second"));
        Read(plan, h, thumb).ShouldBeNull();
        Read(plan, h, main).ShouldNotBeNull();

        // The chain has the main file by then.
        await source.ReadSourceAsync(h.Owner, file.Guid, NoWait, default);
        chain.Load(file.Guid, [new(main.Name, main.Length)]);
        plan = BackupGroupCopyPlan.Create(source, chain, ["thumb"]);

        Read(plan, h, plan.Operations.ShouldHaveSingleItem()).ShouldBe("second");

        // The group is moved to the retained directory: gone from where it was listed, and found by the next listing.
        h.MoveToRetained(file);
        Read(plan, h, plan.Operations[0]).ShouldBeNull();

        await source.ReadSourceAsync(h.Owner, file.Guid, NoWait, default);
        plan = BackupGroupCopyPlan.Create(source, chain, ["thumb"]);
        Read(plan, h, plan.Operations.ShouldHaveSingleItem()).ShouldBe("second");
    }

    [TestMethod]
    public async Task Open_AnotherFileUnderTheName_IsAGroupThatHasChanged()
    {
        await using var h = await RepoVariantsTestHarness.CreateAsync();
        var file = CreateGroup(h);
        var source = new BackupGroupListing();
        var chain = new BackupGroupListing();

        await source.ReadSourceAsync(h.Owner, file.Guid, NoWait, default);
        chain.Load(file.Guid, []);

        var plan = BackupGroupCopyPlan.Create(source, chain);

        var big = plan.Operations.Single(o => o.Name is "big.png");
        string path = h.Group(file).CombineFile("big.png").PathExport;
        Read(plan, h, big).ShouldBe("large");

        h.WriteEntry(file, "big.png", "of another length");
        File.SetLastWriteTimeUtc(path, big.WriteTimeUtc!.Value);
        Read(plan, h, big).ShouldBeNull();

        // Of the same length, a moment later.
        h.WriteEntry(file, "big.png", "LARGE");
        File.SetLastWriteTimeUtc(path, big.WriteTimeUtc.Value.AddMilliseconds(1));
        Read(plan, h, big).ShouldBeNull();

        File.SetLastWriteTimeUtc(path, big.WriteTimeUtc.Value);
        Read(plan, h, big).ShouldBe("LARGE");

        // What does not come from the source is not opened.
        Should.Throw<ArgumentException>(() => plan.TryOpenSource(h.Layout, plan.Operations.First(o => !o.IsFromSource)));
    }

    // A main file, a retired variant that an alias keeps, and something that is not the repository's.
    private static FileId CreateGroup(RepoVariantsTestHarness h)
    {
        var file = h.CreateFile();

        h.WriteEntry(file, "big.png", "large");
        h.WriteEntry(file, "big.del");
        h.WriteEntry(file, "thumb.big.png.alias");
        h.WriteEntry(file, "Thumbs.db", "x");
        h.Group(file).CombineDirectory("a directory").Create();

        return file;
    }

    private static string? Read(BackupGroupCopyPlan plan, RepoVariantsTestHarness h, BackupGroupOperation operation)
    {
        using var stream = plan.TryOpenSource(h.Layout, operation);
        return stream is null ? null : new StreamReader(stream).ReadToEnd();
    }
}
