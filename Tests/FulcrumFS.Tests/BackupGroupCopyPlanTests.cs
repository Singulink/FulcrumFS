using FulcrumFS.Backup;

namespace FulcrumFS;

// What of a group goes to a chain, what goes from it and in which order (the plan's 10.3). Every case is carried out against a chain in memory and stopped
// wherever it can stop (see BackupGroupCopyCheck.Run).
[PrefixTestClass]
public sealed class BackupGroupCopyPlanTests
{
    // Each kind of slot, to a chain that has nothing of the group

    [TestMethod]
    [DataRow("a data file", "$main.txt=main thumb.png=one", "D+ $main.txt|D+ thumb.png")]
    [DataRow("a data file of a later generation", "$main.txt=main thumb@3.png=one", "D+ $main.txt|D+ thumb@3.png")]
    [DataRow("a data file without an extension", "$main=main thumb=one", "D+ $main|D+ thumb")]
    [DataRow("an alias of the main file", "$main.txt=main thumb.$main.txt.alias", "D+ $main.txt|A+ thumb.$main.txt.alias")]
    [DataRow("an alias of a variant", "$main.txt=main big.png=one thumb.big.png.alias", "D+ $main.txt|D+ big.png|A+ thumb.big.png.alias")]
    [DataRow("an alias that holds bytes", "$main.txt=main thumb.$main.txt.alias=cut", "D+ $main.txt|A+ thumb.$main.txt.alias")]
    [DataRow(
        "an alias of a retired variant",
        "$main.txt=main big.png=one big.del thumb.big.png.alias",
        "M+ big.del|D+ $main.txt|D+ big.png|A+ thumb.big.png.alias")]
    [DataRow(
        "an alias of a superseded generation",
        "$main.txt=main big.png=one big@1.png=two thumb.big.png.alias",
        "D+ $main.txt|D+ big.png|D+ big@1.png|A+ thumb.big.png.alias")]
    [DataRow(
        "a variant added again above a retired generation that an alias keeps",
        "$main.txt=main big.png=one big.del big@1.png=two thumb.big.png.alias",
        "M+ big.del|D+ $main.txt|D+ big.png|D+ big@1.png|A+ thumb.big.png.alias")]
    [DataRow("retired, with nothing left", "$main.txt=main thumb.del", "D+ $main.txt")]
    [DataRow("retired, with its data file left", "$main.txt=main thumb.png=one thumb.del", "D+ $main.txt")]
    [DataRow("retired, with an alias left", "$main.txt=main big.png=one big.del thumb.big.png.alias thumb.del", "D+ $main.txt")]
    [DataRow("a superseded generation", "$main.txt=main thumb.png=one thumb@1.png=two", "D+ $main.txt|D+ thumb@1.png")]
    [DataRow("a superseded alias", "$main.txt=main big.png=one big.del thumb.big.png.alias thumb@1.png=two", "D+ $main.txt|D+ thumb@1.png")]
    [DataRow("a rebase marker", "$main.txt=main a.b.rebase", "D+ $main.txt")]
    [DataRow("names that are not known", "$main.txt=main Thumbs.db=x thumb@0.png=x thumb.BAK=x thumb#crc32c.01234567", "D+ $main.txt")]
    [DataRow("a dangling alias", "$main.txt=main thumb.big.png.alias", "D+ $main.txt")]
    [DataRow("a malformed alias", "$main.txt=main thumb.x.alias", "D+ $main.txt")]
    [DataRow("a malformed alias that names no variant", "$main.txt=main THUMB.x.alias", "D+ $main.txt")]
    [DataRow("two data files of one generation", "$main.txt=main thumb.jpg=one thumb.png=two", "D+ $main.txt")]
    [DataRow("a data file and an alias of one generation", "$main.txt=main thumb.$main.txt.alias thumb.png=two", "D+ $main.txt")]
    [DataRow("two aliases of one generation", "$main.txt=main big.png=one big.del thumb.$main.txt.alias thumb.big.png.alias", "D+ $main.txt")]
    [DataRow("two main files", "$main.jpg=other $main.txt=main thumb.$main.jpg.alias", "D+ $main.jpg|D+ $main.txt|A+ thumb.$main.jpg.alias")]
    [DataRow("three main files", "$main=third $main.jpg=other $main.txt=main", "D+ $main|D+ $main.jpg|D+ $main.txt")]
    public void EachSlot_ToAnEmptyChain(string slot, string source, string expected)
    {
        Check(source, string.Empty, expected, because: slot);
    }

