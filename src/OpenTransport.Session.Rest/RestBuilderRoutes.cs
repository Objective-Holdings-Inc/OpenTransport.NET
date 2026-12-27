using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;

namespace OpenTransport.Session.Rest;

/// <summary>The REST paths of one route builder.</summary>
internal sealed class RestBuilderRoutes
{
    private static readonly ConditionalWeakTable<
        IEndpointRouteBuilder,
        RestBuilderRoutes
    > Builders = new();

    private readonly IEndpointRouteBuilder _endpoints;

    // The templates as mapped: what can be checked before any endpoint is built.
    private readonly List<RestRoute> _mapped = [];

    private Services? _services;

    private RestBuilderRoutes(IEndpointRouteBuilder endpoints) => _endpoints = endpoints;

    internal static RestBuilderRoutes Of(IEndpointRouteBuilder endpoints) =>
        Builders.GetValue(endpoints, static builder => new RestBuilderRoutes(builder));

    /// <summary>
    /// Refuses, as it is mapped, a path that serves no REST method with the shape of a REST route of
    /// this builder, or the reverse.
    /// </summary>
    internal void Add(RestRoute route, string pattern)
    {
        lock (_mapped)
        {
            foreach (var other in _mapped)
            {
                if (
                    (route.Method is null) != (other.Method is null)
                    && RestPath.SameShape(route.Segments, other.Segments)
                )
                {
                    throw new InvalidOperationException(
                        "The path '"
                            + pattern
                            + "' is mapped both as a REST route and with MapOpenTransportNotAllowed."
                    );
                }
            }

            _mapped.Add(route);
        }
    }

    /// <summary>
    /// The host options of the routes of this builder on the request's host: whose origins a refusal
    /// that no service owns is judged against (OT-SES-832). A router's data sources are those of its
    /// builder, so another pipeline's services are not among them.
    /// </summary>
    internal List<RestHostOptions> ServicesOn(HttpRequest request)
    {
        var services = _services;
        if (services is null || services.Tokens.Any(static token => token.HasChanged))
        {
            _services = services = Read();
        }

        return
        [
            .. services
                .Routes.Where(route => OnHost(route.Hosts, request))
                .Select(static route => route.Options)
                .Distinct(),
        ];
    }

    private Services Read()
    {
        var sources = _endpoints.DataSources.ToArray();
        var tokens = sources.Select(static source => source.GetChangeToken()).ToArray();
        var routes = new List<(RestHostOptions, IReadOnlyList<string>)>();
        foreach (var endpoint in sources.SelectMany(static source => source.Endpoints))
        {
            if (endpoint.Metadata.GetMetadata<RestRoute>()?.Options is { } options)
            {
                routes.Add((options, endpoint.Metadata.GetMetadata<IHostMetadata>()?.Hosts ?? []));
            }
        }

        return new Services(tokens, [.. routes]);
    }

    // The RequireHost forms: a host or *.suffix or *, each with an optional port or :*. A value
    // accepted here only adds a service that must also allow the origin.
    private static bool OnHost(IReadOnlyList<string> hosts, HttpRequest request)
    {
        if (hosts.Count == 0)
        {
            return true;
        }

        var host = request.Host.Host;
        var port = request.Host.Port ?? (request.IsHttps ? 443 : 80);
        foreach (var value in hosts)
        {
            var allowed = new HostString(value);
            var name = allowed.Host;
            if (allowed.Port is { } allowedPort && allowedPort != port)
            {
                continue;
            }

            if (
                name == "*"
                || string.Equals(name, host, StringComparison.OrdinalIgnoreCase)
                || (
                    name.StartsWith("*.", StringComparison.Ordinal)
                    && host.EndsWith(name[1..], StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                return true;
            }
        }

        return false;
    }

    private sealed record Services(
        IChangeToken[] Tokens,
        (RestHostOptions Options, IReadOnlyList<string> Hosts)[] Routes
    );
}
