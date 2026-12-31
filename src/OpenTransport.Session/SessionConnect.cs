// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// A CONNECT or WebSocket upgrade as the session layer sees it (OT-SES-001, 005, 010, 012, 013). This type is the
/// check. The WebTransport transport is <c>OpenTransport.Session.WebTransport</c>. The WebSocket
/// transport is <c>OpenTransport.Session.WebSocket</c>.
/// </summary>
public sealed class SessionConnectRequest
{
    /// <summary>Builds a request. <paramref name="target"/> may include a query string or a fragment.</summary>
    /// <param name="transport">The session transport.</param>
    /// <param name="target">The request target.</param>
    /// <param name="offeredProtocols">The tokens the client offered, in preference order.</param>
    /// <param name="origin">The <c>Origin</c> header, or <see langword="null"/> when the client is not a browser.</param>
    /// <param name="hasAuthorizationHeader">Whether the request carries an <c>Authorization</c> header.</param>
    /// <param name="ownOrigin">
    /// The origin the server itself is served from (the page that opens the session), or <see langword="null"/> when it is
    /// not known. A request whose <c>Origin</c> equals it is allowed without the policy.
    /// </param>
    public SessionConnectRequest(
        SessionTransportKind transport,
        string target,
        IReadOnlyList<string> offeredProtocols,
        string? origin,
        bool hasAuthorizationHeader,
        string? ownOrigin = null
    )
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(offeredProtocols);
        Transport = transport;
        Target = target;
        OfferedProtocols = offeredProtocols;
        Origin = origin;
        OwnOrigin = ownOrigin;
        HasAuthorizationHeader = hasAuthorizationHeader;
        SplitTarget(target, out var path, out var query, out var fragment);
        Path = path;
        Query = query;
        Fragment = fragment;
    }

    /// <summary>The session transport.</summary>
    public SessionTransportKind Transport { get; }

    /// <summary>The request target as the client sent it.</summary>
    public string Target { get; }

    /// <summary>The path, without a query or a fragment.</summary>
    public string Path { get; }

    /// <summary>The query string without the leading <c>?</c>, or <see langword="null"/> when there is none.</summary>
    public string? Query { get; }

    /// <summary>The fragment without the leading <c>#</c>, or <see langword="null"/> when there is none.</summary>
    public string? Fragment { get; }

    /// <summary>The offered protocol tokens, in preference order.</summary>
    public IReadOnlyList<string> OfferedProtocols { get; }

    /// <summary>The <c>Origin</c>, or <see langword="null"/>.</summary>
    public string? Origin { get; }

    /// <summary>The origin the server is served from, or <see langword="null"/> when it is not known (OT-SES-012).</summary>
    public string? OwnOrigin { get; }

    /// <summary>Whether the request carries an <c>Authorization</c> header (OT-SES-013).</summary>
    public bool HasAuthorizationHeader { get; }

    /// <summary>Whether the target has a query string (the <c>?</c> is present).</summary>
    public bool HasQuery => Query is not null;

    /// <summary>Whether the target has a fragment (the <c>#</c> is present).</summary>
    public bool HasFragment => Fragment is not null;

    private static void SplitTarget(
        string target,
        out string path,
        out string? query,
        out string? fragment
    )
    {
        var hash = target.IndexOf('#', StringComparison.Ordinal);
        var withoutFragment = hash >= 0 ? target[..hash] : target;
        fragment = hash >= 0 ? target[(hash + 1)..] : null;
        var question = withoutFragment.IndexOf('?', StringComparison.Ordinal);
        if (question < 0)
        {
            path = withoutFragment;
            query = null;
            return;
        }

        path = withoutFragment[..question];
        query = withoutFragment[(question + 1)..];
    }
}

/// <summary>The answer to a CONNECT or upgrade (OT-SES-005).</summary>
public sealed class SessionConnectResponse
{
    /// <summary>Builds a response.</summary>
    /// <param name="status">200, 101, 400, 403, 404 or 503.</param>
    /// <param name="protocol">The chosen token on a success; otherwise <see langword="null"/>.</param>
    public SessionConnectResponse(int status, string? protocol)
    {
        Status = status;
        Protocol = protocol;
        Codec = protocol is null ? null : ProtocolTokens.CodecOf(protocol);
    }

    /// <summary>The HTTP status. A success has no body; a refusal has no body.</summary>
    public int Status { get; }

    /// <summary>The chosen protocol token, or <see langword="null"/> on a refusal.</summary>
    public string? Protocol { get; }

    /// <summary>The codec of <see cref="Protocol"/>, or <see langword="null"/>.</summary>
    public SessionCodecKind? Codec { get; }

    /// <summary>Whether the request was accepted.</summary>
    public bool Accepted => Status is 200 or 101;
}

