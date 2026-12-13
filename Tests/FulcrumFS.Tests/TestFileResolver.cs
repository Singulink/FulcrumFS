namespace FulcrumFS;

// A resolver of indeterminate files that a test drives: it answers each file by a rule, Keep unless the test gives another, notes every block
// that it is asked about, and runs what the test gives inside each call, before it answers. Each call checks that every answer it is given is
// unspecified: one that is not fails the call, which the run reports as a failure of the resolver.
internal sealed class TestFileResolver : IRepoIndeterminateFileResolver
{
    private readonly Lock _sync = new();
    private readonly List<Guid[]> _calls = [];

    // The size of a block that the resolver says it accepts, and what its getter throws instead, if anything.
    public int Size { get; set; } = RepoIndeterminateFileResolver.DefaultMaxBlockSize;

    public Exception? SizeFailure { get; set; }

    public int SizeAsked { get; private set; }

    public int MaxBlockSize
    {
        get {
            SizeAsked++;
            return SizeFailure is { } failure ? throw failure : Size;
        }
    }

    public Func<Guid, RepoIndeterminateResolution> Answer { get; set; } = _ => RepoIndeterminateResolution.Keep;

    // Runs inside the call with its number, counted from one, and the run's token.
    public Func<int, CancellationToken, Task>? Inside { get; set; }

    public List<Guid[]> Calls
    {
        get {
            lock (_sync)
                return [.. _calls];
        }
    }

    // Every file that the resolver was asked about, in order.
    public List<Guid> Asked => [.. Calls.SelectMany(call => call)];

    public async ValueTask ResolveAsync(ReadOnlyMemory<FileId> fileIds, Memory<RepoIndeterminateResolution> resolutions, CancellationToken cancellationToken)
    {
        var files = fileIds.ToArray().Select(id => id.Guid).ToArray();
        int call;

        resolutions.Length.ShouldBe(files.Length);
        resolutions.ToArray().ShouldAllBe(answer => answer == RepoIndeterminateResolution.Unspecified);

        lock (_sync)
        {
            _calls.Add(files);
            call = _calls.Count;
        }

        if (Inside is { } inside)
            await inside(call, cancellationToken);

        for (int i = 0; i < files.Length; i++)
            resolutions.Span[i] = Answer(files[i]);
    }
}