    [TestMethod]
    [DataRow("thumb.big.png.alias", nameof(RepoGroupDamageKind.DanglingAlias), "thumb", null)]
    [DataRow("thumb.x.alias", nameof(RepoGroupDamageKind.MalformedAlias), "thumb", null)]
    [DataRow("THUMB.x.alias", nameof(RepoGroupDamageKind.MalformedAlias), null, null)]
    [DataRow("thumb.jpg=one thumb.png=two", nameof(RepoGroupDamageKind.DuplicateEntry), "thumb", "thumb.png")]
    [DataRow("$main.zip=other", nameof(RepoGroupDamageKind.DuplicateEntry), null, "$main.zip")]
    public void Damage_IsReported_InTheTermsOfARead(string entries, string kind, string? variantId, string? otherEntry)
    {
        var plan = BackupGroupCopyCheck.Decide(Parse($"$main.txt=main {entries}"), Parse(string.Empty));
        var damage = plan.Damage.ShouldHaveSingleItem();

        (damage.Kind.ToString(), damage.FileId.Guid, damage.VariantId, damage.OtherEntryName).ShouldBe((kind, BackupGroupCopyCheck.File, variantId, otherEntry));
        plan.Outcome.ShouldBe(BackupGroupCopyOutcome.Copy);
    }

    // The group as a whole

    [TestMethod]
    [DataRow("")]
    [DataRow("thumb.png=one")]
    [DataRow("thumb.jpg=one thumb.png=two small.big.png.alias")]
    public void NoMainFile_TheGroupIsNotCopied_AndNothingOfTheChainIsRemoved(string source)
    {
        var chain = Parse("$main.txt=main old.png=old");
        var plan = BackupGroupCopyCheck.Decide(Parse(source), chain, "thumb");

        (plan.Outcome, plan.Operations.Count, plan.Damage.Count).ShouldBe((BackupGroupCopyOutcome.NoMainFile, 0, 0));
        (plan.BytesAdded, plan.BytesRemoved, plan.ChainBytes, plan.IsHeldByChain).ShouldBe((0, 0, 7, true));
        BackupGroupCopyCheck.Decide(Parse(source), Parse("old.png=old")).IsHeldByChain.ShouldBeFalse();
    }

    [TestMethod]
    public void GroupThatIsNowhere_IsNotFound_AndSaysWhetherTheChainHoldsIt()
    {
        var source = Parse(string.Empty).List(BackupGroupCopyCheck.File);

        var plan = BackupGroupCopyPlan.Create(source, Parse("$main.txt=main").List(BackupGroupCopyCheck.File));
        (plan.Outcome, plan.Operations.Count, plan.IsHeldByChain, plan.ChainBytes).ShouldBe((BackupGroupCopyOutcome.NotFound, 0, true, 4));

        plan = BackupGroupCopyPlan.Create(source, Parse(string.Empty).List(BackupGroupCopyCheck.File));
        (plan.Outcome, plan.IsHeldByChain, plan.ChainBytes).ShouldBe((BackupGroupCopyOutcome.NotFound, false, 0));
    }

