// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.OpenApi;

/// <summary>A catalog this emitter refuses: a format it does not write, or text that is not a catalog.</summary>
public sealed class OpenApiException : Exception
{
    /// <summary>The catalog or emitter code (<c>unsupported-format</c>, <c>invalid-catalog</c>).</summary>
    public string Code { get; }

    /// <summary>Creates the exception with a default code.</summary>
    public OpenApiException()
        : this("invalid-catalog", "the catalog is refused") { }

    /// <summary>Creates the exception with a default code and a message.</summary>
    public OpenApiException(string message)
        : this("invalid-catalog", message) { }

    /// <summary>Creates the exception with a default code, a message and an inner exception.</summary>
    public OpenApiException(string message, Exception? innerException)
        : base(message, innerException)
    {
        Code = "invalid-catalog";
    }

    /// <summary>Creates the exception with the code the CLI prints as a finding.</summary>
    public OpenApiException(string code, string message)
        : base(message)
    {
        Code = code;
    }
}
