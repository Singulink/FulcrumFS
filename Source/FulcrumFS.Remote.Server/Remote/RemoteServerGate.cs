using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Singulink.Enums;
using Singulink.Net.Http.Api;
using Singulink.Net.Http.Api.Service;

namespace FulcrumFS.Remote;

/// <summary>
/// Lets a request through to an endpoint of a role if its key is valid, reaches what the request is for, and has the right that the endpoint needs.
/// </summary>
/// <remarks>
/// The check comes before anything of the request is bound to the parameters of the endpoint, so nothing of its body is read for a client without a key.
/// </remarks>
internal sealed partial class RemoteServerGate(RemoteServerKeys keys, ILogger<RemoteServerGate> logger)
{
    /// <summary>
    /// Puts the gate before every endpoint of a group.
    /// </summary>
    /// <param name="group">The group.</param>
    /// <param name="right">The right that a key needs for the endpoints.</param>
    /// <param name="getScope">Gets the scope that a request is for (see <see cref="RemoteServerKeyEntry.Scope"/>).</param>
    public void Guard(RouteGroupBuilder group, RemoteServerRights right, Func<HttpContext, string> getScope)
    {
        // Last, so that nothing which an endpoint adds comes before the gate.
        ((IEndpointConventionBuilder)group).Finally(endpoint => {
            var next = endpoint.RequestDelegate ?? throw new InvalidOperationException($"The endpoint '{endpoint.DisplayName}' has no handler.");
            endpoint.RequestDelegate = context => InvokeAsync(context, getScope(context), right, next);
        });
    }

    private Task InvokeAsync(HttpContext context, string scope, RemoteServerRights right, RequestDelegate next)
    {
        if (!keys.TryAuthenticate(context.Request.Headers.Authorization, out var key, out var refusal, out string? knownId))
        {
            LogKeyRefused(context.GetEndpoint()?.DisplayName, context.Connection.RemoteIpAddress, refusal, knownId ?? "not known");
            context.Response.Headers.WWWAuthenticate = "Bearer";

            return context.Response.WriteApiErrorAsync(
                new UnauthorizedApiException("The request needs a valid access key.") { ErrorCode = RemoteServerErrorCodes.AccessKeyInvalid },
                context.RequestAborted);
        }

        if (key.Scope != scope)
        {
            LogWrongArea(context.GetEndpoint()?.DisplayName, context.Connection.RemoteIpAddress, key.Id, key.Scope);

            return context.Response.WriteApiErrorAsync(
                new ForbiddenApiException("The access key is not for this area.") { ErrorCode = RemoteServerErrorCodes.AccessKeyWrongArea },
                context.RequestAborted);
        }

        if (!key.Rights.HasAllFlags(right))
        {
            string rightName = RemoteServerRightNames.GetName(right);
            LogRightMissing(context.GetEndpoint()?.DisplayName, context.Connection.RemoteIpAddress, key.Id, rightName);

            return context.Response.WriteApiErrorAsync(
                new ForbiddenApiException($"The access key does not have the right '{rightName}'.") { ErrorCode = RemoteServerErrorCodes.AccessKeyRightMissing },
                context.RequestAborted);
        }

        context.Features.Set(new RemoteServerAccess(key));
        return next(context);
    }

    // What the client sent is not logged, since any part of it can be a secret that was put in the wrong place.

    [LoggerMessage(LogLevel.Warning, "Refused a request from {RemoteAddress} to '{Endpoint}': its access key is not valid ({Reason}, key ID: {KeyId}).")]
    private partial void LogKeyRefused(string? endpoint, System.Net.IPAddress? remoteAddress, RemoteKeyRefusal reason, string keyId);

    [LoggerMessage(LogLevel.Warning, "Refused a request from {RemoteAddress} to '{Endpoint}': the access key '{KeyId}' reaches '{Scope}' only.")]
    private partial void LogWrongArea(string? endpoint, System.Net.IPAddress? remoteAddress, string keyId, string scope);

    [LoggerMessage(LogLevel.Warning, "Refused a request from {RemoteAddress} to '{Endpoint}': the access key '{KeyId}' does not have the right '{Right}'.")]
    private partial void LogRightMissing(string? endpoint, System.Net.IPAddress? remoteAddress, string keyId, string right);
}
