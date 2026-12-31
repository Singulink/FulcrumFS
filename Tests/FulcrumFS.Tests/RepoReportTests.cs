using System.Runtime.InteropServices;
using FulcrumFS.Backup;
using static FulcrumFS.RepoReportTestHarness;

namespace FulcrumFS;

// The rules of the report of a run (the plan's 7.2): which line a file gets from the candidates that name it, where its group is and whether a lost file
// lists it, and the order of the lines.
[PrefixTestClass]
public sealed class RepoReportTests
{
    private static readonly RepoReportCandidateKind[] _fileKinds =
    [
        RepoReportCandidateKind.BeingAdded,
        RepoReportCandidateKind.Deleted,
        RepoReportCandidateKind.DeletionReported,
        RepoReportCandidateKind.Indeterminate,
        RepoReportCandidateKind.Kept,
        RepoReportCandidateKind.Added,
    ];

    // Each candidate by itself: the line where the group is in the files directory, there without a main file, in the retained directory, and in neither;
    // first for a file that no lost file lists, and then for one that a lost file lists. A dash is no line.
    [TestMethod]
    [DataRow("BeingAdded", "----", "----")]
    [DataRow("Deleted", "DDD-", "DDD-")]
    [DataRow("DeletionReported", "----", "----")]
    [DataRow("Indeterminate", "I---", "I---")]
    [DataRow("Kept", "RR--", "I---")]
    [DataRow("Added", "TT--", "I---")]
    [DataRow("VariantChanged", "VVV-", "VVV-")]
    public void OneCandidate_GivesTheLineOfItsRule(string kindName, string unlisted, string listed)
    {
        var h = new RepoReportTestHarness();
        var kind = Enum.Parse<RepoReportCandidateKind>(kindName);

        RepoReportGroup[] groups =
            [RepoReportGroup.InFiles, RepoReportGroup.InFilesWithoutMainFile, RepoReportGroup.Retained, RepoReportGroup.NotFound];

        for (int i = 0; i < groups.Length; i++)
        {
            foreach (bool isListed in (bool[])[false, true])
            {
                var file = h.NewFile(groups[i]);

                if (isListed)
                    h.ListInLostFile(file);

                string expected = (isListed ? listed : unlisted)[i].ToString().Replace("-", string.Empty, StringComparison.Ordinal);
                h.Letters(Create(kind, file)).ShouldBe(expected, $"{kind}, {groups[i]}, listed: {isListed}");
            }
        }
    }

    // Every pair of candidates that can meet for one file whose group is in the files directory: the line for a file that no lost file lists, and the
    // line for one that a lost file lists.
    [TestMethod]
    [DataRow("BeingAdded", "Deleted", "", "")]
    [DataRow("BeingAdded", "DeletionReported", "", "")]
    [DataRow("BeingAdded", "Indeterminate", "", "")]
    [DataRow("BeingAdded", "Kept", "", "")]
    [DataRow("BeingAdded", "Added", "", "")]
    [DataRow("BeingAdded", "VariantChanged", "", "")]
    [DataRow("Deleted", "DeletionReported", "D", "D")]
    [DataRow("Deleted", "Indeterminate", "D", "D")]
    [DataRow("Deleted", "Kept", "D", "D")]
    [DataRow("Deleted", "Added", "D", "D")]
    [DataRow("Deleted", "VariantChanged", "DV", "DV")]
    [DataRow("DeletionReported", "Indeterminate", "", "")]
    [DataRow("DeletionReported", "Kept", "", "")]
    [DataRow("DeletionReported", "Added", "", "")]
    [DataRow("DeletionReported", "VariantChanged", "V", "V")]
    [DataRow("Indeterminate", "Kept", "I", "I")]
    [DataRow("Indeterminate", "Added", "I", "I")]
    [DataRow("Indeterminate", "VariantChanged", "IV", "IV")]
    [DataRow("Kept", "Added", "R", "I")]
    [DataRow("Kept", "VariantChanged", "RV", "IV")]
    [DataRow("Added", "VariantChanged", "TV", "IV")]
    public void TwoCandidatesOfOneFile_GiveTheLineOfTheFirstRuleThatApplies(string first, string second, string unlisted, string listed)
    {
        var h = new RepoReportTestHarness();

        foreach (bool isListed in (bool[])[false, true])
        {
            var file = h.NewFile();

            if (isListed)
                h.ListInLostFile(file);

            var x = Create(Enum.Parse<RepoReportCandidateKind>(first), file);
            var y = Create(Enum.Parse<RepoReportCandidateKind>(second), file);

            // Whatever order they were met in, and however often each was.
            h.Letters(x, y).ShouldBe(isListed ? listed : unlisted);
            h.Letters(y, x).ShouldBe(isListed ? listed : unlisted);
            h.Letters(y, x, x, y, x).ShouldBe(isListed ? listed : unlisted);
        }
    }

