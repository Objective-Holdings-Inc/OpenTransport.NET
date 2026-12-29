// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>How an <see cref="IRecordHub.OpenAsync"/> finished (OT-SES-700).</summary>
public enum RecordOpenKind
{
    /// <summary>The record was created or opened. <see cref="RecordOpenResult.Payload"/> is the first message.</summary>
    Opened = 0,

    /// <summary>The id is missing or unreadable. The session answers 404 <c>record-not-found</c>.</summary>
    NotFound = 1,

    /// <summary>A creation the principal may not make. The session answers 403 <c>forbidden</c>.</summary>
    Forbidden = 2,
}

/// <summary>The outcome of opening one record.</summary>
public sealed class RecordOpenResult
{
    private RecordOpenResult(RecordOpenKind kind, Guid id, ReadOnlyMemory<byte> payload)
    {
        Kind = kind;
        Id = id;
        Payload = payload;
    }

    /// <summary>The outcome.</summary>
    public RecordOpenKind Kind { get; }

    /// <summary>The record id when <see cref="Kind"/> is <see cref="RecordOpenKind.Opened"/>.</summary>
    public Guid Id { get; }

    /// <summary>A copy of the record payload when <see cref="Kind"/> is <see cref="RecordOpenKind.Opened"/>.</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>
    /// The record exists and this payload is its first message. The bytes are copied. No encoded value is empty, so an
    /// empty payload is a fault of the hub: the stream ends with 500 <c>internal-error</c> (OT-SES-410).
    /// </summary>
    /// <param name="id">The id the server assigned or the id that was opened.</param>
    /// <param name="payload">The encoded record.</param>
    /// <returns>The result.</returns>
    public static RecordOpenResult Opened(Guid id, ReadOnlyMemory<byte> payload) =>
        new(RecordOpenKind.Opened, id, payload.ToArray());

    /// <summary>404 <c>record-not-found</c> (OT-SES-700, OT-SES-706).</summary>
    /// <returns>The result.</returns>
    public static RecordOpenResult NotFound() => new(RecordOpenKind.NotFound, default, default);

    /// <summary>403 <c>forbidden</c> for a creation the principal may not make (OT-SES-700).</summary>
    /// <returns>The result.</returns>
    public static RecordOpenResult Forbidden() => new(RecordOpenKind.Forbidden, default, default);
}

/// <summary>How an <see cref="IRecordHub.ApplyAsync"/> finished (OT-SES-701 to 704).</summary>
public enum RecordApplyKind
{
    /// <summary>The whole record after the change. A slow reader may skip an unsent snapshot (OT-SES-701).</summary>
    Snapshot = 0,

    /// <summary>An in-band refusal. The stream stays open and this message is not skipped (OT-SES-703).</summary>
    InBand = 1,

    /// <summary>A terminal <see cref="Problem"/>. The stream ends (OT-SES-703).</summary>
    Fault = 2,

    /// <summary>The record ceased to exist. The session sends this message and then <c>END</c> (OT-SES-704).</summary>
    Gone = 3,
}

/// <summary>The outcome of applying one client message to a record.</summary>
public sealed class RecordApplyResult
{
    private RecordApplyResult(
        RecordApplyKind kind,
        ReadOnlyMemory<byte> payload,
        Problem? problem,
        bool isProtocolFault = false
    )
    {
        Kind = kind;
        Payload = payload;
        Problem = problem;
        IsProtocolFault = isProtocolFault;
    }

    /// <summary>The outcome.</summary>
    public RecordApplyKind Kind { get; }

    /// <summary>A copy of the message payload for every kind except <see cref="RecordApplyKind.Fault"/>.</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    /// <summary>The problem when <see cref="Kind"/> is <see cref="RecordApplyKind.Fault"/>.</summary>
    public Problem? Problem { get; }

    internal bool IsProtocolFault { get; }

    /// <summary>The whole record after the change. The bytes are copied.</summary>
    /// <param name="payload">The encoded record.</param>
    /// <returns>The result.</returns>
    public static RecordApplyResult Snapshot(ReadOnlyMemory<byte> payload) =>
        new(RecordApplyKind.Snapshot, payload.ToArray(), null);

    /// <summary>An in-band response. The bytes are copied. The stream stays open.</summary>
    /// <param name="payload">The encoded response.</param>
    /// <returns>The result.</returns>
    public static RecordApplyResult InBand(ReadOnlyMemory<byte> payload) =>
        new(RecordApplyKind.InBand, payload.ToArray(), null);

