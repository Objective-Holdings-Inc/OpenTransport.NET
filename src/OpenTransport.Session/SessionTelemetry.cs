// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace OpenTransport.Session;

/// <summary>
/// The built-in signal of a server session (System.Diagnostics only: no logging dependency, no log line). One
/// <see cref="ActivitySource"/> and one <see cref="Meter"/>, both named <see cref="Name"/>. Subscribe with
/// <c>AddSource(SessionTelemetry.Name)</c> and <c>AddMeter(SessionTelemetry.Name)</c>.
/// </summary>
/// <remarks>
/// The activity <c>opentransport.session</c> (kind <see cref="ActivityKind.Server"/>, a new trace) starts when a session
/// is established and stops when its transport closes. The counter <c>opentransport.session.established</c> (unit
/// <c>{session}</c>) counts the sessions established. Both carry the tags <c>transport</c> (<c>webtransport</c> or
/// <c>websocket</c>) and <c>http.version</c> (the HTTP version of the request that carried the session: <c>3</c> for
/// WebTransport; for WebSocket as the host reports it: <c>1.1</c> or <c>2</c>, <c>1.0</c> for HTTP/1.0, and <c>other</c> for
/// any protocol string that is none of HTTP/1.0, 1.1, 2 and 3, so the tag has a bounded set of values).
/// </remarks>
public static class SessionTelemetry
{
    /// <summary>The name of the <see cref="ActivitySource"/> and of the <see cref="Meter"/>: <c>OpenTransport.Session</c>.</summary>
    public const string Name = "OpenTransport.Session";

    internal const string ActivityName = "opentransport.session";
    internal const string EstablishedName = "opentransport.session.established";
    internal const string TransportTag = "transport";
    internal const string HttpVersionTag = "http.version";

    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter SessionMeter = new(Name);
    private static readonly Counter<long> Established = SessionMeter.CreateCounter<long>(
        EstablishedName,
        unit: "{session}",
        description: "Sessions established."
    );

    /// <summary>
    /// Counts an established session and starts its activity. The caller stops the returned activity when the session's
    /// transport has closed; it is <see langword="null"/> when nobody listens.
    /// </summary>
    /// <param name="transport">The session transport.</param>
    /// <param name="httpVersion">The HTTP version of the request, without the <c>HTTP/</c> prefix.</param>
    internal static Activity? Establish(SessionTransportKind transport, string httpVersion)
    {
        ArgumentNullException.ThrowIfNull(httpVersion);
        var name = transport switch
        {
            SessionTransportKind.WebTransport => "webtransport",
            SessionTransportKind.WebSocket => "websocket",
            _ => throw new ArgumentOutOfRangeException(nameof(transport)),
        };
        Established.Add(
            1,
            new KeyValuePair<string, object?>(TransportTag, name),
            new KeyValuePair<string, object?>(HttpVersionTag, httpVersion)
        );
        if (!Source.HasListeners())
        {
            return null;
        }

        // A session outlives the request that carried it: its activity is a new trace, not a child of the request's, and it
        // is not the current activity of the caller afterwards, so whatever the host does next is not its child.
        var previous = Activity.Current;
        Activity.Current = null;
        try
        {
            return Source.StartActivity(
                ActivityName,
                ActivityKind.Server,
                parentContext: default,
                tags:
                [
                    new KeyValuePair<string, object?>(TransportTag, name),
                    new KeyValuePair<string, object?>(HttpVersionTag, httpVersion),
                ]
            );
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    /// <summary>Stops the activity of a session whose transport closed, leaving the current activity of the caller as it was.</summary>
    /// <param name="session">The activity <see cref="Establish"/> returned, or <see langword="null"/>.</param>
    internal static void End(Activity? session)
    {
        if (session is null)
        {
            return;
        }

        var previous = Activity.Current;
        try
        {
            session.Dispose();
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    /// <summary>
    /// The HTTP version of the protocol string a host reports, as a plain string: <c>1.0</c>, <c>1.1</c>, <c>2</c> or
    /// <c>3</c>; any other value is <c>other</c>, so the tag has a bounded set of values.
    /// </summary>
    /// <param name="protocol">The protocol the host reports, such as <c>HTTP/1.1</c>.</param>
    internal static string HttpVersion(string protocol)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        return protocol switch
        {
            "HTTP/1.0" => "1.0",
            "HTTP/1.1" => "1.1",
            "HTTP/2" => "2",
            "HTTP/3" => "3",
            _ => "other",
        };
    }
}
