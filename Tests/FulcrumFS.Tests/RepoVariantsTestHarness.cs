using System.Text;

namespace FulcrumFS;

// A format version 3 repository whose owner holds the lock, with its variant operations and a run over it, and what the tests of variants and of
// touched groups do again and again: make a file, put entries into its group as an earlier owner or format version 2 left them, look at the group and
// at the touches, and stop or hold an operation at a step.
internal sealed class RepoVariantsTestHarness : IAsyncDisposable
{
    public static readonly byte[] ThumbContent = Encoding.UTF8.GetBytes("thumb");

    private RepoVariantsTestHarness(RepoHousekeepingTestHarness housekeeping)
    {
        Housekeeping = housekeeping;
        Variants = new RepoVariants(housekeeping.Owner);
    }

    public RepoHousekeepingTestHarness Housekeeping { get; private set; }

    public RepoVariants Variants { get; private set; }

    public RepoOwner Owner => Housekeeping.Owner;

    public RepoLayout Layout => Housekeeping.Layout;

    public RepoHousekeeping Run => Housekeeping.Run;

    public static async Task<RepoVariantsTestHarness> CreateAsync(RepoHousekeepingOptions? options = null)
    {
        return new RepoVariantsTestHarness(await RepoHousekeepingTestHarness.CreateAsync(options));
    }

    public ValueTask DisposeAsync() => Housekeeping.DisposeAsync();

    // A stop of the process and a start of another: the hooks of the operations go with the old owner.
    public async Task RestartAsync()
    {
        Housekeeping = await Housekeeping.RestartAsync();
        Variants = new RepoVariants(Housekeeping.Owner);
    }

    // Files and groups

    // A file that exists: a group with its main file, "$main.txt".
    public FileId CreateFile() => new(Housekeeping.CreateFile());

    public IAbsoluteDirectoryPath Group(FileId fileId) => Layout.GetGroupDirectory(fileId.Guid);

    // The names of the files in a group, in ordinal order; none if the group is not there.
    public List<string> Entries(FileId fileId)
    {
        var group = Group(fileId);
        return group.Exists ? [.. group.GetChildFiles().Select(f => f.Name).Order(StringComparer.Ordinal)] : [];
    }

    public void WriteEntry(FileId fileId, string name, string content = "")
    {
        File.WriteAllText(Group(fileId).CombineFile(name, PathOptions.None).PathExport, content);
    }

    public void DeleteEntry(FileId fileId, string name) => Group(fileId).CombineFile(name, PathOptions.None).Delete();

    public string ReadEntry(FileId fileId, string name) => File.ReadAllText(Group(fileId).CombineFile(name, PathOptions.None).PathExport);

    // A variant as a reader finds it: the content of the data file it resolves to, or null if it does not exist.
    public string? ReadVariant(FileId fileId, string variantId)
    {
        var info = Variants.TryGetVariant(fileId, variantId);
        return info is null ? null : File.ReadAllText(info.Path.PathExport);
    }

    public void MarkDeleted(FileId fileId) => Owner.Groups.TryWriteDeletedMarker(fileId.Guid).ShouldBeTrue();

    public void MoveToRetained(FileId fileId) => Housekeeping.MoveToRetained(fileId.Guid);

    // Touches

    // The names in the touched directory, in ordinal order.
    public List<string> Touches() => [.. Layout.Touched.Directory.GetChildEntries().Select(e => e.Name).Order(StringComparer.Ordinal)];

    public static string TouchName(FileId fileId, string? variantId = null) => variantId is null ? fileId.ToString() : $"{fileId} {variantId}";

    public void WriteTouch(FileId fileId, string? variantId = null)
    {
        Layout.Touched.TryCreate(variantId is null ? TouchMarker.ForGroup(fileId.Guid) : TouchMarker.ForVariant(fileId.Guid, variantId)).ShouldBeTrue();
    }

    // Operations

    public static FileProcessingPipeline Data(string content = "thumb") => VariantPipelines.RealData(Encoding.UTF8.GetBytes(content));

    public static FileProcessingPipeline Alias() => VariantPipelines.Alias();

