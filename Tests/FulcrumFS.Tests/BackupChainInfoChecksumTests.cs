using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The second review of the backup's formats: chain.info with its checksum, the stricter values, and a chain's directory in every damaged state. The numbers of
// cases are in the output. The test whose name ends with _Finding fails as the code is.
[PrefixTestClass]
public sealed class BackupChainInfoChecksumTests
{
    private static readonly Guid _writeId = Guid.Parse(BackupTestSupport.PreviousIdText);
    private static readonly DateTime _time = new(2026, 11, 13, 2, 0, 0, DateTimeKind.Utc);
    private static readonly BackupPolicy _policy = new(TimeSpan.FromDays(90), "local") { AllowedClockOffset = TimeSpan.FromMinutes(15) };

    private static readonly BackupChainInfoFile _newChain =
        new(Guid.Parse("c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8"), Guid.Parse(BackupTestSupport.IdText), BackupTargetContent.AllFiles, _policy);

    private static readonly BackupChainInfoFile _fullChain = _newChain with
    {
        FirstRestorableRun = 12,
        AsOf = BackupTestSupport.Reference,
        TrimmedThrough = new BackupRunBound(20, _time.AddDays(-90)),
        SealedBefore = new BackupRunBound(43, _time.AddDays(-1)),
        Closing = new BackupChainClosing(42, _time),
        IsBeingDeleted = true,
        Bytes = 183421177,
    };

    public required TestContext TestContext { get; set; }

    private CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public void ChainInfo_AnySingleDamage_IsRefused()
    {
        string body = Encoding.UTF8.GetString(BodyOf(_fullChain.GetContent(_writeId))) + "# caf\u00E9\nlater=\u65E5\u672C=1\n";

        (string Name, byte[] Content)[] files =
        [
            ("full", _fullChain.GetContent(_writeId)),
            ("new", _newChain.GetContent(_writeId)),
            ("with unknown lines", BackupTestSupport.WithChecksum(body)),
            ("by hand: byte order mark, CR LF and blanks",
                BackupTestSupport.WithChecksum("\uFEFF\r\n" + body.Replace("\n", " \r\n", StringComparison.Ordinal).Replace("=", " = ", StringComparison.Ordinal))),
        ];

        foreach (var (name, content) in files)
        {
            BackupChainInfoFile.Parse(content).Problem.ShouldBeNull(name);
            var counts = new SortedDictionary<string, (int Damaged, int Newer)>(StringComparer.Ordinal);
            var newer = new List<string>();

            foreach (var (kind, where, changed) in Damage(content))
            {
                if (changed.AsSpan().SequenceEqual(content))
                    continue;

                var result = BackupChainInfoFile.Parse(changed);

                if (result.Status is BackupFileReadStatus.Valid || result.File is not null || result.Problem is null)
                    throw new ShouldAssertException($"{name}: read although {kind} at {where}.");

                var (damaged, ofNewer) = counts.GetValueOrDefault(kind);
                bool isNewer = result.Status is BackupFileReadStatus.NotSupported;
                counts[kind] = isNewer ? (damaged, ofNewer + 1) : (damaged + 1, ofNewer);

                if (isNewer && kind is "bit flipped")
                    newer.Add($"{where}: {result.Problem}");
            }

            TestContext.WriteLine($"{name}: {content.Length} bytes, {counts.Values.Sum(c => c.Damaged + c.Newer)} cases, none read");

            foreach (var (kind, (damaged, ofNewer)) in counts)
                TestContext.WriteLine($"  {kind}: {damaged} damaged, {ofNewer} newer");

            foreach (string flip in newer)
                TestContext.WriteLine($"  newer by a flip at {flip}");
        }
    }