    [TestMethod]
    [DataRow("$main.txt=main", true)]
    [DataRow("$main.txt=mai", false)]
    [DataRow("$main.jpg=main", false)]
    [DataRow("thumb.png=one", false)]
    [DataRow("", false)]
    public void IsHeldByChain_IsTheMainFileAtItsLength(string chain, bool expected)
    {
        BackupGroupCopyCheck.Decide(Parse("$main.txt=main thumb.png=one"), Parse(chain)).IsHeldByChain.ShouldBe(expected);
    }

    [TestMethod]
    public void ListingsOfDifferentFiles_AreRefused()
    {
        var source = Parse("$main.txt=main").List(BackupGroupCopyCheck.File, RepoGroupPlace.Files);
        var chain = Parse("$main.txt=main").List(BackupTestSupport.MakeFile(0x0103));

        Should.Throw<ArgumentException>(() => BackupGroupCopyPlan.Create(source, chain));
    }

    // Against what the chain has

    [TestMethod]
    [DataRow("the same", "$main.txt=main a.png=one", "$main.txt=main a.png=one", "", "")]
    [DataRow("a data file of another length", "$main.txt=main a.png=one", "$main.txt=main a.png=on", "", "D+ a.png")]
    [DataRow("a main file of another length", "$main.txt=main", "$main.txt=mai", "", "D+ $main.txt")]
    [DataRow("the same length and a V line", "$main.txt=main a.png=new b.png=one", "$main.txt=main a.png=old b.png=one", "a", "D+ a.png")]
    [DataRow("a V line for an alias", "$main.txt=main a.$main.txt.alias", "$main.txt=main a.$main.txt.alias", "a", "")]
    [DataRow(
        "a V line for a variant with a backing file and a later generation",
        "$main.txt=main a.png=one a@1.png=two b.a.png.alias",
        "$main.txt=main a.png=one a@1.png=two b.a.png.alias",
        "a",
        "D+ a.png|D+ a@1.png")]
    [DataRow("a V line for a variant that is new", "$main.txt=main a.png=one", "$main.txt=main", "a", "D+ a.png")]
    [DataRow("a V line for a variant that is nowhere", "$main.txt=main", "$main.txt=main", "a", "")]
    [DataRow("a replacement", "$main.txt=main a@1.png=two", "$main.txt=main a.png=one", "a", "D+ a@1.png|D- a.png")]
    [DataRow("a replacement by an alias", "$main.txt=main a@1.$main.txt.alias", "$main.txt=main a.png=one", "a", "A+ a@1.$main.txt.alias|D- a.png")]
    [DataRow(
        "a replacement of a file that an alias keeps",
        "$main.txt=main a.png=one a@1.png=two b.a.png.alias",
        "$main.txt=main a.png=one b.a.png.alias",
        "a",
        "D+ a.png|D+ a@1.png")]
    [DataRow("a retirement", "$main.txt=main a.del a.png=one", "$main.txt=main a.png=one", "a", "D- a.png")]
    [DataRow("a retirement, tidied", "$main.txt=main", "$main.txt=main a.png=one b.$main.txt.alias", "a b", "A- b.$main.txt.alias|D- a.png")]
    [DataRow(
        "a retirement of a file that an alias keeps",
        "$main.txt=main a.del a.png=one b.a.png.alias",
        "$main.txt=main a.png=one b.a.png.alias",
        "",
        "A+ a.del")]
    [DataRow(
        "a retirement of the alias that kept a file",
        "$main.txt=main",
        "$main.txt=main a.del a.png=one b.a.png.alias",
        "b",
        "A- b.a.png.alias|D- a.png|M- a.del")]
    [DataRow("a delete marker with nothing left to hide", "$main.txt=main", "$main.txt=main a.del", "", "M- a.del")]
    [DataRow("numbering that started again", "$main.txt=main a.png=new", "$main.txt=main a@2.png=old", "a", "D+ a.png|D- a@2.png")]
    [DataRow(
        "numbering that started again under a marker of the chain",
        "$main.txt=main a.png=new",
        "$main.txt=main a@2.del a@2.png=old b.a@2.png.alias",
        "a b",
        "D+ a.png|A- b.a@2.png.alias|D- a@2.png|M- a@2.del")]
    [DataRow("another main file", "$main.txt=main", "$main.jpg=other $main.txt=main", "", "D- $main.jpg")]
    [DataRow("another main file only", "$main.txt=main", "$main.jpg=other", "", "D+ $main.txt|D- $main.jpg")]
    [DataRow("what does not belong there", "$main.txt=main", "$main.txt=main $deleted a.b.rebase Thumbs.db=x", "", "D- $deleted|D- Thumbs.db|D- a.b.rebase")]
    public void AgainstWhatTheChainHas(string what, string source, string chain, string changed, string expected)
    {
        Check(source, chain, expected, changed, what);
    }