    [TestMethod]
    public void EveryCombinationOfCandidatesGroupAndListing_FollowsTheRules()
    {
        var h = new RepoReportTestHarness();
        var candidates = new List<RepoReportCandidate>();
        var expected = new Dictionary<Guid, string>();

        for (int set = 0; set < 1 << _fileKinds.Length; set++)
        {
            foreach (var group in Enum.GetValues<RepoReportGroup>())
            {
                foreach (bool isListed in (bool[])[false, true])
                {
                    foreach (bool hasVariant in (bool[])[false, true])
                    {
                        var file = h.NewFile(group);
                        var kinds = _fileKinds.Where((_, i) => (set & (1 << i)) is not 0).ToHashSet();

                        if (isListed)
                            h.ListInLostFile(file);

                        candidates.AddRange(kinds.Select(k => Create(k, file)));

                        if (hasVariant)
                            candidates.Add(Variant(file, "thumb"));

                        expected.Add(file, Expect(kinds, group, isListed, hasVariant));
                    }
                }
            }
        }

        // The combinations are worked out in one report, so that no file takes anything over from the one before it.
        foreach (var options in (RepoReportOptions[])[new(), Smallest])
        {
            var lines = h.Report(candidates, options);
            var actual = expected.Keys.ToDictionary(f => f, _ => string.Empty);

            foreach (var line in lines)
                actual[line.FileGuid] += (char)line.Kind;

            foreach (var (file, letters) in expected)
                actual[file].ShouldBe(letters);
        }

        static string Expect(HashSet<RepoReportCandidateKind> kinds, RepoReportGroup group, bool isListed, bool hasVariant)
        {
            if (kinds.Contains(RepoReportCandidateKind.BeingAdded) || group is RepoReportGroup.NotFound)
                return string.Empty;

            string variant = hasVariant ? "V" : string.Empty;

            if (kinds.Contains(RepoReportCandidateKind.Deleted))
                return "D" + variant;

            if (kinds.Contains(RepoReportCandidateKind.DeletionReported))
                return variant;

            bool isAddedOrKept = kinds.Contains(RepoReportCandidateKind.Added) || kinds.Contains(RepoReportCandidateKind.Kept);

            if (group is RepoReportGroup.Retained)
                return variant;

            if (kinds.Contains(RepoReportCandidateKind.Indeterminate) || (isAddedOrKept && isListed))
                return (group is RepoReportGroup.InFiles ? "I" : string.Empty) + variant;

            if (!isAddedOrKept)
                return variant;

            return (kinds.Contains(RepoReportCandidateKind.Kept) ? "R" : "T") + variant;
        }
    }

    [TestMethod]
    public void LostFileThatIsGone_ListsNothing_AndOneThatIsNotKeepsTheFileIndeterminate()
    {
        var h = new RepoReportTestHarness();
        Guid added = h.NewFile(), kept = h.NewFile(), both = h.NewFile();

        // The lost file of a late commit that the run read as committed: it is deleted only after the report, and does not hold its own files back.
        foreach (var file in (Guid[])[added, kept, both])
        {
            int index = h.ListInLostFile(file);
            h.UnresolvedFiles.LostFiles[index].IsGone = true;
        }

        h.Letters(Added(added)).ShouldBe("T");
        h.Letters(Kept(kept)).ShouldBe("R");

        // Another lost file lists it still, whichever of the two the map gives first.
        h.ListInLostFile(both);
        h.Letters(Added(both)).ShouldBe("I");
    }

    [TestMethod]
    public void DeletionThatAnEarlierRunReported_HoldsBackWhatWouldFollowIt_ButNoDeletionAndNoVariant()
    {
        var h = new RepoReportTestHarness();
        Guid stuck = h.NewFile(), moved = h.NewFile(RepoReportGroup.Retained), other = h.NewFile();

        h.ListInLostFile(stuck);

        // The group could not be moved out, so it is in the files directory still, and everything that can name a file names this one.
        h.Letters(DeletionReported(stuck), Indeterminate(stuck), Kept(stuck), Added(stuck)).ShouldBeEmpty();
        h.Asked.ShouldBeEmpty();
        h.Letters(DeletionReported(stuck), Indeterminate(stuck), Kept(stuck), Added(stuck), Variant(stuck, "a")).ShouldBe("V");
        h.Letters(DeletionReported(stuck), Indeterminate(stuck), Kept(stuck), Added(stuck), Variant(stuck, "a"), Deleted(stuck)).ShouldBe("DV");
        h.Letters(DeletionReported(moved), Deleted(moved), Variant(moved, "a")).ShouldBe("DV");

        // It says nothing about the file that comes after it.
        h.Report([DeletionReported(stuck), Added(stuck), Added(other)]).ShouldBe([ChangeSetLine.Added(other)]);
    }

