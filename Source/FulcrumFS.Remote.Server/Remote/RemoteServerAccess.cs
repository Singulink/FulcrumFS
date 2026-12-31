using Microsoft.AspNetCore.Http;

namespace FulcrumFS.Remote;

/// <summary>
/// What the gate let a request through with. An endpoint behind the gate takes it as a parameter.
/// </summary>
internal sealed class RemoteServerAccess(RemoteServerKeyEntry key)
{
    /// <summary>
    /// Gets the ID of the key.
    /// </summary>
    public string KeyId => key.Id;

    /// <summary>
    /// Gets the ID of the client (see <see cref="RemoteServerKeyEntry.UserId"/>).
    /// </summary>
    public string UserId => key.UserId;

    /// <summary>
    /// Gets what the key reaches, which is what the request is for (see <see cref="RemoteServerKeyEntry.Scope"/>).
    /// </summary>
    public string Scope => key.Scope;

    /// <summary>
    /// Gets what the key can do.
    /// </summary>
    public RemoteServerRights Rights => key.Rights;

    /// <summary>
    /// Gets the access of a request that the gate let through.
    /// </summary>
    /// <exception cref="InvalidOperationException">The endpoint is not behind the gate.</exception>
    public static RemoteServerAccess Get(HttpContext context)
    {
        return context.Features.Get<RemoteServerAccess>() ?? throw new InvalidOperationException("The endpoint is not one that needs a key.");
    }

    /// <summary>
    /// Gets the <see cref="UserId"/> of whoever makes a request, whether the gate has let it through yet or not. This is the function that the HTTP library
    /// takes for finding out whose uploads and whose idempotency keys a request is about.
    /// </summary>
    /// <remarks>
    /// <b>It says who the client is and not what it may do.</b> The key can be one for another area, or lack the right that the endpoint needs, so this does
    /// not take the place of the gate.
    /// </remarks>
    /// <exception cref="Singulink.Net.Http.Api.UnauthorizedApiException">The key of the request is missing or not valid. It is the error that the gate
    /// gives.</exception>
    public static ValueTask<string> GetUserIdAsync(HttpContext context)
    {
        return new(RemoteServerAuthentication.Get(context).Key?.UserId ?? throw RemoteServerAuthentication.Refuse(context));
    }

    /// <summary>
    /// Provides the parameter of an endpoint.
    /// </summary>
    public static ValueTask<RemoteServerAccess?> BindAsync(HttpContext context) => new(Get(context));
}