    [TestMethod]
    public void ChecksumMarkersOfTheChain_AreLeftToTheTarget_AndCountForNothing()
    {
        // Of the main file, of a variant that stays, of one that goes and of one that is replaced.
        var chain = Parse("$main.txt=main $main#crc32c.01234567 a@1.png=one a@1#crc32c.89abcdef b.png=old b#crc32c.00000000 c.png=xx c#crc32c.00000001");
        var plan = BackupGroupCopyCheck.Decide(Parse("$main.txt=main a@1.png=one c.png=new"), chain, "c");

        BackupGroupCopyCheck.Describe(plan).ShouldBe(["D+ c.png", "D- b.png"]);
        (plan.BytesAdded, plan.BytesRemoved, plan.ChainBytes, plan.IsHeldByChain).ShouldBe((3, 5, 10, true));

        // A marker that lost its data file is no reason to do anything.
        BackupGroupCopyCheck.Decide(Parse("$main.txt=main"), Parse("$main.txt=main b#crc32c.00000000")).Outcome.ShouldBe(BackupGroupCopyOutcome.UpToDate);
    }

    [TestMethod]
    public void Bytes_AreThoseThatArePutAndThoseThatAreRemovedOrReplaced()
    {
        // Replaced at another length, put again by a V line, new, removed, and left as it is.
        var plan = BackupGroupCopyCheck.Decide(
            Parse("$main.txt=main a.png=12345 b.png=123 c.png=1234567 e.$main.txt.alias"), Parse("$main.txt=main a.png=12 b.png=321 d.png=123456789"), "b");

        BackupGroupCopyCheck.Describe(plan).ShouldBe(["D+ a.png", "D+ b.png", "D+ c.png", "A+ e.$main.txt.alias", "D- d.png"]);
        plan.Operations.Select(o => o.Length).ShouldBe([5L, 3, 7, 0, 9]);
        (plan.BytesAdded, plan.BytesRemoved, plan.ChainBytes).ShouldBe((15, 14, 19));
    }

    // A variant that is damaged in the source, and what the chain has of it

    [TestMethod]
    [DataRow("a.x.alias")]
    [DataRow("a.jpg=1 a.gif=2")]
    [DataRow("a.gone.png.alias")]
    [DataRow("a@4.x.alias")]
    public void DamagedVariant_WhatTheChainHoldsOfItStays(string damaged)
    {
        // Its own data file, whether a V line names it or not, and an alias with the file that it rests on, which the source has or not.
        Check($"$main.txt=main {damaged}", "$main.txt=main a.png=one", string.Empty);
        Check($"$main.txt=main {damaged}", "$main.txt=main a.png=one", string.Empty, "a");
        Check($"$main.txt=main {damaged}", "$main.txt=main a.$main.txt.alias", string.Empty, "a");
        Check($"$main.txt=main b.png=two {damaged}", "$main.txt=main b.png=two a.b.png.alias", string.Empty, "a");
        Check($"$main.txt=main b@1.png=three {damaged}", "$main.txt=main b.png=two a.b.png.alias", "D+ b@1.png", "a b");

        // Retired there, with the file that another alias needs.
        Check($"$main.txt=main {damaged}", "$main.txt=main a.del a.png=one", string.Empty, "a");
        Check($"$main.txt=main {damaged}", "$main.txt=main a@1.del a.png=one", string.Empty, "a");

        // The rest of the group is mirrored as ever.
        Check($"$main.txt=main c.png=new {damaged}", "$main.txt=main a.png=one d.png=old", "D+ c.png|D- d.png");
    }

