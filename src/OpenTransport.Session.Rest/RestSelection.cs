using System;
using System.Collections.Generic;

namespace OpenTransport.Session.Rest;

/// <summary>What the OT-SES-800 search over the routes offered for a request found.</summary>
internal sealed class RestSelection
{
    // The route that answers: an operation, or a path that is not REST. Null when the method is not
    // served or no route names the raw path.
    private RestRoute? _selected;

    // A REST route and a path that is not REST of one shape: a mapping clash. Routing reports it as
    // ambiguous when it scores the two equally; otherwise the request is refused with 405.
    private bool _clash;

    private RestSelection() { }

    /// <summary>The route that answers the request; null when it is refused without one.</summary>
    internal RestRoute? Selected => _selected;

    /// <summary>Whether a route names the raw path: 405 rather than 404.</summary>
    internal bool Known { get; private set; }

    /// <summary>Whether any highest-ranked route matching the raw path is a <c>file-download</c> (OT-SES-832, OT-SES-834).</summary>
    internal bool IsFileDownload { get; private set; }

    /// <summary>The methods the search passed (OT-SES-800); null when it passed none.</summary>
    internal string? Allow { get; private set; }

    /// <summary>
    /// The host options of the highest ranked routes that name the raw path; null when no route names
    /// it or one of those was mapped without options.
    /// </summary>
    internal List<RestHostOptions>? Owners { get; private set; }

    /// <summary>The host options of every route offered for the request.</summary>
    internal List<RestHostOptions> Offered { get; } = [];

    /// <summary>
    /// Searches the offered routes, each with its candidate score: of one rank, the lower score is
    /// the one routing prefers (a more specific host, a lower order), and of one score the route
    /// mapped first.
    /// </summary>
    internal static RestSelection Of(
        List<(RestRoute Route, int Score)> offered,
        string path,
        string requested
    )
    {
        var selection = new RestSelection();
        var matching = new List<(RestRoute Route, int Score)>();
        foreach (var (route, score) in offered)
        {
            if (route.Options is { } options && !selection.Offered.Contains(options))
            {
                selection.Offered.Add(options);
            }

            if (route.Matches(path))
            {
                matching.Add((route, score));
            }
        }

        matching.Sort(
            static (left, right) =>
            {
                var rank = RestPath.CompareRank(left.Route.Segments, right.Route.Segments);
                if (rank != 0)
                {
                    return rank;
                }

                var score = left.Score.CompareTo(right.Score);
                return score != 0 ? score : left.Route.Sequence.CompareTo(right.Route.Sequence);
            }
        );
        selection.Search(matching.ConvertAll(static match => match.Route), requested);
        return selection;
    }

    /// <summary>
    /// Whether routing keeps this candidate. Without a selected route the one routing ranks highest,
    /// <paramref name="best"/>, stays and answers the refusal.
    /// </summary>
    internal bool Keeps(RestRoute route, RestRoute best)
    {
        if (_selected is null)
        {
            return ReferenceEquals(route, best);
        }

        if (ReferenceEquals(route, _selected))
        {
            return true;
        }

        // Twins of one method and shape, and a clash, are left to routing, which reports equal scores
        // as ambiguous. Of twins it takes the lowest score, the selected one. In a clash the path
        // that is not REST is selected: if the REST route scores lower, its handler refuses (405).
        return RestPath.SameShape(route.Segments, _selected.Segments)
            && (_clash || (_selected.Method is not null && route.Method == _selected.Method));
    }

    private void Search(List<RestRoute> matching, string requested)
    {
        Known = matching.Count > 0;
        if (!Known)
        {
            return;
        }

        var passed = new SortedSet<string>(StringComparer.Ordinal);
        var start = 0;
        while (start < matching.Count && _selected is null)
        {
            var end = start + 1;
            while (
                end < matching.Count
                && RestPath.CompareRank(matching[start].Segments, matching[end].Segments) == 0
            )
            {
                end++;
            }

            var rank = matching.GetRange(start, end - start);
            if (start == 0)
            {
                Owners = OwnersOf(rank);
                IsFileDownload = rank.Exists(static route => route.IsFileDownload);
            }

            // A path that is not REST ends the search.
            _selected = rank.Find(static route => route.Method is null);
            if (_selected is not null)
            {
                _clash = rank.Exists(static route => route.Method is not null);
            }
            else
            {
                _selected = rank.Find(route =>
                    string.Equals(route.Method, requested, StringComparison.Ordinal)
                );
                if (_selected is null)
                {
                    foreach (var route in rank)
                    {
                        passed.Add(route.Method!);
                    }
                }
            }

            start = end;
        }

        Allow = passed.Count == 0 ? null : string.Join(", ", passed);
    }

    private static List<RestHostOptions>? OwnersOf(List<RestRoute> rank)
    {
        var owners = new List<RestHostOptions>();
        foreach (var route in rank)
        {
            if (route.Options is null)
            {
                return null;
            }

            owners.Add(route.Options);
        }

        return owners;
    }
}
