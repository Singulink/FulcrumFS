using System.Diagnostics;
using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// Every small change that can be made to a valid file of the backup, one by one: what each reader makes of it. The number of cases is in the output.
[PrefixTestClass]
public sealed class BackupFormatMutationTests
{
    private const string OtherIdText = "c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8";

    private static readonly DateTime _time = new(2026, 11, 13, 2, 0, 0, DateTimeKind.Utc);

    private static readonly BackupPolicy _policy =
        new(TimeSpan.FromDays(90), new BackupPolicyTarget("local"), new BackupPolicyTarget("offsite") { Content = BackupTargetContent.DeletedFilesOnly })
        {
            AllowedClockOffset = TimeSpan.FromMinutes(15),
        };

    private static readonly BackupChainInfoFile _chainInfo = new(Guid.Parse(OtherIdText), Guid.Parse(BackupTestSupport.IdText), BackupTargetContent.AllFiles, _policy)
    {
        FirstRestorableRun = 12,
        AsOf = BackupTestSupport.Reference,
        TrimmedThrough = new BackupRunBound(20, _time.AddDays(-90)),
        SealedBefore = new BackupRunBound(42, _time.AddDays(-1)),
        Closing = new BackupChainClosing(42, _time),
        IsBeingDeleted = true,
        Bytes = 183421177,
    };

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public void LineFormats_AnyChange_IsRefusedWithAClearResult()
    {
        foreach (var (name, content) in GetLineFiles())
        {
            Rewrite(content, name).ShouldBe(content, name);

            int cases = 0;
            int newer = 0;

            foreach (var (what, changed) in Mutate(content))
            {
                if (changed.AsSpan().SequenceEqual(content))
                    continue;

                cases++;

                try
                {
                    Rewrite(changed, name);
                    throw new ShouldAssertException($"{name}: read although {what}.");
                }
                catch (InvalidDataException)
                {
                }
                catch (NotSupportedException)
                {
                    newer++;
                }
            }

            TestContext.WriteLine($"{name}: {content.Length} bytes, {cases} cases, all refused, {newer} of them as a newer version");
        }
    }