    [TestMethod]
    public void DamagedVariant_TheFileItRestsOnStays_ButTheVariantThatTheSourceLacksIsHidden()
    {
        // The data file is lost, so the alias dangles and its source does not exist: the chain has the only copy of it.
        Check("$main.txt=main a.b.png.alias", "$main.txt=main b.png=two a.b.png.alias", "A+ b.del");

        // As it stays from then on.
        Check("$main.txt=main a.b.png.alias", "$main.txt=main b.png=two b.del a.b.png.alias", string.Empty);

        // The source has its marker still.
        Check("$main.txt=main b.del a.b.png.alias", "$main.txt=main b.png=two a.b.png.alias", "A+ b.del");

        // Another generation goes, and what stays does not come up in its place.
        Check("$main.txt=main a.x.alias", "$main.txt=main b.png=two b@1.png=three a.b.png.alias", "A+ b.del|D- b@1.png", "b");

        // Once the damage is mended, everything goes.
        Check("$main.txt=main a@1.png=new", "$main.txt=main b.png=two b.del a.b.png.alias", "D+ a@1.png|A- a.b.png.alias|D- b.png|M- b.del", "a");
    }

    [TestMethod]
    public void DamagedVariant_GivesWayToWhatIsLive()
    {
        // The name of the file that it rests on has come back with other content.
        Check("$main.txt=main b.png=new a.x.alias", "$main.txt=main b.png=old a.b.png.alias", "D+ b.png|A- a.b.png.alias", "b");

        // The file it rests on would be read in place of the live one, or beside it.
        Check("$main.txt=main b.png=new a.x.alias", "$main.txt=main b@3.png=old a.b@3.png.alias", "D+ b.png|A- a.b@3.png.alias|D- b@3.png", "b");
        Check("$main.txt=main b.jpg=new a.x.alias", "$main.txt=main b.png=old a.b.png.alias", "D+ b.jpg|A- a.b.png.alias|D- b.png", "b");
        Check("$main.txt=main a.x.alias", "$main.jpg=other $main.txt=main a.$main.jpg.alias", "A- a.$main.jpg.alias|D- $main.jpg");

        // Without the V line, which a later change set brings, a copy that is stopped before it deletes the alias cannot tell any more and leaves it.
        var plan = BackupGroupCopyCheck.Decide(Parse("$main.txt=main b.png=longer a.x.alias"), Parse("$main.txt=main b.png=old a.b.png.alias"));
        BackupGroupCopyCheck.Describe(plan).ShouldBe(["D+ b.png", "A- a.b.png.alias"]);
    }

    [TestMethod]
    public void DamagedVariant_AFileOfItThatAnotherAliasNames_GoesForThatAlias_AndDoesNotBecomeTheVariant()
    {
        Check(
            "$main.txt=main a.png=one a@1.jpg=1 a@1.gif=2 b.a.png.alias",
            string.Empty,
            "M+ a.del|D+ $main.txt|D+ a.png|A+ b.a.png.alias").Read("a").ShouldBeNull();

        // One of the two entries.
        Check("$main.txt=main a.jpg=1 a.gif=2 b.a.jpg.alias", "$main.txt=main", "M+ a.del|D+ a.jpg|A+ b.a.jpg.alias").Read("b").ShouldBe("1");

        // The chain shows the variant already, and goes on with it.
        Check("$main.txt=main a.png=one a@1.jpg=1 a@1.gif=2 b.a.png.alias", "$main.txt=main a.png=one", "A+ b.a.png.alias").Read("a").ShouldBe("one");

        // A generation that the source has retired is shown by nothing.
        Check("$main.txt=main a.png=one a.del a@1.x.alias b.a.png.alias", "$main.txt=main a.png=one", "A+ a.del|A+ b.a.png.alias").Read("a").ShouldBeNull();
    }

