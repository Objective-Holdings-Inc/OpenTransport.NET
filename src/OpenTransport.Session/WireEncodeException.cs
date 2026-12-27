using System;
using System.Diagnostics.CodeAnalysis;
using OpenTransport.Serialization;

namespace OpenTransport.Session;

/// <summary>
/// Raised when encoding a server response payload fails with a non-<see cref="WireReason.None"/> reason.
/// Reported to <see cref="IOpenTransportExceptionMapper"/> for logging and telemetry; the wire response is
/// always 500 <c>internal-error</c> with <c>detail: null</c>.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1032:Implement standard exception constructors",
    Justification = "The exception has no meaning without the serialization WireReason."
)]
public sealed class WireEncodeException : InvalidOperationException
{
    /// <summary>Creates an exception describing a response encode failure.</summary>
    /// <param name="reason">The failure reason reported by the writer (must not be <see cref="WireReason.None"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reason"/> is <see cref="WireReason.None"/>.</exception>
    public WireEncodeException(WireReason reason)
        : base(Describe(reason)) => Reason = reason;

    /// <summary>The serialization failure reason reported by the writer.</summary>
    public WireReason Reason { get; }

    private static string Describe(WireReason reason)
    {
        if (reason == WireReason.None)
        {
            throw new ArgumentOutOfRangeException(
                nameof(reason),
                "A wire encode failure requires a non-None WireReason."
            );
        }

        return $"Response encoding failed ({reason.ToCode()}).";
    }
}
