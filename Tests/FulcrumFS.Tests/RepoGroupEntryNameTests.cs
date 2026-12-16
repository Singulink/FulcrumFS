namespace FulcrumFS;

// The names of the entries of a group at a generation (the plan's 8.3 and decision 136): generation 0 is written without its number, every other has
// one spelling, and a name spelled in any other way does not parse.
[PrefixTestClass]
public sealed class RepoGroupEntryNameTests
{
    [TestMethod]
    public void Data_WritesGeneration0WithoutItsNumber()
    {
        RepoGroupEntryName.Data("thumb", 0, ".jpg").ShouldBe("thumb.jpg");
        RepoGroupEntryName.Data("thumb", 1, ".jpg").ShouldBe("thumb@1.jpg");
        RepoGroupEntryName.Data("thumb", 10, string.Empty).ShouldBe("thumb@10");
        RepoGroupEntryName.Data("thumb", int.MaxValue, ".jpg").ShouldBe("thumb@2147483647.jpg");
    }

    [TestMethod]
    public void Alias_NamesTheExactDataFile_AndTheMainFileWithoutAGeneration()
    {
        RepoGroupEntryName.Alias("small", 0, null, 0, ".jpg").ShouldBe("small.$main.jpg.alias");
        RepoGroupEntryName.Alias("small", 2, null, 0, ".jpg").ShouldBe("small@2.$main.jpg.alias");
        RepoGroupEntryName.Alias("small", 0, "big", 3, ".png").ShouldBe("small.big@3.png.alias");
        RepoGroupEntryName.Alias("small", 1, "big", 0, string.Empty).ShouldBe("small@1.big..alias");
    }

    [TestMethod]
    public void DeleteMarker_WritesGeneration0WithoutItsNumber()
    {
        RepoGroupEntryName.DeleteMarker("thumb", 0).ShouldBe("thumb.del");
        RepoGroupEntryName.DeleteMarker("thumb", 7).ShouldBe("thumb@7.del");
    }

    [TestMethod]
    [DataRow("thumb", "thumb", 0)]
    [DataRow("thumb@1", "thumb", 1)]
    [DataRow("thumb@9", "thumb", 9)]
    [DataRow("thumb@10", "thumb", 10)]
    [DataRow("thumb@2147483647", "thumb", int.MaxValue)]
    [DataRow("a-b_c@42", "a-b_c", 42)]
    public void TryParseStem_ReadsAVariantAndItsGeneration(string stem, string variantId, int generation)
    {
        RepoGroupEntryName.TryParseStem(stem, out string? parsedId, out int parsedGeneration).ShouldBeTrue();
        (parsedId, parsedGeneration).ShouldBe((variantId, generation));
    }

    [TestMethod]
    [DataRow("thumb@0")]
    [DataRow("thumb@00")]
    [DataRow("thumb@01")]
    [DataRow("thumb@")]
    [DataRow("thumb@+1")]
    [DataRow("thumb@-1")]
    [DataRow("thumb@ 1")]
    [DataRow("thumb@1 ")]
    [DataRow("thumb@1a")]
    [DataRow("thumb@1@2")]
    [DataRow("thumb@2147483648")]
    [DataRow("thumb@4294967297")]
    [DataRow("thumb@99999999999999999999")]
    [DataRow("thumb@١")]
    [DataRow("thumb@１")]
    [DataRow("@1")]
    [DataRow("")]
    [DataRow("Thumb@1")]
    [DataRow("$main")]
    [DataRow("$main@1")]
    public void TryParseStem_RefusesEveryOtherSpelling(string stem)
    {
        RepoGroupEntryName.TryParseStem(stem, out string? variantId, out int generation).ShouldBeFalse();
        (variantId, generation).ShouldBe((null, 0));
    }

    [TestMethod]
    [DataRow("small.$main.jpg", "small", 0, null, 0, ".jpg")]
    [DataRow("small@2.$main.jpg", "small", 2, null, 0, ".jpg")]
    [DataRow("small.big@3.png", "small", 0, "big", 3, ".png")]
    [DataRow("small@4.big.", "small", 4, "big", 0, "")]
    public void TryParseAlias_ReadsBothGenerations(
        string name, string variantId, int generation, string? sourceVariantId, int sourceGeneration, string sourceExtension)
    {
        RepoGroupEntryName.TryParseAlias(name, out string? id, out int g, out string? source, out int sg, out string? extension).ShouldBeTrue();
        (id, g, source, sg, extension).ShouldBe((variantId, generation, sourceVariantId, sourceGeneration, sourceExtension));
    }

    [TestMethod]
    [DataRow("small.$main@1.jpg")]
    [DataRow("small@0.$main.jpg")]
    [DataRow("small.big@0.png")]
    [DataRow("small.big@01.png")]
    [DataRow("small@2147483648.big.png")]
    [DataRow("small.big@2147483648.png")]
    [DataRow("small.big@1@2.png")]
    public void TryParseAlias_RefusesAGenerationSpelledInAnotherWay_AndAMainFileWithOne(string name)
    {
        RepoGroupEntryName.TryParseAlias(name, out _, out _, out _, out _, out _).ShouldBeFalse();
    }

    [TestMethod]
    public void EveryNameThatIsBuilt_ParsesBackToWhatBuiltIt()
    {
        int[] generations = [0, 1, 9, 10, 99, 100, 123456789, int.MaxValue - 1, int.MaxValue];

        foreach (int g in generations)
        {
            RepoGroupEntryName.TryParseStem(RepoGroupEntryName.DeleteMarker("thumb", g).AsSpan()[..^".del".Length], out string? id, out int parsed).ShouldBeTrue();
            (id, parsed).ShouldBe(("thumb", g));

            foreach (int sg in generations)
            {
                string alias = RepoGroupEntryName.Alias("small", g, "big", sg, ".png");

                RepoGroupEntryName.TryParseAlias(alias.AsSpan()[..^".alias".Length], out id, out parsed, out string? source, out int sourceGeneration, out _)
                    .ShouldBeTrue();

                (id, parsed, source, sourceGeneration).ShouldBe(("small", g, "big", sg));
                RepoGroupEntry.Parse(alias).AliasTarget.ShouldBe(RepoGroupEntryName.Data("big", sg, ".png"));
            }
        }
    }
}
