namespace FulcrumFS;

[PrefixTestClass]
public sealed class FileProcessorTests
{
    [TestMethod]
    public void MemoryStreamManager_FreePoolsAreLimited()
    {
        // A limit of 0 means unlimited: the pool would then keep every block and buffer it ever handed out instead of shrinking back after a burst.
        var settings = FileProcessor.MemoryStreamManager.Settings;

        settings.MaximumSmallPoolFreeBytes.ShouldBeGreaterThan(0);
        settings.MaximumLargePoolFreeBytes.ShouldBeGreaterThan(0);
    }
}
