// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The names, tag keys and tag values of the session-established signal (<see cref="SessionTelemetry"/>), without a
/// host. Listeners filter to <see cref="SessionTelemetry.ActivityName"/> and
/// <see cref="SessionTelemetry.EstablishedName"/> because other tests in this project emit rate-limit fault telemetry
/// on the shared source and meter.
/// </summary>
[NotInParallel("session-telemetry")]
internal sealed class SessionTelemetryTests
{
    [Test]
    public void TheHostsHttpProtocolIsReportedAsAPlainVersion()
    {
        Expect.That(SessionTelemetry.HttpVersion("HTTP/1.1") == "1.1", "HTTP/1.1");
        Expect.That(SessionTelemetry.HttpVersion("HTTP/2") == "2", "HTTP/2");
        Expect.That(SessionTelemetry.HttpVersion("HTTP/3") == "3", "HTTP/3");
        Expect.That(SessionTelemetry.HttpVersion("HTTP/1.0") == "1.0", "HTTP/1.0");

        // The tag has a bounded set of values: nothing else a host reports is passed through.
        Expect.That(SessionTelemetry.HttpVersion("http/2") == "other", "http/2");
        Expect.That(SessionTelemetry.HttpVersion("2") == "other", "2");
        Expect.That(SessionTelemetry.HttpVersion("HTTP/9.9") == "other", "HTTP/9.9");
        Expect.That(SessionTelemetry.HttpVersion("") == "other", "empty");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport, "webtransport", "3")]
    [Arguments(SessionTransportKind.WebSocket, "websocket", "1.1")]
    [Arguments(SessionTransportKind.WebSocket, "websocket", "2")]
    public void AnEstablishedSessionIsCountedAndTracedWithTheTagsOfItsTransport(
        SessionTransportKind transport,
        string expectedTransport,
        string httpVersion
    )
    {
        var started = new List<Activity>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SessionTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                if (activity.OperationName == SessionTelemetry.ActivityName)
                {
                    started.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(activities);
        var counted =
            new List<(string Name, string Unit, long Value, string? Transport, string? Http)>();
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (
                    instrument.Meter.Name == SessionTelemetry.Name
                    && instrument.Name == SessionTelemetry.EstablishedName
                )
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) =>
            {
                string? transportTag = null;
                string? httpTag = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "transport")
                    {
                        transportTag = tag.Value as string;
                    }
                    else if (tag.Key == "http.version")
                    {
                        httpTag = tag.Value as string;
                    }
                }

                counted.Add((instrument.Name, instrument.Unit ?? "", value, transportTag, httpTag));
            }
        );
        meters.Start();

        using var session =
            SessionTelemetry.Establish(transport, httpVersion)
            ?? throw new InvalidOperationException("no activity started");

        Expect.That(started.Count == 1, $"{started.Count} activities");
        Expect.That(session.OperationName == "opentransport.session", session.OperationName);
        Expect.That(session.Kind == ActivityKind.Server, $"{session.Kind}");
        Expect.That(session.Source.Name == "OpenTransport.Session", session.Source.Name);
        Expect.That(
            (string?)session.GetTagItem("transport") == expectedTransport,
            $"{session.GetTagItem("transport")}"
        );
        Expect.That(
            (string?)session.GetTagItem("http.version") == httpVersion,
            $"{session.GetTagItem("http.version")}"
        );
        Expect.That(counted.Count == 1, $"{counted.Count} measurements");
        var one = counted[0];
        Expect.That(one.Name == "opentransport.session.established", one.Name);
        Expect.That(one.Unit == "{session}", one.Unit);
        Expect.That(one.Value == 1, $"{one.Value}");
        Expect.That(one.Transport == expectedTransport, one.Transport ?? "null");
        Expect.That(one.Http == httpVersion, one.Http ?? "null");
    }

    /// <summary>
    /// A session outlives the request that carried it: its activity is a new trace, not a child of the current
    /// activity of the caller, and it does not stay the caller's current activity. Stopping it leaves the current
    /// activity of the code that stops it alone.
    /// </summary>
    [Test]
    public void TheSessionActivityIsARootThatNeverBecomesTheCurrentOne()
    {
        using var outerSource = new ActivitySource("OpenTransport.Session.Tests.Outer");
        using var all = new ActivityListener
        {
            ShouldListenTo = source =>
                source.Name is "OpenTransport.Session.Tests.Outer" or SessionTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(all);
        using var outer =
            outerSource.StartActivity("request")
            ?? throw new InvalidOperationException("no outer activity");
        Expect.That(Activity.Current == outer, "the outer activity is not current");

        var session = SessionTelemetry.Establish(SessionTransportKind.WebSocket, "1.1");

        Expect.That(session is not null, "no session activity");
        Expect.That(session!.ParentId is null, $"parent {session.ParentId}");
        Expect.That(
            session.TraceId != outer.TraceId,
            "the session activity joined the trace of the request"
        );
        Expect.That(Activity.Current == outer, "the session activity became the current one");

        SessionTelemetry.End(session);
        Expect.That(session.IsStopped, "the session activity did not stop");
        Expect.That(Activity.Current == outer, "ending the session changed the current activity");
    }

    [Test]
    public void TheCounterFiresWithoutAnActivityListener()
    {
        var counted = 0;
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (
                    instrument.Meter.Name == SessionTelemetry.Name
                    && instrument.Name == SessionTelemetry.EstablishedName
                )
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.SetMeasurementEventCallback<long>((_, _, _, _) => counted++);
        meters.Start();

        using var session = SessionTelemetry.Establish(SessionTransportKind.WebSocket, "1.1");

        Expect.That(counted == 1, $"{counted} measurements");
    }

    [Test]
    public void AnAcceptFaultIsCountedAndTracedWithExceptionAndStage()
    {
        var stopped = new List<Activity>();
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SessionTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStopped = activity => stopped.Add(activity),
        };
        ActivitySource.AddActivityListener(activities);

        var counted =
            new List<(
                string Name,
                string Unit,
                long Value,
                string? Transport,
                string? Http,
                string? Stage
            )>();
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == SessionTelemetry.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) =>
            {
                string? transportTag = null;
                string? httpTag = null;
                string? stageTag = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "transport")
                    {
                        transportTag = tag.Value as string;
                    }
                    else if (tag.Key == "http.version")
                    {
                        httpTag = tag.Value as string;
                    }
                    else if (tag.Key == "fault.stage")
                    {
                        stageTag = tag.Value as string;
                    }
                }

                counted.Add(
                    (instrument.Name, instrument.Unit ?? "", value, transportTag, httpTag, stageTag)
                );
            }
        );
        meters.Start();

        var fault = new InvalidOperationException("accept-fault-detail");
        SessionTelemetry.RecordAcceptFault(
            SessionTransportKind.WebTransport,
            "3",
            SessionTelemetry.OriginPolicyFaultStage,
            fault
        );

        Expect.That(counted.Count == 1, $"{counted.Count} measurements");
        var one = counted[0];
        Expect.That(one.Name == "opentransport.session.accept_faults", one.Name);
        Expect.That(one.Unit == "{fault}", one.Unit);
        Expect.That(one.Value == 1, $"{one.Value}");
        Expect.That(one.Transport == "webtransport", one.Transport ?? "null");
        Expect.That(one.Http == "3", one.Http ?? "null");
        Expect.That(one.Stage == "origin_policy", one.Stage ?? "null");

        Expect.That(stopped.Count == 1, $"{stopped.Count} fault activities");
        var activity = stopped[0];
        Expect.That(
            activity.OperationName == "opentransport.session.accept_fault",
            activity.OperationName
        );
        Expect.That(activity.Kind == ActivityKind.Server, $"{activity.Kind}");
        Expect.That(activity.Status == ActivityStatusCode.Error, $"{activity.Status}");
        Expect.That(
            (string?)activity.GetTagItem("fault.stage") == "origin_policy",
            $"{activity.GetTagItem("fault.stage")}"
        );
        var hasExceptionEvent = false;
        foreach (var ev in activity.Events)
        {
            if (ev.Name == "exception")
            {
                foreach (var tag in ev.Tags)
                {
                    if (
                        tag.Key == "exception.message"
                        && tag.Value as string == "accept-fault-detail"
                    )
                    {
                        hasExceptionEvent = true;
                    }
                }
            }
        }

        Expect.That(hasExceptionEvent, "expected exception event with message on fault activity");
    }

    [Test]
    public void AThrowingTelemetryListenerDoesNotEscapeRecordAcceptFault()
    {
        using var activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SessionTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStarted = _ => throw new InvalidOperationException("activity-listener-boom"),
        };
        ActivitySource.AddActivityListener(activities);

        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == SessionTelemetry.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.SetMeasurementEventCallback<long>(
            (_, _, _, _) => throw new InvalidOperationException("meter-listener-boom")
        );
        meters.Start();

        SessionTelemetry.RecordAcceptFault(
            SessionTransportKind.WebTransport,
            "3",
            SessionTelemetry.OriginPolicyFaultStage,
            new InvalidOperationException("origin-boom")
        );
    }

    [Test]
    public void AThrowingActivityStoppedListenerDoesNotEscapeEnd()
    {
        using var outerSource = new ActivitySource("OpenTransport.Session.Tests.EndOuter");
        using var listener = new ActivityListener
        {
            ShouldListenTo = source =>
                source.Name is "OpenTransport.Session.Tests.EndOuter" or SessionTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "opentransport.session")
                {
                    throw new InvalidOperationException("activity-stopped-boom");
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        using var outer =
            outerSource.StartActivity("request")
            ?? throw new InvalidOperationException("no outer activity");
        var session = SessionTelemetry.Establish(SessionTransportKind.WebTransport, "3");
        Expect.That(session is not null, "expected session activity");

        SessionTelemetry.End(session);
        Expect.That(Activity.Current == outer, "outer activity must be restored after End");
    }
}