    // A replacement that reached the disk only in part: the beginning of one version of the file with the end of another.
    [TestMethod]
    public void ChainInfo_PartsOfTwoVersions_AreNotReadAsAThird()
    {
        byte[] first = _fullChain.GetContent(Guid.Parse("3f0c9d5e-7a41-4c88-b2d6-1e9f5a7b3c20"));
        byte[] second = (_fullChain with { AsOf = new ChangeSetReference(43, Guid.Parse("9b1f0a52-3f5b-4a86-9d0e-2b6c8f1a4e73")), Bytes = 283421188 }).GetContent(_writeId);
        int cases = 0;

        foreach (var (a, b) in new[] { (first, second), (second, first) })
        {
            for (int i = 0; i <= a.Length; i++)
            {
                for (int j = 0; j <= b.Length; j++)
                {
                    byte[] mixed = [.. a[..i], .. b[j..]];

                    if (mixed.AsSpan().SequenceEqual(a) || mixed.AsSpan().SequenceEqual(b))
                        continue;

                    cases++;
                    BackupChainInfoFile.Parse(mixed).File.ShouldBeNull($"{i} and {j}");
                }
            }
        }

        TestContext.WriteLine($"{cases} mixtures, none read");
    }

    // Values at random within their ranges and at their ends, with lines that are not known, through the writer, the reader and the writer again.
    [TestMethod]
    public void EveryValueThatCanBeWritten_IsReadBack()
    {
        var random = new Random(11);
        long maxSeconds = (long)TimeSpan.MaxValue.TotalSeconds;
        string[] unknown = [string.Empty, "later=1\n", "# x\n#\na= b =c \n", "caf\u00E9=\u65E5\u672C\n\n", "crc=1\n#crc32c=00000000\nk=\0\n"];
        const int Cases = 20_000;

        for (int i = 0; i < Cases; i++)
        {
            var retention = i switch
            {
                0 => TimeSpan.FromDays(1),
                1 => TimeSpan.MaxValue,
                2 => new TimeSpan(1, 23, 59, 59) + new TimeSpan(9_999_999),
                _ => i % 2 is 0 ? TimeSpan.FromSeconds(random.NextInt64(86_400, maxSeconds)) : new TimeSpan(random.NextInt64(TimeSpan.TicksPerDay, long.MaxValue)),
            };

            var offset = i switch
            {
                0 => TimeSpan.FromSeconds(1),
                1 => TimeSpan.FromHours(1),
                _ => i % 3 is 0 ? new TimeSpan(random.NextInt64(TimeSpan.TicksPerSecond, TimeSpan.TicksPerHour)) : TimeSpan.FromSeconds(random.Next(1, 3601)),
            };

            var policy = new BackupPolicy(retention, "a", "b") { AllowedClockOffset = offset, TimeValidation = (BackupTimeValidation)(i % 2) };
            BackupPolicyFile.Parse(new BackupPolicyFile(policy).GetContent()).File.ShouldBe(new BackupPolicyFile(policy));

            long asOf = i is 1 ? BackupText.MaxRun : random.NextInt64(1, BackupText.MaxRun + 1);
            var chain = new BackupChainInfoFile(Guid.NewGuid(), Guid.NewGuid(), (BackupTargetContent)(i % 2), policy) { Bytes = random.NextInt64() };

            if (i % 4 is not 0)
            {
                chain = chain with
                {
                    AsOf = new ChangeSetReference(asOf, Guid.NewGuid()),
                    FirstRestorableRun = random.NextInt64(1, BackupText.MaxRun + 1),
                    TrimmedThrough = i % 3 is 0 ? null : new BackupRunBound(random.NextInt64(1, asOf + 1), RandomTime()),
                    SealedBefore = i % 5 is 0 ? null : new BackupRunBound(random.NextInt64(1, BackupText.MaxRun + 1), RandomTime()),
                };
            }

            if (i % 7 < 3)
            {
                chain = chain with
                {
                    Closing = new BackupChainClosing(chain.AsOf?.Run, i % 7 is 0 ? null : RandomTime()),
                    IsBeingDeleted = i % 7 is 1,
                };
            }

            byte[] content = chain.GetContent(_writeId);
            content = BackupTestSupport.WithChecksum([.. BodyOf(content), .. Encoding.UTF8.GetBytes(unknown[i % unknown.Length])]);

            var read = BackupChainInfoFile.Parse(content).File.ShouldNotBeNull();
            byte[] again = read.GetContent(_writeId);
            BackupChainInfoFile.Parse(again).File.ShouldBe(read);
            again.ShouldBe(BackupTestSupport.WithChecksum(BodyOf(again)));

            if (i % unknown.Length is 0)
                read.ShouldBe(chain with { WriteId = _writeId });
        }

        TestContext.WriteLine($"{Cases} files");

        DateTime RandomTime() => new(random.NextInt64(0, new DateTime(9999, 12, 31, 23, 59, 59).Ticks + 1), DateTimeKind.Utc);
    }

