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
/// </remarks>
public delegate void RepoEventHandler<in TRepository, in TInfo>(TRepository repository, TInfo info);