    /// <summary>Ends the stream with <paramref name="problem"/> (OT-SES-703).</summary>
    /// <param name="problem">The problem. Status 400, 403, 409 or 422.</param>
    /// <returns>The result.</returns>
    /// <remarks>
    /// The status must also be listed in the operation's <c>problems</c>; otherwise the client receives 500
    /// <c>internal-error</c> (OT-SES-410).
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The status of <paramref name="problem"/> is not 400, 403, 409 or 422.</exception>
    public static RecordApplyResult Fault(Problem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        if (problem.Status is not (400 or 403 or 409 or 422))
        {
            throw new ArgumentOutOfRangeException(
                nameof(problem),
                problem.Status,
                "A refusal of one client message is a PROBLEM with status 400, 403, 409 or 422 (OT-SES-703)."
            );
        }

        return new RecordApplyResult(RecordApplyKind.Fault, default, problem);
    }

    /// <summary>
    /// Ends the stream with a protocol <c>400 invalid-data</c> problem carrying the wire codec reason code
    /// (OT-SES-341). Used by generated record-hub wrappers when a client patch fails wire decoding; unlike
    /// application <see cref="Fault"/> results, a wire-decode refusal is a protocol problem and is not filtered
    /// against <see cref="OperationDescriptor.Problems"/>.
    /// </summary>
    /// <param name="reason">The wire refusal reason reported by the codec. Must not be <see cref="WireReason.None"/>.</param>
    /// <returns>The result.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reason"/> is <see cref="WireReason.None"/>.</exception>
    public static RecordApplyResult InvalidPatch(WireReason reason)
    {
        if (reason == WireReason.None)
        {
            throw new ArgumentOutOfRangeException(
                nameof(reason),
                reason,
                "A wire decode fault requires a non-None WireReason."
            );
        }

        return new(
            RecordApplyKind.Fault,
            ReadOnlyMemory<byte>.Empty,
            ProblemCodes.Create(400, "invalid-data", reason.ToCode()),
            isProtocolFault: true
        );
    }

    /// <summary>The deletion case, then the session writes <c>END</c>. The bytes are copied.</summary>
    /// <param name="payload">
    /// The encoded deletion case. When the response union declares no deletion case, an empty payload ends the
    /// stream with <c>END</c> alone (OT-SES-704).
    /// </param>
    /// <returns>The result.</returns>
    public static RecordApplyResult Gone(ReadOnlyMemory<byte> payload) =>
        new(RecordApplyKind.Gone, payload.ToArray(), null);
}

/// <summary>
/// The application side of one record operation (OT-SES-700 to 706). The session owns framing, order,
/// the principal at apply time, coalescing of unsent snapshots, and the re-judge. The hub owns the record.
/// </summary>
public interface IRecordHub
{
    /// <summary>The catalog key of the record <c>Open</c>, for example <c>v1/boards/open/{id}</c>.</summary>
    string OperationKey { get; }

    /// <summary>
    /// Creates a record when <paramref name="id"/> is null, or opens the record with that id (OT-SES-700, OT-SES-706).
    /// A set id that does not exist is <see cref="RecordOpenKind.NotFound"/> and never creates.
    /// </summary>
    /// <param name="id">The <c>RecordOpen.id</c>, null to create.</param>
    /// <param name="principal">The principal at <c>OPEN</c>.</param>
    /// <param name="codec">The session codec (OT-SES-322).</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The outcome.</returns>
    ValueTask<RecordOpenResult> OpenAsync(
        Guid? id,
        SessionPrincipal principal,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Applies one client <c>MESSAGE</c> in order, authorized with <paramref name="principal"/>
    /// (the session's principal at apply time, OT-SES-702).
    /// </summary>
    /// <param name="id">The open record.</param>
    /// <param name="message">The encoded request.</param>
    /// <param name="principal">The principal now, which may be a refreshed one.</param>
    /// <param name="codec">The session codec (OT-SES-322).</param>
    /// <param name="cancellationToken">Cancels the apply.</param>
    /// <returns>The outcome.</returns>
    ValueTask<RecordApplyResult> ApplyAsync(
        Guid id,
        ReadOnlyMemory<byte> message,
        SessionPrincipal principal,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Whether <paramref name="principal"/> may still read the open record. A refresh re-judges a live record
    /// stream with this check (OT-SES-253). False ends that stream with 403 <c>forbidden</c>. A slow check is
    /// abandoned at <c>rejudgeDeadline</c> (OT-SES-259). So is the check an open makes of the principal that holds the
    /// session when a created record's id appears: the stream is reset <c>internal-error</c> when the deadline passes
    /// first. A create that a refresh demotes while <see cref="OpenAsync"/> runs has already been created, under the
    /// principal it was opened with, when the 403 is sent.
    /// </summary>
    /// <param name="id">The open record.</param>
    /// <param name="principal">The principal after the refresh.</param>
    /// <returns><see langword="false"/> when the stream must end.</returns>
    bool MayRead(Guid id, SessionPrincipal principal);
}
