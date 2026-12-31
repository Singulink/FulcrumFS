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
internal sealed partial class RemoteServerGate(RemoteRefusalCounts refusals, ILogger<RemoteServerGate> logger)
{
    /// <summary>
    /// Puts the gate before every endpoint of a group, and gives each the <see cref="RemoteServerRightMetadata"/> that says so.
    /// </summary>
    /// <param name="group">The group.</param>
    /// <param name="right">The right that a key needs for the endpoints.</param>
    /// <param name="getScope">Gets the scope that a request is for (see <see cref="RemoteServerKeyEntry.Scope"/>), or <see langword="null"/> if what it names
    /// cannot exist, which no key reaches.</param>
    public void Guard(RouteGroupBuilder group, RemoteServerRights right, Func<HttpContext, string?> getScope)
    {
        // Last, so that nothing which an endpoint adds comes before the gate.
        ((IEndpointConventionBuilder)group).Finally(endpoint => {
            var next = endpoint.RequestDelegate ?? throw new InvalidOperationException($"The endpoint '{endpoint.DisplayName}' has no handler.");
            endpoint.RequestDelegate = context => InvokeAsync(context, getScope(context), right, next);
            endpoint.Metadata.Add(new RemoteServerRightMetadata(right));
        });
    }

    private Task InvokeAsync(HttpContext context, string? scope, RemoteServerRights right, RequestDelegate next)
    {
        var address = context.Connection.RemoteIpAddress;
        var (key, refusal, knownId) = RemoteServerAuthentication.Get(context);

        if (key is null)
        {
            if (refusals.Add(address, refusal!.Value, knownId))
                LogKeyRefused(context.GetEndpoint()?.DisplayName, address, refusal.Value, knownId ?? "not known");

            return context.Response.WriteApiErrorAsync(RemoteServerAuthentication.Refuse(context), context.RequestAborted);
        }

        if (key.Scope != scope)
        {
            if (refusals.Add(address, RemoteKeyRefusal.WrongArea, key.Id))
                LogWrongArea(context.GetEndpoint()?.DisplayName, address, key.Id, key.Scope);

            return context.Response.WriteApiErrorAsync(
                new ForbiddenApiException("The access key is not for this area.") { ErrorCode = RemoteServerErrorCodes.AccessKeyWrongArea },
                context.RequestAborted);
        }

        if (!key.Rights.HasAllFlags(right))
        {
            string rightName = RemoteServerRightNames.GetName(right);

            if (refusals.Add(address, RemoteKeyRefusal.RightMissing, key.Id))
                LogRightMissing(context.GetEndpoint()?.DisplayName, address, key.Id, rightName);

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
