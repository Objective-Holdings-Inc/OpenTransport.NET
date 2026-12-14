// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.Tasks;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Listens to the session signal (<see cref="SessionTelemetry"/>) the way an application does: an
/// <see cref="ActivityListener"/> for the source and a <see cref="MeterListener"/> for the meter. The host test projects
/// link this file.
/// </summary>
internal sealed class SessionTelemetryProbe : IDisposable
{
    private readonly ActivityListener _activities;
    private readonly MeterListener _meters;
    private readonly List<Activity> _started = [];
    private readonly List<Measurement> _measurements = [];
    private readonly TaskCompletionSource<Activity> _stopped = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal SessionTelemetryProbe()
    {
        _activities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SessionTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                lock (_started)
                {
                    _started.Add(activity);
                }
            },
            ActivityStopped = activity => _stopped.TrySetResult(activity),
        };
        ActivitySource.AddActivityListener(_activities);
        _meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == SessionTelemetry.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meters.SetMeasurementEventCallback<long>(
            (instrument, value, tags, _) =>
            {
                string? transport = null;
                string? http = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "transport")
                    {
                        transport = tag.Value as string;
                    }
                    else if (tag.Key == "http.version")
                    {
                        http = tag.Value as string;
                    }
                }

                lock (_measurements)
                {
                    _measurements.Add(
                        new Measurement(
                            instrument.Name,
                            instrument.Unit ?? "",
                            value,
                            transport,
                            http
                        )
                    );
                }
            }
        );
        _meters.Start();
    }

    /// <summary>The activities of the source that started, oldest first.</summary>
    internal IReadOnlyList<Activity> Started
    {
        get
        {
            lock (_started)
            {
                return [.. _started];
            }
        }
    }

    /// <summary>The measurements of the meter, oldest first.</summary>
    internal IReadOnlyList<Measurement> Measurements
    {
        get
        {
            lock (_measurements)
            {
                return [.. _measurements];
            }
        }
    }

    /// <summary>Completes with the first activity of the source that stopped.</summary>
    internal Task<Activity> FirstStopped => _stopped.Task;

    public void Dispose()
    {
        _meters.Dispose();
        _activities.Dispose();
    }

    internal sealed record Measurement(
        string Name,
        string Unit,
        long Value,
        string? Transport,
        string? HttpVersion
    );
}
