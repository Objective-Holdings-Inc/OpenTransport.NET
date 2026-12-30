// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;

namespace OpenTransport.Session;

/// <summary>The bounds of the credential settings, and the wait of an expiry timer, that every host shares.</summary>
internal static class CredentialBounds
{
    internal static void CheckExpiryGrace(TimeSpan value, string name)
    {
        if (
            value < TimeSpan.Zero
            || value > TimeSpan.FromSeconds(SessionLimits.ExpiryGraceCeilingSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                name,
                value,
                "expiryGrace is at most 30 seconds (OT-SES-225)."
            );
        }
    }

    internal static void CheckMaximumCredentialLifetime(TimeSpan value, string name)
    {
        if (
            value < TimeSpan.FromSeconds(SessionLimits.MaximumCredentialLifetimeFloorSeconds)
            || value > TimeSpan.FromHours(SessionLimits.MaximumCredentialLifetimeCeilingHours)
        )
        {
            throw new ArgumentOutOfRangeException(
                name,
                value,
                "maximumCredentialLifetime is at least 30 seconds and at most 24 hours (OT-SES-224)."
            );
        }
    }

    internal static void CheckTerminalWriteDeadline(TimeSpan value, string name)
    {
        if (
            value <= TimeSpan.Zero
            || value > TimeSpan.FromSeconds(SessionLimits.TerminalWriteDeadlineCeilingSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                name,
                value,
                "terminalWriteDeadline is greater than zero and at most 30 seconds (OT-SES-944)."
            );
        }
    }

    // OT-SES-835: the default and ceiling of a REFRESH validation (OT-SES-261).
    internal static void CheckCredentialValidationDeadline(TimeSpan value, string name)
    {
        if (
            value <= TimeSpan.Zero
            || value > TimeSpan.FromSeconds(SessionLimits.RefreshValidationDeadlineCeilingSeconds)
        )
        {
            throw new ArgumentOutOfRangeException(
                name,
                value,
                "credentialValidationDeadline is greater than zero and at most 30 seconds (OT-SES-835)."
            );
        }
    }

    /// <summary>Timers count whole milliseconds: a wait is rounded up, and zero or less is now.</summary>
    internal static TimeSpan TimerWait(TimeSpan due) =>
        due <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(
                (due.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond
            );
}