    // The checksum is made to fit, so that only the strictness of the lines is left. What is read must be exactly what a writer writes.
    [TestMethod]
    public void LineFormats_AnyChangeWithAFittingTrailer_IsRefusedOrIsWhatAWriterWrites()
    {
        foreach (var (name, content) in GetLineFiles())
        {
            byte[] body = content[..content.AsSpan().LastIndexOf("END "u8)];
            int headerLines = name.StartsWith("change set", StringComparison.Ordinal) ? 8 : 9;
            int cases = 0;
            int read = 0;

            foreach (var (what, changed) in Mutate(body))
            {
                int lines = changed.AsSpan().Count((byte)'\n') - headerLines - (headerLines is 9 ? 1 : 0);
                byte[] file = [.. changed, .. Encoding.ASCII.GetBytes($"END {lines} {Crc32C.Compute(changed):x8}\n")];
                cases++;

                try
                {
                    byte[] rewritten = Rewrite(file, name);
                    read++;

                    if (!rewritten.AsSpan().SequenceEqual(file))
                        throw new ShouldAssertException($"{name}: read as something else although {what}.");
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                {
                }
            }

            TestContext.WriteLine($"{name}: {cases} cases with a fitting trailer, {read} read, each written back the same");
        }
    }

    [TestMethod]
    public void LineFormats_StreamWithoutEnd_IsRefusedWithinOneBuffer()
    {
        byte[] changeSet = GetLineFiles()[0].Content;

        foreach (byte[] start in (byte[][])[[], changeSet[..100], changeSet[..^20], changeSet])
        {
            foreach (byte fill in (byte[])[0, (byte)'T', (byte)'\n', 0xFF, (byte)' '])
            {
                using var stream = new EndlessStream(start, fill);
                Should.Throw<InvalidDataException>(() => ReadChangeSet(stream));
                stream.BytesRead.ShouldBeLessThanOrEqualTo(start.Length + (2 * BackupLineFormat.DefaultBufferSize));
            }
        }
    }

    [TestMethod]
    public void KeyFiles_AnyChange_HasAClearResult_AndIsRewrittenToAFileThatReads()
    {
        foreach (var (name, content, read) in GetKeyFiles())
        {
            read(content).Rewritten.ShouldBe(content, name);

            var counts = new SortedDictionary<string, (int Cases, int Same, int Different)>(StringComparer.Ordinal);
            var examples = new List<string>();

            foreach (var (what, changed) in Mutate(content))
            {
                string kind = what[..what.IndexOf(' ')];
                var (cases, same, different) = counts.GetValueOrDefault(kind);

                var (status, rewritten) = read(changed);
                status.ShouldNotBe(BackupFileReadStatus.None);

                if (name is "chain.info" && !changed.AsSpan().SequenceEqual(content))
                    status.ShouldNotBe(BackupFileReadStatus.Valid, $"{name}: {what}");

                if (rewritten is not null)
                {
                    if (rewritten.AsSpan().SequenceEqual(content))
                    {
                        same++;
                    }
                    else
                    {
                        different++;

                        if (kind is "cut")
                            examples.Add($"{what}: ...{Encoding.UTF8.GetString(changed[^Math.Min(30, changed.Length)..]).ReplaceLineEndings("|")}");
                    }

                    var again = read(rewritten);
                    again.Rewritten.ShouldNotBeNull($"{name}: {what}").ShouldBe(rewritten, $"{name}: {what}");
                }

                counts[kind] = (cases + 1, same, different);
            }

            TestContext.WriteLine($"{name}: {content.Length} bytes, {counts.Values.Sum(c => c.Cases)} cases");

            foreach (var (kind, (cases, same, different)) in counts)
                TestContext.WriteLine($"  {kind}: {cases} cases, {same} read as the same, {different} read as something else");

            // What is left of a file is the same or nothing.
            examples.ShouldBeEmpty(name);
        }
    }

    // One changed bit, and every beginning of the file, its last line feed included: nothing of it is taken for the content of a chain.
    [TestMethod]
    public void ChainInfo_AnyBitChanged_AndAnyCut_IsRefused()
    {
        var writeId = Guid.Parse(BackupTestSupport.PreviousIdText);
        var newChain = new BackupChainInfoFile(_chainInfo.ChainId, _chainInfo.RepositoryId, _chainInfo.Content, _policy);

        foreach (byte[] content in (byte[][])[_chainInfo.GetContent(writeId), newChain.GetContent(writeId)])
        {
            BackupChainInfoFile.Parse(content).Status.ShouldBe(BackupFileReadStatus.Valid);
            int malformed = 0;
            int newer = 0;

            for (int i = 0; i < content.Length * 8; i++)
            {
                byte[] changed = [.. content];
                changed[i / 8] ^= (byte)(1 << (i % 8));
                Refuse(changed, $"bit {i % 8} of byte {i / 8}");
            }

            TestContext.WriteLine($"{content.Length} bytes: {content.Length * 8} bits, {malformed} refused as damaged and {newer} as a newer version, 0 read");
            malformed = newer = 0;

            for (int i = 0; i < content.Length; i++)
                Refuse(content[..i], $"cut at {i}");

            TestContext.WriteLine($"{content.Length} cuts, {malformed} refused as damaged and {newer} as a newer version, 0 read");

            void Refuse(byte[] changed, string what)
            {
                var status = BackupChainInfoFile.Parse(changed).Status;
                status.ShouldNotBe(BackupFileReadStatus.Valid, what);

                if (status is BackupFileReadStatus.Malformed)
                    malformed++;
                else
                    newer++;
            }
        }
    }

    [TestMethod]
    public void RunFileNames_SortAsTheirRuns_AndNoChangedNameParsesUnlessItIsAnotherName()
    {
        long[] runs = [1, 2, 9, 10, 11, 99, 100, 999_999_999, 1_000_000_000, 9_999_999_998, 9_999_999_999];

        foreach (var kind in Enum.GetValues<BackupRunFileKind>())
        {
            string[] names = [.. runs.Select(r => new BackupRunFileName(kind, r).ToString())];
            names.Reverse().Order(StringComparer.Ordinal).ShouldBe(names);
        }

        int cases = 0;

        foreach (var kind in Enum.GetValues<BackupRunFileKind>())
        {
            foreach (var (_, changed) in Mutate(Encoding.ASCII.GetBytes(new BackupRunFileName(kind, 42).ToString())))
            {
                string text = Encoding.Latin1.GetString(changed);
                cases++;

                if (BackupRunFileName.TryParse(text, out var name))
                    name.ToString().ShouldBe(text);
            }
        }

        TestContext.WriteLine($"{cases} names");
    }

    // Every length up to several words, at every offset in memory, in one go and cut in two at every place, against the definition of the algorithm. Run with
    // DOTNET_EnableHWIntrinsic=0 as well, which leaves the software path.
    [TestMethod]
    public void Crc32C_EveryShortLengthAndSplit_IsThatOfTheDefinition()
    {
        byte[] data = new byte[80];
        new Random(5).NextBytes(data);
        int cases = 0;

        for (int offset = 0; offset < 8; offset++)
        {
            for (int length = 0; length <= 70; length++)
            {
                var span = data.AsSpan(offset, length);
                uint crc = 0xFFFFFFFF;

                foreach (byte b in span)
                {
                    crc ^= b;

                    for (int bit = 0; bit < 8; bit++)
                        crc = (crc & 1) is not 0 ? (crc >> 1) ^ 0x82F63B78 : crc >> 1;
                }

                Crc32C.Compute(span).ShouldBe(~crc);

                for (int split = 0; split <= length; split++)
                {
                    var inTwo = default(Crc32C);
                    inTwo.Append(span[..split]);
                    inTwo.Append(span[split..]);
                    inTwo.Value.ShouldBe(~crc);
                    cases++;
                }
            }
        }

        TestContext.WriteLine($"{cases} splits, SSE4.2 {System.Runtime.Intrinsics.X86.Sse42.IsSupported}, ARM {System.Runtime.Intrinsics.Arm.Crc32.IsSupported}");
    }

    private static IEnumerable<(string What, byte[] Content)> Mutate(byte[] content)
    {
        for (int i = 0; i < content.Length; i++)
        {
            yield return ($"cut at {i}", content[..i]);
            yield return ($"zeros from {i}", [.. content[..i], .. new byte[content.Length - i]]);
            yield return ($"left-out byte {i}", [.. content[..i], .. content[(i + 1)..]]);
            yield return ($"doubled byte {i}", [.. content[..(i + 1)], .. content[i..]]);

            for (int bit = 0; bit < 8; bit++)
            {
                byte[] flipped = [.. content];
                flipped[i] ^= (byte)(1 << bit);
                yield return ($"flipped bit {bit} of byte {i}", flipped);
            }

            foreach (byte value in " \t\r\n\0#=0-+"u8.ToArray())
            {
                byte[] replaced = [.. content];
                replaced[i] = value;
                yield return ($"replaced byte {i} by {value:x2}", replaced);
                yield return ($"inserted {value:x2} at {i}", [.. content[..i], value, .. content[i..]]);
            }
        }

        string[] lines = Encoding.UTF8.GetString(content).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        for (int i = 0; i < lines.Length; i++)
        {
            yield return ($"line {i} left out", Join(lines.Where((_, index) => index != i)));
            yield return ($"line {i} doubled", Join([.. lines[..(i + 1)], .. lines[i..]]));

            if (i > 0)
                yield return ($"line {i} moved up", Join([.. lines[..(i - 1)], lines[i], lines[i - 1], .. lines[(i + 1)..]]));
        }

        yield return ("form with a byte order mark", [0xEF, 0xBB, 0xBF, .. content]);
        yield return ("form with CR LF", Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(content).Replace("\n", "\r\n", StringComparison.Ordinal)));
        yield return ("form as UTF-16", Encoding.Unicode.GetBytes(Encoding.UTF8.GetString(content)));
        yield return ("tail of itself", [.. content, .. content]);
        yield return ("tail of a zero", [.. content, 0]);
        yield return ("tail of zeros", [.. content, .. new byte[4096]]);
        yield return ("tail of a long line", [.. content, .. Enumerable.Repeat((byte)'x', 1_000_000)]);
        yield return ("content of zeros", new byte[content.Length]);

        foreach (var (name, other) in GetLineFiles())
        {
            yield return ($"tail of a {name}", [.. content, .. other]);

            if (!other.AsSpan().SequenceEqual(content) && !other.AsSpan().StartsWith(content.AsSpan(0, Math.Min(18, content.Length))))
                yield return ($"content of a {name}", other);
        }

        static byte[] Join(IEnumerable<string> lines) => Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n")));
    }

