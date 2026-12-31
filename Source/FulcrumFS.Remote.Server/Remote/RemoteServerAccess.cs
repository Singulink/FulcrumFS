using Microsoft.AspNetCore.Http;

namespace FulcrumFS.Remote;

/// <summary>
/// What the gate let a request through with. An endpoint behind the gate takes it as a parameter.
/// </summary>
internal sealed class RemoteServerAccess
{
    private readonly RemoteServerKeyEntry _key;

    public RemoteServerAccess(RemoteServerKeyEntry key)
    {
        _key = key;
        UserId = $"{key.Scope}/{key.Id}";
    }

    /// <summary>
    /// Gets the ID of the key.
    /// </summary>
    public string KeyId => _key.Id;

    /// <summary>
    /// Gets an ID of the client that stays the same for as long as the key has its name and its area, such as <c>backups/group-a/node1</c>. No client of
    /// another key has it. It is not secret.
    /// </summary>
    public string UserId { get; }

    /// <summary>
    /// Gets what the key can do.
    /// </summary>
    public RemoteServerRights Rights => _key.Rights;

    /// <summary>
    /// Gets the access of a request that the gate let through.
    /// </summary>
    /// <exception cref="InvalidOperationException">The endpoint is not behind the gate.</exception>
    public static RemoteServerAccess Get(HttpContext context)
    {
        return context.Features.Get<RemoteServerAccess>() ?? throw new InvalidOperationException("The endpoint is not one that needs a key.");
    }

    /// <summary>
    /// Gets the <see cref="UserId"/> of a request that the gate let through. This is the function that upload endpoints of the HTTP library take for finding out
    /// whose uploads a request is about.
    /// </summary>
    public static ValueTask<string> GetUserIdAsync(HttpContext context) => new(Get(context).UserId);

    /// <summary>
    /// Provides the parameter of an endpoint.
    /// </summary>
    public static ValueTask<RemoteServerAccess?> BindAsync(HttpContext context) => new(Get(context));
}
