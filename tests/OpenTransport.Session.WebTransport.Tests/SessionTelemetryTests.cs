// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

/// <summary>
/// The built-in signal of a server session: one <see cref="ActivitySource"/> and one <see cref="System.Diagnostics.Metrics.Meter"/>
/// named <c>OpenTransport.Session</c>, an activity per session and a counter of the sessions established, both tagged with
/// the transport and the HTTP version of the request.
/// </summary>
[NotInParallel("session-webtransport")]
internal sealed class SessionTelemetryTests
{
    [Test]
    public async Task AWebTransportSessionIsCountedAndTracedWithItsTransportAndHttpVersion()
    {
        using var probe = new SessionTelemetryProbe();
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        await using (var connected = await loop.OpenAsync().ConfigureAwait(false))
        {
            var started = probe.Started;
            Expect.That(started.Count == 1, $"{started.Count} session activities started");
            var session = started[0];
            Expect.That(session.OperationName == "opentransport.session", session.OperationName);
            Expect.That(session.Kind == ActivityKind.Server, $"{session.Kind}");
            Expect.That(
                (string?)session.GetTagItem("transport") == "webtransport",
                $"transport {session.GetTagItem("transport")}"
            );
            Expect.That(
                (string?)session.GetTagItem("http.version") == "3",
                $"http.version {session.GetTagItem("http.version")}"
            );
            Expect.That(!session.IsStopped, "the activity stopped while the session is open");
        }

        var ended = await probe.FirstStopped.WaitAsync(TestBounds.Limit).ConfigureAwait(false);
        Expect.That(ended.IsStopped, "the activity did not stop when the session ended");

        var measurements = probe.Measurements;
        Expect.That(measurements.Count == 1, $"{measurements.Count} measurements");
        var one = measurements.Single();
        Expect.That(one.Name == "opentransport.session.established", one.Name);
        Expect.That(one.Unit == "{session}", $"unit {one.Unit}");
        Expect.That(one.Value == 1, $"value {one.Value}");
        Expect.That(one.Transport == "webtransport", $"transport {one.Transport}");
        Expect.That(one.HttpVersion == "3", $"http.version {one.HttpVersion}");
    }
}
