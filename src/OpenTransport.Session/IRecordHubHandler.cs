using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>The typed outcome of opening one record (OT-SES-700).</summary>
/// <typeparam name="TResponse">The record type, or a union containing it (OT-CAT-080).</typeparam>
[SuppressMessage(
    "Design",
    "CA1000:Do not declare static members on generic types",
    Justification = "Factory methods match the non-generic RecordOpenResult shape the session already uses."
)]
public sealed class RecordOpenResult<TResponse>
{
    private RecordOpenResult(RecordOpenKind kind, Guid id, TResponse? value)
    {
        Kind = kind;
        Id = id;
        Value = value;
    }

    /// <summary>The outcome.</summary>
    public RecordOpenKind Kind { get; }

    /// <summary>The record id when <see cref="Kind"/> is <see cref="RecordOpenKind.Opened"/>.</summary>
    public Guid Id { get; }

    /// <summary>The record when <see cref="Kind"/> is <see cref="RecordOpenKind.Opened"/>.</summary>
    public TResponse? Value { get; }

    /// <summary>The record exists and this value is its first message.</summary>
    /// <param name="id">The id the server assigned or the id that was opened.</param>
    /// <param name="value">The record.</param>
    /// <returns>The result.</returns>
    public static RecordOpenResult<TResponse> Opened(Guid id, TResponse value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new RecordOpenResult<TResponse>(RecordOpenKind.Opened, id, value);
    }

    /// <summary>404 <c>record-not-found</c> (OT-SES-700, OT-SES-706).</summary>
    /// <returns>The result.</returns>
    public static RecordOpenResult<TResponse> NotFound() =>
        new(RecordOpenKind.NotFound, default, default);

    /// <summary>403 <c>forbidden</c> for a creation the principal may not make (OT-SES-700).</summary>
    /// <returns>The result.</returns>
    public static RecordOpenResult<TResponse> Forbidden() =>
        new(RecordOpenKind.Forbidden, default, default);
}

/// <summary>The typed outcome of applying one client message to a record (OT-SES-701 to 704).</summary>
/// <typeparam name="TResponse">The record type, or a union containing it (OT-CAT-080).</typeparam>
[SuppressMessage(
    "Design",
    "CA1000:Do not declare static members on generic types",
    Justification = "Factory methods match the non-generic RecordApplyResult shape the session already uses."
)]
public sealed class RecordApplyResult<TResponse>
{
    private RecordApplyResult(RecordApplyKind kind, TResponse? value, Problem? problem)
    {
        Kind = kind;
        Value = value;
        Problem = problem;
    }

    /// <summary>The outcome.</summary>
    public RecordApplyKind Kind { get; }

    /// <summary>The encoded message for every kind except <see cref="RecordApplyKind.Fault"/>.</summary>
    public TResponse? Value { get; }

    /// <summary>The problem when <see cref="Kind"/> is <see cref="RecordApplyKind.Fault"/>.</summary>
    public Problem? Problem { get; }

    /// <summary>The whole record after the change.</summary>
    /// <param name="value">The record.</param>
    /// <returns>The result.</returns>
    public static RecordApplyResult<TResponse> Snapshot(TResponse value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new RecordApplyResult<TResponse>(RecordApplyKind.Snapshot, value, null);
    }

    /// <summary>An in-band response. The stream stays open.</summary>
    /// <param name="value">The response.</param>
    /// <returns>The result.</returns>
    public static RecordApplyResult<TResponse> InBand(TResponse value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new RecordApplyResult<TResponse>(RecordApplyKind.InBand, value, null);
    }

    /// <summary>Ends the stream with <paramref name="problem"/> (OT-SES-703).</summary>
    /// <param name="problem">The problem. Status 400, 403, 409 or 422.</param>
    /// <returns>The result.</returns>
    /// <remarks>
    /// The status must also be listed in the operation's <c>problems</c>; otherwise the client receives 500
    /// <c>internal-error</c> (OT-SES-410).
    /// </remarks>
    public static RecordApplyResult<TResponse> Fault(Problem problem)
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

        return new RecordApplyResult<TResponse>(RecordApplyKind.Fault, default, problem);
    }

    /// <summary>The deletion case, then the session writes <c>END</c> (OT-SES-704).</summary>
    /// <param name="value">The deletion case. Null ends the stream with <c>END</c> alone.</param>
    /// <returns>The result.</returns>
    public static RecordApplyResult<TResponse> Gone(TResponse? value) =>
        new(RecordApplyKind.Gone, value, null);
}

/// <summary>
/// The application side of one record operation, with catalog types (OT-SES-700 to 706). The generated
/// <c>IRecordHub</c> adapter owns encoding. The session owns framing.
/// </summary>
/// <typeparam name="TRequest">The patch type, or a union containing it (OT-CAT-080).</typeparam>
/// <typeparam name="TResponse">The record type, or a union containing it (OT-CAT-080).</typeparam>
public interface IRecordHubHandler<TRequest, TResponse>
{
    /// <summary>
    /// Creates a record when <paramref name="id"/> is null, or opens the record with that id (OT-SES-700, OT-SES-706).
    /// </summary>
    /// <param name="id">The <c>RecordOpen.id</c>, null to create.</param>
    /// <param name="principal">The principal at <c>OPEN</c>.</param>
    /// <param name="cancellationToken">Cancels the open.</param>
    /// <returns>The outcome.</returns>
    ValueTask<RecordOpenResult<TResponse>> OpenAsync(
        Guid? id,
        SessionPrincipal principal,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Applies one client message in order, authorized with <paramref name="principal"/> (OT-SES-702).
    /// </summary>
    /// <param name="id">The open record.</param>
    /// <param name="request">The decoded request.</param>
    /// <param name="principal">The principal now, which may be a refreshed one.</param>
    /// <param name="cancellationToken">Cancels the apply.</param>
    /// <returns>The outcome.</returns>
    ValueTask<RecordApplyResult<TResponse>> ApplyAsync(
        Guid id,
        TRequest request,
        SessionPrincipal principal,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Whether <paramref name="principal"/> may still read the open record (OT-SES-253).
    /// </summary>
    /// <param name="id">The open record.</param>
    /// <param name="principal">The principal after the refresh.</param>
    /// <returns><see langword="false"/> when the stream must end.</returns>
    bool MayRead(Guid id, SessionPrincipal principal);
}
