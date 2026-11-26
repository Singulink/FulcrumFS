using System.Globalization;
using System.Text;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class SessionFileTests
{
    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();

    private static int _counter;

    [TestMethod]
    public void Open_NoFile_CreatesItEmptyAndHasNoId()
    {
        var baseDir = CreateBaseDirectory();

        using var session = SessionFile.Open(baseDir);

        baseDir.CombineFile(SessionFile.FileName, PathOptions.None).Exists.ShouldBeTrue();
        session.TryRead(out var id).ShouldBeFalse();
        id.ShouldBe(Guid.Empty);
    }

    [TestMethod]
    public void WriteNew_WritesAnIdThatIsReadBack()
    {
        var baseDir = CreateBaseDirectory();
        using var session = SessionFile.Open(baseDir);

        var written = session.WriteNew();

        written.ShouldNotBe(Guid.Empty);
        session.TryRead(out var read).ShouldBeTrue();
        read.ShouldBe(written);
    }

    [TestMethod]
    public void WriteNew_Again_ReplacesTheIdInPlace()
    {
        var baseDir = CreateBaseDirectory();
        using var session = SessionFile.Open(baseDir);

        var first = session.WriteNew();
        var second = session.WriteNew();

        second.ShouldNotBe(first);
        session.TryRead(out var read).ShouldBeTrue();
        read.ShouldBe(second);
        ReadContent(baseDir).ShouldBe(second.ToString("N") + "\n");
    }

    [TestMethod]
    public void Open_Again_ReadsTheIdThatWasWritten()
    {
        var baseDir = CreateBaseDirectory();
        Guid written;

        using (var session = SessionFile.Open(baseDir))
            written = session.WriteNew();

        using var reopened = SessionFile.Open(baseDir);

        reopened.TryRead(out var read).ShouldBeTrue();
        read.ShouldBe(written);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("0f8fad5bd9cb469fa16570867728950e")]
    [DataRow("0f8fad5bd9cb469fa16570867728950\n")]
    [DataRow("0f8fad5bd9cb469fa16570867728950e\n\n")]
    [DataRow("0f8fad5bd9cb469fa16570867728950e\r\n")]
    [DataRow("0F8FAD5BD9CB469FA16570867728950E\n")]
    [DataRow("0f8fad5b-d9cb-469f-a165-70867728950e\n")]
    [DataRow("0f8fad5bd9cb469fa16570867728950g\n")]
    [DataRow("0f8fad5bd9cb469f\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\n")]
    [DataRow("\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0")]
    [DataRow("this is not a session file at all")]
    public void TryRead_NotExactlyAnId_ReturnsFalse(string content)
    {
        var baseDir = CreateBaseDirectory();
        File.WriteAllBytes(baseDir.CombineFile(SessionFile.FileName, PathOptions.None).PathExport, Encoding.ASCII.GetBytes(content));

        using var session = SessionFile.Open(baseDir);

        session.TryRead(out var id).ShouldBeFalse();
        id.ShouldBe(Guid.Empty);
    }

    [TestMethod]
    public void WriteNew_OverLongerContent_LeavesExactlyAnId()
    {
        var baseDir = CreateBaseDirectory();
        File.WriteAllText(baseDir.CombineFile(SessionFile.FileName, PathOptions.None).PathExport, new string('x', 200));

        using var session = SessionFile.Open(baseDir);
        var written = session.WriteNew();

        ReadContent(baseDir).ShouldBe(written.ToString("N") + "\n");
        session.TryRead(out var read).ShouldBeTrue();
        read.ShouldBe(written);
    }

    [TestMethod]
    public void OpenFile_CanBeReadByAReaderThatSharesWriting()
    {
        var baseDir = CreateBaseDirectory();
        using var session = SessionFile.Open(baseDir);
        var written = session.WriteNew();

        // The owner keeps the file open for writing, so a reader has to share writing, and can then never make a write fail.
        ReadContent(baseDir).ShouldBe(written.ToString("N") + "\n");

        session.WriteNew().ShouldNotBe(written);
    }

    private static string ReadContent(IAbsoluteDirectoryPath baseDir)
    {
        var file = baseDir.CombineFile(SessionFile.FileName, PathOptions.None);

        using var stream = file.OpenStream(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.ASCII);

        return reader.ReadToEnd();
    }

    private static IAbsoluteDirectoryPath CreateBaseDirectory()
    {
        var baseDir = _appDir.CombineDirectory("SessionFile_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture), PathOptions.None);

        if (baseDir.Exists)
            baseDir.Delete(true);

        baseDir.Create();
        return baseDir;
    }
}
