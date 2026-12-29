// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>
/// The problem a server answered a call with (OT-SES-400), raised by a generated client. It is not a
/// <see cref="ProblemException"/>: that type is what a stub throws to answer its own caller with a listed problem, so
/// a stub that lets this one escape is answered 500 <c>internal-error</c> like any other fault, and a
/// <c>catch (ProblemException)</c> never sees it.
/// Every member of <see cref="Problem"/> (title, type, detail, each error) is text the server chose, and the client
/// does not check it: treat it as untrusted. Encode it before it goes to a log or to a screen, and never write it
/// into the problem of another call. OT-SES-402 binds a server, not the client that reads it. The message holds the
/// status, which the client has checked against OT-SES-401, and the code of <c>type</c> when that is the protocol
/// prefix followed by a code of the table of section 6.2 (OT-SES-404).
/// </summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "The exception has no meaning without the problem the server sent."
)]
public sealed class RemoteProblemException : Exception
{
    /// <summary>Builds the exception around the problem the server sent.</summary>
    /// <param name="problem">The problem of the <c>PROBLEM</c> frame; its status is one OT-SES-401 names.</param>
    public RemoteProblemException(Problem problem)
        : base(Describe(problem)) => Problem = problem;

    /// <summary>The problem the server sent. Untrusted text; see the type remarks.</summary>
    public Problem Problem { get; }

    private static string Describe(Problem problem)
    {
        return "The server answered the call with the problem "
            + ProblemCodes.Describe(problem)
            + ".";
    }
}
