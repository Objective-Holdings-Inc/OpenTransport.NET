// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;

namespace OpenTransport.Session;

/// <summary>
/// The built-in signal of a server session (System.Diagnostics only: no logging dependency, no log line). One
/// <see cref="ActivitySource"/> and one <see cref="Meter"/>, both named <see cref="Name"/>. Subscribe with
/// <c>AddSource(SessionTelemetry.Name)</c> and <c>AddMeter(SessionTelemetry.Name)</c>.
/// </summary>
/// <remarks>
/// <para>
/// The activity <c>opentransport.session</c> (kind <see cref="ActivityKind.Server"/>, a new trace) starts when a session
/// is established and stops when its transport closes. The counter <c>opentransport.session.established</c> (unit
/// <c>{session}</c>) counts the sessions established. Both carry the tags <c>transport</c> (<c>webtransport</c> or
/// <c>websocket</c>) and <c>http.version</c> (the HTTP version of the request that carried the session: <c>3</c> for
/// WebTransport; for WebSocket as the host reports it: <c>1.1</c> or <c>2</c>, <c>1.0</c> for HTTP/1.0, and <c>other</c> for
/// any protocol string that is none of HTTP/1.0, 1.1, 2 and 3, so the tag has a bounded set of values).
/// </para>
/// <para>
/// When a host catches an unhandled exception while judging, refusing, accepting, starting, or
/// tearing down a session on the WebTransport accept path (for example a throwing
/// <see cref="IOpenTransportOriginPolicy"/> or synchronous session scope factory), it increments the
/// counter <c>opentransport.session.accept_faults</c> (unit <c>{fault}</c>) and, when an activity listener is attached,
/// emits a short <see cref="ActivityKind.Server"/> activity named <c>opentransport.session.accept_fault</c> with
/// <see cref="ActivityStatusCode.Error"/> and the exception recorded via <see cref="Activity.AddException"/>. Both carry
/// <c>transport</c>, <c>http.version</c>, and <c>fault.stage</c> (<c>origin_policy</c>, <c>connect_refusal</c>, or
/// <c>session_start</c>).
/// </para>
/// <para>
/// When a per-call rate-limit check times out or throws (OT-SES-317), the counter
/// <c>opentransport.session.rate_limit_faults</c> (unit <c>{fault}</c>) increments and the error activity
/// <c>opentransport.session.rate_limit_fault</c> (kind <see cref="ActivityKind.Server"/>, status
/// <see cref="ActivityStatusCode.Error"/>) records the fault (and exception when thrown). Both carry the tags
/// <c>transport</c>, <c>operation</c> (catalog key template), <c>fault.kind</c> (<c>timeout</c> or <c>exception</c>),
/// and <c>failure_mode_deny</c> (<see langword="true"/> or <see langword="false"/>).
/// </para>
/// </remarks>
public static class SessionTelemetry
{
    /// <summary>The name of the <see cref="ActivitySource"/> and of the <see cref="Meter"/>: <c>OpenTransport.Session</c>.</summary>
    public const string Name = "OpenTransport.Session";

