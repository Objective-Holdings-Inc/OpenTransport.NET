using System;
using System.Collections.Generic;

namespace OpenTransport.Session;

/// <summary>The protocol problem codes of spec/session.md section 6.2.</summary>
public static class ProblemCodes
{
    /// <summary>The type URI prefix.</summary>
    public const string TypePrefix = "https://opentransport.dev/problems/";

    /// <summary>The code of the local problem of a token provider that failed on an automatic refresh (OT-SES-263, OT-SES-412).</summary>
    internal const string TokenProviderFailedCode = "token-provider-failed";

    /// <summary>The code of the local problem of an automatic refresh that met a lost connection (OT-SES-264, OT-SES-412).</summary>
    internal const string ConnectionLostCode = "connection-lost";

    /// <summary>Builds a protocol problem whose <c>title</c> is the code and whose <c>type</c> is the prefix plus the code.</summary>
    /// <param name="status">The HTTP status.</param>
    /// <param name="code">The code, such as <c>unauthenticated</c>.</param>
    /// <param name="detail">A text or <see langword="null"/>; never a token or an exception message (OT-SES-402).</param>
    /// <param name="errors">Validation errors; omit for every problem that is not a validation problem.</param>
    /// <returns>The problem.</returns>
    public static Problem Create(
        int status,
        string code,
        string? detail = null,
        IReadOnlyList<ProblemError>? errors = null
    )
    {
        ArgumentNullException.ThrowIfNull(code);
        return new Problem(detail, errors ?? [], status, code, TypePrefix + code);
    }

    // The codes of the table of section 6.2.
    private static readonly HashSet<string> TableCodes = new(StringComparer.Ordinal)
    {
        "invalid-data",
        "unsupported-media-type",
        "query-not-allowed",
        "token-in-url",
        "unauthenticated",
        "subject-changed",
        "forbidden",
        "unknown-operation",
        "record-not-found",
        "not-allowed",
        "client-already-open",
        "stale-credential",
        "payload-too-large",
        "validation",
        "too-many-calls",
        "internal-error",
        "client-too-slow",
        "unavailable",
    };

    /// <summary>
    /// The text a client composes about a problem it read (OT-SES-404): the status and, when <c>type</c> is the protocol
    /// prefix followed by a code of the table of section 6.2, that code. Never a <c>title</c>, a <c>detail</c>, a message,
    /// a path or another <c>type</c>: they are text of the peer.
    /// </summary>
    internal static string Describe(Problem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        var status = problem.Status.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (
            problem.Type.StartsWith(TypePrefix, StringComparison.Ordinal)
            && TableCodes.TryGetValue(problem.Type[TypePrefix.Length..], out var code)
        )
        {
            return status + " " + code;
        }

        return status;
    }

    /// <summary>401 <c>unauthenticated</c>, <c>detail</c> null (OT-SES-221).</summary>
    public static Problem Unauthenticated { get; } = Create(401, "unauthenticated");

    /// <summary>403 <c>subject-changed</c>.</summary>
    public static Problem SubjectChanged { get; } = Create(403, "subject-changed");

    /// <summary>403 <c>forbidden</c>.</summary>
    public static Problem Forbidden { get; } = Create(403, "forbidden");

    /// <summary>500 <c>internal-error</c>, <c>detail</c> null (OT-SES-410, OT-SES-402).</summary>
    public static Problem InternalError { get; } = Create(500, "internal-error");

    /// <summary>409 <c>stale-credential</c>.</summary>
    public static Problem StaleCredential { get; } = Create(409, "stale-credential");

    /// <summary>429 <c>too-many-calls</c>.</summary>
    public static Problem TooManyCalls { get; } = Create(429, "too-many-calls");

    /// <summary>404 <c>unknown-operation</c>.</summary>
    public static Problem UnknownOperation { get; } = Create(404, "unknown-operation");

    /// <summary>405 <c>not-allowed</c>.</summary>
    public static Problem NotAllowed { get; } = Create(405, "not-allowed");

    /// <summary>400 <c>invalid-data</c>.</summary>
    public static Problem InvalidData { get; } = Create(400, "invalid-data");

    /// <summary>413 <c>payload-too-large</c>.</summary>
    public static Problem PayloadTooLarge { get; } = Create(413, "payload-too-large");

    /// <summary>409 <c>client-already-open</c>.</summary>
    public static Problem ClientAlreadyOpen { get; } = Create(409, "client-already-open");

    /// <summary>404 <c>record-not-found</c> (OT-SES-700).</summary>
    public static Problem RecordNotFound { get; } = Create(404, "record-not-found");

    /// <summary>503 <c>client-too-slow</c> (OT-SES-613).</summary>
    public static Problem ClientTooSlow { get; } = Create(503, "client-too-slow");

    /// <summary>400 <c>unsupported-media-type</c> (OT-SES-810, OT-SES-811).</summary>
    public static Problem UnsupportedMediaType { get; } = Create(400, "unsupported-media-type");

    /// <summary>400 <c>query-not-allowed</c> (OT-SES-802).</summary>
    public static Problem QueryNotAllowed { get; } = Create(400, "query-not-allowed");

    /// <summary>400 <c>token-in-url</c> (OT-SES-802).</summary>
    public static Problem TokenInUrl { get; } = Create(400, "token-in-url");

    /// <summary>422 <c>validation</c> (OT-SES-315, OT-SES-803).</summary>
    public static Problem Validation { get; } = Create(422, "validation");

    /// <summary>503 <c>unavailable</c> (OT-SES-005, OT-SES-803).</summary>
    public static Problem Unavailable { get; } = Create(503, "unavailable");
}
