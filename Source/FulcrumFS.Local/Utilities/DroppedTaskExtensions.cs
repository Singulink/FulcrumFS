namespace FulcrumFS.Utilities;

internal static class DroppedTaskExtensions
{
    /// <summary>
    /// Looks at what a task fails with, for one that nothing waits for, or may stop waiting for, and that runs code of the host. The runtime would otherwise report
    /// the failure to the application as an exception that nobody has observed (see <see cref="TaskScheduler.UnobservedTaskException"/>).
    /// </summary>
    /// <remarks>
    /// It is not for a task that runs only code of the library and never fails: if one does, that is a defect, and the report of the runtime is all that says so.
    /// </remarks>
    public static void ObserveFailure(this Task task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
