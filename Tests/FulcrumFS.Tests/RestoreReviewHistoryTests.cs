using FulcrumFS.Backup;
using static FulcrumFS.BackupApplyTestHarness;

namespace FulcrumFS;

// Review of the restore writer: random histories with a fixed seed, applied by the apply of the library, restored over every span that the chain can serve and
// opened with FileRepo. What the restored repository has is compared with the history, and not with the manifests.
[PrefixTestClass]
public sealed class RestoreReviewHistoryTests
{
    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow(false, 100, 12)]
    [DataRow(true, 200, 8)]
    public async Task Restore_OfRandomHistories_IsTheHistory(bool isFileSystem, int firstSeed, int seeds)
    {
        int cases = 0, indeterminate = 0, files = 0;

        for (int seed = firstSeed; seed < firstSeed + seeds; seed++)
        {
            await using var h = await CreateAsync(isFileSystem);
            var random = new Random(seed);
            var history = new History(h, random);
            await history.MakeAsync(runs: 5);

            // Merged and trimmed chains as well.
            long trimmed = 0;

            if (seed % 3 is 1)
                await history.MergeAsync(2, 4);

            if (seed % 4 is 1 or 2)
                await history.TrimAsync(trimmed = history.ManifestRunOf(2 + random.Next(3)), isInterrupted: seed % 4 is 1);

            var chain = await h.ReadChainAsync();
            var info = ParseInfo(chain[BackupChainLayout.ChainInfoFileKey]);

            // The byte total says how much the chain has to hold. An interrupted trim has subtracted what is still there.
            long held = chain.Where(o => o.Key.StartsWith("files/", StringComparison.Ordinal)).Sum(o => (long)o.Value.Length);

            if (trimmed is 0 || seed % 4 is not 1)
                held.ShouldBe(info.Bytes, $"seed {seed}");
            else
                held.ShouldBeGreaterThanOrEqualTo(info.Bytes, $"seed {seed}");

            for (long first = Math.Max(2, trimmed + 1); first <= history.NewestRun + 1; first++)
            {
                for (long last = Math.Min(first, history.NewestRun); last <= history.NewestRun; last++)
                {
                    var identity = cases % 2 is 0 ? RestoreIdentity.Replace : RestoreIdentity.Copy;
                    var (count, asked) = await CheckAsync(h, history, first, last, identity, $"seed {seed}, runs {first} to {last}, {identity}");
                    cases++;
                    files += count;
                    indeterminate += asked;
                }
            }

            string.Join("\n", await h.ReadChainAsync()).ShouldBe(string.Join("\n", chain));
        }

        cases.ShouldBeGreaterThan(80);
        indeterminate.ShouldBeGreaterThan(cases);
        TestContext.WriteLine($"{cases} restores, {files} files compared, {indeterminate} of them indeterminate.");
    }

    private async Task<(int Files, int Indeterminate)> CheckAsync(
        BackupApplyTestHarness h, History history, long first, long last, RestoreIdentity identity, string because)
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);

        try
        {
            var writer = new RestoreWriter(h.Target, h.Address, first, RestoreEnd.AtRun(last), identity, owners.BaseDirectory);
            var result = await writer.RunAsync(Token);

            var expected = history.Files.Where(f => f.IsRestored(first, last)).ToList();
            var asked = expected.Where(f => f.IsIndeterminate(first, last)).Select(f => f.Id).ToHashSet();

            result.MissingFiles.ShouldBeEmpty(because);
            result.PossiblyMissingFiles.ShouldBeEmpty(because);
            result.FileProblems.ShouldBeEmpty(because);
            result.SizeCheck.ShouldBe(RestoreSizeCheck.Passed, because);
            result.Gaps.ShouldBeEmpty(because);
            result.RestoredFiles.ShouldBe(expected.Count, because);
            result.IndeterminateFiles.ShouldBe(asked.Count, because);
            result.RestoredBytes.ShouldBe(expected.Sum(f => Size(history.InChain(f))), because);
            (result.RepositoryId == h.Address.RepositoryId).ShouldBe(identity is RestoreIdentity.Replace, because);

            // The database is put back to the run before the span: what was live then is referenced, and a file that was unresolved then is referenced or not by
            // what its resolution came to say.
            var referenced = history.Files.Where(f => f.IsReferencedAsOf(first - 1)).Select(f => f.Id).ToHashSet();

            var resolver = new TestFileResolver
            {
                Answer = f => referenced.Contains(f) ? IndeterminateResolution.Keep : IndeterminateResolution.Delete,
            };

            await using var repo = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.AtCommit, o => o.IndeterminateFileResolver = resolver);
            await repo.EnsureInitializedAsync(Token);
            repo.RepositoryId.ShouldBe(result.RepositoryId, because);

            var entries = await repo.EnumerateFilesAsync(Token).ToListAsync(Token);
            entries.Select(e => e.FileId.Guid).ShouldBe(expected.Select(f => f.Id), ignoreOrder: true, because);
            entries.Where(e => e.IsIndeterminate).Select(e => e.FileId.Guid).ShouldBe(asked, ignoreOrder: true, because);
            entries.ShouldAllBe(e => !e.IsPendingDeletion, because);

            foreach (var file in expected)
                await ShouldReadAsync(repo, file, because);

            await repo.RunHousekeepingAsync(Token);
            resolver.Asked.ShouldBe(asked, ignoreOrder: true, because);

            // Everything that the restored database does not agree with was put to it, so the repository is what the database says.
            (await repo.EnumerateFilesAsync(Token).ToListAsync(Token)).Select(e => e.FileId.Guid).ShouldBe(referenced, ignoreOrder: true, because);

            return (expected.Count, asked.Count);
        }
        finally
        {
            owners.Root.Delete(recursive: true);
        }
    }

    // The same chains with damage in one to three places. Whatever the restored repository has otherwise than the history is named in the result.
    [TestMethod]
    [DataRow(300, 4)]
    [DataRow(405, 4)]
    public async Task Restore_OfRandomHistoriesWithDamage_NamesWhatDiffers(int firstSeed, int seeds)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);

        for (int seed = firstSeed; seed < firstSeed + seeds; seed++)
        {
            await using var h = await CreateAsync(isFileSystem: true);
            var random = new Random(seed);
            var history = new History(h, random);
            await history.MakeAsync(runs: 5);
            long trimmed = 0;

            if (seed % 3 is 1)
                await history.MergeAsync(2, 4);

            if (seed % 4 is 1 or 2)
                await history.TrimAsync(trimmed = history.ManifestRunOf(2 + random.Next(3)), isInterrupted: seed % 4 is 1);

            long recorded = (await h.ReadInfoAsync()).Bytes;
            var chain = Directory.EnumerateFiles(h.ChainDirectory, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

            for (int round = 0; round < 3; round++)
            {
                var damage = new ChainDamage(h.ChainDirectory);

                for (int i = random.Next(1, 4); i > 0; i--)
                    damage.Make(random);

                // Up to the newest run, where the span can be empty, and up to one before it.
                foreach (long last in new[] { history.NewestRun, random.NextInt64(trimmed + 1, history.NewestRun) })
                {
                    if (last < 2)
                        continue;

                    long first = random.NextInt64(Math.Max(2, trimmed + 1), last == history.NewestRun ? last + 2 : last + 1);

                    await CheckDamagedAsync(
                        h, history, first, last, damage, recorded, trimmed, counts, $"seed {seed}, round {round}, runs {first} to {last}, {damage}");
                }

                Directory.Delete(h.ChainDirectory, recursive: true);

                foreach (var (file, content) in chain)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllBytes(file, content);
                }
            }
        }

        TestContext.WriteLine(string.Join(", ", counts.Select(c => $"{c.Key} {c.Value}")));
        string[] all = ["main file", "variant", "there", "indeterminate", "same", "refused"];
        all.ShouldBeSubsetOf(counts.Keys);
    }

    private async Task CheckDamagedAsync(
        BackupApplyTestHarness h, History history, long first, long last, ChainDamage damage, long recorded, long trimmed,
        SortedDictionary<string, int> counts, string because)
    {
        var owners = new RepoOwnerTestHarness(createDirectory: false);

        try
        {
            var writer = new RestoreWriter(h.Target, h.Address, first, RestoreEnd.AtRun(last), RestoreIdentity.Replace, owners.BaseDirectory);
            RestoreResult result;

            try
            {
                result = await writer.RunAsync(Token);
            }
            catch (InvalidOperationException)
            {
                // The only refusal: a last run whose manifest cannot be used, unless chain.info names it. A merged one is that of its older runs as well.
                damage.Runs.ShouldContain(history.ManifestRunOf(last), because);
                last.ShouldBeLessThan(history.NewestRun, because);
                Count("refused");
                return;
            }

            var referenced = history.Files.Where(f => f.IsReferencedAsOf(first - 1)).Select(f => f.Id).ToHashSet();

            var resolver = new TestFileResolver
            {
                Answer = f => referenced.Contains(f) ? IndeterminateResolution.Keep : IndeterminateResolution.Delete,
            };

            await using var repo = FileRepoTestHarness.NewRepo(owners, DeletedFileRemoval.AtCommit, o => o.IndeterminateFileResolver = resolver);
            await repo.EnsureInitializedAsync(Token);
            var entries = await repo.EnumerateFilesAsync(Token).ToDictionaryAsync(e => e.FileId.Guid, cancellationToken: Token);
            entries.Values.ShouldAllBe(e => !e.IsPendingDeletion, because);

            // How much is gone is said to the byte. What an interrupted trim has left does not count for as long as the manifest is there that says what it is. If that
            // is damaged, a loss is only said that is larger than what was left, and otherwise that nothing was compared. If it is gone, nothing tells.
            var left = history.Files.Where(f => f.DeletedIn <= trimmed && !damage.Runs.Contains(history.ManifestRunOf(f.DeletedIn.Value))).Select(f => f.Id);
            long difference = damage.GetHeldBytes(except: left.ToHashSet()) - recorded;
            bool isTrimmedRecordGone = damage.Runs.Any(r => r <= trimmed && !damage.DamagedRuns.Contains(r));

            result.MissingBytes.ShouldBe(Math.Max(0, -difference), because);

            var expectedCheck = difference switch
            {
                < 0 => RestoreSizeCheck.BytesMissing,
                _ when damage.DamagedRuns.Any(r => r <= trimmed) => RestoreSizeCheck.NotCheckedDamagedRecord,
                0 => RestoreSizeCheck.Passed,
                _ => RestoreSizeCheck.MoreThanRecorded,
            };

            result.SizeCheck.ShouldBe(expectedCheck, because);

            Count($"{result.SizeCheck}");
            bool isLossSaid = result.SizeCheck is not RestoreSizeCheck.Passed || isTrimmedRecordGone;
            var read = new List<Guid>();

            foreach (var file in history.Files)
            {
                string about = $"{because}, {file}";
                bool isExpected = file.IsRestored(first, last);

                if (!isExpected)
                {
                    if (entries.ContainsKey(file.Id))
                        ShouldBeInAGap("there", [file.AddedIn, file.DeletedIn]);

                    continue;
                }

                bool isNamed = result.MissingFiles.Concat(result.PossiblyMissingFiles).Contains(new FileId(file.Id)) ||
                    result.FileProblems.Any(p => p.FileId.Guid == file.Id);

                // Content that is not right is only given where nothing could check it, or where the chain has lost what is newer.
                bool canBeWrong = isLossSaid || result.FileProblems.Any(p => p.FileId.Guid == file.Id && p.Kind is RestoreFileProblemKind.UnclearChecksum);

                string? main = await ReadAsync(file.Id, null);
                bool isMainRead = main == file.Group.Files["$main.txt"];
                (isMainRead || main is null || canBeWrong).ShouldBeTrue($"main file reads as {main}: {about}");

                if (isMainRead)
                    read.Add(file.Id);
                else
                    ShouldBeNamed("main file", isNamed || isLossSaid);

                foreach (string variant in new[] { "a", "b", "c" })
                {
                    string? content = await ReadAsync(file.Id, variant);

                    if (content == file.Group.Read(variant))
                        continue;

                    ShouldBeNamed("variant", isNamed || isLossSaid);
                    (content is null || canBeWrong).ShouldBeTrue($"{variant} reads as {content}: {about}");
                }

                if (isMainRead && entries[file.Id].IsIndeterminate != file.IsIndeterminate(first, last))
                    ShouldBeInAGap("indeterminate", [file.AddedIn, file.DeletedIn, .. file.Unresolved.SelectMany(u => new[] { u.Since, u.Until })]);

                if (isMainRead && !isNamed)
                    Count("same");

                void ShouldBeNamed(string what, bool isSaid)
                {
                    isSaid.ShouldBeTrue($"{what}: {about}");
                    Count(what);
                }

                void ShouldBeInAGap(string what, long?[] runs)
                {
                    // A record of a run that was trimmed is not missed.
                    (result.Gaps.Any(g => runs.Any(r => r > (g.AfterRun ?? 0) && r <= g.ThroughRun)) ||
                        runs.Any(r => r <= trimmed && damage.Runs.Contains(history.ManifestRunOf(r.Value)))).ShouldBeTrue($"{what}: {about}");
                    Count(what);
                }
            }

            // A gap for each manifest that cannot be used.
            foreach (var gap in result.Gaps)
                (damage.DamagedRuns.Contains(gap.ThroughRun) == gap.IsDamaged && damage.Runs.Contains(gap.ThroughRun)).ShouldBeTrue($"{because}, gap at {gap.ThroughRun}");

            // Nothing that could be read and that the database references goes without having been asked about, or at all.
            await repo.RunHousekeepingAsync(Token);
            await repo.RunHousekeepingAsync(Token);

            foreach (var file in read.Where(referenced.Contains))
                (await ReadAsync(file, null)).ShouldNotBeNull($"{because}, {file}");

            async Task<string?> ReadAsync(Guid file, string? variant)
            {
                try
                {
                    await using var stream = variant is null
                        ? await repo.OpenAsync(new FileId(file), FileAccessPattern.Sequential, Token)
                        : await repo.OpenVariantAsync(new FileId(file), variant, FileAccessPattern.Sequential, Token);

                    return await new StreamReader(stream).ReadToEndAsync(Token);
                }
                catch (Exception ex) when (ex is IOException or RepoCorruptedException)
                {
                    return null;
                }
            }
        }
        finally
        {
            owners.Root.Delete(recursive: true);
        }

        void Count(string what) => counts[what] = counts.GetValueOrDefault(what) + 1;
    }

    private async Task ShouldReadAsync(FileRepo repo, FileHistory file, string because)
    {
        var id = new FileId(file.Id);
        because = $"{because}, {file}";

        await using (var main = await repo.OpenAsync(id, FileAccessPattern.Sequential, Token))
            (await new StreamReader(main).ReadToEndAsync(Token)).ShouldBe(file.Group.Files["$main.txt"], because);

        var group = await repo.GetGroupAsync(id, Token);
        group.DanglingAliases.ShouldBeEmpty(because);
        string[] variants = [.. new[] { "a", "b", "c" }.Where(v => file.Group.Read(v) is not null)];
        group.VariantFiles.Select(v => v.VariantId).ShouldBe(variants, ignoreOrder: true, because);

        foreach (string variant in variants)
        {
            await using var stream = await repo.OpenVariantAsync(id, variant, FileAccessPattern.Sequential, Token);
            (await new StreamReader(stream).ReadToEndAsync(Token)).ShouldBe(file.Group.Read(variant), because);
        }
    }

    // What goes wrong in the directory of a chain. An entry without content, such as an alias, is not taken away: neither a record nor the size tells of it.
    private sealed class ChainDamage(string directory)
    {
        private readonly List<string> _made = [];

        // The runs whose manifest cannot be used, and those of them that still have one.
        public HashSet<long> Runs { get; } = [];

        public HashSet<long> DamagedRuns { get; } = [];

        // The size of the groups that the chain holds now.
        public long GetHeldBytes(HashSet<Guid> except)
        {
            string files = Path.Combine(directory, "files");
            return Directory.Exists(files)
                ? DataFiles(files).Where(f => !except.Contains(Guid.Parse(Path.GetFileName(Path.GetDirectoryName(f))!))).Sum(f => new FileInfo(f).Length)
                : 0;
        }

        public void Make(Random random)
        {
            string[] files = [.. DataFiles(Path.Combine(directory, "files")).Order(StringComparer.Ordinal)];
            string[] manifests = [.. Directory.GetFiles(Path.Combine(directory, "backups"), "*.manifest").Order(StringComparer.Ordinal)];
            int kind = random.Next(9);

            if (kind is 0 or 1 ? manifests.Length is 0 : files.Length is 0)
                return;

            string file = kind is 0 or 1 ? manifests[random.Next(manifests.Length)] : files[random.Next(files.Length)];
            string group = Path.GetDirectoryName(file)!;
            _made.Add($"{kind} at {Path.GetFileName(group)}/{Path.GetFileName(file)}");

            switch (kind)
            {
                case 0:
                    File.Delete(file);
                    Runs.Add(GetRun(file));
                    DamagedRuns.Remove(GetRun(file));
                    break;

                // A second bit could undo the first.
                case 1 when DamagedRuns.Contains(GetRun(file)):
                    break;

                case 1:
                    byte[] manifest = File.ReadAllBytes(file);
                    manifest[random.Next(manifest.Length)] ^= 0x20;
                    File.WriteAllBytes(file, manifest);
                    Runs.Add(GetRun(file));
                    DamagedRuns.Add(GetRun(file));
                    break;

                case 2:
                    Directory.Delete(group, recursive: true);
                    break;

                case 3 or 4:
                    File.Delete(file);
                    break;

                case 5:
                    File.WriteAllText(file, "#" + File.ReadAllText(file)[1..]);
                    break;

                case 6:
                    File.WriteAllText(file, File.ReadAllText(file)[1..]);
                    break;

                case 7:
                    File.WriteAllText(Path.Combine(group, random.Next(2) is 0 ? "$deleted" : "$main.gif"), string.Empty);
                    break;

                default:
                    // The marker of the file is there, and the second one makes it useless.
                    File.WriteAllText($"{Path.Combine(group, Path.GetFileNameWithoutExtension(file))}#crc32c.00000000", string.Empty);
                    File.WriteAllText(file, "#" + File.ReadAllText(file)[1..]);
                    break;
            }
        }

        public override string ToString() => string.Join(", ", _made);

        private static long GetRun(string manifest) => long.Parse(Path.GetFileNameWithoutExtension(manifest), System.Globalization.CultureInfo.InvariantCulture);

        private static IEnumerable<string> DataFiles(string directory) =>
            Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Where(f => new FileInfo(f).Length > 0);
    }

    // What happened to a file, by the runs that reported it.
    internal sealed class FileHistory(Guid id, long addedIn, BackupGroupModel group)
    {
        public Guid Id => id;

        public long AddedIn => addedIn;

        public long? DeletedIn { get; set; }

        // The runs that reported it as unresolved and those that ended that, in pairs.
        public List<(long Since, long? Until)> Unresolved { get; } = [];

        public BackupGroupModel Group => group;

        public bool IsUnresolved => Unresolved.Count > 0 && Unresolved[^1].Until is null;

        public bool IsRestored(long first, long last) => addedIn <= last && !(DeletedIn < first);

        // Added, deleted or resolved in the span; or unresolved at its end or since.
        public bool IsIndeterminate(long first, long last)
        {
            return IsIn(addedIn) || IsIn(DeletedIn) || Unresolved.Exists(u => IsIn(u.Until) || u.Until is null || u.Until > last);

            bool IsIn(long? run) => run >= first && run <= last;
        }

        // Whether a database that is put back to the end of a run has the file. One that never came to be known is taken as referenced.
        public bool IsReferencedAsOf(long run) => addedIn <= run && !(DeletedIn <= run);

        public override string ToString() => $"{id} added {addedIn} deleted {DeletedIn} unresolved {string.Join(',', Unresolved)}: {string.Join(' ', group.Names)}";
    }

    internal sealed class History(BackupApplyTestHarness h, Random random)
    {
        private ushort _nextShard;

        public List<FileHistory> Files { get; } = [];

        public long NewestRun { get; private set; } = 1;

        private (long First, long Last) _merged;

        // The run by which the manifest is named that has the records of a run.
        public long ManifestRunOf(long run) => run >= _merged.First && run <= _merged.Last ? _merged.Last : run;

        // What the chain holds of a file: what is live in its group, or was when it was deleted.
        public BackupGroupModel InChain(FileHistory file) => BackupGroupHistory.Tidied(file.Group);

        public async Task MakeAsync(int runs)
        {
            for (int i = 0; i < 5; i++)
            {
                var file = NewFile(1);
                h.Base.Add(file.Id, BackupGroupHistory.Tidied(file.Group));
                h.SetGroup(file.Id, RepoGroupPlace.Files, file.Group);
            }

            await h.MakeBaseAsync();
            await h.OpenOwnerAsync();

            for (int i = 0; i < runs; i++)
                await RunAsync();
        }

        private async Task RunAsync()
        {
            long run = ++NewestRun;
            var lines = new List<ChangeSetLine>();

            foreach (var file in Files.Where(f => f.DeletedIn is null).ToList())
            {
                // Variants change beside whatever else happens.
                if (random.Next(3) is 0)
                    ChangeVariants(file, lines);

                switch (random.Next(10))
                {
                    case 0 or 1:
                        Delete(file, run, lines);
                        break;

                    case 2 or 3 when !file.IsUnresolved:
                        // A deletion that was lost.
                        file.Unresolved.Add((run, null));
                        lines.Add(ChangeSetLine.Indeterminate(file.Id));
                        break;

                    case >= 4 and <= 6 when file.IsUnresolved:
                        file.Unresolved[^1] = (file.Unresolved[^1].Since, run);
                        lines.Add(ChangeSetLine.Resolved(file.Id));
                        break;
                }
            }

            for (int i = random.Next(4); i > 0; i--)
            {
                var file = NewFile(run);
                h.SetGroup(file.Id, RepoGroupPlace.Files, file.Group);

                switch (random.Next(5))
                {
                    case 0:
                        file.Unresolved.Add((run, null));
                        lines.Add(ChangeSetLine.Indeterminate(file.Id));
                        break;

                    case 1:
                        // Added and deleted between two runs.
                        Delete(file, run, lines);
                        break;

                    default:
                        lines.Add(ChangeSetLine.Added(file.Id));
                        break;
                }
            }

            // A transaction that was rolled back after a run had seen its deletion, which leaves nothing, and one that is still open, which is not reported.
            lines.Add(ChangeSetLine.Deleted(BackupTestSupport.MakeFile(++_nextShard, _nextShard)));
            h.SetGroup(BackupTestSupport.MakeFile(++_nextShard, _nextShard), RepoGroupPlace.Files, "$main.txt=open");

            h.Seal(lines);
            await h.ShouldSucceedAsync(run);

            // The gate has opened, and the retained groups are destroyed.
            foreach (var file in Files.Where(f => f.DeletedIn == run && random.Next(2) is 0))
                h.RemoveGroup(file.Id);
        }

        private void Delete(FileHistory file, long run, List<ChangeSetLine> lines)
        {
            file.DeletedIn = run;

            if (file.IsUnresolved)
                file.Unresolved[^1] = (file.Unresolved[^1].Since, run);

            h.SetGroup(file.Id, RepoGroupPlace.Retained, file.Group);
            lines.Add(ChangeSetLine.Deleted(file.Id));
        }

        private void ChangeVariants(FileHistory file, List<ChangeSetLine> lines)
        {
            var changed = new HashSet<string>();

            for (int i = random.Next(1, 4); i > 0; i--)
                BackupGroupHistory.Change(file.Group, changed, random, withDamage: false);

            h.SetGroup(file.Id, RepoGroupPlace.Files, file.Group);
            lines.AddRange(changed.Select(v => ChangeSetLine.VariantChanged(file.Id, v)));
        }

        private FileHistory NewFile(long run)
        {
            var group = BackupGroupModel.Create($"$main.txt=main {random.Next()}");

            for (int i = random.Next(4); i > 0; i--)
                BackupGroupHistory.Change(group, [], random, withDamage: false);

            var file = new FileHistory(BackupTestSupport.MakeFile(++_nextShard, _nextShard), run, group);
            Files.Add(file);

            return file;
        }

        public async Task MergeAsync(long first, long last)
        {
            _merged = (first, last);
            var chain = await h.ReadChainAsync();
            var members = Enumerable.Range((int)first, (int)(last - first + 1)).Select(r => ManifestOf(chain, r)).ToList();
            var newest = members[^1].Header;
            var header = new ManifestHeader(h.Address.ChainId, newest.Newest, first, members[0].Header.Previous, newest.Times);

            await using var writer = await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, default);
            await BackupApplyTestHarness.CommitAsync(writer, BackupChainLayout.GetManifestKey(last), RestoreTestHarness.Write(header, members.SelectMany(m => m.Lines)));
            await writer.DeleteAsync([.. Enumerable.Range((int)first, (int)(last - first)).Select(r => BackupChainLayout.GetManifestKey(r))], default);
            await writer.FlushAsync(default);
        }

        // As the plan's 10.5 has it: chain.info, the groups, and the manifests, which an interrupted trim leaves with some of the groups.
        public async Task TrimAsync(long through, bool isInterrupted)
        {
            var chain = await h.ReadChainAsync();
            var groups = GroupsOf(chain);

            var runs = BackupsOf(chain).Select(n => long.Parse(n.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture)).ToList();

            var deleted = runs.SelectMany(r => ManifestOf(chain, r).Lines).Where(l => l.Kind is ManifestLineKind.Deleted && l.Run <= through)
                .Select(l => l.FileGuid).Distinct().ToList();

            await h.ChangeInfoAsync(i => i with
            {
                TrimmedThrough = new BackupRunBound(through, Times(through).SealedAt),
                Bytes = i.Bytes - deleted.Sum(f => Size(groups[f])),
            });

            await using var writer = await h.Target.OpenWriterAsync(h.Address, BackupChainOpenMode.Existing, default);

            foreach (var file in deleted.Where(_ => !isInterrupted || random.Next(2) is 0))
                await writer.DeleteAsync([.. groups[file].Names.Select(n => $"{BackupChainLayout.GetGroupKey(file)}/{n}")], default);

            await writer.FlushAsync(default);

            if (!isInterrupted)
            {
                await writer.DeleteAsync([.. runs.Where(r => r <= through).Select(BackupChainLayout.GetManifestKey)], default);
                await writer.FlushAsync(default);
            }
        }
    }
}