    // What the code writes when it closes a chain, in each state that a chain can be in then.
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Close_OfAChainInAnyState_WritesAFileThatReads(bool hasAsOf, bool isSystemClock)
    {
        await using var chain = new FileSystemBackupTestChain();
        var policy = _policy with { TimeValidation = isSystemClock ? BackupTimeValidation.SystemClock : BackupTimeValidation.ReferenceSource };
        var info = new BackupChainInfoFile(chain.Address.ChainId, chain.Address.RepositoryId, BackupTargetContent.AllFiles, policy);

        if (hasAsOf)
        {
            info = info with
            {
                AsOf = BackupTestSupport.Reference,
                FirstRestorableRun = 43,
                SealedBefore = new BackupRunBound(43, _time),
                TrimmedThrough = new BackupRunBound(42, _time),
            };
        }

        byte[] content = BackupTestSupport.WithChecksum([.. BodyOf(info.GetContent(_writeId)), .. "later=\u00E9\n"u8]);
        await CommitAsync(chain, content);
        (await BackupChainClose.CloseAsync(chain.Target, chain.Address, TimeProvider.System, Token)).ShouldBeTrue();

        byte[] closed = await File.ReadAllBytesAsync(chain.GetFile("chain.info").PathExport, Token);
        var file = BackupChainInfoFile.Parse(closed).File.ShouldNotBeNull();
        file.Closing.ShouldNotBeNull().Run.ShouldBe(hasAsOf ? 42 : null);
        file.Closing.Value.Time.HasValue.ShouldBe(isSystemClock);
        file.UnknownLines.ShouldBe(["later=\u00E9"]);
    }

    // The base commits its manifest before it writes the as-of (the plan's 10.3, base step 4). A chain-level trim that comes in between finds a newest run, the
    // base's, that has no validated time, and records the time by which it was sealed (10.5), as it does after an apply that ended at the same place.
    [TestMethod]
    public void SealedBefore_OfAChainWhoseBaseEndedBetweenItsManifestAndItsAsOf_CanBeWritten()
    {
        var chain = _newChain with { SealedBefore = new BackupRunBound(42, _time) };
        BackupChainInfoFile.Parse(chain.GetContent(_writeId)).Status.ShouldBe(BackupFileReadStatus.Valid);
    }