    internal const string ActivityName = "opentransport.session";
    internal const string EstablishedName = "opentransport.session.established";
    internal const string AcceptFaultActivityName = "opentransport.session.accept_fault";
    internal const string AcceptFaultsName = "opentransport.session.accept_faults";
    internal const string RateLimitFaultActivityName = "opentransport.session.rate_limit_fault";
    internal const string RateLimitFaultsName = "opentransport.session.rate_limit_faults";
    internal const string TransportTag = "transport";
    internal const string HttpVersionTag = "http.version";
    internal const string FaultStageTag = "fault.stage";
    internal const string OriginPolicyFaultStage = "origin_policy";
    internal const string ConnectRefusalFaultStage = "connect_refusal";
    internal const string SessionStartFaultStage = "session_start";
    internal const string OperationTag = "operation";
    internal const string FaultKindTag = "fault.kind";
    internal const string FailureModeDenyTag = "failure_mode_deny";

    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter SessionMeter = new(Name);
    private static readonly Counter<long> Established = SessionMeter.CreateCounter<long>(
        EstablishedName,
        unit: "{session}",
        description: "Sessions established."
    );
    private static readonly Counter<long> AcceptFaults = SessionMeter.CreateCounter<long>(
        AcceptFaultsName,
        unit: "{fault}",
        description: "Session accept faults."
    );
    private static readonly Counter<long> RateLimitFaults = SessionMeter.CreateCounter<long>(
        RateLimitFaultsName,
        unit: "{fault}",
        description: "Per-call rate-limit checks that timed out or threw."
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
        var name = TransportName(transport);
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

    /// <summary>
    /// Counts a host accept-loop fault and, when an activity listener is attached, records a short
    /// error activity carrying <paramref name="exception"/>. A failing telemetry listener never
    /// escapes this method, so it cannot stop the accept loop.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing telemetry listener must not stop the host's accept loop or prevent a 403 refusal."
    )]
    internal static void RecordAcceptFault(
        SessionTransportKind transport,
        string httpVersion,
        string stage,
        Exception exception
    )
    {
        ArgumentNullException.ThrowIfNull(httpVersion);
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(exception);
        var name = TransportName(transport);
        try
        {
            AcceptFaults.Add(
                1,
                new KeyValuePair<string, object?>(TransportTag, name),
                new KeyValuePair<string, object?>(HttpVersionTag, httpVersion),
                new KeyValuePair<string, object?>(FaultStageTag, stage)
            );
        }
        catch (Exception)
        {
            // A throwing MeterListener must not stop the accept loop or skip activity recording.
        }

        if (!Source.HasListeners())
        {
            return;
        }

        var previous = Activity.Current;
        Activity.Current = null;
        try
        {
            using var activity = Source.StartActivity(
                AcceptFaultActivityName,
                ActivityKind.Server,
                parentContext: default,
                tags:
                [
                    new KeyValuePair<string, object?>(TransportTag, name),
                    new KeyValuePair<string, object?>(HttpVersionTag, httpVersion),
                    new KeyValuePair<string, object?>(FaultStageTag, stage),
                ]
            );
            if (activity is not null)
            {
                activity.SetStatus(ActivityStatusCode.Error, exception.Message);
                activity.AddException(exception);
            }
        }
        catch (Exception)
        {
            // A throwing ActivityListener must not stop the accept loop.
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    /// <summary>
    /// Reports a per-call rate-limit timeout (<paramref name="exception"/> is <see langword="null"/>) or exception
    /// through <see cref="SessionTelemetry"/> (OT-SES-317), so hosts without <c>ILogger</c> (such as WebTransport)
    /// surface fail-open and fail-closed rate-limit faults.
    /// </summary>
    internal static void RateLimitFault(
        SessionTransportKind transport,
        string operationKey,
        bool failureModeDeny,
        Exception? exception
    )
    {
        var transportName = TransportName(transport);
        var faultKind = exception is null ? "timeout" : "exception";
        RateLimitFaults.Add(
            1,
            new KeyValuePair<string, object?>(TransportTag, transportName),
            new KeyValuePair<string, object?>(OperationTag, operationKey),
            new KeyValuePair<string, object?>(FaultKindTag, faultKind),
            new KeyValuePair<string, object?>(FailureModeDenyTag, failureModeDeny)
        );
        if (!Source.HasListeners())
        {
            return;
        }

        using var activity = Source.StartActivity(
            RateLimitFaultActivityName,
            ActivityKind.Server,
            parentContext: default,
            tags:
            [
                new KeyValuePair<string, object?>(TransportTag, transportName),
                new KeyValuePair<string, object?>(OperationTag, operationKey),
                new KeyValuePair<string, object?>(FaultKindTag, faultKind),
                new KeyValuePair<string, object?>(FailureModeDenyTag, failureModeDeny),
            ]
        );
        if (activity is null)
        {
            return;
        }

        activity.SetStatus(ActivityStatusCode.Error);
        if (exception is not null)
        {
            activity.AddException(exception);
        }
    }

    private static string TransportName(SessionTransportKind transport) =>
        transport switch
        {
            SessionTransportKind.WebTransport => "webtransport",
            SessionTransportKind.WebSocket => "websocket",
            _ => throw new ArgumentOutOfRangeException(nameof(transport)),
        };

    /// <summary>Stops the activity of a session whose transport closed, leaving the current activity of the caller as it was.</summary>
    /// <param name="session">The activity <see cref="Establish"/> returned, or <see langword="null"/>.</param>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A throwing ActivityListener in ActivityStopped must not break transport close or session cleanup."
    )]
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
        catch (Exception)
        {
            // A throwing ActivityListener must not break session close or cleanup.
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
