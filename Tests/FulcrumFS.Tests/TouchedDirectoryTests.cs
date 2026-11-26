using System.Globalization;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class TouchedDirectoryTests
{
    private const string FileIdText = "0f8fad5b-d9cb-469f-a165-70867728950e";

    // A file ID in upper case, which on a case-insensitive file system must not share a name with a marker that a test creates.
    private const string UpperFileIdText = "7C9E6679-7425-40DE-944B-E07FC1F90AE7";

    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();
    private static readonly Guid _fileGuid = Guid.Parse(FileIdText);

    private static int _counter;

    [TestMethod]
    public void Create_MakesTheDirectory()
    {
        var touched = CreateTouched(create: false);
        touched.Directory.Exists.ShouldBeFalse();

        touched.Create();
        touched.Create();

        touched.Directory.Exists.ShouldBeTrue();
        touched.Directory.PathDisplay.ShouldEndWith("touched" + Path.DirectorySeparatorChar);
    }

    [TestMethod]
    public void Marker_NamesAreTheFileIdAndTheVariantId()
    {
        TouchMarker.ForVariant(_fileGuid, "thumb").ToString().ShouldBe(FileIdText + " thumb");
        TouchMarker.ForGroup(_fileGuid).ToString().ShouldBe(FileIdText);

        // A FileId converts to its GUID.
        var fileId = FileId.Parse(FileIdText);
        TouchMarker.ForVariant(fileId, "thumb").ToString().ShouldBe(fileId + " thumb");

        var touched = CreateTouched();
        touched.GetMarkerFile(TouchMarker.ForVariant(_fileGuid, "thumb")).Name.ShouldBe(FileIdText + " thumb");
        touched.GetMarkerFile(TouchMarker.ForGroup(_fileGuid)).ParentDirectory.PathDisplay.ShouldBe(touched.Directory.PathDisplay);
    }

    [TestMethod]
    public void TryCreate_CreatesAnEmptyMarkerOnce()
    {
        var touched = CreateTouched();
        var variant = TouchMarker.ForVariant(_fileGuid, "thumb");
        var group = TouchMarker.ForGroup(_fileGuid);

        touched.TryCreate(variant).ShouldBeTrue();
        touched.TryCreate(variant).ShouldBeFalse();
        touched.TryCreate(group).ShouldBeTrue();
        touched.TryCreate(group).ShouldBeFalse();

        var file = touched.GetMarkerFile(variant);
        file.Exists.ShouldBeTrue();
        file.Length.ShouldBe(0);
        touched.GetMarkerFile(group).Exists.ShouldBeTrue();
    }

    [TestMethod]
    public void TryCreate_ExistingMarkerWithContent_IsLeftAsItIs()
    {
        var touched = CreateTouched();
        var marker = TouchMarker.ForVariant(_fileGuid, "thumb");
        File.WriteAllText(touched.GetMarkerFile(marker).PathExport, "kept");

        touched.TryCreate(marker).ShouldBeFalse();

        File.ReadAllText(touched.GetMarkerFile(marker).PathExport).ShouldBe("kept");
    }

    [TestMethod]
    public void TryCreate_DirectoryThatSomethingElsePutUnderTheMarkersName_Throws()
    {
        var touched = CreateTouched();
        var marker = TouchMarker.ForVariant(_fileGuid, "thumb");
        System.IO.Directory.CreateDirectory(touched.GetMarkerFile(marker).PathExport);

        // Only a file is a marker to whatever lists the directory, so this is a marker that could not be created, and not one that is there.
        Should.Throw<IOException>(() => touched.TryCreate(marker));

        var listed = new List<TouchMarker>();
        touched.List(listed).ShouldBe(1);
        listed.ShouldBeEmpty();
        touched.HasAny(_fileGuid).ShouldBeFalse();
    }

    [TestMethod]
    public void TryCreate_NoDirectory_ThrowsAndCreatesNothing()
    {
        var touched = CreateTouched(create: false);

        Should.Throw<DirectoryNotFoundException>(() => touched.TryCreate(TouchMarker.ForVariant(_fileGuid, "thumb")));
        touched.Directory.Exists.ShouldBeFalse();
    }

    [TestMethod]
    public void TryRemove_RemovesOnlyThatMarker()
    {
        var touched = CreateTouched();
        var thumb = TouchMarker.ForVariant(_fileGuid, "thumb");
        var large = TouchMarker.ForVariant(_fileGuid, "large");
        var group = TouchMarker.ForGroup(_fileGuid);

        touched.TryCreate(thumb);
        touched.TryCreate(large);
        touched.TryCreate(group);

        touched.TryRemove(thumb).ShouldBeTrue();
        touched.TryRemove(thumb).ShouldBeFalse();
        touched.TryRemove(group).ShouldBeTrue();

        touched.GetMarkerFile(large).Exists.ShouldBeTrue();
        touched.HasAny(_fileGuid).ShouldBeTrue();

        touched.TryRemove(large).ShouldBeTrue();
        touched.HasAny(_fileGuid).ShouldBeFalse();
    }

    [TestMethod]
    public void TryRemove_NoDirectory_ReturnsFalse()
    {
        CreateTouched(create: false).TryRemove(TouchMarker.ForGroup(_fileGuid)).ShouldBeFalse();
    }

    [TestMethod]
    public void HasAny_FindsVariantAndGroupMarkersOfThatFileOnly()
    {
        var touched = CreateTouched();
        var other = Guid.NewGuid();
        var third = Guid.CreateVersion7();

        touched.HasAny(_fileGuid).ShouldBeFalse();

        touched.TryCreate(TouchMarker.ForVariant(other, "thumb"));
        WriteEmpty(touched, FileIdText.ToUpperInvariant() + " small");
        WriteEmpty(touched, FileIdText + " Large");
        WriteEmpty(touched, FileIdText + ".tmp");
        touched.Directory.CombineDirectory(FileIdText + " thumb", PathOptions.None).Create();

        touched.HasAny(_fileGuid).ShouldBeFalse();
        touched.HasAny(other).ShouldBeTrue();

        touched.TryCreate(TouchMarker.ForGroup(third));
        touched.HasAny(third).ShouldBeTrue();

        Should.Throw<ArgumentException>(() => touched.HasAny(Guid.Empty));
    }

    [TestMethod]
    public void List_ReturnsEveryMarkerAndCountsWhatIsNotOne()
    {
        var touched = CreateTouched();
        var second = Guid.CreateVersion7();

        TouchMarker[] markers =
        [
            TouchMarker.ForVariant(_fileGuid, "thumb"),
            TouchMarker.ForVariant(_fileGuid, "large"),
            TouchMarker.ForGroup(_fileGuid),
            TouchMarker.ForVariant(second, "a"),
            TouchMarker.ForVariant(second, "-"),
            TouchMarker.ForVariant(second, "x_1-y"),
            TouchMarker.ForVariant(second, new string('v', TouchMarker.MaxVariantIdLength)),
        ];

        foreach (var marker in markers)
            touched.TryCreate(marker).ShouldBeTrue();

        // None of these is a name the repository writes; a directory with a marker's name is not a marker either.
        string[] invalid =
        [
            "notes.txt",
            UpperFileIdText,
            UpperFileIdText + " small",
            _fileGuid.ToString("N"),
            _fileGuid.ToString("B"),
            "0f8fad5b-d9cb-169f-a165-70867728950e",
            "00000000-0000-0000-0000-000000000000",
            FileIdText + "thumb",
            FileIdText + "  thumb",
            FileIdText + " thumb large",
            FileIdText + " Medium",
            FileIdText + " thumb.tmp",
            FileIdText + "_thumb",
            FileIdText + ".tmp",
            FileIdText[..35],
        ];

        foreach (string name in invalid)
            WriteEmpty(touched, name);

        touched.Directory.CombineDirectory(FileIdText + " small", PathOptions.None).Create();

        var listed = new List<TouchMarker>();
        int skipped = touched.List(listed);

        skipped.ShouldBe(invalid.Length + 1);
        listed.Select(m => m.ToString()).Order(StringComparer.Ordinal).ShouldBe(markers.Select(m => m.ToString()).Order(StringComparer.Ordinal));
        listed.ShouldContain(TouchMarker.ForGroup(_fileGuid));
        listed.Single(m => m.FileGuid == _fileGuid && m.VariantId is null).ShouldBe(TouchMarker.ForGroup(_fileGuid));

        // Nothing that was skipped was removed.
        foreach (string name in invalid)
            touched.Directory.CombineFile(name, PathOptions.None).Exists.ShouldBeTrue();
    }

    [TestMethod]
    public void List_AddsToTheCallersList()
    {
        var touched = CreateTouched();
        touched.TryCreate(TouchMarker.ForGroup(_fileGuid));

        var listed = new List<TouchMarker> { TouchMarker.ForGroup(Guid.NewGuid()) };
        touched.List(listed).ShouldBe(0);

        listed.Count.ShouldBe(2);
        listed[1].ShouldBe(TouchMarker.ForGroup(_fileGuid));
    }

    [TestMethod]
    public void List_NoDirectory_Throws()
    {
        Should.Throw<DirectoryNotFoundException>(() => CreateTouched(create: false).List([]));
    }

    [TestMethod]
    public void Marker_VariantIdAtTheLimits()
    {
        var touched = CreateTouched();

        string longest = new('z', TouchMarker.MaxVariantIdLength);
        var marker = TouchMarker.ForVariant(_fileGuid, longest);

        marker.Length.ShouldBe(TouchMarker.MaxLength);
        touched.TryCreate(marker).ShouldBeTrue();
        touched.GetMarkerFile(marker).Name.Length.ShouldBe(255);

        TouchMarker.TryParse(marker.ToString(), out var parsed).ShouldBeTrue();
        parsed.ShouldBe(marker);

        TouchMarker.ForVariant(_fileGuid, "0").ToString().Length.ShouldBe(TouchMarker.FileIdLength + 2);

        Should.Throw<ArgumentException>(() => TouchMarker.ForVariant(_fileGuid, longest + "z"));
        TouchMarker.TryParse(FileIdText + " " + longest + "z", out _).ShouldBeFalse();
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("Thumb")]
    [DataRow("thumb.jpg")]
    [DataRow("thumb large")]
    [DataRow("über")]
    public void ForVariant_NotANormalizedVariantId_Throws(string variantId)
    {
        Should.Throw<ArgumentException>(() => TouchMarker.ForVariant(_fileGuid, variantId));
    }

    [TestMethod]
    public void Marker_NotTheGuidOfAFileId_Throws()
    {
        var version1 = Guid.Parse("0f8fad5b-d9cb-169f-a165-70867728950e");

        Should.Throw<ArgumentException>(() => TouchMarker.ForGroup(Guid.Empty));
        Should.Throw<ArgumentException>(() => TouchMarker.ForGroup(version1));
        Should.Throw<ArgumentException>(() => TouchMarker.ForVariant(version1, "thumb"));

        var touched = CreateTouched();
        Should.Throw<ArgumentException>(() => touched.TryCreate(default));
        Should.Throw<ArgumentException>(() => touched.TryRemove(default));

        default(TouchMarker).IsDefault.ShouldBeTrue();
        default(TouchMarker).ToString().ShouldBe(string.Empty);
    }

    [TestMethod]
    public void TryParse_GivesTheVariantAsASpan()
    {
        string name = FileIdText + " thumb";
        string group = FileIdText;

        TouchMarker.TryParse(name, out var guid, out var variant).ShouldBeTrue();
        guid.ShouldBe(_fileGuid);
        variant.ToString().ShouldBe("thumb");

        TouchMarker.TryParse(group, out guid, out variant).ShouldBeTrue();
        guid.ShouldBe(_fileGuid);
        variant.IsEmpty.ShouldBeTrue();
    }

    [TestMethod]
    public void TryCreate_SameMarkerFromManyThreads_CreatesItOnceAndNeverFails()
    {
        var touched = CreateTouched();
        const int threads = 8;

        for (int round = 0; round < 25; round++)
        {
            var marker = round % 2 is 0 ? TouchMarker.ForVariant(Guid.NewGuid(), "thumb") : TouchMarker.ForGroup(Guid.NewGuid());
            int created = 0;
            using var barrier = new Barrier(threads);

            var tasks = Enumerable.Range(0, threads).Select(_ => Task.Factory.StartNew(
                () =>
                {
                    barrier.SignalAndWait();

                    if (touched.TryCreate(marker))
                        Interlocked.Increment(ref created);
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default)).ToArray();

            Task.WaitAll(tasks);

            created.ShouldBe(1);
            touched.GetMarkerFile(marker).Exists.ShouldBeTrue();
        }

        var listed = new List<TouchMarker>();
        touched.List(listed).ShouldBe(0);
        listed.Count.ShouldBe(25);
    }

    private static void WriteEmpty(TouchedDirectory touched, string name) => File.WriteAllBytes(touched.Directory.CombineFile(name, PathOptions.None).PathExport, []);

    private static TouchedDirectory CreateTouched(bool create = true)
    {
        var baseDir = _appDir.CombineDirectory("Touched_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture), PathOptions.None);

        if (baseDir.Exists)
            baseDir.Delete(true);

        baseDir.Create();

        var touched = new TouchedDirectory(baseDir);

        if (create)
            touched.Create();

        return touched;
    }
}