    // The entry point for chains, for a chain of a target whose two files are in each state.
    [TestMethod]
    [DataRow("sound", "sound", null, null)]
    [DataRow("sound", "none", typeof(DirectoryNotFoundException), typeof(NotSupportedException))]
    [DataRow("sound", "empty", typeof(InvalidDataException), typeof(NotSupportedException))]
    [DataRow("sound", "flipped", typeof(InvalidDataException), typeof(NotSupportedException))]
    [DataRow("sound", "no checksum", typeof(InvalidDataException), typeof(NotSupportedException))]
    [DataRow("sound", "newer", typeof(NotSupportedException), typeof(NotSupportedException))]
    [DataRow("no mark", "sound", typeof(InvalidDataException), typeof(NotSupportedException))]
    [DataRow("no mark", "empty", typeof(InvalidDataException), typeof(NotSupportedException))]
    [DataRow("version 2", "sound", typeof(InvalidDataException), typeof(NotSupportedException))]
    [DataRow("newer", "sound", typeof(NotSupportedException), typeof(NotSupportedException))]
    [DataRow("newer broken", "sound", typeof(NotSupportedException), typeof(NotSupportedException))]
    [DataRow("readable newer broken", "sound", typeof(InvalidDataException), typeof(InvalidDataException))]
    [DataRow("broken", "sound", typeof(InvalidDataException), typeof(InvalidDataException))]
    [DataRow("none", "sound", typeof(DirectoryNotFoundException), typeof(DirectoryNotFoundException))]
    public async Task Chain_WithItsFilesInAnyState_IsOpenedOnlyIfSound_AndNothingIsChanged(string info, string chainInfo, Type? expected, Type? expectedAsRepository)
    {
        await using var chain = new FileSystemBackupTestChain();
        var file = new BackupChainInfoFile(chain.Address.ChainId, chain.Address.RepositoryId, BackupTargetContent.AllFiles, _policy);
        byte[] content = file.GetContent(_writeId);
        await CommitAsync(chain, content);

        string infoPath = chain.GetFile("fulcrumfs.info").PathExport;
        string text = await File.ReadAllTextAsync(infoPath, Token);
        string chainInfoPath = chain.GetFile("chain.info").PathExport;

        Set(infoPath, info switch
        {
            "sound" => Encoding.UTF8.GetBytes(text),
            "no mark" => Encoding.UTF8.GetBytes(text.Replace("backup-chain=true\n", string.Empty, StringComparison.Ordinal)),
            "version 2" => "version=2\nread-compat-version=1\nclean-compat-version=2\n"u8.ToArray(),
            "newer" => "version=4\nread-compat-version=3\n"u8.ToArray(),
            "newer broken" => "version=4\n[x]\n"u8.ToArray(),
            "readable newer broken" => "version=4\nread-compat-version=3\n[x]\n"u8.ToArray(),
            "broken" => "x"u8.ToArray(),
            _ => null,
        });

        byte[] flipped = [.. content];
        flipped[50] ^= 1;

        Set(chainInfoPath, chainInfo switch
        {
            "sound" => content,
            "empty" => [],
            "flipped" => flipped,
            "no checksum" => BodyOf(content),
            "newer" => "version=2\n{}\n"u8.ToArray(),
            _ => null,
        });

        string before = Snapshot(chain.Host.Directory);

        await using (var repo = FileRepoBackup.OpenChainReadOnly((FileSystemBackupTarget)chain.Target, new BackupChainInfo(file)))
        {
            await CheckAsync(expected, () => repo.EnsureInitializedAsync(Token));
            await CheckAsync(expected, () => FileRepoEnumerateTestHarness.EnumerateAsync(repo, Token));
        }

        var asRepository = expectedAsRepository ?? typeof(NotSupportedException);

        await using (var reader = FileRepo.OpenReadOnly(chain.Directory))
            await CheckAsync(asRepository, () => reader.EnsureInitializedAsync(Token));

        // One of the two files always tells, before the lock file is created.
        await using (var owner = new FileRepo(chain.Directory, RepoFormatVersion.Latest, DeletedFileRemoval.AtCommit))
            await Should.ThrowAsync<NotSupportedException>(() => owner.EnsureCreatedAsync(Token));

        Should.Throw<Exception>(() => FileRepo.DryRunUpgrade(chain.Directory));
        (Snapshot(chain.Host.Directory) == before).ShouldBeTrue("something in the target was created or changed");

        async Task CheckAsync(Type? type, Func<Task> open)
        {
            Exception? thrown = null;

            try
            {
                await open();
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            thrown?.GetType().ShouldBe(type, thrown.ToString());
            (thrown is null).ShouldBe(type is null);
        }

        static void Set(string path, byte[]? bytes)
        {
            if (bytes is null)
                File.Delete(path);
            else
                File.WriteAllBytes(path, bytes);
        }
    }

    private static byte[] BodyOf(byte[] chainInfo) => chainInfo[..chainInfo.AsSpan().LastIndexOf("crc32c="u8)];

    private static async Task CommitAsync(FileSystemBackupTestChain chain, byte[] content)
    {
        await using var writer = await chain.OpenWriterAsync(BackupChainOpenMode.CreateIfMissing);
        await writer.CommitAsync(BackupChainLayout.ChainInfoFileKey, BackupContent.FromBytes(content), BackupCondition.MustNotExist, default);
    }

    private static string Snapshot(IAbsoluteDirectoryPath directory)
    {
        var times = Directory.EnumerateDirectories(directory.PathExport, "*", SearchOption.AllDirectories).Append(directory.PathExport).Order(StringComparer.Ordinal)
            .Select(d => $"{d} {Directory.GetLastWriteTimeUtc(d).Ticks} {Directory.GetCreationTimeUtc(d).Ticks}");

        return RepoOwnerTestHarness.TreeSnapshot(directory) + "\n" + string.Join("\n", times);
    }

    private static IEnumerable<(string Kind, string Where, byte[] Content)> Damage(byte[] content)
    {
        for (int i = 0; i < content.Length; i++)
        {
            yield return ("cut", $"{i}", content[..i]);
            yield return ("beginning lost", $"{i}", content[(i + 1)..]);
            yield return ("zeros to the end", $"{i}", [.. content[..i], .. new byte[content.Length - i]]);
            yield return ("byte doubled", $"{i}", [.. content[..(i + 1)], .. content[i..]]);

            for (int bit = 0; bit < 8; bit++)
            {
                byte[] flipped = [.. content];
                flipped[i] ^= (byte)(1 << bit);
                yield return ("bit flipped", $"bit {bit} of byte {i}", flipped);
            }

            for (int value = 0; value < 256; value++)
            {
                byte[] replaced = [.. content];
                replaced[i] = (byte)value;
                yield return ("byte replaced", $"{i} by {value:x2}", replaced);
            }

            // What has a meaning in the format, at every place, the end included.
            foreach (byte value in "\n\r\t #=0:.-,ac\0\uFEFF"u8.ToArray())
                yield return ("byte inserted", $"{i} {value:x2}", [.. content[..i], value, .. content[i..]]);

            for (int length = 1; length <= content.Length - i; length++)
                yield return ("block lost", $"{i} length {length}", [.. content[..i], .. content[(i + length)..]]);

            if (i > 0)
            {
                byte[] swapped = [.. content];
                (swapped[i], swapped[i - 1]) = (swapped[i - 1], swapped[i]);
                yield return ("bytes swapped", $"{i}", swapped);
            }
        }

        for (int value = 0; value < 256; value++)
            yield return ("byte appended", $"{value:x2}", [.. content, (byte)value]);

        var lines = new List<byte[]>();

        for (int start = 0; start < content.Length;)
        {
            int length = content.AsSpan(start).IndexOf((byte)'\n') + 1;
            lines.Add(content[start..(start + length)]);
            start += length;
        }

        for (int from = 0; from < lines.Count; from++)
        {
            for (int to = 0; to <= lines.Count; to++)
            {
                yield return ("line copied", $"{from} to {to}", Join([.. lines[..to], lines[from], .. lines[to..]]));

                var rest = lines.Where((_, index) => index != from).ToList();

                if (to < lines.Count)
                    yield return ("line moved", $"{from} to {to}", Join([.. rest[..to], lines[from], .. rest[to..]]));
            }
        }

        yield return ("twice", "the end", [.. content, .. content]);
        yield return ("upper case", "the end", Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content).ToUpperInvariant()));
        yield return ("CR LF", "the end", Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content).Replace("\n", "\r\n", StringComparison.Ordinal)));
        yield return ("mark added", "the end", [0xEF, 0xBB, 0xBF, .. content]);
        yield return ("longer than a file", "the end", [.. content, .. new byte[70_000]]);

        static byte[] Join(IEnumerable<byte[]> lines) => [.. lines.SelectMany(l => l)];
    }
}
