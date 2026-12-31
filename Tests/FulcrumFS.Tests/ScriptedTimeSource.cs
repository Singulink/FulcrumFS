using FulcrumFS.Backup;

namespace FulcrumFS;

// A reference time source that does what the test says each time it is asked. Unless told otherwise, it answers at once that the system clock is right.
internal class ScriptedTimeSource : IReferenceTimeSource
{
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;

    public TimeSpan? Offset { get; set; } = TimeSpan.Zero;

    // What is done in the place of answering with the offset.
    public Func<CancellationToken, ValueTask<TimeSpan?>>? Script { get; set; }

    public int Calls => Volatile.Read(ref _calls);

    // Completes once the source has been asked for the first time.
    public Task Asked => _asked.Task;

    public ValueTask<TimeSpan?> GetSystemClockOffsetAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        _asked.TrySetResult();

        return Script?.Invoke(cancellationToken) ?? new(Offset);
    }

    // Makes the source answer only when the test completes what this returns, whatever becomes of the token.
    public TaskCompletionSource<TimeSpan?> Hold()
    {
        var held = new TaskCompletionSource<TimeSpan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Script = _ => new(held.Task);

        return held;
    }
}

// One that is equal to every other one with an equal key.
internal sealed class ScriptedTimeSourceWithKey(object key) : ScriptedTimeSource, IReferenceTimeSourceKey
{
    public object ValidationKey { get; } = key;
}
