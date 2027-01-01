// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest;

/// <summary>
/// Per-operation REST host overrides: message payload limit, client-stream body limit, request
/// timeout, and ASP.NET Core endpoint conventions. No serialization configuration.
/// </summary>
public sealed class RestOperationOptions
{
    private int? _messageLimit;
    private long? _clientStreamLimit;
    private TimeSpan? _requestTimeout;

    /// <summary>
    /// The maximum finite <see cref="RequestTimeout"/> supported by timer-based cancellation:
    /// 4,294,967,294 ms (<see cref="uint.MaxValue"/> - 1 milliseconds).
    /// </summary>
    internal static TimeSpan MaxRequestTimeout { get; } =
        TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>
    /// Optional per-operation message payload byte limit for unary and server-stream request bodies
    /// and for each frame of a framed REST client-stream request. When set, must be between 1 and
    /// <see cref="SessionLimits.MessagePayload"/> and must not exceed
    /// <see cref="RestHostOptions.MessageLimit"/>.
    /// </summary>
    public int? MessageLimit
    {
        get => _messageLimit;
        init
        {
            if (value is { } limit && (limit <= 0 || limit > SessionLimits.MessagePayload))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    limit,
                    "MessageLimit must be positive and at most SessionLimits.MessagePayload."
                );
            }

            _messageLimit = value;
        }
    }

    /// <summary>
    /// Optional per-operation total byte limit for a framed REST client-stream request body.
    /// When set, must be positive and at most <see cref="long.MaxValue"/> - 1. Applies only to
    /// <see cref="CallShape.ClientStream"/> operations; mapping any other shape with it set throws
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    public long? ClientStreamLimit
    {
        get => _clientStreamLimit;
        init
        {
            if (value is { } limit && (limit <= 0 || limit > long.MaxValue - 1))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    limit,
                    "ClientStreamLimit must be positive and at most long.MaxValue - 1."
                );
            }

            _clientStreamLimit = value;
        }
    }

    /// <summary>
    /// Optional per-operation request timeout (OT-SES-825, OT-SES-826). When set (including
    /// <see cref="Timeout.InfiniteTimeSpan"/>), this value replaces any host-wide default for every
    /// shape, including <see cref="CallShape.ServerStream"/>, <see cref="CallShape.ClientStream"/>,
    /// <see cref="CallShape.FileDownload"/>, and <see cref="CallShape.FileUpload"/>. When
    /// <see langword="null"/>, <see cref="CallShape.Unary"/> inherits
    /// <see cref="RestHostOptions.RequestTimeout"/> and the other shapes have no OpenTransport
    /// timeout. <see cref="Timeout.InfiniteTimeSpan"/> disables the timeout and ASP.NET Core's
    /// <c>RequestTimeouts</c> middleware; a finite value must be greater than
    /// <see cref="TimeSpan.Zero"/> and at most 4,294,967,294 ms (<c>uint.MaxValue - 1</c> ms). Both
    /// finite and infinite values disable ASP.NET Core's <c>RequestTimeouts</c> middleware so
    /// <see cref="RestEndpointRuntime"/> enforces the timeout cooperatively via
    /// <see cref="CancellationToken"/> and emits OT-SES-401 <c>503 unavailable</c> rather than a
    /// bare middleware 504. Handlers that ignore <see cref="CancellationToken"/> are not forcibly
    /// aborted, but a unary result completed after expiry is answered 503, and a response write
    /// still pending at expiry aborts the connection. A <c>503 unavailable</c> PROBLEM written after
    /// expiry gets <see cref="RestHost.TerminalWriteDeadline"/> to be taken before the same abort
    /// (OT-SES-825, matching OT-SES-824).
    /// </summary>
    public TimeSpan? RequestTimeout
    {
        get => _requestTimeout;
        init
        {
            ValidateRequestTimeout(value, nameof(value));
            _requestTimeout = value;
        }
    }

    /// <summary>
    /// Optional ASP.NET Core endpoint convention callback invoked when this operation is mapped.
    /// Applies only to mapped REST operation routes (not 405 <c>not-allowed</c> or 404 fallback
    /// routes) and must not attach ASP.NET Core <c>RequireAuthorization</c> /
    /// <c>IAuthorizeData</c> or <c>RequireCors</c> / <c>ICorsMetadata</c> metadata; that guard
    /// is enforced by the OpenTransport CORS startup check after all conventions run (including <c>MapGroup</c>).
    /// </summary>
    public Action<IEndpointConventionBuilder>? ConfigureEndpoint { get; init; }

    internal static void ValidateRequestTimeout(TimeSpan? value, string paramName)
    {
        if (value is not { } timeout || timeout == Timeout.InfiniteTimeSpan)
        {
            return;
        }

        if (timeout <= TimeSpan.Zero || timeout > MaxRequestTimeout)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                timeout,
                "RequestTimeout must be greater than TimeSpan.Zero and at most 4,294,967,294 ms (uint.MaxValue - 1 ms), or Timeout.InfiniteTimeSpan."
            );
        }
    }
}