    [TestMethod]
    public void FileThatOnlyTheMapNames_GetsNoLine()
    {
        var h = new RepoReportTestHarness();
        Guid listed = h.NewFile(), other = h.NewFile();

        // An unresolved file is reported once: a lost file that has been reported gives no candidates.
        h.ListInLostFile(listed);

        h.Report([Added(other)]).ShouldBe([ChangeSetLine.Added(other)]);
    }

    [TestMethod]
    public void Variants_GiveALineEach_AfterTheLineOfTheFile_InOrderAndOnce()
    {
        var h = new RepoReportTestHarness();
        var file = h.NewFile(RepoReportGroup.Retained);
        string longest = new('x', TouchMarker.MaxVariantIdLength);

        h.Report([Variant(file, "b"), Variant(file, longest), Variant(file, "a-1"), Deleted(file), Variant(file, "b"), Variant(file, "a_1")], Smallest).ShouldBe(
        [
            ChangeSetLine.Deleted(file),
            ChangeSetLine.VariantChanged(file, "a-1"),
            ChangeSetLine.VariantChanged(file, "a_1"),
            ChangeSetLine.VariantChanged(file, "b"),
            ChangeSetLine.VariantChanged(file, longest),
        ]);
    }

    [TestMethod]
    public void Lines_ComeInTheOrderOfAWalkOfTheFilesDirectory()
    {
        var h = new RepoReportTestHarness();

        // Files that share one shard or both, and IDs of either version, among random ones.
        List<Guid> files =
        [
            Guid.Parse("ffffffff-0000-4000-8000-000000000000"),
            Guid.Parse("00000000-0001-4000-8000-000000000000"),
            Guid.Parse("80000000-0001-4000-8000-000000000000"),
            Guid.Parse("7fffffff-0001-7000-8000-000000000000"),
            Guid.Parse("7fffffff-0001-7000-8000-00000000000a"),
            Guid.Parse("00000000-0100-4000-8000-000000000000"),
            Guid.Parse("00000000-8000-4000-8000-000000000000"),
            Guid.Parse("00000000-ff00-7fff-bfff-ffffffffffff"),
            Guid.Parse("00000000-ff00-7fff-8fff-ffffffffffff"),
        ];

        for (int i = 0; i < 500; i++)
            files.Add(i % 2 is 0 ? Guid.NewGuid() : Guid.CreateVersion7());

        using var report = new RepoReport(h.Directory, Smallest, CancellationToken.None);

        foreach (var file in files.OrderBy(_ => Random.Shared.Next()))
            report.Add(Added(file));

        report.Complete(h.UnresolvedFiles, static _ => RepoReportGroup.InFiles);

        var actual = new List<string>();

        while (report.TryRead(out var line))
            actual.Add(new FileId(line.FileGuid).RelativeDirectory.PathDisplay.Replace('\\', '/'));

        actual.ShouldBe(files.Select(f => new FileId(f).RelativeDirectory.PathDisplay.Replace('\\', '/')).Order(StringComparer.Ordinal));
    }

    // The order of the lines of a report is the one that a change set has to have, whatever the files and the variants are.
    [TestMethod]
    public void Lines_AreWrittenToAChangeSetAsTheyCome_AndReadBack()
    {
        var h = new RepoReportTestHarness();
        var candidates = new List<RepoReportCandidate>();

        // IDs whose ordinal order is not that of a culture, or of their lengths.
        string[] variantIds = ["a", "a-1", "a_1", "a1", "aa", "b", "0", new('x', TouchMarker.MaxVariantIdLength)];

        for (int i = 0; i < 300; i++)
        {
            var file = h.NewFile(i % 5 is 0 ? RepoReportGroup.Retained : RepoReportGroup.InFiles);

            candidates.AddRange(_fileKinds.Where((_, k) => k is not 0 && (i & (1 << k)) is not 0).Select(k => Create(k, file)));
            candidates.AddRange(variantIds.Where((_, v) => ((i * 37) & (1 << v)) is not 0).Select(v => Variant(file, v)));
        }

        Random.Shared.Shuffle(CollectionsMarshal.AsSpan(candidates));

        foreach (var options in (RepoReportOptions[])[new(), Smallest])
        {
            var lines = h.Report(candidates, options);
            lines.Select(l => l.Kind).Distinct().Count().ShouldBe(5);

            using var stream = new MemoryStream();
            using var writer = new ChangeSetWriter(stream, new ChangeSetHeader(BackupTestSupport.Reference, null, BackupTestSupport.Times));

            foreach (var line in lines)
                writer.Write(line);

            writer.Complete();
            stream.Position = 0;

            using var reader = ChangeSetReader.Open(stream);
            var read = new List<ChangeSetLine>();

            while (reader.TryRead(out var line))
                read.Add(line);

            read.ShouldBe(lines);
        }
    }

