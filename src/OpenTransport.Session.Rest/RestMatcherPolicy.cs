using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;

namespace OpenTransport.Session.Rest;

/// <summary>
/// Leaves one OpenTransport candidate of a request: the route OT-SES-800 selects among those the
/// current router offers, or the one that answers the refusal. A router offers only its own
/// endpoints, those of the request's host, so nothing here has to predict what routing does. Other
/// endpoints are left as they are.
/// </summary>
internal sealed class RestMatcherPolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    // After the framework's own policies.
    public override int Order => 1000;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        foreach (var endpoint in endpoints)
        {
            if (
                endpoint.Metadata.GetMetadata<RestRoute>() is not null
                || endpoint.Metadata.GetMetadata<RestFallback>() is not null
            )
            {
                return true;
            }
        }

        return false;
    }

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(candidates);
        SelectFallback(candidates);
        SelectRoute(httpContext, candidates);
        return Task.CompletedTask;
    }

    // Fallbacks of one score are a tie routing cannot break, as of two services: the first mapped
    // answers.
    private static void SelectFallback(CandidateSet candidates)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (Fallback(candidates, i) is not { } fallback)
            {
                continue;
            }

            for (var j = 0; j < candidates.Count; j++)
            {
                if (
                    Fallback(candidates, j) is { } other
                    && candidates[j].Score == candidates[i].Score
                    && other.Sequence < fallback.Sequence
                )
                {
                    candidates.SetValidity(i, false);
                    break;
                }
            }
        }
    }

    private static RestFallback? Fallback(CandidateSet candidates, int index) =>
        candidates.IsValidCandidate(index)
            ? candidates[index].Endpoint.Metadata.GetMetadata<RestFallback>()
            : null;

    private static void SelectRoute(HttpContext context, CandidateSet candidates)
    {
        var offered = new List<(RestRoute, int)>();
        var best = -1;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (Route(candidates, i) is not { } route)
            {
                continue;
            }

            offered.Add((route, candidates[i].Score));
            if (best < 0 || Precedes(candidates, i, best))
            {
                best = i;
            }
        }

        if (best < 0)
        {
            return;
        }

        var bestRoute = candidates[best].Endpoint.Metadata.GetRequiredMetadata<RestRoute>();
        var selection = RestSelection.Of(
            offered,
            RestPath.RawPath(context),
            RestRoute.RequestedMethod(context.Request)
        );
        context.Features.Set(selection);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (Route(candidates, i) is { } route && !selection.Keeps(route, bestRoute))
            {
                candidates.SetValidity(i, false);
            }
        }
    }

    // The better router rank, and of one rank the path mapped first.
    private static bool Precedes(CandidateSet candidates, int index, int other) =>
        candidates[index].Score != candidates[other].Score
            ? candidates[index].Score < candidates[other].Score
            : Route(candidates, index)!.Sequence < Route(candidates, other)!.Sequence;

    private static RestRoute? Route(CandidateSet candidates, int index) =>
        candidates.IsValidCandidate(index)
            ? candidates[index].Endpoint.Metadata.GetMetadata<RestRoute>()
            : null;
}
