using System;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace OpenTransport.Session.Rest;

/// <summary>The metadata of one mapped path of a built endpoint.</summary>
internal sealed class RestRoute
{
    private static int _mapped;

    internal RestRoute(
        RestPath.Segment[] segments,
        string? method,
        RestHostOptions? options = null,
        int sequence = 0,
        bool isFileDownload = false
    )
    {
        Segments = segments;
        Method = method;
        Options = options;
        Sequence = sequence;
        IsFileDownload = isFileDownload;
    }

    /// <summary>The whole path, with any group prefix.</summary>
    internal RestPath.Segment[] Segments { get; }

    /// <summary>Null for a path that serves no REST method (405 with no <c>Allow</c>).</summary>
    internal string? Method { get; }

    /// <summary>The host options of the service that mapped the path; null when none were given.</summary>
    internal RestHostOptions? Options { get; }

    /// <summary>The order of the mapping calls: it decides between paths mapped twice.</summary>
    internal int Sequence { get; }

    /// <summary>Whether this route belongs to a <c>file-download</c> operation (OT-SES-832, OT-SES-834).</summary>
    internal bool IsFileDownload { get; }

    internal static int NextSequence() => Interlocked.Increment(ref _mapped);

    /// <summary>Whether the raw path is one of this route's, capturing nothing.</summary>
    internal bool Matches(string path) => RestPath.Matches(path, Segments);

    /// <summary>Matches the raw path, capturing the parameters of the operation's template.</summary>
    internal bool TryMatch(string path, out string[]? rawParameters) =>
        RestPath.TryMatch(path, Segments, out rawParameters);

    internal static bool IsPreflight(HttpRequest request) =>
        HttpMethods.IsOptions(request.Method)
        && request.Headers.ContainsKey(HeaderNames.AccessControlRequestMethod);

    /// <summary>The method the request asks for: of a preflight, the one it names.</summary>
    internal static string RequestedMethod(HttpRequest request)
    {
        if (!IsPreflight(request))
        {
            return request.Method;
        }

        var named = request.Headers.AccessControlRequestMethod;
        return named.Count == 1 ? named[0] ?? string.Empty : string.Empty;
    }
}

/// <summary>The metadata of one mapped 404 fallback.</summary>
internal sealed record RestFallback(int Sequence);