    private static List<(string Name, byte[] Content)> GetLineFiles()
    {
        var file = BackupTestSupport.MakeFile(0x0102, 3);
        var next = BackupTestSupport.MakeFile(0xffff, uint.MaxValue);
        var unvalidated = new BackupRunTimes(_time, _time, _time, null);
        var chain = Guid.Parse(OtherIdText);

        return
        [
            ("change set", WriteChangeSet(
                new(BackupTestSupport.Reference, BackupTestSupport.Previous, BackupTestSupport.Times),
                [ChangeSetLine.Deleted(file), ChangeSetLine.VariantChanged(file, "a"), ChangeSetLine.VariantChanged(file, "ab-2"), ChangeSetLine.Added(next)])),
            ("change set with no line", WriteChangeSet(new(BackupTestSupport.Reference, null, unvalidated), [])),
            ("manifest", WriteManifest(
                new(chain, BackupTestSupport.Reference, 40, new ChangeSetReference(39, chain), BackupTestSupport.Times), -17,
                [ManifestLine.Added(40, file, 1024), ManifestLine.Deleted(41, file, 1024), ManifestLine.Resolved(41, file), ManifestLine.Added(42, next, 0)])),
            ("plan", WriteManifest(
                new(chain, BackupTestSupport.Reference, 42, null, unvalidated), 1834211, [ManifestLine.Added(42, BackupTestSupport.MakeFile(1), 12)], isPlan: true)),
            ("manifest with no line", WriteManifest(new(chain, BackupTestSupport.Reference, 42, null, unvalidated), 0, [])),
        ];
    }

