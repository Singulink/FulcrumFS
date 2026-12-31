using System.Diagnostics;

namespace FulcrumFS;

// How the tests of SntpTimeSource wait. Their clocks stand still unless a test moves them, so a question that does not end would hang the test run.
internal static class SntpTestExtensions
{
    // Nothing waits for it to pass.
    private static readonly TimeSpan _hangLimit = TimeSpan.FromMinutes(1);

    // Asks the source. What does not end by itself fails with a TimeoutException.
    public static Task<TimeSpan?> AskAsync(this SntpTimeSource source, CancellationToken cancellationToken)
    {
        return source.GetSystemClockOffsetAsync(cancellationToken).AsTask().OrFailAsync();
    }

    public static Task<T> OrFailAsync<T>(this Task<T> task) => task.WaitAsync(_hangLimit);

    // Lets what goes on by itself come to a point, which it does without any time of the clock.
    public static async Task UntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();

        while (!condition())
        {
            Stopwatch.GetElapsedTime(start).ShouldBeLessThan(_hangLimit);
            await Task.Delay(1, cancellationToken);
        }
    }
}
