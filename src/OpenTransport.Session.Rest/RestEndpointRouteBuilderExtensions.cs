using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace OpenTransport.Session.Rest;

/// <summary>Maps OpenTransport REST operations onto an ASP.NET Core endpoint route builder.</summary>
public static class RestEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps <paramref name="operation"/> at <c>/</c> plus its template, all HTTP methods, with
    /// <c>AllowAnonymous</c> so a host fallback policy cannot preempt OT-SES-803.
    /// </summary>
    public static IEndpointConventionBuilder MapOpenTransportRest(
        this IEndpointRouteBuilder endpoints,
        RestOperation operation,
        RestHostOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(options);
        return endpoints
            .Map(
                "/" + operation.Template,
                context => RestEndpointRuntime.HandleAsync(context, operation, options)
            )
            .AllowAnonymous();
    }

    /// <summary>
    /// Maps a known non-REST path (session-only, duplex, push, or <c>{hub}/client</c>) to 405
    /// <c>not-allowed</c> with no <c>Allow</c> header (OT-SES-800).
    /// </summary>
    public static IEndpointConventionBuilder MapOpenTransportNotAllowed(
        this IEndpointRouteBuilder endpoints,
        string path
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var pattern = path[0] == '/' ? path : "/" + path;
        return endpoints
            .Map(pattern, RestEndpointRuntime.NotAllowedAsync)
            .AllowAnonymous()
            .ExcludeFromDescription();
    }

    /// <summary>
    /// Opt-in 404 <c>unknown-operation</c> for paths that are not a route of this service. Hosts
    /// that also serve <c>/healthz</c> omit this.
    /// </summary>
    public static IEndpointConventionBuilder MapOpenTransportRestFallback(
        this IEndpointRouteBuilder endpoints
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapFallback(RestEndpointRuntime.UnknownOperationAsync).AllowAnonymous();
    }
}