    [TestMethod]
    public void NoCandidates_GiveNoLines()
    {
        var h = new RepoReportTestHarness();

        h.Report([]).ShouldBeEmpty();
        h.Asked.ShouldBeEmpty();
    }

    [TestMethod]
    public void Group_IsAskedForOnce_AndNotForAFileThatIsLeftOut()
    {
        var h = new RepoReportTestHarness();
        Guid file = h.NewFile(), leftOut = h.NewFile();

        h.Report([Added(file), Kept(file), Variant(file, "a"), Variant(file, "b"), BeingAdded(leftOut), Deleted(leftOut), Variant(leftOut, "a")]);
        h.Asked.ShouldBe([file]);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void GroupThatCannotBeLookedFor_FailsTheReport_WhichThenGivesNoEnd(bool isLarge)
    {
        var h = new RepoReportTestHarness();
        var files = Enumerable.Range(0, 5).Select(_ => h.NewFile()).OrderBy(f => f, Comparer<Guid>.Create(BackupFileOrder.Compare)).ToList();

        using var report = new RepoReport(h.Directory, isLarge ? Smallest : new RepoReportOptions(), CancellationToken.None);

        foreach (var file in files)
            report.Add(Deleted(file));

        // The last file: every candidate has been read by then.
        report.Complete(h.UnresolvedFiles, f => f == files[^1] ? throw new IOException("The volume does not answer.") : RepoReportGroup.Retained);

        foreach (var file in files[..^1])
        {
            report.TryRead(out var line).ShouldBeTrue();
            line.ShouldBe(ChangeSetLine.Deleted(file));
        }

        Should.Throw<IOException>(() => report.TryRead(out _)).Message.ShouldBe("The volume does not answer.");

        // It does not look like the end of the report.
        Should.Throw<ObjectDisposedException>(() => report.TryRead(out _));
        h.FileNames().ShouldBeEmpty();
    }

    [TestMethod]
    public void Calls_AreMadeInOrder()
    {
        var h = new RepoReportTestHarness();
        var file = h.NewFile();

        using var report = new RepoReport(h.Directory, new RepoReportOptions(), CancellationToken.None);

        Should.Throw<InvalidOperationException>(() => report.TryRead(out _));
        Should.Throw<ArgumentException>(() => report.Add(default));

        report.Add(Added(file));
        report.Complete(h.UnresolvedFiles, h.FindGroup);

        Should.Throw<InvalidOperationException>(() => report.Add(Added(file)));
        Should.Throw<InvalidOperationException>(() => report.Complete(h.UnresolvedFiles, h.FindGroup));

        // A call that was refused changes nothing.
        report.TryRead(out var line).ShouldBeTrue();
        line.ShouldBe(ChangeSetLine.Added(file));
        report.TryRead(out _).ShouldBeFalse();
    }

    [TestMethod]
    public void Candidate_IsMadeOnlyOfPartsThatFit()
    {
        var file = Guid.NewGuid();

        Should.Throw<ArgumentException>(() => Added(Guid.Empty));
        Should.Throw<ArgumentOutOfRangeException>(() => RepoReportCandidate.ForFile(default, file));
        Should.Throw<ArgumentOutOfRangeException>(() => RepoReportCandidate.ForFile(RepoReportCandidateKind.VariantChanged, file));
        Should.Throw<ArgumentException>(() => Variant(Guid.Empty, "a"));
        Should.Throw<ArgumentException>(() => Variant(file, string.Empty));
        Should.Throw<ArgumentException>(() => Variant(file, "A"));
        Should.Throw<ArgumentException>(() => Variant(file, new string('x', TouchMarker.MaxVariantIdLength + 1)));

        RepoReportCandidate.TryCreate(RepoReportCandidateKind.Added, file, "a", out _).ShouldBeFalse();
        RepoReportCandidate.TryCreate(RepoReportCandidateKind.VariantChanged, file, null, out _).ShouldBeFalse();
    }

    private static RepoReportCandidate Create(RepoReportCandidateKind kind, Guid file)
    {
        return kind is RepoReportCandidateKind.VariantChanged ? Variant(file, "thumb") : RepoReportCandidate.ForFile(kind, file);
    }
}
