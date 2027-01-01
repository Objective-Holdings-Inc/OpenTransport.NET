// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics.CodeAnalysis;
using OpenTransport.Serialization;

namespace OpenTransport.AGUI;

/// <summary>
/// Internal encode failure that carries the OpenTransport <see cref="WireReason"/> so
/// <see cref="AGUISession"/> can raise <c>WireEncodeException</c> (forced 500) instead of a bare
/// <see cref="FormatException"/>.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "The exception has no meaning without the serialization WireReason."
)]
internal sealed class AguiJsonEncodeException : FormatException
{
    internal AguiJsonEncodeException(WireReason reason)
        : base($"The value cannot be encoded as OpenTransport json ({reason.ToCode()}).")
    {
        if (reason == WireReason.None)
        {
            throw new ArgumentOutOfRangeException(nameof(reason));
        }

        Reason = reason;
    }

    internal AguiJsonEncodeException(WireReason reason, Exception innerException)
        : base(
            $"The value cannot be encoded as OpenTransport json ({reason.ToCode()}).",
            innerException
        )
    {
        if (reason == WireReason.None)
        {
            throw new ArgumentOutOfRangeException(nameof(reason));
        }

        Reason = reason;
    }

    internal WireReason Reason { get; }
}
