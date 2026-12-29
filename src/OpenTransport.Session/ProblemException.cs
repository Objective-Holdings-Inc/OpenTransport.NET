// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>
/// An application <see cref="Problem"/> a stub raises. The dispatcher maps it per OT-SES-401 to 410: a status
/// the operation lists is written as that <c>PROBLEM</c>; any other status, or any other throw, is 500
/// <c>internal-error</c> with a null detail.
/// </summary>
public sealed class ProblemException : Exception
{
    /// <summary>500 <c>internal-error</c>.</summary>
    public ProblemException()
        : this(ProblemCodes.InternalError) { }

    /// <summary>500 <c>internal-error</c>. The message is not written on the wire (OT-SES-402).</summary>
    /// <param name="message">A local message; never a wire detail.</param>
    public ProblemException(string? message)
        : base(message) => Problem = ProblemCodes.InternalError;

    /// <summary>500 <c>internal-error</c>. The message is not written on the wire (OT-SES-402).</summary>
    /// <param name="message">A local message; never a wire detail.</param>
    /// <param name="innerException">The cause; never a wire detail.</param>
    public ProblemException(string? message, Exception? innerException)
        : base(message, innerException) => Problem = ProblemCodes.InternalError;

    /// <summary>Builds the exception around <paramref name="problem"/>.</summary>
    /// <param name="problem">The problem the stub wants written.</param>
    public ProblemException(Problem problem)
        : base(problem is null ? null : problem.Title)
    {
        ArgumentNullException.ThrowIfNull(problem);
        Problem = problem;
    }

    /// <summary>The problem.</summary>
    public Problem Problem { get; }
}
