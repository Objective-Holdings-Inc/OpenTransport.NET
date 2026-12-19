using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenTransport.Session;

/// <summary>
/// Validates a decoded request before the authored handler runs (OT-SES-315). Return a non-empty list to refuse
/// with 422 <c>validation</c>; return <see langword="null"/> or an empty list when the request is valid.
/// </summary>
/// <typeparam name="TRequest">The request type of the operation.</typeparam>
public interface IRequestValidator<in TRequest>
{
    /// <summary>Validates <paramref name="request"/>.</summary>
    /// <param name="request">The decoded request.</param>
    /// <param name="cancellationToken">Cancels the validation.</param>
    /// <returns>The errors, or <see langword="null"/> when the request is valid.</returns>
    ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
        TRequest request,
        CancellationToken cancellationToken
    );
}
