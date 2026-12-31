using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Singulink.Net.Http.Api;

namespace FulcrumFS.Remote;

/// <summary>
/// Who makes a request, by its key. It says nothing of what they may do, which is for <see cref="RemoteServerGate"/>.
/// </summary>
/// <param name="Key">The key, or <see langword="null"/> if it is refused.</param>
/// <param name="Refusal">Why it is refused, or <see langword="null"/> if it is not.</param>
/// <param name="KnownId">The ID of the key that the request names, if there is one, also when the secret is wrong.</param>
internal sealed record RemoteServerAuthentication(RemoteServerKeyEntry? Key, RemoteKeyRefusal? Refusal, string? KnownId)
{
    /// <summary>
    /// Checks the key of a request, once: whoever asks again for the same request gets the same answer.
    /// </summary>
    public static RemoteServerAuthentication Get(HttpContext context)
    {
        if (context.Features.Get<RemoteServerAuthentication>() is { } known)
            return known;

        var keys = context.RequestServices.GetRequiredService<RemoteServerKeys>();
        bool isValid = keys.TryAuthenticate(context.Request.Headers.Authorization, out var key, out var refusal, out string? knownId);

        var authentication = new RemoteServerAuthentication(key, isValid ? null : refusal, knownId);
        context.Features.Set(authentication);

        return authentication;
    }

    /// <summary>
    /// Sets the header that belongs to the answer for a key that is refused, and returns the error, which does not say why.
    /// </summary>
    public static UnauthorizedApiException Refuse(HttpContext context)
    {
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return new UnauthorizedApiException("The request needs a valid access key.") { ErrorCode = RemoteServerErrorCodes.AccessKeyInvalid };
    }
}
