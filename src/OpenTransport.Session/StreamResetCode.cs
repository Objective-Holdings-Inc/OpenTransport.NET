// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Diagnostics.CodeAnalysis;

namespace OpenTransport.Session;

/// <summary>The stream reset codes of spec/session.md section 7.1 (OT-SES-500).</summary>
[SuppressMessage(
    "Design",
    "CA1028:Enum storage should be Int32",
    Justification = "The reset code on the wire is one byte (OT-SES-500)."
)]
public enum StreamResetCode : byte
{
    /// <summary><c>cancel</c> (0).</summary>
    Cancel = 0,

    /// <summary><c>refused</c> (1).</summary>
    Refused = 1,

    /// <summary><c>frame-error</c> (2).</summary>
    FrameError = 2,

    /// <summary><c>too-large</c> (3).</summary>
    TooLarge = 3,

    /// <summary><c>timeout</c> (4).</summary>
    Timeout = 4,

    /// <summary><c>overloaded</c> (5).</summary>
    Overloaded = 5,

    /// <summary><c>internal-error</c> (6).</summary>
    InternalError = 6,
}

/// <summary>The reset code names as the specification spells them.</summary>
public static class StreamResetCodeExtensions
{
    /// <summary>The name of the code; a value the table does not hold is read as <c>internal-error</c> (OT-SES-500).</summary>
    /// <param name="code">The code.</param>
    /// <returns>The name.</returns>
    public static string ToReason(this StreamResetCode code) =>
        code switch
        {
            StreamResetCode.Cancel => "cancel",
            StreamResetCode.Refused => "refused",
            StreamResetCode.FrameError => "frame-error",
            StreamResetCode.TooLarge => "too-large",
            StreamResetCode.Timeout => "timeout",
            StreamResetCode.Overloaded => "overloaded",
            StreamResetCode.InternalError => "internal-error",
            _ => "internal-error",
        };

    /// <summary>Maps a byte to a reset code; an unknown byte is <see cref="StreamResetCode.InternalError"/>.</summary>
    /// <param name="value">The payload byte.</param>
    /// <returns>The code.</returns>
    public static StreamResetCode FromByte(byte value) =>
        value <= 6 ? (StreamResetCode)value : StreamResetCode.InternalError;
}
