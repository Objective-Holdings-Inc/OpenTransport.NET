using System;
using System.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace OpenTransport.Session.Rest;

/// <summary>Maps OpenTransport REST operations onto an ASP.NET Core endpoint route builder.</summary>
public static class RestEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps <paramref name="operation"/> at <c>/</c> plus its template, all HTTP methods, with
    /// <c>AllowAnonymous</c> so a host fallback policy cannot preempt OT-SES-803. Where mapped paths
    /// overlap, a request goes to the one that serves its raw path and method among those its router
    /// offers. A <c>MapGroup</c> prefix holds only literal and <c>{name}</c> segments.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <see cref="RestServiceCollectionExtensions.AddOpenTransportRest"/> was not called, or the path
    /// has the shape of one mapped on this builder with
    /// <see cref="MapOpenTransportNotAllowed(IEndpointRouteBuilder, string)"/> or
    /// <see cref="MapOpenTransportNotAllowed(IEndpointRouteBuilder, string, RestHostOptions)"/>.
    /// </exception>
    public static IEndpointConventionBuilder MapOpenTransportRest(
        this IEndpointRouteBuilder endpoints,
        RestOperation operation,
        RestHostOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(options);
        EnsureRegistered(endpoints);
        var builder = RestBuilderRoutes.Of(endpoints);
        return MapRoute(
            endpoints,
            builder,
            "/" + operation.Template,
            operation.Segments,
            operation.Invoke is null ? null : operation.Method,
            options,
            context => RestEndpointRuntime.HandleAsync(context, operation, options, builder)
        );
    }

    /// <summary>
    /// Maps a known non-REST path (session-only, duplex, push, or <c>{hub}/client</c>) to 405
    /// <c>not-allowed</c> with no <c>Allow</c> header (OT-SES-800). <paramref name="path"/> is a
    /// composed path of literal and <c>{name}</c> segments; literals match the raw target
    /// case-sensitively. A trailing <c>{**name}</c> also takes every path below the one before it, as
    /// the client channel <c>{hub}/client</c> does.
    /// </summary>
    /// <remarks>
    /// The path names no service. A refusal here carries the CORS headers only for an origin that
    /// every <see cref="RestHostOptions"/> mapped on this route builder for the request's host
    /// allows, unless a route mapped with options ranks above this one for the request path.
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
    /// Maps a known non-REST path of the service of <paramref name="options"/>, as
    /// <see cref="MapOpenTransportNotAllowed(IEndpointRouteBuilder, string)"/> does.
    /// </summary>
    /// <remarks>
    /// A refusal here carries the CORS headers for an origin that <paramref name="options"/> allows,
    /// never for one that only another service allows.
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
        RestHostOptions options
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(options);
        return MapNotAllowed(endpoints, path, options);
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
        return builder;
    }

    private static IEndpointConventionBuilder MapRoute(
        IEndpointRouteBuilder endpoints,
        RestBuilderRoutes routes,
        string pattern,
        RestPath.Segment[] template,
        string? method,
        RestHostOptions? options,
        RequestDelegate handler
    )
    {
        var sequence = RestRoute.NextSequence();
        routes.Add(new RestRoute(template, method, options, sequence), pattern);
        var builder = endpoints.Map(pattern, handler).AllowAnonymous();
        // After every convention, so the group prefix is on the endpoint.
        builder.Finally(endpoint =>
        {
            var built = ((RouteEndpointBuilder)endpoint).RoutePattern;
            endpoint.Metadata.Add(
                new RestRoute(RestPath.Compose(built, template), method, options, sequence)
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
}
