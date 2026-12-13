namespace FulcrumFS;

/// <summary>
/// Represents a method that handles an event of a repository. A handler returns at once: slow work is started and not awaited.
/// </summary>
/// <typeparam name="TRepository">The type of the repository that raises the event.</typeparam>
/// <typeparam name="TInfo">The type of the information that the event carries.</typeparam>
/// <param name="repository">The repository that raised the event.</param>
/// <param name="info">What the event reports.</param>
/// <remarks>
/// <para>
/// A handler is synchronous, and it runs only after the work that raised its event is done. An <see langword="async"/> lambda converts to this
/// delegate as a method whose work runs on after it returns: nothing waits for that work, and an exception it throws after its first
/// <see langword="await"/> is not seen by the repository. Start such work deliberately and handle its failures in it.</para>
/// <para>
/// Each event says which calls can throw an exception that its handler throws, and where such an exception is reported otherwise.</para>
/// <para>
/// A handler runs on the thread of the operation that raises its event, which for an event of the repository's background work is a thread of the
/// thread pool. It is not called under a synchronization context that the application set.</para>
/// <para>
/// The type parameters are not variant, as those of <see cref="EventHandler{TEventArgs}"/> are not: handlers of different constructed types cannot be
/// combined in one event. A method or a lambda with wider parameter types still converts to the event's type.</para>
/// </remarks>
public delegate void RepoEventHandler<TRepository, TInfo>(TRepository repository, TInfo info);
