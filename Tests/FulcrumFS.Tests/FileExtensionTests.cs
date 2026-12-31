using System.Text;
using FulcrumFS.Utilities;

namespace FulcrumFS;

// What an extension may be, and that a normalized one is the same on every platform and in a backup chain.
[PrefixTestClass]
public sealed class FileExtensionTests
{
    [TestMethod]
    [DataRow(".JPG", ".jpg")]
    [DataRow(".jpg", ".jpg")]
    [DataRow(".\u01C5", ".\u01C6")]
    [DataRow(".\uD801\uDC00", ".\uD801\uDC28")]
    [DataRow(".\uD83D\uDE00", ".\uD83D\uDE00")]
    [DataRow("", "")]
    public void Normalize_LowersEveryCharacter(string extension, string expected)
    {
        FileExtension.Normalize(extension).ShouldBe(expected);
        FileExtension.IsValidAndNormalized(expected).ShouldBeTrue();
    }

    // Format version 2 accepted one, so a file that is there can have it.
    [TestMethod]
    public async Task AnUnpairedSurrogate_IsRefusedForANewFile_AndIsReadInANameThatIsThere()
    {
        // Built here and not given as data: an attribute cannot hold text that is not well-formed.
        string[] extensions = [$".a{(char)0xD83D}", $".{(char)0xDE00}a", $".{(char)0xDE00}{(char)0xD83D}", $".{(char)0xD83D}a{(char)0xDE00}"];

        foreach (string extension in extensions)
        {
            Should.Throw<ArgumentException>(() => FileExtension.Normalize(extension));
            FileExtension.IsValidAndNormalized(extension).ShouldBeTrue();
            FileExtension.IsValidAndNormalized(extension + "A").ShouldBeFalse();
            FileExtension.IsValidAndNormalized(extension + "\u00DC").ShouldBeFalse();

            var id = FileId.CreateSecure();
            id.GetRelativeFilePath(null, extension).Extension.ShouldBe(extension);
            Should.Throw<ArgumentException>(() => id.GetRelativeFilePath(null, extension + "A"));

            // A variant can be made from such a main file.
            var directory = DirectoryPath.GetAppBase();
            var file = directory.CombineFile("$main" + extension, PathOptions.None);
            await using var context = new FileProcessingContext("thumb", directory.CombineDirectory("temp"), file, default);
            context.Extension.ShouldBe(extension);
        }
    }

    [TestMethod]
    [DataRow(".JPG")]
    [DataRow(".jpG")]
    [DataRow(".\u01C5")]
    [DataRow(".a\u01C5")]
    [DataRow(".\uD801\uDC00")]
    [DataRow("jpg")]
    public void ACharacterThatIsNotItsOwnLowerCase_IsNotNormalized(string extension) => FileExtension.IsValidAndNormalized(extension).ShouldBeFalse();

    [TestMethod]
    public void Normalize_OfEveryCharacter_GivesANormalizedExtension()
    {
        var failed = new List<int>();

        for (int value = 0; value <= 0x10FFFF; value++)
        {
            if (!Rune.TryCreate(value, out var rune))
                continue;

            string extension = $".a{rune}";

            if (!PathFormat.Universal.IsValidExtension(extension))
                continue;

            string normalized = FileExtension.Normalize(extension);

            if (!FileExtension.IsValidAndNormalized(normalized) || FileExtension.Normalize(normalized) != normalized)
                failed.Add(value);
        }

        failed.ShouldBeEmpty();
    }
}
