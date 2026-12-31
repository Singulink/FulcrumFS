namespace FulcrumFS.Utilities;

/// <summary>
/// A cancellation whose token is given to code of the host, and that follows up to two other tokens. The callbacks that the host registers on the token run on
/// the thread pool, and nothing of the library waits for them or gets what they throw.
/// </summary>
/// <remarks>
/// A linked <see cref="CancellationTokenSource"/> does not do: it runs those callbacks inside the cancellation of the token that it follows, together with
/// everything else that waits for that one; disposing it waits for a callback that is running; and disposing it right after
/// <see cref="CancellationTokenSource.CancelAsync"/> loses the callbacks that have not started.
/// </remarks>
internal sealed class HostCancellation : IDisposable
{
    // Never disposed, for the last of the reasons above. It has no timer and nothing else that would have to be.
    private readonly CancellationTokenSource _source = new();

    private readonly CancellationTokenRegistration _first;
    private readonly CancellationTokenRegistration _second;

    public HostCancellation(CancellationToken first, CancellationToken second = default)
    {
        _first = first.UnsafeRegister(static s => ((HostCancellation)s!).Cancel(), this);
        _second = second.UnsafeRegister(static s => ((HostCancellation)s!).Cancel(), this);
    }

    /// <summary>
    /// Gets the token for the host.
    /// </summary>
    public CancellationToken Token => _source.Token;

    /// <summary>
    /// Cancels the token, which says so at once.
    /// </summary>
    public void Cancel() => _source.CancelAsync().ObserveFailure();

    /// <summary>
    /// Stops following the other tokens. The token stays as it is.
    /// </summary>
    public void Dispose()
    {
        _first.Dispose();
        _second.Dispose();
    }
}
