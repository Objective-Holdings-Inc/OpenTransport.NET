// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;

namespace OpenTransport.Session;

/// <summary>The RFC 9457 problem details of this protocol (OT-SES-400).</summary>
public sealed class Problem
{
    /// <summary>Builds a problem. Members are in D17 order: detail, errors, status, title, type.</summary>
    /// <param name="detail">A text or <see langword="null"/>.</param>
    /// <param name="errors">The validation errors; empty unless the problem is a validation problem.</param>
    /// <param name="status">One of 400, 401, 403, 404, 405, 409, 413, 422, 429, 500, 503 (OT-SES-401).</param>
    /// <param name="title">A short text; a protocol problem uses the code itself.</param>
    /// <param name="type">An absolute URI.</param>
    public Problem(
        string? detail,
        IReadOnlyList<ProblemError> errors,
        int status,
        string title,
        string type
    )
    {
        ArgumentNullException.ThrowIfNull(errors);
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(type);
        Detail = detail;
        Errors = errors;
        Status = status;
        Title = title;
        Type = type;
    }

    /// <summary>A text or <see langword="null"/>.</summary>
    public string? Detail { get; }

    /// <summary>The validation errors.</summary>
    public IReadOnlyList<ProblemError> Errors { get; }

    /// <summary>The HTTP status.</summary>
    public int Status { get; }

    /// <summary>A short text.</summary>
    public string Title { get; }

    /// <summary>An absolute URI.</summary>
    public string Type { get; }

    /// <summary>
    /// Whether a client keeps this problem a peer wrote (OT-SES-403): its <see cref="Status"/> is one of the statuses
    /// OT-SES-401 names and its <see cref="Type"/> is not one of the two local types OT-SES-412 reserves for the problems a
    /// client builds itself. A client refuses a problem for which this is <see langword="false"/> (the reason <c>range</c>).
    /// </summary>
    public bool HasAllowedStatus =>
        Status is 400 or 401 or 403 or 404 or 405 or 409 or 413 or 422 or 429 or 500 or 503
        && !HasReservedType;

    /// <summary>
    /// Whether <see cref="Type"/> is, byte for byte, one of the two types of the local problems of OT-SES-412
    /// (<c>token-provider-failed</c> and <c>connection-lost</c>), whatever the status, the title and the other members: a
    /// server never sends either.
    /// </summary>
    internal bool HasReservedType =>
        string.Equals(Type, TokenProviderFailedType, StringComparison.Ordinal)
        || string.Equals(Type, ConnectionLostType, StringComparison.Ordinal);

    /// <summary>
    /// The problem a server answers for this one that a handler raised (OT-SES-410): this problem, or 500
    /// <c>internal-error</c> when its type is reserved by OT-SES-412.
    /// </summary>
    internal Problem OrInternalError() => HasReservedType ? ProblemCodes.InternalError : this;

    private const string TokenProviderFailedType =
        ProblemCodes.TypePrefix + ProblemCodes.TokenProviderFailedCode;

    private const string ConnectionLostType =
        ProblemCodes.TypePrefix + ProblemCodes.ConnectionLostCode;
}
