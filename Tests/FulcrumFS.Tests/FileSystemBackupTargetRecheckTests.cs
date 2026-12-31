using System.Diagnostics;
using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;
using static FulcrumFS.FileSystemBackupTestChain;

namespace FulcrumFS;

// The cases that the check of the fix round of slice T1b found missing.
[PrefixTestClass]
[DoNotParallelize] // DurableIO.Observer is process-wide.
public sealed class FileSystemBackupTargetRecheckTests
{
    // The deletion of chain.info is durable, and what comes after it in the removal is lost with the power. So temp/replacing is there again if it was there
    // then, with what had reached the disk of it. It is written in place, so that can be any state that it had since it was flushed last, if it ever was: also
    // the one from while chain.info was replaced last, for the mark that the chain is being deleted.
    [TestMethod]
    public async Task Removal_ThatAPowerLossCutsShort_LeavesNothingInTheWay_WhateverWasOnTheDiskOfTheReplacements()
    {
        RepoOwnerTestHarness.RequireWindows("A look goes by what is being replaced");

        await using var chain = new FileSystemBackupTestChain();
        var target = (FileSystemBackupTarget)chain.Target;
        await (await chain.CreateAsync()).DisposeAsync();

        var file = chain.GetFile("temp/replacing");
        var info = chain.GetFile("chain.info");
        string mark = chain.GetFile("fulcrumfs.info").PathExport;
        byte[] markContent = await File.ReadAllBytesAsync(mark);

        // The worst that can be on the disk, and what there is once chain.info is durably gone.
        byte[]? onDisk = null;
        byte[]? left = null;
        bool isSeen = false;

        target.Observer = step =>
        {
            if (step is FileSystemBackupStep.Changing && file.Exists && FileSystemBackupReplacementsFile.Read(file, default).IsReplacing("chain.info"))
            {
                onDisk = ReadShared(file.PathExport);
                isSeen = true;
            }
            else if (step is FileSystemBackupStep.Durable && !info.Exists && file.Exists)
            {
                left = onDisk ?? ReadShared(file.PathExport);
            }
        };

        DurableIO.Observer = path =>
        {
            if (path == file.PathExport)
                onDisk = null;
        };

        try
        {
            await using var writer = await target.OpenWriterAsync(chain.Address, BackupChainOpenMode.Existing, default);
            await writer.CommitAsync("chain.info", chain.NewChainInfo(), BackupCondition.None, default);
            await writer.DeleteChainAsync(default);
        }
        finally
        {
            DurableIO.Observer = null;
            target.Observer = null;
        }

        isSeen.ShouldBeTrue();
        chain.Directory.CombineDirectory("temp").Create();
        await File.WriteAllBytesAsync(mark, markContent);
        await File.WriteAllBytesAsync(chain.GetFile("fulcrumfs.lock").PathExport, [0]);

        if (left is not null)
            await File.WriteAllBytesAsync(file.PathExport, left);

        // The chain has no chain.info, and nobody has touched it but its writer.
        var problems = new List<string>();

        if ((await ListChainsAsync(chain.Target)).Length > 0)
            problems.Add("it is listed");

        await using (var reader = await chain.OpenReaderAsync())
            await NoteAsync("a reading of chain.info", BackupTargetErrorKind.NotFound, async () => await reader.OpenReadAsync("chain.info", 0, default));

        await NoteAsync("the opening of the existing chain", BackupTargetErrorKind.NotFound, () => chain.OpenWriterAsync());
        await NoteAsync("its creation", null, async () => await (await chain.OpenWriterAsync(BackupChainOpenMode.CreateIfMissing)).DisposeAsync());
        problems.ShouldBeEmpty();

        async Task NoteAsync(string what, BackupTargetErrorKind? expected, Func<Task> call)
        {
            BackupTargetErrorKind? kind = null;

            try
            {
                await call();
            }
            catch (BackupTargetException ex)
            {
                kind = ex.Kind;
            }

            if (kind != expected)
                problems.Add($"{what}: {kind}");
        }
    }

    // temp/ is cleared at every opening. A link in it is deleted as a link, and so has to be one in its place.
    [TestMethod]
    public async Task Open_OfAChainWhoseTempIsALink_DeletesNothingThatTheLinkLeadsTo()
    {
        await using var chain = new FileSystemBackupTestChain();
        await (await chain.CreateAsync()).DisposeAsync();

        var outside = chain.Host.Directory.CombineDirectory("outside");
        outside.Create();
        string precious = outside.CombineFile("precious").PathExport;
        await File.WriteAllTextAsync(precious, "text");

        var temp = chain.Directory.CombineDirectory("temp");
        temp.MoveTo(chain.Host.Directory.CombineDirectory("temp-before"));

        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", temp.PathDisplay.TrimEnd('\\'), outside.PathDisplay])
            {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            })!;

            await process.WaitForExitAsync();
        }
        else
        {
            Directory.CreateSymbolicLink(temp.PathExport.TrimEnd('/'), outside.PathExport);
        }

        temp.Exists.ShouldBeTrue();

        try
        {
            await (await chain.OpenWriterAsync()).DisposeAsync();
        }
        catch (BackupTargetException)
        {
        }
        finally
        {
            // The clean-up of the test does not get past it.
            if (OperatingSystem.IsWindows())
                Directory.Delete(temp.PathExport);
        }

        File.Exists(precious).ShouldBeTrue("the opening has cleared the directory that the link leads to");
    }

    // The content of a put or a commit is given a token, and what it registers there runs when the writer ends.
    [TestMethod]
    public async Task Dispose_GivesTheLeaseUp_AlthoughWhatTheContentRegisteredThrows()
    {
        await using var chain = new FileSystemBackupTestChain();
        var writer = await chain.CreateAsync();
        var isOpening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var put = Task.Run(async () => await writer.PutAsync(chain.NewVariantKey(), new BackupContent(1, null, async token =>
        {
            token.Register(() => throw new InvalidOperationException("The source of the content fails at its cancellation."));
            isOpening.SetResult();
            await goOn.Task;
            return new MemoryStream(Encoding.UTF8.GetBytes("x"));
        }), default));

        await isOpening.Task;
        var first = writer.DisposeAsync().AsTask();
        await first.ContinueWith(_ => { }, TaskScheduler.Default);
        goOn.SetResult();
        await put.ContinueWith(_ => { }, TaskScheduler.Default);
        var second = writer.DisposeAsync().AsTask();
        await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(5)));

        try
        {
            second.IsCompleted.ShouldBeTrue("a second dispose never returns");
            await (await chain.OpenWriterAsync()).DisposeAsync();
        }
        finally
        {
            ((FileSystemBackupWriter)writer).Lease.Dispose();
            ((FileSystemBackupWriter)writer).Replacements.Dispose();
        }
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] content = new byte[stream.Length];
        stream.ReadExactly(content);

        return content;
    }
}
