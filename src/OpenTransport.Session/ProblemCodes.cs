// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using OpenTransport.Serialization;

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

    // The codes and statuses of the table of section 6.2 (never the OT-SES-412 local codes).
    private static readonly Dictionary<string, int> TableStatusByCode = new(StringComparer.Ordinal)
    {
        ["invalid-data"] = 400,
        ["unsupported-media-type"] = 400,
        ["query-not-allowed"] = 400,
        ["token-in-url"] = 400,
        ["unauthenticated"] = 401,
        ["subject-changed"] = 403,
        ["forbidden"] = 403,
        ["unknown-operation"] = 404,
        ["record-not-found"] = 404,
        ["not-allowed"] = 405,
        ["client-already-open"] = 409,
        ["stale-credential"] = 409,
        ["payload-too-large"] = 413,
        ["validation"] = 422,
        ["too-many-calls"] = 429,
        ["internal-error"] = 500,
        ["client-too-slow"] = 503,
        ["unavailable"] = 503,
    };

    /// <summary>
    /// Filters a problem raised by an application handler against the operation's declared problem statuses
    /// (OT-SES-410, OT-SES-411, OT-SES-412): a <see langword="null"/> problem, a problem whose <c>type</c> is reserved
    /// by OT-SES-412, a problem whose status is outside OT-SES-401, or a problem whose status is not listed in
    /// <see cref="OperationDescriptor.Problems"/> maps to 500 <c>internal-error</c>.
    /// </summary>
    /// <param name="operation">The operation descriptor whose <see cref="OperationDescriptor.Problems"/> gates the status.</param>
    /// <param name="problem">The problem raised by the handler, or <see langword="null"/>.</param>
    /// <returns>The problem to write on the wire.</returns>
    public static Problem FilterHandlerProblem(OperationDescriptor operation, Problem? problem)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (problem is null)
        {
            return InternalError;
        }

        problem = problem.OrInternalError();
        if (!problem.HasAllowedStatus)
        {
            return InternalError;
        }

        foreach (var allowed in operation.Problems)
        {
            if (allowed != problem.Status)
            {
                continue;
            }

            // The PayloadTooLarge instance marks the dispatcher's own refusal, which stops the client's sending with
            // too-large. A handler that raises it gets an equal copy, so the sending stops with cancel (section 12).
            return ReferenceEquals(problem, PayloadTooLarge)
                ? new Problem(
                    problem.Detail,
                    problem.Errors,
                    problem.Status,
                    problem.Title,
                    problem.Type
                )
                : problem;
        }

        return InternalError;
    }

    /// <summary>
    /// Whether <paramref name="problem"/> is an exact protocol problem of spec/session.md section 6.2:
    /// its <see cref="Problem.Type"/> is <see cref="TypePrefix"/> plus a table code, its <see cref="Problem.Title"/>
    /// equals that code, its <see cref="Problem.Status"/> is the table's exact status for that code, its
    /// <see cref="Problem.Errors"/> are non-empty for <c>validation</c> and empty for every other code, and its
    /// <see cref="Problem.Detail"/> is <see langword="null"/>, except that <c>invalid-data</c> may carry the code of a
    /// <see cref="WireReason"/> or a <see cref="FrameReason"/>.
    /// Never matches the OT-SES-412 local codes (<c>token-provider-failed</c>, <c>connection-lost</c>).
    /// </summary>
    internal static bool IsProtocolTableProblem(Problem? problem)
    {
        if (problem is null || !problem.Type.StartsWith(TypePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var code = problem.Type[TypePrefix.Length..];
        return string.Equals(problem.Title, code, StringComparison.Ordinal)
            && TableStatusByCode.TryGetValue(code, out var expectedStatus)
            && problem.Status == expectedStatus
            && (code == "validation") == (problem.Errors.Count > 0)
            && (
                problem.Detail is null
                || (code == "invalid-data" && ReasonCodes.Contains(problem.Detail))
                || (
                    code == "payload-too-large"
                    && PayloadTooLargeFileDetails.Contains(problem.Detail)
                )
            );
    }

    /// <summary>Whether <paramref name="problem"/> is the exact <c>internal-error</c> row of
    /// section 6.2.</summary>
    internal static bool IsInternalErrorRow(Problem problem) =>
        IsProtocolTableProblem(problem)
        && string.Equals(problem.Type, InternalError.Type, StringComparison.Ordinal);

    /// <summary>
    /// Whether <see cref="EncodeOrInternal"/> replaced <paramref name="requested"/> with 500
    /// <c>internal-error</c> because it cannot be encoded or is over the payload limit.
    /// </summary>
    internal static bool IsDowngrade(Problem requested, Problem sent) =>
        ReferenceEquals(sent, InternalError)
        && !requested.HasReservedType
        && !IsInternalErrorRow(requested);

    /// <summary>The closed <c>detail</c> codes for a file-transfer refusal (spec/session.md OT-SES-113, 114, 325, 343, 815, 816, section 14).</summary>
    [SuppressMessage(
        "Design",
        "CA1034:Nested types should not be visible",
        Justification = "The closed file detail codes are one nested static class of ProblemCodes, the approved name ProblemCodes.FileDetail."
    )]
    public static class FileDetail
    {
        /// <summary>A <c>DATA</c> frame arrived before any <c>head</c>.</summary>
        public const string DataBeforeHead = "data-before-head";

        /// <summary>A multipart delimiter line exceeded 100 bytes after its boundary (413 <c>payload-too-large</c>).</summary>
        public const string DelimiterTooLong = "delimiter-too-long";

        /// <summary>A <c>DATA</c> frame had an empty payload.</summary>
        public const string EmptyData = "empty-data";

        /// <summary>A multipart epilogue exceeded 16,384 bytes (413 <c>payload-too-large</c>).</summary>
        public const string EpilogueTooLarge = "epilogue-too-large";

        /// <summary>A multipart part carried a forbidden <c>filename*</c> parameter.</summary>
        public const string ExtendedFileName = "extended-file-name";

        /// <summary>A <c>fileName</c> contained a forbidden character (<c>/</c>, <c>\</c>, <c>Cc</c> or <c>Bidi_Control</c>).</summary>
        public const string FileNameCharacter = "file-name-character";

        /// <summary>A <c>fileName</c> was empty or exceeded 255 UTF-8 bytes.</summary>
        public const string FileNameLength = "file-name-length";

        /// <summary>A <c>fileName</c> was the reserved name <c>.</c> or <c>..</c>.</summary>
        public const string FileNameReserved = "file-name-reserved";

        /// <summary>All files of an upload together exceeded <c>maxTotalBytes</c> (413 <c>payload-too-large</c>).</summary>
        public const string FilesTooLarge = "files-too-large";

        /// <summary>A file exceeded <c>maxFileBytes</c> (413 <c>payload-too-large</c>).</summary>
        public const string FileTooLarge = "file-too-large";

        /// <summary>A file ran past its declared <c>contentLength</c>.</summary>
        public const string FileTooLong = "file-too-long";

        /// <summary>A file ended short of its declared <c>contentLength</c>.</summary>
        public const string FileTooShort = "file-too-short";

        /// <summary>A <c>fileName</c> held invalid UTF-8 bytes.</summary>
        public const string InvalidUtf8 = "invalid-utf8";

        /// <summary>A raw upload's <c>Content-Disposition</c> did not match the one required form.</summary>
        public const string MalformedContentDisposition = "malformed-content-disposition";

        /// <summary>A multipart delimiter line held unexpected trailing bytes.</summary>
        public const string MalformedDelimiter = "malformed-delimiter";

        /// <summary>A multipart part header broke the header syntax.</summary>
        public const string MalformedPartHeader = "malformed-part-header";

        /// <summary>A multipart body ended without its close delimiter.</summary>
        public const string MissingCloseDelimiter = "missing-close-delimiter";

        /// <summary>A multipart part lacked a <c>Content-Disposition</c> header.</summary>
        public const string MissingContentDisposition = "missing-content-disposition";

        /// <summary>A multipart part's <c>Content-Disposition</c> lacked a <c>name</c> parameter.</summary>
        public const string MissingPartName = "missing-part-name";

        /// <summary>A multipart upload for an operation with a <c>request</c> had no <c>request</c> part.</summary>
        public const string MissingRequest = "missing-request";

        /// <summary>A file <c>head</c> declared a negative <c>contentLength</c>.</summary>
        public const string NegativeLength = "negative-length";

        /// <summary>A raw upload's <c>Content-Disposition</c> held non-canonical percent-encoding.</summary>
        public const string NonCanonicalText = "non-canonical-text";

        /// <summary>A multipart part had more than 16 header fields or more than 16,384 header bytes (413 <c>payload-too-large</c>).</summary>
        public const string PartHeadersTooLarge = "part-headers-too-large";

        /// <summary>A multipart preamble exceeded 16,384 bytes (413 <c>payload-too-large</c>).</summary>
        public const string PreambleTooLarge = "preamble-too-large";

        /// <summary>A raw upload carried more than one <c>Content-Disposition</c> header.</summary>
        public const string RepeatedContentDisposition = "repeated-content-disposition";

        /// <summary>A multipart part repeated <c>Content-Disposition</c>, <c>Content-Type</c> or <c>Content-Transfer-Encoding</c>.</summary>
        public const string RepeatedPartHeader = "repeated-part-header";

        /// <summary>A multipart part's <c>Content-Disposition</c> repeated <c>name</c> or <c>filename</c>.</summary>
        public const string RepeatedPartParameter = "repeated-part-parameter";

        /// <summary>A multipart upload carried a second <c>request</c> part.</summary>
        public const string RepeatedRequest = "repeated-request";

        /// <summary>A multipart upload placed a file part before the required <c>request</c> part.</summary>
        public const string RequestNotFirst = "request-not-first";

        /// <summary>The upload contained fewer than <c>minFiles</c> files.</summary>
        public const string TooFewFiles = "too-few-files";

        /// <summary>The upload contained more than <c>maxFiles</c> files.</summary>
        public const string TooManyFiles = "too-many-files";

        /// <summary>A multipart part had a <c>name</c> other than the operation's expected part names.</summary>
        public const string UnknownPart = "unknown-part";

        /// <summary>A multipart part's <c>name</c> or <c>filename</c> parameter was not a quoted string.</summary>
        public const string UnquotedPartParameter = "unquoted-part-parameter";
    }

    private static readonly HashSet<string> PayloadTooLargeFileDetails = new(StringComparer.Ordinal)
    {
        FileDetail.DelimiterTooLong,
        FileDetail.EpilogueTooLarge,
        FileDetail.FilesTooLarge,
        FileDetail.FileTooLarge,
        FileDetail.PartHeadersTooLarge,
        FileDetail.PreambleTooLarge,
    };

    // The detail texts of an invalid-data protocol problem: every reason code of the two codecs plus file details.
    private static readonly HashSet<string> ReasonCodes = CreateReasonCodes();

    private static HashSet<string> CreateReasonCodes()
    {
        var codes = new HashSet<string>(StringComparer.Ordinal)
        {
            FileDetail.DataBeforeHead,
            FileDetail.EmptyData,
            FileDetail.ExtendedFileName,
            FileDetail.FileNameCharacter,
            FileDetail.FileNameLength,
            FileDetail.FileNameReserved,
            FileDetail.FileTooLong,
            FileDetail.FileTooShort,
            FileDetail.InvalidUtf8,
            FileDetail.MalformedContentDisposition,
            FileDetail.MalformedDelimiter,
            FileDetail.MalformedPartHeader,
            FileDetail.MissingCloseDelimiter,
            FileDetail.MissingContentDisposition,
            FileDetail.MissingPartName,
            FileDetail.MissingRequest,
            FileDetail.NegativeLength,
            FileDetail.NonCanonicalText,
            FileDetail.RepeatedContentDisposition,
            FileDetail.RepeatedPartHeader,
            FileDetail.RepeatedPartParameter,
            FileDetail.RepeatedRequest,
            FileDetail.RequestNotFirst,
            FileDetail.TooFewFiles,
            FileDetail.TooManyFiles,
            FileDetail.UnknownPart,
            FileDetail.UnquotedPartParameter,
        };
        foreach (var reason in Enum.GetValues<WireReason>())
        {
            if (reason != WireReason.None)
            {
                codes.Add(reason.ToCode());
            }
        }

        foreach (var reason in Enum.GetValues<FrameReason>())
        {
            if (reason != FrameReason.None)
            {
                codes.Add(reason.ToCode());
            }
        }

        return codes;
    }

    /// <summary>
    /// The payload of the <c>PROBLEM</c> a server sends for <paramref name="problem"/>, and the problem it holds: 500
    /// <c>internal-error</c> when the type is reserved by OT-SES-412, the codec refuses a value of the problem, or the
    /// payload is longer than <see cref="SessionLimits.ProblemPayload"/>.
    /// </summary>
    internal static (Problem Problem, byte[] Payload) EncodeOrInternal(
        SessionCodecKind codec,
        Problem problem
    )
    {
        problem = problem.OrInternalError();
        var writer = new ArrayBufferWriter<byte>();
        if (
            ProtocolCodec.WriteProblem(codec, writer, problem) != WireReason.None
            || writer.WrittenCount > SessionLimits.ProblemPayload
        )
        {
            problem = InternalError;
            writer = new ArrayBufferWriter<byte>();
            _ = ProtocolCodec.WriteProblem(codec, writer, problem);
        }

        return (problem, writer.WrittenSpan.ToArray());
    }

    /// <summary>
    /// The text a client composes about a problem it read (OT-SES-404): the status and, when <c>type</c> is the protocol
    /// prefix followed by a code of the table of section 6.2, that code. Never a <c>title</c>, a <c>detail</c>, a message,
    /// a path or another <c>type</c>: they are text of the peer.
    /// </summary>
    internal static string Describe(Problem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        var status = problem.Status.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (problem.Type.StartsWith(TypePrefix, StringComparison.Ordinal))
        {
            var code = problem.Type[TypePrefix.Length..];
            if (TableStatusByCode.ContainsKey(code))
            {
                return status + " " + code;
            }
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