    // A pipeline that makes a data file with the content and declares the variants.
    public static FileProcessingPipeline DataWith(string content, params (string Id, FileProcessingPipeline Pipeline)[] variants)
    {
        var pipeline = new RewriteProcessor(Encoding.UTF8.GetBytes(content)).ToPipeline();
        return WithVariants(pipeline, variants);
    }

    // An alias pipeline that declares the variants.
    public static FileProcessingPipeline AliasWith(params (string Id, FileProcessingPipeline Pipeline)[] variants)
    {
        return WithVariants(VariantPipelines.Alias(), variants);
    }

    public async Task<IReadOnlyList<RepoFileInfo>> AddAsync(FileId fileId, string variantId, FileProcessingPipeline? pipeline = null, string? source = null)
    {
        return await Variants.AddAsync(fileId, variantId, source, pipeline ?? Data());
    }

    public async Task<IReadOnlyList<RepoFileInfo>?> TryAddAsync(FileId fileId, string variantId, FileProcessingPipeline? pipeline = null, string? source = null)
    {
        return await Variants.TryAddAsync(fileId, variantId, source, pipeline ?? Data());
    }

    public async Task<IReadOnlyList<RepoFileInfo>> GetOrAddAsync(
        FileId fileId, string variantId, FileProcessingPipeline? pipeline = null, string? source = null)
    {
        return await Variants.GetOrAddAsync(fileId, variantId, source, pipeline ?? Data());
    }

    public async Task<IReadOnlyList<RepoFileInfo>> ReplaceAsync(
        FileId fileId, string variantId, FileProcessingPipeline? pipeline = null, string? source = null)
    {
        return await Variants.ReplaceAsync(fileId, variantId, source, pipeline ?? Data());
    }

    public async Task<IReadOnlyList<string>> RetireAsync(FileId fileId, params string[] variantIds) => await Variants.RetireAsync(fileId, variantIds);

    public Task<RepoRunStepsResult> RunAsync() => Housekeeping.RunToCompletionAsync(RepoRunCutOff.None);

    // A run that has something to consume, so that it cuts: a committed transaction that deletes nothing but adds a file is enough.
    public async Task<RepoRunStepsResult> RunWithCutAsync()
    {
        await Housekeeping.CommittedAsync(adds: 1);
        var result = await Housekeeping.RunToCompletionAsync(Housekeeping.Due);

        result.HasCut.ShouldBeTrue();
        return result;
    }

    // Hooks

    // Stops the operation where a crash would: from the time that the step is reached for the specified time, which counts from 1, that step throws.
    public void CrashAt(RepoVariantStep where, int occurrence = 1)
    {
        int reached = 0;

        Variants.StepHook = (step, _) =>
        {
            if (step == where && ++reached >= occurrence)
                throw new SimulatedCrashException();
        };
    }

    // Runs something once, the first time an operation reaches a step.
    public void At(RepoVariantStep where, Action action)
    {
        var previous = Variants.StepHook;
        bool done = false;

        Variants.StepHook = (step, fileGuid) =>
        {
            previous?.Invoke(step, fileGuid);

            if (step == where && !done)
            {
                done = true;
                action();
            }
        };
    }

    // Holds the operation up at a step until the returned gate is opened.
    public RepoOwnerTestHarness.Gate HoldAt(RepoVariantStep where)
    {
        var gate = new RepoOwnerTestHarness.Gate();
        At(where, gate.Enter);

        return gate;
    }

    // Makes the removal of a leftover fail, as it does on Windows while something holds the file open without sharing deletion, until the returned
    // object is disposed.
    public IDisposable HoldLeftover(FileId fileId, string name)
    {
        var previous = Owner.LeftoverRemovingHook;

        Owner.LeftoverRemovingHook = (fileGuid, removing) =>
        {
            if (fileGuid == fileId.Guid && removing == name)
                throw new IOException("Something holds the leftover open.");

            previous?.Invoke(fileGuid, removing);
        };

        return new Release(() => Owner.LeftoverRemovingHook = previous);
    }

    private static FileProcessingPipeline WithVariants(FileProcessingPipeline pipeline, (string Id, FileProcessingPipeline Pipeline)[] variants)
    {
        foreach (var (id, variant) in variants)
            pipeline = pipeline.WithVariant(id, variant);

        return pipeline;
    }

    private sealed class Release(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
