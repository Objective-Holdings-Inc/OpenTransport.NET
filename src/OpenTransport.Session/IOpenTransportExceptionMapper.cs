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
/// <para>Fail-closed rules (OT-SES-401, OT-SES-402, OT-SES-410, OT-SES-411, OT-SES-412):</para>
/// <list type="bullet">
/// <item>
/// Returning <see langword="null"/>, returning a reserved OT-SES-412 local problem type, returning a status
/// outside OT-SES-401 (such as <c>408</c>), or returning a status not listed in
/// <see cref="OperationDescriptor.Problems"/> collapses to 500 <c>internal-error</c> with <c>detail: null</c>.
/// </item>
/// <item>
/// Throwing any exception (other than cancellation caused by <c>cancellationToken</c>) collapses to
/// 500 <c>internal-error</c> with <c>detail: null</c>. Exception text is never written to the wire.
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
    /// <see langword="null"/> to answer 500 <c>internal-error</c>.
    /// </returns>
    ValueTask<Problem?> MapAsync(
        Exception exception,
        CallContext context,
        CancellationToken cancellationToken
    );
}

internal static class ExceptionMapping
{
    internal static Problem FilterHandlerProblem(OperationDescriptor operation, Problem? problem)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (problem is null)
        {
            return ProblemCodes.InternalError;
        }

        problem = problem.OrInternalError();
        if (!problem.HasAllowedStatus)
        {
            return ProblemCodes.InternalError;
        }

        foreach (var allowed in operation.Problems)
        {
            if (allowed == problem.Status)
            {
                return problem;
            }
        }

        return ProblemCodes.InternalError;
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "OT-SES-410: a throwing exception mapper or DI lookup fails closed to 500 internal-error with null detail; exception text is never a wire value."
    )]
    internal static async ValueTask<Problem> MapAsync(
        Func<IOpenTransportExceptionMapper?> resolveMapper,
        OperationDescriptor operation,
        CallContext context,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var mapper = resolveMapper();
            if (mapper is null)
            {
                return ProblemCodes.InternalError;
            }

            var mapped = await mapper
                .MapAsync(exception, context, cancellationToken)
                .ConfigureAwait(false);
            return FilterHandlerProblem(operation, mapped);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return ProblemCodes.InternalError;
        }
    }

    internal static ValueTask<Problem> MapAsync(
        IOpenTransportExceptionMapper? mapper,
        OperationDescriptor operation,
        CallContext context,
        Exception exception,
        CancellationToken cancellationToken
    ) =>
        mapper is null
            ? new ValueTask<Problem>(ProblemCodes.InternalError)
            : MapAsync(() => mapper, operation, context, exception, cancellationToken);
}