/// <summary>The CONNECT and upgrade checks of spec/session.md section 2 (OT-SES-001, 005, 010, 012, 013).</summary>
public static class SessionConnect
{
    /// <summary>Judges a CONNECT or upgrade against one service mount.</summary>
    /// <param name="request">The request.</param>
    /// <param name="mount">The service <c>mount</c>, without a leading slash.</param>
    /// <param name="allowedOrigins">
    /// The origins a browser may use. A request without <c>Origin</c> is not refused for it; a request whose origin is
    /// neither the <see cref="SessionConnectRequest.OwnOrigin"/>, in this list, nor allowed by
    /// <paramref name="originPolicy"/> is refused with 403.
    /// </param>
    /// <param name="originPolicy">The policy asked for an origin that is not already allowed; <see langword="null"/> for none.</param>
    /// <param name="takingSessions">Whether the server takes another session (false: 503).</param>
    /// <param name="cancellationToken">Cancelled when the caller no longer wants the answer.</param>
    /// <returns>The response. A refusal has no body. It completes synchronously unless the policy is asked.</returns>
    public static ValueTask<SessionConnectResponse> AcceptAsync(
        SessionConnectRequest request,
        string mount,
        IReadOnlyList<string> allowedOrigins,
        IOpenTransportOriginPolicy? originPolicy,
        bool takingSessions,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(allowedOrigins);

        if (request.HasQuery || request.HasFragment || request.HasAuthorizationHeader)
        {
            return ValueTask.FromResult(new SessionConnectResponse(400, null));
        }

        string? chosen = null;
        foreach (var token in request.OfferedProtocols)
        {
            if (ProtocolTokens.CodecOf(token) is not null)
            {
                chosen = token;
                break;
            }
        }

        if (chosen is null)
        {
            return ValueTask.FromResult(new SessionConnectResponse(400, null));
        }

        var expected =
            request.Transport == SessionTransportKind.WebSocket ? "/" + mount + "-ws" : "/" + mount;
        if (!string.Equals(request.Path, expected, StringComparison.Ordinal))
        {
            return ValueTask.FromResult(new SessionConnectResponse(404, null));
        }

        if (request.Origin is not null && !IsStaticallyAllowed(request, allowedOrigins))
        {
            if (originPolicy is null)
            {
                return ValueTask.FromResult(new SessionConnectResponse(403, null));
            }

            return AwaitOriginAsync(
                request,
                chosen,
                originPolicy,
                takingSessions,
                cancellationToken
            );
        }

        return ValueTask.FromResult(Finish(request, chosen, takingSessions));
    }

    // The origin of the server itself and the configured list need no policy; both are exact, ordinal matches.
    private static bool IsStaticallyAllowed(
        SessionConnectRequest request,
        IReadOnlyList<string> allowedOrigins
    )
    {
        var origin = request.Origin;
        if (origin is null)
        {
            return true;
        }

        if (request.OwnOrigin is { } own && string.Equals(own, origin, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var candidate in allowedOrigins)
        {
            if (string.Equals(candidate, origin, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static async ValueTask<SessionConnectResponse> AwaitOriginAsync(
        SessionConnectRequest request,
        string chosen,
        IOpenTransportOriginPolicy originPolicy,
        bool takingSessions,
        CancellationToken cancellationToken
    )
    {
        var allowed = await originPolicy
            .IsAllowedAsync(request, cancellationToken)
            .ConfigureAwait(false);
        return allowed
            ? Finish(request, chosen, takingSessions)
            : new SessionConnectResponse(403, null);
    }

    private static SessionConnectResponse Finish(
        SessionConnectRequest request,
        string chosen,
        bool takingSessions
    )
    {
        if (!takingSessions)
        {
            return new SessionConnectResponse(503, null);
        }

        var status = request.Transport == SessionTransportKind.WebSocket ? 101 : 200;
        return new SessionConnectResponse(status, chosen);
    }

    /// <summary>
    /// Whether a client accepts the server's chosen token (OT-SES-010): it must be one the client offered.
    /// </summary>
    /// <param name="offered">The tokens the client offered.</param>
    /// <param name="answered">The token the server named, or <see langword="null"/>.</param>
    /// <param name="codec">The codec when the answer is accepted.</param>
    /// <returns><see langword="true"/> when the client keeps the session.</returns>
    public static bool TryAcceptAnswer(
        IReadOnlyList<string> offered,
        string? answered,
        out SessionCodecKind codec
    )
    {
        ArgumentNullException.ThrowIfNull(offered);
        codec = default;
        if (answered is null || ProtocolTokens.CodecOf(answered) is not { } named)
        {
            return false;
        }

        foreach (var token in offered)
        {
            if (string.Equals(token, answered, StringComparison.Ordinal))
            {
                codec = named;
                return true;
            }
        }

        return false;
    }
}