    // Two generations in the chain of a variant that the source has no more

    [TestMethod]
    public void VariantThatIsGone_NoOlderGenerationOfItComesUpWhileItIsRemoved()
    {
        // The older one was kept for an alias. A marker that nothing needs in the end covers both while they go.
        Check(
            "$main.txt=main",
            "$main.txt=main a.png=one a@1.png=two b.a.png.alias",
            "A+ a@1.del|A- b.a.png.alias|D- a.png|D- a@1.png|M- a@1.del",
            "a b");

        Check(
            "$main.txt=main",
            "$main.txt=main a.png=one a@1.$main.txt.alias b.a.png.alias",
            "A+ a@1.del|A- a@1.$main.txt.alias|A- b.a.png.alias|D- a.png|M- a@1.del",
            "a b");

        // The chain has a marker over the older one, so none is needed.
        Check(
            "$main.txt=main",
            "$main.txt=main a.png=one a.del a@1.png=two b.a.png.alias",
            "A- b.a.png.alias|D- a.png|D- a@1.png|M- a.del",
            "a b");

        // The older one stays, under the marker of the source.
        Check(
            "$main.txt=main a.png=one a@1.del b.a.png.alias",
            "$main.txt=main a.png=one a@1.png=two b.a.png.alias",
            "D+ a.png|A+ a@1.del|D- a@1.png",
            "a");
    }

    // A chain that is behind by any number of changes, over groups that change as the repository changes them and are damaged now and then

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(2, false)]
    [DataRow(3, true)]
    [DataRow(4, true)]
    public void AnyHistory_WithCopiesStoppedAnywhere_EndsWithWhatTheSourceHas(int seed, bool withDamage)
    {
        var random = new Random(seed);

        for (int round = 0; round < 150; round++)
        {
            var source = Parse("$main.txt=main");
            var chain = Parse(string.Empty);
            var changed = new HashSet<string>(StringComparer.Ordinal);

            for (int step = 0; step < 25; step++)
            {
                for (int i = random.Next(4); i >= 0; i--)
                    BackupGroupHistory.Change(source, changed, random, withDamage);

                if (random.Next(3) is 0)
                {
                    // A copy that is stopped: what it did is there and the variants are named again.
                    foreach (var operation in BackupGroupCopyCheck.Decide(source, chain, [.. changed]).Operations.Take(random.Next(6)))
                        chain.Apply(operation, source);

                    continue;
                }

                chain = BackupGroupCopyCheck.Run(source, chain, changed, random);
                changed.Clear();

                if (!withDamage)
                    chain.Names.ShouldBe(BackupGroupHistory.Tidied(source).Names, BackupGroupCopyCheck.Show(source));
            }
        }
    }

    // Decides, checks the operations, carries them out with every stop, and returns the chain.
    private static BackupGroupModel Check(string source, string chain, string expected, string changed = "", string? because = null)
    {
        string[] changedIds = changed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var plan = BackupGroupCopyCheck.Decide(Parse(source), Parse(chain), changedIds);

        BackupGroupCopyCheck.Describe(plan).ShouldBe(expected.Split('|', StringSplitOptions.RemoveEmptyEntries), $"{because}: {source} -> {chain}");
        return BackupGroupCopyCheck.Run(Parse(source), Parse(chain), changedIds);
    }

    private static BackupGroupModel Parse(string files) => BackupGroupModel.Create(files.Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
