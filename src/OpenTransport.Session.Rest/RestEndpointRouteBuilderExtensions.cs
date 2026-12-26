using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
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
    /// <remarks>
    /// Conventions attached to the returned builder apply only to this REST operation route.
    /// Do not attach ASP.NET Core <see cref="IAuthorizeData"/> metadata (for example,
    /// <c>RequireAuthorization</c>): OpenTransport enforces authentication and authorization inside
    /// OT-SES-803 via <see cref="RestHostOptions.Validator"/> and
    /// <see cref="RestHostOptions.Authorizer"/>, and attaching <see cref="IAuthorizeData"/> throws
    /// <see cref="InvalidOperationException"/> when endpoints are built because the route carries
    /// <c>AllowAnonymous</c>.
    /// </remarks>
    public static IEndpointConventionBuilder MapOpenTransportRest(
        this IEndpointRouteBuilder endpoints,
        RestOperation operation,
        RestHostOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(options);
        var builder = endpoints
            .Map(
                "/" + operation.Template,
                context => RestEndpointRuntime.HandleAsync(context, operation, options)
            )
            .AllowAnonymous();

        var effectiveTimeout = options.GetRequestTimeout(operation.Descriptor.Key);
        if (effectiveTimeout is not null)
        {
            // Both infinite and finite OpenTransport timeouts disable ASP.NET Core's
            // RequestTimeouts middleware so RestEndpointRuntime enforces the timeout with
            // OT-SES-401 503 unavailable problems rather than a bare middleware 504.
            builder.DisableRequestTimeout();
        }

        options.ConfigureEndpoint?.Invoke(operation, builder);
        if (
            options.TryGetOperationOptions(operation.Descriptor.Key, out var opOptions)
            && opOptions.ConfigureEndpoint is { } configureOp
        )
        {
            configureOp(builder);
        }

        builder.Finally(static endpointBuilder =>
        {
            foreach (var metadata in endpointBuilder.Metadata)
            {
                if (metadata is IAuthorizeData)
                {
                    throw new InvalidOperationException(
                        "OpenTransport REST endpoints enforce authentication and authorization in the OT-SES-803 pipeline via RestHostOptions.Validator and RestHostOptions.Authorizer; do not attach ASP.NET Core RequireAuthorization or IAuthorizeData metadata because endpoints carry AllowAnonymous."
                    );
                }
            }
        });

        return builder;
    }

    /// <summary>
    /// Maps a batch of REST <paramref name="operations"/> and returns a composite
    /// <see cref="IEndpointConventionBuilder"/> that applies conventions to every mapped operation.
    /// </summary>
    /// <remarks>
    /// Validates before mapping any route that every key in
    /// <see cref="RestHostOptions.OperationOptions"/> matches an operation in
    /// <paramref name="operations"/>, throwing <see cref="ArgumentException"/> on unknown keys so
    /// mistyped overrides cannot fail open. Conventions apply only to mapped REST operation routes
    /// (not 405 <c>not-allowed</c> or 404 fallback routes) and must not attach ASP.NET Core
    /// <see cref="IAuthorizeData"/> metadata.
    /// </remarks>
    public static IEndpointConventionBuilder MapOpenTransportRestOperations(
        this IEndpointRouteBuilder endpoints,
        IReadOnlyList<RestOperation> operations,
        RestHostOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(options);
        for (var i = 0; i < operations.Count; i++)
        {
            if (operations[i] is null)
            {
                throw new ArgumentException(
                    "An operation entry must not be null.",
                    nameof(operations)
                );
            }
        }

        if (options.OperationOptions.Count > 0)
        {
            var mappedKeys = new HashSet<string>(operations.Count, StringComparer.Ordinal);
            for (var i = 0; i < operations.Count; i++)
            {
                mappedKeys.Add(operations[i].Descriptor.Key);
            }

            foreach (var key in options.OperationOptions.Keys)
            {
                if (!mappedKeys.Contains(key))
                {
                    throw new ArgumentException(
                        $"OperationOptions key '{key}' does not match any mapped REST operation.",
                        nameof(options)
                    );
                }
            }
        }

        if (operations.Count == 0)
        {
            return new CompositeEndpointConventionBuilder([]);
        }

        var builders = new IEndpointConventionBuilder[operations.Count];
        for (var i = 0; i < operations.Count; i++)
        {
            builders[i] = endpoints.MapOpenTransportRest(operations[i], options);
        }

        return new CompositeEndpointConventionBuilder(builders);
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

    private sealed class CompositeEndpointConventionBuilder(IEndpointConventionBuilder[] builders)
        : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention)
        {
            ArgumentNullException.ThrowIfNull(convention);
            foreach (var builder in builders)
            {
                builder.Add(convention);
            }
        }

        public void Finally(Action<EndpointBuilder> finallyConvention)
        {
            ArgumentNullException.ThrowIfNull(finallyConvention);
            foreach (var builder in builders)
            {
                builder.Finally(finallyConvention);
            }
        }
    }
}
