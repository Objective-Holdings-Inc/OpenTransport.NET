// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Session;
using OpenTransport.Session.AspNetCore;

namespace OpenTransport.Session.Rest;

/// <summary>Maps OpenTransport REST operations onto an ASP.NET Core endpoint route builder.</summary>
public static class RestEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps <paramref name="operation"/> of <paramref name="host"/> at <c>/</c> plus its template, all HTTP methods, with
    /// <c>AllowAnonymous</c> so a host fallback policy cannot preempt OT-SES-803. Where mapped paths
    /// overlap, a request goes to the one that serves its raw path and method among those its router
    /// offers. A <c>MapGroup</c> prefix holds only literal and <c>{name}</c> segments.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Do not attach ASP.NET Core <see cref="IAuthorizeData"/>, <see cref="AuthorizationPolicy"/>, or
    /// <see cref="IAuthorizationRequirementData"/> metadata (for example, <c>RequireAuthorization</c>):
    /// OpenTransport enforces authentication and authorization inside the OT-SES-803 pipeline via
    /// <see cref="RestHostOptions.Validator"/> and <see cref="RestHostOptions.Authorizer"/>, and every
    /// mapped REST route carries <c>AllowAnonymous</c> so a host fallback policy cannot preempt that
    /// pipeline. The OpenTransport CORS startup check refuses those metadata types on every marked
    /// OpenTransport endpoint after all conventions run (including <c>MapGroup</c>).
    /// </para>
    /// <para>
    /// Do not attach <see cref="ICorsMetadata"/> (for example, <c>RequireCors</c>) either:
    /// OT-SES-832 handles CORS through the host's allowed-origin policy, and the same startup check
    /// refuses CORS metadata on marked endpoints.
    /// </para>
    /// <para>
    /// When the effective OpenTransport request timeout for this operation is not
    /// <see langword="null"/> (host-wide <see cref="RestHostOptions.RequestTimeout"/> on
    /// <see cref="CallShape.Unary"/>, or any shape's <see cref="RestOperationOptions.RequestTimeout"/>,
    /// including <see cref="Timeout.InfiniteTimeSpan"/>; OT-SES-826), this method calls
    /// <c>DisableRequestTimeout</c> so <c>RestEndpointRuntime</c> owns the cooperative timeout
    /// (OT-SES-825). Streaming and file shapes without a per-operation timeout do not disable
    /// ASP.NET Core RequestTimeouts. Do not attach <see cref="RequestTimeoutAttribute"/> or
    /// <see cref="RequestTimeoutPolicy"/> afterwards through
    /// <see cref="RestHostOptions.ConfigureEndpoint"/> or
    /// <see cref="RestOperationOptions.ConfigureEndpoint"/> when OpenTransport owns the timeout: a
    /// <see cref="IEndpointConventionBuilder.Finally"/> convention refuses that metadata so ASP.NET
    /// Core's RequestTimeouts middleware cannot override OT-SES-401.
    /// </para>
    /// <para>
    /// This method maps one operation and ignores <see cref="RestHostOptions.OperationOptions"/>
    /// keys that do not match it, so a mistyped key silently leaves the host defaults in force.
    /// Prefer <c>MapOpenTransportRestOperations</c>, which validates every key at mapping
    /// time, or use the generated <c>{Service}Rest.OperationKeys</c> constants.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="RestServiceCollectionExtensions.AddOpenTransportRest"/> was not called, or the path
    /// has the shape of one mapped on this builder with
    /// <see cref="MapOpenTransportNotAllowed(IEndpointRouteBuilder, string)"/> or
    /// <see cref="MapOpenTransportNotAllowed(IEndpointRouteBuilder, string, RestHost)"/>, or
    /// <see cref="RestOperationOptions.ClientStreamLimit"/> is set for an operation whose shape is
    /// not <see cref="CallShape.ClientStream"/>.
    /// </exception>
    public static IEndpointConventionBuilder MapOpenTransportRest(
        this IEndpointRouteBuilder endpoints,
        RestOperation operation,
        RestHost host
    ) => MapOpenTransportRest(endpoints, operation, host, corsPolicyName: null);

    /// <summary>
    /// Maps <paramref name="operation"/> of <paramref name="host"/> with an optional bound CORS policy name from
    /// <c>Add{Service}(corsPolicyName: ...)</c>. Throws <see cref="InvalidOperationException"/> when
    /// <see cref="RestHostOptions.CorsPolicyName"/> is set to a different name than <paramref name="corsPolicyName"/>.
    /// </summary>
    public static IEndpointConventionBuilder MapOpenTransportRest(
        this IEndpointRouteBuilder endpoints,
        RestOperation operation,
        RestHost host,
        string? corsPolicyName
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(host);
        if (
            operation.Descriptor.Shape is CallShape.FileDownload or CallShape.FileUpload
            && host.Options.GetMessageLimit(operation.Descriptor.Key)
                < SessionLimits.FileMessageLimitFloorBytes
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(host),
                $"MessageLimit must be at least {SessionLimits.FileMessageLimitFloorBytes} for file operations (OT-SES-328)."
            );
        }

        EnsureRegistered(endpoints);
        ThrowIfClientStreamLimitUnusable(operation, host.Options);
        var options = ResolveHostOptions(host.Options, corsPolicyName);
        var builderRoutes = RestBuilderRoutes.Of(endpoints);
        var builder = MapRoute(
            endpoints,
            builderRoutes,
            "/" + operation.Template,
            operation.Segments,
            operation.Invoke is null ? null : operation.Method,
            options,
            operation.Descriptor.Shape == CallShape.FileDownload,
            context =>
                RestEndpointRuntime.HandleAsync(context, operation, host, builderRoutes, options)
        );

        var effectiveTimeout = options.GetRequestTimeout(
            operation.Descriptor.Key,
            operation.Descriptor.Shape
        );
        if (effectiveTimeout is not null)
        {
            // Both infinite and finite effective timeouts disable ASP.NET Core's RequestTimeouts
            // middleware so RestEndpointRuntime enforces OT-SES-401 503 unavailable (OT-SES-825).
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

        TryAttachSubjectRevoker(endpoints.ServiceProvider, host);

        if (effectiveTimeout is not null)
        {
            // ConfigureEndpoint may run after DisableRequestTimeout; refuse a later WithRequestTimeout
            // so ASP.NET Core middleware cannot replace OT-SES-401.
            builder.Finally(static endpointBuilder =>
            {
                foreach (var metadata in endpointBuilder.Metadata)
                {
                    if (metadata is RequestTimeoutAttribute or RequestTimeoutPolicy)
                    {
                        throw new InvalidOperationException(
                            "OpenTransport REST endpoints that configure RequestTimeout disable ASP.NET Core RequestTimeouts "
                                + "so RestEndpointRuntime enforces OT-SES-401; do not attach RequestTimeoutAttribute or "
                                + "RequestTimeoutPolicy via ConfigureEndpoint."
                        );
                    }
                }
            });
        }

        return builder;
    }

    /// <summary>
    /// Maps every operation in <paramref name="operations"/> of <paramref name="host"/> and returns a
    /// composite <see cref="IEndpointConventionBuilder"/> whose conventions apply only to those
    /// operation routes (not 405 <c>not-allowed</c> or 404 fallback routes).
    /// </summary>
    /// <remarks>
    /// Validates that every key in <see cref="RestHostOptions.OperationOptions"/> matches an operation in
    /// <paramref name="operations"/>, and that <see cref="RestOperationOptions.ClientStreamLimit"/> is only
    /// set on client-stream operations, before mapping any route. Conventions attached to the returned
    /// builder, and those from <see cref="RestHostOptions.ConfigureEndpoint"/> /
    /// <see cref="RestOperationOptions.ConfigureEndpoint"/>, must not attach ASP.NET Core authorization
    /// metadata (<see cref="IAuthorizeData"/>, <see cref="AuthorizationPolicy"/>,
    /// <see cref="IAuthorizationRequirementData"/>) or <see cref="ICorsMetadata"/>; the OpenTransport CORS
    /// startup check refuses those on every marked endpoint after conventions run. When an effective
    /// OpenTransport timeout is configured for an operation they also must not attach
    /// <see cref="RequestTimeoutAttribute"/> or <see cref="RequestTimeoutPolicy"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// An <see cref="RestHostOptions.OperationOptions"/> key does not match any mapped operation, or
    /// <see cref="RestOperationOptions.ClientStreamLimit"/> is set for an operation whose shape is
    /// not <see cref="CallShape.ClientStream"/>.
    /// </exception>
    public static IEndpointConventionBuilder MapOpenTransportRestOperations(
        this IEndpointRouteBuilder endpoints,
        IReadOnlyList<RestOperation> operations,
        RestHost host
    ) => MapOpenTransportRestOperations(endpoints, operations, host, corsPolicyName: null);

    /// <summary>
    /// Maps every operation in <paramref name="operations"/> of <paramref name="host"/> with an optional bound CORS
    /// policy name from <c>Add{Service}(corsPolicyName: ...)</c>.
    /// </summary>
    public static IEndpointConventionBuilder MapOpenTransportRestOperations(
        this IEndpointRouteBuilder endpoints,
        IReadOnlyList<RestOperation> operations,
        RestHost host,
        string? corsPolicyName
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(operations);
        ArgumentNullException.ThrowIfNull(host);
        for (var i = 0; i < operations.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(operations[i]);
        }

        var options = host.Options;
        if (options.OperationOptions.Count > 0)
        {
            var mapped = new HashSet<string>(operations.Count, StringComparer.Ordinal);
            foreach (var operation in operations)
            {
                _ = mapped.Add(operation.Descriptor.Key);
            }

            foreach (var key in options.OperationOptions.Keys)
            {
                if (!mapped.Contains(key))
                {
                    throw new InvalidOperationException(
                        $"OperationOptions key '{key}' does not match any mapped REST operation."
                    );
                }
            }
        }

        // Reject ClientStreamLimit on the wrong shape before any route is mapped, matching the
        // unknown-key check above so a later throw cannot leave earlier operations registered.
        for (var i = 0; i < operations.Count; i++)
        {
            ThrowIfClientStreamLimitUnusable(operations[i], options);
        }

        if (operations.Count == 0)
        {
            return new CompositeEndpointConventionBuilder([]);
        }

        var builders = new IEndpointConventionBuilder[operations.Count];
        for (var i = 0; i < operations.Count; i++)
        {
            builders[i] = endpoints.MapOpenTransportRest(operations[i], host, corsPolicyName);
        }

        // Attach after every route maps successfully (MapOpenTransportRest also attaches; idempotent).
        TryAttachSubjectRevoker(endpoints.ServiceProvider, host);
        return new CompositeEndpointConventionBuilder(builders);
    }

    /// <summary>
    /// Maps a known non-REST path (session-only, duplex, push, or <c>{hub}/client</c>) to 405
    /// <c>not-allowed</c> with no <c>Allow</c> header (OT-SES-800). <paramref name="path"/> is a
    /// composed path of literal and <c>{name}</c> segments; literals match the raw target
    /// case-sensitively. A trailing <c>{**name}</c> also takes every path below the one before it, as
    /// the client channel <c>{hub}/client</c> does.
    /// </summary>
    /// <remarks>
    /// The path names no service. A refusal here carries the CORS headers only for an origin that the configured
    /// allowed-origin list allows (the default policy, or each mapped service's named policy when bound).
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// A segment is not a literal, <c>{name}</c> or a trailing <c>{**name}</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <see cref="RestServiceCollectionExtensions.AddOpenTransportRest"/> was not called, or the path
    /// has the shape of a REST route mapped on this builder. Across builders such a clash is an
    /// ambiguous match when requested if routing scores the two equally, and is otherwise answered
    /// 405 <c>not-allowed</c>.
    /// </exception>
    public static IEndpointConventionBuilder MapOpenTransportNotAllowed(
        this IEndpointRouteBuilder endpoints,
        string path
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(path);
        return MapNotAllowed(endpoints, path, options: null);
    }

    /// <summary>
    /// Maps a known non-REST path of the service of <paramref name="host"/>, as
    /// <see cref="MapOpenTransportNotAllowed(IEndpointRouteBuilder, string)"/> does.
    /// </summary>
    /// <remarks>
    /// A refusal here carries the CORS headers only for an origin that this host's configured allowed-origin policy
    /// allows (the default policy, or <see cref="RestHostOptions.CorsPolicyName"/> / the service's bound policy when
    /// set).
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// A segment is not a literal, <c>{name}</c> or a trailing <c>{**name}</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// <see cref="RestServiceCollectionExtensions.AddOpenTransportRest"/> was not called, or the path
    /// has the shape of a REST route mapped on this builder. Across builders such a clash is an
    /// ambiguous match when requested if routing scores the two equally, and is otherwise answered
    /// 405 <c>not-allowed</c>.
    /// </exception>
    public static IEndpointConventionBuilder MapOpenTransportNotAllowed(
        this IEndpointRouteBuilder endpoints,
        string path,
        RestHost host
    ) => MapOpenTransportNotAllowed(endpoints, path, host, corsPolicyName: null);

    /// <summary>
    /// Maps a known non-REST path of the service of <paramref name="host"/> with an optional bound CORS policy name
    /// from <c>Add{Service}(corsPolicyName: ...)</c>. Throws <see cref="InvalidOperationException"/> when
    /// <see cref="RestHostOptions.CorsPolicyName"/> is set to a different name than <paramref name="corsPolicyName"/>.
    /// </summary>
    public static IEndpointConventionBuilder MapOpenTransportNotAllowed(
        this IEndpointRouteBuilder endpoints,
        string path,
        RestHost host,
        string? corsPolicyName
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(host);
        var options = ResolveHostOptions(host.Options, corsPolicyName);
        return MapNotAllowed(endpoints, path, options);
    }

    private static RestHostOptions ResolveHostOptions(
        RestHostOptions options,
        string? corsPolicyName
    )
    {
        if (corsPolicyName is null)
        {
            return options;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(corsPolicyName);
        if (options.CorsPolicyName is { } explicitName)
        {
            if (!string.Equals(explicitName, corsPolicyName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"RestHostOptions.CorsPolicyName ('{explicitName}') conflicts with the service's bound CORS policy '{corsPolicyName}'."
                );
            }

            return options;
        }

        return options.WithCorsPolicyName(corsPolicyName);
    }

    private static IEndpointConventionBuilder MapNotAllowed(
        IEndpointRouteBuilder endpoints,
        string path,
        RestHostOptions? options
    )
    {
        var pattern = path[0] == '/' ? path : "/" + path;
        var segments = RestPath.ParseNotAllowedTemplate(pattern.Trim('/'));
        EnsureRegistered(endpoints);
        var builder = RestBuilderRoutes.Of(endpoints);
        return MapRoute(
                endpoints,
                builder,
                pattern,
                segments,
                method: null,
                options,
                isFileDownload: false,
                context => RestEndpointRuntime.RefuseMappedAsync(context, builder)
            )
            .ExcludeFromDescription();
    }

    /// <summary>
    /// Opt-in 404 <c>unknown-operation</c> for paths that are not a route of this service. Hosts
    /// that also serve <c>/healthz</c> omit this. It takes file-like paths too, so static files are
    /// served only by middleware that runs before routing.
    /// </summary>
    /// <remarks>
    /// May be mapped more than once, as by two services. Of fallbacks routing ranks the same for a
    /// request (one order, pattern and host), the first mapped answers, with its own conventions
    /// only. Put conventions that every unknown path needs on that one, or on a group.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <see cref="RestServiceCollectionExtensions.AddOpenTransportRest"/> was not called.
    /// </exception>
    public static IEndpointConventionBuilder MapOpenTransportRestFallback(
        this IEndpointRouteBuilder endpoints
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        EnsureRegistered(endpoints);
        var routes = RestBuilderRoutes.Of(endpoints);
        // Not the default pattern, which leaves out a path whose last segment holds a dot.
        var builder = endpoints
            .MapFallback(
                "{*path}",
                context =>
                    RestEndpointRuntime.RefuseUnknownAsync(
                        context,
                        routes.ServicesOn(context.Request)
                    )
            )
            .AllowAnonymous();
        builder.WithMetadata(new RestFallback(RestRoute.NextSequence()));
        builder.WithMetadata(OpenTransportEndpointMarker.Instance);
        return builder;
    }

    private static IEndpointConventionBuilder MapRoute(
        IEndpointRouteBuilder endpoints,
        RestBuilderRoutes routes,
        string pattern,
        RestPath.Segment[] template,
        string? method,
        RestHostOptions? options,
        bool isFileDownload,
        RequestDelegate handler
    )
    {
        var sequence = RestRoute.NextSequence();
        if (options?.CorsPolicyName is { } policyName)
        {
            OpenTransportCorsServiceCollectionExtensions.RecordBoundPolicyName(
                endpoints.ServiceProvider,
                policyName
            );
        }

        routes.Add(new RestRoute(template, method, options, sequence, isFileDownload), pattern);
        var builder = endpoints.Map(pattern, handler).AllowAnonymous();
        builder.WithMetadata(OpenTransportEndpointMarker.Instance);
        // After every convention, so the group prefix is on the endpoint.
        builder.Finally(endpoint =>
        {
            var built = ((RouteEndpointBuilder)endpoint).RoutePattern;
            endpoint.Metadata.Add(
                new RestRoute(
                    RestPath.Compose(built, template),
                    method,
                    options,
                    sequence,
                    isFileDownload
                )
            );
        });
        return builder;
    }

    private static void EnsureRegistered(IEndpointRouteBuilder endpoints)
    {
        if (
            !endpoints
                .ServiceProvider.GetServices<MatcherPolicy>()
                .OfType<RestMatcherPolicy>()
                .Any()
        )
        {
            throw new InvalidOperationException(
                "OpenTransport REST routes need services.AddOpenTransportRest(), which the "
                    + "generated Add{Service} calls."
            );
        }
    }

    private static void TryAttachSubjectRevoker(IServiceProvider services, RestHost host)
    {
        if (services.GetService<SubjectRevoker>() is { } revoker)
        {
            host.AttachSubjectRevoker(revoker);
        }
    }

    private static void ThrowIfClientStreamLimitUnusable(
        RestOperation operation,
        RestHostOptions options
    )
    {
        if (
            operation.Descriptor.Shape != CallShape.ClientStream
            && options.TryGetOperationOptions(operation.Descriptor.Key, out var opOptions)
            && opOptions.ClientStreamLimit is not null
        )
        {
            throw new InvalidOperationException(
                $"OperationOptions '{operation.Descriptor.Key}' sets ClientStreamLimit, "
                    + "which applies only to client-stream operations."
            );
        }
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