    private static List<(string Name, byte[] Content, Func<byte[], (BackupFileReadStatus Status, byte[]? Rewritten)> Read)> GetKeyFiles()
    {
        var chain = Guid.Parse(OtherIdText);

        return
        [
            ("policy", new BackupPolicyFile(_policy).GetContent(), c => Get(BackupPolicyFile.Parse(c), f => f.GetContent())),
            ("seq", new BackupSequenceFile(BackupTestSupport.Reference).GetContent(), c => Get(BackupSequenceFile.Parse(c), f => f.GetContent())),
            ("cursor", new BackupCursorFile(chain, BackupTargetContent.AllFiles, BackupTestSupport.Reference).GetContent(),
                c => Get(BackupCursorFile.Parse(c), f => f.GetContent())),
            ("base", new BackupBaseFile(chain, BackupTargetContent.AllFiles, BackupTestSupport.Reference).GetContent(),
                c => Get(BackupBaseFile.Parse(c), f => f.GetContent())),
            ("begun base", new BackupBaseFile(chain, BackupTargetContent.AllFiles, BackupTestSupport.Reference) { WriteId = chain, PreviousWriteIds = [chain, chain] }.GetContent(),
                c => Get(BackupBaseFile.Parse(c), f => f.GetContent())),
            ("chain.info", _chainInfo.GetContent(chain), c => Get(BackupChainInfoFile.Parse(c), f => f.GetContent(f.WriteId))),

            // The checksum is made to fit, so that only the rules for the lines are left. What was cut off is not missed then unless it is required.
            ("body of chain.info", BodyOf(_chainInfo.GetContent(chain)),
                c => Get(BackupChainInfoFile.Parse(BackupTestSupport.WithChecksum(c)), f => BodyOf(f.GetContent(f.WriteId)))),
        ];

        static byte[] BodyOf(byte[] chainInfo) => chainInfo[..chainInfo.AsSpan().LastIndexOf("crc32c="u8)];

        static (BackupFileReadStatus Status, byte[]? Rewritten) Get<T>(BackupFileReadResult<T> result, Func<T, byte[]> write) where T : class
        {
            (result.File is null).ShouldBe(result.Problem is not null);
            return (result.Status, result.File is { } file ? write(file) : null);
        }
    }

    private static byte[] Rewrite(byte[] content, string name)
    {
        if (name.StartsWith("change set", StringComparison.Ordinal))
        {
            var (header, lines) = ReadChangeSet(new MemoryStream(content));
            return WriteChangeSet(header, lines);
        }

        bool isPlan = name is "plan";
        using var reader = ManifestReader.Open(new MemoryStream(content), isPlan: isPlan);
        var manifestLines = new List<ManifestLine>();

        while (reader.TryRead(out var line))
            manifestLines.Add(line);

        return WriteManifest(reader.Header, isPlan ? reader.BytesBefore : reader.BytesChange, manifestLines, isPlan);
    }

    private static (ChangeSetHeader Header, List<ChangeSetLine> Lines) ReadChangeSet(Stream stream)
    {
        using var reader = ChangeSetReader.Open(stream);
        var lines = new List<ChangeSetLine>();

        while (reader.TryRead(out var line))
            lines.Add(line);

        return (reader.Header, lines);
    }

    private static byte[] WriteChangeSet(ChangeSetHeader header, IEnumerable<ChangeSetLine> lines)
    {
        var stream = new MemoryStream();
        using var writer = new ChangeSetWriter(stream, header);

        foreach (var line in lines)
            writer.Write(line);

        writer.Complete();
        return stream.ToArray();
    }

    private static byte[] WriteManifest(ManifestHeader header, long bytes, IEnumerable<ManifestLine> lines, bool isPlan = false)
    {
        var stream = new MemoryStream();
        using var writer = new ManifestWriter(stream, header, isPlan: isPlan);

        foreach (var line in lines)
            writer.Write(line);

        writer.Complete(bytes);
        return stream.ToArray();
    }

    // Gives what it starts with and then one byte value without end.
    private sealed class EndlessStream(byte[] start, byte fill) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (BytesRead > 100_000_000)
                throw new UnreachableException("The reader goes on without end.");

            for (int i = 0; i < count; i++, BytesRead++)
                buffer[offset + i] = BytesRead < start.Length ? start[BytesRead] : fill;

            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
