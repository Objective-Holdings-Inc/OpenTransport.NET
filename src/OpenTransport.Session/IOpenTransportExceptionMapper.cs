using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Opt-in transport-neutral mapper invoked on unhandled application handler exceptions across REST and Session
/// (excluding <see cref="ProblemException"/> and caller/session-driven cancellation). Implementations may log
/// the exception together with <see cref="CallContext"/> and ambient trace context, and optionally return a
/// <see cref="Problem"/> to answer on the wire.
/// </summary>
/// <remarks>
/// <para>
/// Trace context: <see cref="MapAsync"/> runs on the call's execution context, so
/// <c>Activity.Current</c> is the ambient activity of the call when the host records one. The
/// library's own log events carry the operation key (the catalog template, never path values) and
/// the exception; a logging provider adds trace identifiers from <c>Activity.Current</c>.
/// </para>
/// <para>
/// A failed stop of the client's sending (<c>StopSendingAsync</c>) after the terminal <c>END</c> or
/// <c>PROBLEM</c> frame and finish have gone out is neither mapped nor reported, and the failure of a
/// call's own <c>MESSAGE</c>, <c>END</c>, or <c>PROBLEM</c> write (when the handler does not catch it)
/// is never offered to the mapper. Apart from these, a <see cref="ProblemException"/>, and a caller- or
/// session-driven cancellation, <see cref="MapAsync"/> is also invoked for an unhandled exception thrown
/// after the call has already emitted its ending. The returned <see cref="Problem"/> is then ignored, no
/// collapse warning is logged and no second ending is written. On such a call
/// <c>cancellationToken</c> may already be cancelled, so a mapper records the exception before it awaits
/// anything on that token; when the mapper cancels, the host still logs the original exception.
/// </para>
/// <para>Fail-closed rules (OT-SES-401, OT-SES-402, OT-SES-410, OT-SES-411, OT-SES-412):</para>
/// <list type="bullet">
/// <item>
/// Returning <see langword="null"/> answers 500 <c>internal-error</c> with <c>detail: null</c> and
/// logs no collapse warning, so a mapper may only log.
/// </item>
/// <item>
/// Returning a reserved OT-SES-412 local problem type, a status outside OT-SES-401 (such as
/// <c>408</c>), or a status not listed in <see cref="OperationDescriptor.Problems"/> collapses to
/// 500 <c>internal-error</c> with <c>detail: null</c>. The exact <c>internal-error</c> problem of
/// section 6.2 is never a collapse.
/// </item>
/// <item>
/// Throwing any exception (other than cancellation caused by <c>cancellationToken</c>) collapses to
/// 500 <c>internal-error</c> with <c>detail: null</c>. Exception text is never written to the wire.
/// </item>
/// <item>
/// Server response-encoding failures (<see cref="WireEncodeException"/>) are also reported to
/// <see cref="MapAsync"/> for logging and telemetry and always answer 500 <c>internal-error</c> with
/// <c>detail: null</c> on the wire regardless of any <see cref="Problem"/> returned.
/// </item>
/// </list>
/// </remarks>
public interface IOpenTransportExceptionMapper
{
    /// <summary>Logs and optionally maps an unhandled handler <paramref name="exception"/> to a declared <see cref="Problem"/>.</summary>
    /// <param name="exception">The unhandled exception thrown by the handler.</param>
    /// <param name="context">The transport-neutral call context.</param>
    /// <param name="cancellationToken">Cancels mapping when the call or session is aborted.</param>
    /// <returns>
    /// A <see cref="Problem"/> to filter against <see cref="OperationDescriptor.Problems"/>, or
    /// <see langword="null"/> to answer 500 <c>internal-error</c> without a collapse warning.
    /// </returns>
    ValueTask<Problem?> MapAsync(
        Exception exception,
        CallContext context,
        CancellationToken cancellationToken
    );
}

internal readonly record struct ExceptionMappingOutcome(
    Problem Problem,
    bool MapperFound,
    Exception? MapperException,
    bool ResultCollapsed,
    bool TransportWriteFault = false,
    bool CallScopeInitializerFault = false,
    bool HubOperationHookFault = false
)
{
    /// <summary>
    /// True when the host has something to report: no mapper, a failed or unusable one, a failed
    /// call scope initializer, or a failed hub operation hook.
    /// </summary>
    internal bool ShouldReport =>
        !MapperFound
        || MapperException is not null
        || ResultCollapsed
        || CallScopeInitializerFault
        || HubOperationHookFault;
}

internal static class ExceptionMapping
{
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410: a throwing exception mapper or DI lookup fails closed to 500 internal-error with null detail; exception text is never a wire value."
    )]
    internal static async ValueTask<ExceptionMappingOutcome> MapWithOutcomeAsync(
        Func<IOpenTransportExceptionMapper?> resolveMapper,
        OperationDescriptor operation,
        CallContext context,
        Exception exception,
        CancellationToken cancellationToken,
        bool willWriteProblem = true
    )
    {
        try
        {
            var mapper = resolveMapper();
            if (mapper is null)
            {
                return new ExceptionMappingOutcome(
                    ProblemCodes.InternalError,
                    MapperFound: false,
                    MapperException: null,
                    ResultCollapsed: false
                );
            }

            var mapped = await mapper
                .MapAsync(exception, context, cancellationToken)
                .ConfigureAwait(false);
            // An encode failure is forced to 500 whatever the mapper returns, so it never collapses.
            var forced = exception is WireEncodeException;
            var problem = forced
                ? ProblemCodes.InternalError
                : ProblemCodes.FilterHandlerProblem(operation, mapped);
            return new ExceptionMappingOutcome(
                problem,
                MapperFound: true,
                MapperException: null,
                // A declared PayloadTooLarge is answered with an equal copy, so only a swap to InternalError collapses.
                // When nothing will be written, no collapse warning is emitted because no result was replaced.
                ResultCollapsed: willWriteProblem
                    && !forced
                    && mapped is not null
                    && ReferenceEquals(problem, ProblemCodes.InternalError)
                    && !ProblemCodes.IsInternalErrorRow(mapped)
            );
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception mapperEx)
        {
            return new ExceptionMappingOutcome(
                ProblemCodes.InternalError,
                MapperFound: true,
                MapperException: mapperEx,
                ResultCollapsed: false
            );
        }
    }
}
