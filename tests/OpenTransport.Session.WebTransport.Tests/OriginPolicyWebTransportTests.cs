// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Quic;
using OpenTransport.Session;
using OpenTransport.Session.AspNetCore;
using OpenTransport.Tests.Shared;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

[NotInParallel("session-webtransport")]
internal sealed class OriginPolicyWebTransportTests
{
    [Test]
    public async Task ThrowingPredicate_RefusesWith403ReportsTelemetryKeepsAcceptingAndDisposes()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var probe = new AcceptFaultTelemetryProbe();
        var policy = OriginPolicyFakes.Predicate(origin =>
        {
            if (origin == "https://boom.example")
            {
                throw new InvalidOperationException("origin-predicate-boom");
            }

            return origin == "https://ok.example";
        });
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                [],
                new SessionOptions { OriginPolicy = policy },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            var boomStatus = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://boom.example"
                )
                .ConfigureAwait(false);
            Expect.That(boomStatus == 403, $"expected 403 when predicate throws, got {boomStatus}");

            var faultActivity = await probe.FirstFaultActivity.Bound().ConfigureAwait(false);
            AssertFaultTelemetry(probe, faultActivity, "origin_policy", "origin-predicate-boom");

            var okStatus = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            Expect.That(
                okStatus == 200,
                $"expected 200 for subsequent allowed origin, got {okStatus}"
            );
        }
        finally
        {
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ThrowingTelemetryListener_StillRefusesWith403AndKeepsAccepting()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var throwingActivities = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SessionTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                if (activity.OperationName == "opentransport.session.accept_fault")
                {
                    throw new InvalidOperationException("activity-listener-boom");
                }
            },
        };
        ActivitySource.AddActivityListener(throwingActivities);
        using var throwingMeters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == SessionTelemetry.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        throwingMeters.SetMeasurementEventCallback<long>(
            (instrument, _, _, _) =>
            {
                if (instrument.Name == "opentransport.session.accept_faults")
                {
                    throw new InvalidOperationException("meter-listener-boom");
                }
            }
        );
        throwingMeters.Start();

        var policy = OriginPolicyFakes.Predicate(origin =>
        {
            if (origin == "https://boom.example")
            {
                throw new InvalidOperationException("origin-predicate-boom");
            }

            return origin == "https://ok.example";
        });
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                [],
                new SessionOptions { OriginPolicy = policy },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            var boomStatus = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://boom.example"
                )
                .ConfigureAwait(false);
            Expect.That(
                boomStatus == 403,
                $"expected 403 even when telemetry listener throws, got {boomStatus}"
            );

            var okStatus = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            Expect.That(
                okStatus == 200,
                $"expected 200 for subsequent allowed origin, got {okStatus}"
            );
        }
        finally
        {
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ThrowingSyncScopeFactory_ReportsTelemetryReleasesSlotOnceAndKeepsAccepting()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var probe = new AcceptFaultTelemetryProbe();
        var factoryCalls = 0;
        var secondFactoryCalled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                ["https://ok.example"],
                new SessionOptions(),
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 1,
                () =>
                {
                    if (Interlocked.Increment(ref factoryCalls) == 1)
                    {
                        throw new InvalidOperationException("scope-factory-boom");
                    }

                    secondFactoryCalled.TrySetResult();
                    return new SessionHandlerScope();
                },
                default
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            await ConnectExpectingServerCloseAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);

            var faultActivity = await probe.FirstFaultActivity.Bound().ConfigureAwait(false);
            await probe.FirstSessionActivityStopped.Bound().ConfigureAwait(false);
            AssertFaultTelemetry(probe, faultActivity, "session_start", "scope-factory-boom");

            // Keep the second session open and verify a third CONNECT gets 503 under maxSessions: 1,
            // proving the slot was released exactly once (not leaked and not double-released).
            await using var second = await ConnectOpenAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            await secondFactoryCalled.Task.Bound().ConfigureAwait(false);
            Expect.That(
                Volatile.Read(ref factoryCalls) == 2,
                $"expected 2 scope factory calls, got {Volatile.Read(ref factoryCalls)}"
            );

            var thirdStatus = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            Expect.That(
                thirdStatus == 503,
                $"expected 503 while single slot is held, got {thirdStatus}"
            );
        }
        finally
        {
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ThrowingAttachAndOwnerDispose_ReportsBothFaultsClosesClientReleasesSlotOnceAndKeepsAccepting()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var probe = new AcceptFaultTelemetryProbe();
        var factoryCalls = 0;
        var ownerDisposals = 0;
        var secondFactoryCalled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                ["https://ok.example"],
                new SessionOptions(),
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 1,
                () =>
                {
                    if (Interlocked.Increment(ref factoryCalls) == 1)
                    {
                        return new SessionHandlerScope(
                            owner: new DelegateAsyncDisposable(() =>
                            {
                                Interlocked.Increment(ref ownerDisposals);
                                throw new InvalidOperationException("owner-dispose-boom");
                            }),
                            attach: _ => throw new InvalidOperationException("attach-boom")
                        );
                    }

                    secondFactoryCalled.TrySetResult();
                    return new SessionHandlerScope();
                },
                default
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            await ConnectExpectingServerCloseAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);

            await probe.FirstSessionActivityStopped.Bound().ConfigureAwait(false);
            Expect.That(
                Volatile.Read(ref ownerDisposals) == 1,
                $"expected owner disposed once, got {Volatile.Read(ref ownerDisposals)}"
            );

            var faultActivities = probe.FaultActivities;
            Expect.That(
                faultActivities.Count == 2,
                $"expected 2 fault activities (attach + owner dispose), got {faultActivities.Count}"
            );
            AssertFaultActivity(faultActivities[0], "session_start", "attach-boom");
            AssertFaultActivity(faultActivities[1], "session_start", "owner-dispose-boom");

            var faultMeasurements = probe.FaultMeasurements;
            Expect.That(
                faultMeasurements.Count == 2,
                $"expected 2 fault measurements, got {faultMeasurements.Count}"
            );
            foreach (var measurement in faultMeasurements)
            {
                Expect.That(measurement.Unit == "{fault}", $"unit {measurement.Unit}");
                Expect.That(measurement.Value == 1, $"value {measurement.Value}");
                Expect.That(
                    measurement.Transport == "webtransport",
                    $"transport {measurement.Transport}"
                );
                Expect.That(
                    measurement.HttpVersion == "3",
                    $"http.version {measurement.HttpVersion}"
                );
                Expect.That(
                    measurement.Stage == "session_start",
                    $"fault.stage {measurement.Stage}"
                );
            }

            // Keep the second session open and assert a third CONNECT gets 503 under maxSessions: 1.
            await using var second = await ConnectOpenAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            await secondFactoryCalled.Task.Bound().ConfigureAwait(false);

            var thirdStatus = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            Expect.That(
                thirdStatus == 503,
                $"expected 503 while single slot is held, got {thirdStatus}"
            );
        }
        finally
        {
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task HeldFailedStartTeardown_DoesNotBlockSecondConnect()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var probe = new AcceptFaultTelemetryProbe();
        var factoryCalls = 0;
        var disposeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseDispose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondFactoryCalled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                ["https://ok.example"],
                new SessionOptions(),
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 2,
                () =>
                {
                    if (Interlocked.Increment(ref factoryCalls) == 1)
                    {
                        return new SessionHandlerScope(
                            owner: new DelegateAsyncDisposable(async () =>
                            {
                                disposeEntered.TrySetResult();
                                await releaseDispose.Task.ConfigureAwait(false);
                            }),
                            attach: _ => throw new InvalidOperationException("held-attach-boom")
                        );
                    }

                    secondFactoryCalled.TrySetResult();
                    return new SessionHandlerScope();
                },
                default
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            await using var first = await ConnectOpenAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            await disposeEntered.Task.Bound().ConfigureAwait(false);

            // While the first teardown is still blocked in Owner.DisposeAsync, a second CONNECT
            // must be answered with 200 without waiting for the held teardown.
            await using (
                var second = await ConnectOpenAsync(
                        listener.LocalEndPoint.Port,
                        hash,
                        "https://ok.example"
                    )
                    .ConfigureAwait(false)
            )
            {
                await secondFactoryCalled.Task.Bound().ConfigureAwait(false);
            }

            // Wait until the second session has fully ended on the server so only the held
            // teardown remains when DisposeAsync runs.
            await probe.FirstSessionActivityStopped.Bound().ConfigureAwait(false);

            var disposeTask = host.DisposeAsync().AsTask();
            var completedBeforeRelease = await CompletesWithin(
                    disposeTask,
                    TimeSpan.FromMilliseconds(200)
                )
                .ConfigureAwait(false);
            Expect.That(
                !completedBeforeRelease,
                "DisposeAsync must wait for held background teardown"
            );
            releaseDispose.TrySetResult();
            await disposeTask.Bound().ConfigureAwait(false);
        }
        finally
        {
            releaseDispose.TrySetResult();
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task HeldFailedStarts_DoNotFillAcceptQueueOrCause503()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        const int heldCountTarget = WebTransportSessionHost.AcceptQueueCapacity;
        var factoryCalls = 0;
        var heldCount = 0;
        var allHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAll = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                    MaxHandshakesPerAddress = 0,
                },
                "desk/.well-known/desk",
                ["https://ok.example"],
                new SessionOptions(),
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: heldCountTarget + 4,
                () =>
                {
                    if (Interlocked.Increment(ref factoryCalls) <= heldCountTarget)
                    {
                        return new SessionHandlerScope(
                            owner: new DelegateAsyncDisposable(async () =>
                            {
                                if (Interlocked.Increment(ref heldCount) == heldCountTarget)
                                {
                                    allHeld.TrySetResult();
                                }

                                await releaseAll.Task.ConfigureAwait(false);
                            }),
                            attach: _ => throw new InvalidOperationException("held-queue-boom")
                        );
                    }

                    return new SessionHandlerScope();
                },
                default
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        var heldClients = new List<WebTransportSession>(heldCountTarget);
        try
        {
            var connectTasks = new Task<WebTransportSession>[heldCountTarget];
            for (var i = 0; i < heldCountTarget; i++)
            {
                connectTasks[i] = ConnectOpenAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                );
            }

            heldClients.AddRange(await Task.WhenAll(connectTasks).Bound().ConfigureAwait(false));
            await allHeld.Task.Bound().ConfigureAwait(false);

            Expect.That(
                host.QueuedSessions == 0,
                $"expected 0 queued sessions while {heldCountTarget} teardowns are held, got {host.QueuedSessions}"
            );

            var nextStatus = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            Expect.That(
                nextStatus == 200,
                $"expected 200 despite {heldCountTarget} held failed-start teardowns, got {nextStatus}"
            );
        }
        finally
        {
            releaseAll.TrySetResult();
            foreach (var client in heldClients)
            {
                await client.DisposeAsync().Bound().ConfigureAwait(false);
            }

            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task BlockedPredicate_NeverExceedsConnectWorkerBound()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        const int totalConnects = WebTransportSessionHost.ConnectWorkerCount + 4;
        var inFlight = 0;
        var maxInFlight = 0;
        var totalCalls = 0;
        var workersFull = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releasePredicate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var policy = OriginPolicyFakes.Predicate(_ =>
        {
            Interlocked.Increment(ref totalCalls);
            var current = Interlocked.Increment(ref inFlight);
            while (true)
            {
                var seen = Volatile.Read(ref maxInFlight);
                if (
                    current <= seen
                    || Interlocked.CompareExchange(ref maxInFlight, current, seen) == seen
                )
                {
                    break;
                }
            }

            if (current == WebTransportSessionHost.ConnectWorkerCount)
            {
                workersFull.TrySetResult();
            }

            try
            {
                releasePredicate.Task.GetAwaiter().GetResult();
                return true;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        });
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                    MaxHandshakesPerAddress = 0,
                },
                "desk/.well-known/desk",
                [],
                new SessionOptions { OriginPolicy = policy },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: totalConnects
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            var connects = new Task<int>[totalConnects];
            for (var i = 0; i < totalConnects; i++)
            {
                connects[i] = StatusAsync(listener.LocalEndPoint.Port, hash, "https://ok.example");
            }

            await workersFull.Task.Bound().ConfigureAwait(false);
            // Keep all 4 workers blocked briefly so the remaining 4 CONNECTs arrive and prove they
            // stay queued in the listener instead of exceeding ConnectWorkerCount.
            await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            Expect.That(
                Volatile.Read(ref totalCalls) == WebTransportSessionHost.ConnectWorkerCount,
                $"expected exactly {WebTransportSessionHost.ConnectWorkerCount} calls while workers are blocked, got {Volatile.Read(ref totalCalls)}"
            );
            releasePredicate.TrySetResult();

            var statuses = await Task.WhenAll(connects).Bound().ConfigureAwait(false);
            foreach (var status in statuses)
            {
                Expect.That(status == 200, $"expected 200, got {status}");
            }

            Expect.That(
                Volatile.Read(ref totalCalls) == totalConnects,
                $"expected {totalConnects} predicate calls, got {Volatile.Read(ref totalCalls)}"
            );
            Expect.That(
                Volatile.Read(ref maxInFlight) <= WebTransportSessionHost.ConnectWorkerCount,
                $"expected at most {WebTransportSessionHost.ConnectWorkerCount} concurrent predicate calls, got {Volatile.Read(ref maxInFlight)}"
            );
        }
        finally
        {
            releasePredicate.TrySetResult();
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task DisposeWhilePredicateHoldsAllowedConnect_RefusesWith503AndRecordsNoFault()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var probe = new AcceptFaultTelemetryProbe();
        var predicateEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releasePredicate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var policy = OriginPolicyFakes.Predicate(_ =>
        {
            predicateEntered.TrySetResult();
            releasePredicate.Task.GetAwaiter().GetResult();
            return true;
        });
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                [],
                new SessionOptions { OriginPolicy = policy },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            var connectTask = StatusAsync(listener.LocalEndPoint.Port, hash, "https://ok.example");
            await predicateEntered.Task.Bound().ConfigureAwait(false);

            var disposeTask = host.DisposeAsync().AsTask();
            releasePredicate.TrySetResult();

            var status = await connectTask.Bound().ConfigureAwait(false);
            Expect.That(status == 503, $"expected 503 when host stops during judge, got {status}");
            await disposeTask.Bound().ConfigureAwait(false);

            Expect.That(
                probe.FaultActivities.Count == 0 && probe.FaultMeasurements.Count == 0,
                $"expected 0 faults on clean stop refusal, got {probe.FaultActivities.Count} activities and {probe.FaultMeasurements.Count} measurements"
            );
        }
        finally
        {
            releasePredicate.TrySetResult();
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task HeldRefusals_DoNotBlockValidConnect()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var probe = new AcceptFaultTelemetryProbe();
        const int stalledCount = WebTransportSessionHost.ConnectWorkerCount;
        var entered = new TaskCompletionSource[stalledCount];
        var release = new TaskCompletionSource[stalledCount];
        for (var i = 0; i < stalledCount; i++)
        {
            entered[i] = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            release[i] = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
        }

        var policy = OriginPolicyFakes.Predicate(origin =>
        {
            if (origin == "https://app.example.com")
            {
                return true;
            }

            for (var i = 0; i < stalledCount; i++)
            {
                if (origin == $"https://denied-{i}.example")
                {
                    entered[i].TrySetResult();
                    release[i].Task.GetAwaiter().GetResult();
                    return false;
                }
            }

            return false;
        });
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                [],
                new SessionOptions { OriginPolicy = policy },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        var relays = new List<UdpRelay>(stalledCount);
        var rawClients = new List<RawH3Client>(stalledCount);
        try
        {
            // One connection and one UDP relay per stalled refusal, matching ConnectWorkerCount:
            // once each CONNECT enters the predicate, drop its client packets so the server's
            // RejectAsync blocks for 5 s in DisposeStreamAsync (no RESET_STREAM can reach the server).
            for (var i = 0; i < stalledCount; i++)
            {
                var relay = new UdpRelay(listener.LocalEndPoint);
                relays.Add(relay);
                var rawClient = await RawH3Client
                    .ConnectAsync(relay.EndPoint, hash)
                    .ConfigureAwait(false);
                rawClients.Add(rawClient);
                _ = await rawClient
                    .SendConnectWithoutFinAsync(
                        listener.LocalEndPoint.Port,
                        "/desk/.well-known/desk",
                        $"https://denied-{i}.example"
                    )
                    .ConfigureAwait(false);
                await entered[i].Task.Bound().ConfigureAwait(false);
                relay.DropClientPackets = true;
                release[i].TrySetResult();
            }

            var sw = Stopwatch.StartNew();
            var validStatus = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://app.example.com"
                )
                .ConfigureAwait(false);
            sw.Stop();
            Expect.That(
                validStatus == 200,
                $"expected 200 for valid CONNECT while {stalledCount} refusals are held, got {validStatus}"
            );
            Expect.That(
                sw.Elapsed < TimeSpan.FromSeconds(2),
                $"valid CONNECT took {sw.Elapsed.TotalMilliseconds:F0} ms while refusals were held"
            );

            // Prove the 4 refusals are genuinely still held in DisposeStreamAsync: once the valid
            // session ends, DisposeAsync must remain pending until the silent peers are released.
            await probe.FirstSessionActivityStopped.Bound().ConfigureAwait(false);
            var disposeTask = host.DisposeAsync().AsTask();
            var completedEarly = await CompletesWithin(disposeTask, TimeSpan.FromMilliseconds(200))
                .ConfigureAwait(false);
            Expect.That(
                !completedEarly,
                "DisposeAsync must still be waiting on the 4 held refusal teardowns"
            );

            foreach (var relay in relays)
            {
                relay.DropClientPackets = false;
            }

            foreach (var rawClient in rawClients)
            {
                await rawClient.DisposeAsync().Bound().ConfigureAwait(false);
            }

            rawClients.Clear();
            await disposeTask.Bound().ConfigureAwait(false);
        }
        finally
        {
            foreach (var gate in release)
            {
                gate.TrySetResult();
            }

            foreach (var relay in relays)
            {
                relay.DropClientPackets = false;
            }

            foreach (var rawClient in rawClients)
            {
                await rawClient.DisposeAsync().Bound().ConfigureAwait(false);
            }

            await host.DisposeAsync().Bound().ConfigureAwait(false);
            foreach (var relay in relays)
            {
                await relay.DisposeAsync().Bound().ConfigureAwait(false);
            }

            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task StopSendingAccepts_DoNotBlockValidConnect()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var probe = new AcceptFaultTelemetryProbe();
        using var peerAborts = new PeerReceiveAbortedProbe();
        const int stalledCount = WebTransportSessionHost.ConnectWorkerCount;
        var entered = new TaskCompletionSource[stalledCount];
        var release = new TaskCompletionSource[stalledCount];
        for (var i = 0; i < stalledCount; i++)
        {
            entered[i] = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            release[i] = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
        }

        var policy = OriginPolicyFakes.Predicate(origin =>
        {
            if (origin == "https://ok.example")
            {
                return true;
            }

            for (var i = 0; i < stalledCount; i++)
            {
                if (origin == $"https://stalled-{i}.example")
                {
                    entered[i].TrySetResult();
                    release[i].Task.GetAwaiter().GetResult();
                    return true;
                }
            }

            return false;
        });
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                [],
                new SessionOptions { OriginPolicy = policy },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: stalledCount + 4
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        var relays = new List<UdpRelay>(stalledCount);
        var rawClients = new List<RawH3Client>(stalledCount);
        try
        {
            // One connection and one UDP relay per stalled accept, matching ConnectWorkerCount:
            // send CONNECT, pause in the predicate and send STOP_SENDING. Each one is waited for
            // until the server reports that it processed it, before the next step. Then every relay
            // drops client packets and every predicate is released, so AcceptAsync fails writing 200
            // and blocks for 5 s in DisposeStreamAsync. Releasing one at a time would let an earlier
            // teardown reach its client, and the STOP_SENDING it causes would be counted here.
            for (var i = 0; i < stalledCount; i++)
            {
                var relay = new UdpRelay(listener.LocalEndPoint);
                relays.Add(relay);
                var rawClient = await RawH3Client
                    .ConnectAsync(relay.EndPoint, hash)
                    .ConfigureAwait(false);
                rawClients.Add(rawClient);
                var stream = await rawClient
                    .SendConnectWithoutFinAsync(
                        listener.LocalEndPoint.Port,
                        "/desk/.well-known/desk",
                        $"https://stalled-{i}.example"
                    )
                    .ConfigureAwait(false);
                await entered[i].Task.Bound().ConfigureAwait(false);
                stream.Abort(QuicAbortDirection.Read, 0x100);
                await peerAborts.WaitForProcessedAsync(i + 1).Bound().ConfigureAwait(false);
            }

            foreach (var relay in relays)
            {
                relay.DropClientPackets = true;
            }

            for (var i = 0; i < stalledCount; i++)
            {
                release[i].TrySetResult();
            }

            Expect.That(
                host.QueuedSessions == 0,
                $"expected 0 queued sessions when {stalledCount} accepts stalled on STOP_SENDING, got {host.QueuedSessions}"
            );

            var sw = Stopwatch.StartNew();
            var okStatus = await StatusAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            sw.Stop();
            Expect.That(
                okStatus == 200,
                $"expected 200 for valid CONNECT alongside {stalledCount} STOP_SENDING accepts, got {okStatus}"
            );
            Expect.That(
                sw.Elapsed < TimeSpan.FromSeconds(2),
                $"valid CONNECT took {sw.Elapsed.TotalMilliseconds:F0} ms while accepts were held by STOP_SENDING"
            );

            // Prove the 4 accepts are genuinely still held in DisposeStreamAsync: once the valid
            // session ends, at most the valid session itself may be queued (covering the 4th
            // stalled client as well), and DisposeAsync must remain pending until the silent peers
            // are released.
            await probe.FirstSessionActivityStopped.Bound().ConfigureAwait(false);
            Expect.That(
                host.QueuedSessions <= 1,
                $"expected at most 1 queued session (only the valid CONNECT), got {host.QueuedSessions}"
            );
            var disposeTask = host.DisposeAsync().AsTask();
            var completedEarly = await CompletesWithin(disposeTask, TimeSpan.FromMilliseconds(200))
                .ConfigureAwait(false);
            Expect.That(
                !completedEarly,
                "DisposeAsync must still be waiting on the 4 held STOP_SENDING accept teardowns"
            );

            foreach (var relay in relays)
            {
                relay.DropClientPackets = false;
            }

            foreach (var rawClient in rawClients)
            {
                await rawClient.DisposeAsync().Bound().ConfigureAwait(false);
            }

            rawClients.Clear();
            await disposeTask.Bound().ConfigureAwait(false);
        }
        finally
        {
            foreach (var gate in release)
            {
                gate.TrySetResult();
            }

            foreach (var relay in relays)
            {
                relay.DropClientPackets = false;
            }

            foreach (var rawClient in rawClients)
            {
                await rawClient.DisposeAsync().Bound().ConfigureAwait(false);
            }

            await host.DisposeAsync().Bound().ConfigureAwait(false);
            foreach (var relay in relays)
            {
                await relay.DisposeAsync().Bound().ConfigureAwait(false);
            }

            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task DisposeAsync_DisposesAllSessionsEvenWhenOwnersThrow()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        var owner1Disposals = 0;
        var owner2Disposals = 0;
        var scopeCount = 0;
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                ["https://ok.example"],
                new SessionOptions(),
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4,
                () =>
                {
                    var index = Interlocked.Increment(ref scopeCount);
                    return new SessionHandlerScope(
                        owner: new DelegateAsyncDisposable(() =>
                        {
                            if (index == 1)
                            {
                                Interlocked.Increment(ref owner1Disposals);
                                throw new InvalidOperationException("owner-1-dispose-boom");
                            }

                            Interlocked.Increment(ref owner2Disposals);
                            throw new InvalidOperationException("owner-2-dispose-boom");
                        })
                    );
                },
                default
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            await using var accepted = host.AcceptAsync().GetAsyncEnumerator();
            await using var client1 = await ConnectOpenAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            Expect.That(
                await accepted.MoveNextAsync().AsTask().Bound().ConfigureAwait(false),
                "expected first accepted session"
            );
            await using var client2 = await ConnectOpenAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            Expect.That(
                await accepted.MoveNextAsync().AsTask().Bound().ConfigureAwait(false),
                "expected second accepted session"
            );

            AggregateException? caught = null;
            try
            {
                await host.DisposeAsync().Bound().ConfigureAwait(false);
            }
            catch (AggregateException ex)
            {
                caught = ex;
            }

            Expect.That(
                caught is not null && caught.InnerExceptions.Count == 2,
                $"expected AggregateException with 2 failures, got {caught?.InnerExceptions.Count}"
            );
            await client1.Closed.Bound().ConfigureAwait(false);
            await client2.Closed.Bound().ConfigureAwait(false);
            Expect.That(
                Volatile.Read(ref owner1Disposals) == 1,
                $"expected owner 1 disposed once, got {Volatile.Read(ref owner1Disposals)}"
            );
            Expect.That(
                Volatile.Read(ref owner2Disposals) == 1,
                $"expected owner 2 disposed once, got {Volatile.Read(ref owner2Disposals)}"
            );
        }
        finally
        {
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ThrowingActivityStoppedListener_StillClosesClientSessionOnDispose()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        using var throwingStopped = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SessionTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "opentransport.session")
                {
                    throw new InvalidOperationException("session-activity-stopped-boom");
                }
            },
        };
        ActivitySource.AddActivityListener(throwingStopped);

        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                },
                "desk/.well-known/desk",
                ["https://ok.example"],
                new SessionOptions(),
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            await using var accepted = host.AcceptAsync().GetAsyncEnumerator();
            await using var client = await ConnectOpenAsync(
                    listener.LocalEndPoint.Port,
                    hash,
                    "https://ok.example"
                )
                .ConfigureAwait(false);
            Expect.That(
                await accepted.MoveNextAsync().AsTask().Bound().ConfigureAwait(false),
                "expected accepted session"
            );

            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await client.Closed.Bound().ConfigureAwait(false);
        }
        finally
        {
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ListedOriginIsAccepted_LookAlikesAndApexAreRefused()
    {
        // The application's ASP.NET CORS policy is the list, through the policy AddOpenTransportCors registers.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://app.example.com"))
        );
        services.AddOpenTransportCors();
        await using var provider = services.BuildServiceProvider();
        var realPolicy = provider.GetRequiredService<IOpenTransportOriginPolicy>();

        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        var listenerOptions = new WebTransportListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ServerCertificate = certificate,
        };
        var host = await WebTransportSessionHost
            .ListenAsync(
                listenerOptions,
                "desk/.well-known/desk",
                [],
                new SessionOptions { OriginPolicy = realPolicy },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            Expect.That(
                await StatusAsync(listener.LocalEndPoint.Port, hash, "https://app.example.com")
                    .ConfigureAwait(false) == 200,
                "expected 200 for allowed subdomain"
            );

            foreach (
                var refused in new[]
                {
                    "https://example.com",
                    "https://evil-example.com",
                    "https://app.example.com.evil.example",
                    "https://APP.example.com",
                    "http://app.example.com",
                    "null",
                }
            )
            {
                var status = await StatusAsync(listener.LocalEndPoint.Port, hash, refused)
                    .ConfigureAwait(false);
                Expect.That(status == 403, $"expected 403 for {refused}, got {status}");
            }
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            await listener.DisposeAsync().ConfigureAwait(false);
        }
    }

    // An origin check that answers only when released. Its ValueTask is incomplete while it is held, so the request
    // waits (design section 4), unlike BlockedPredicate, which blocks a worker.
    private sealed class HeldOriginPolicy(Task release, Action onCall) : IOpenTransportOriginPolicy
    {
        public async ValueTask<bool> IsAllowedAsync(
            SessionConnectRequest request,
            CancellationToken cancellationToken
        )
        {
            onCall();
            await release.WaitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    // Design section 5, on the shared origin policy: a listed origin is admitted, anything else is refused with 403, and
    // no Origin is never refused for it. The canonical-form rules live in the one shared source (AspNetCore tests).
    private static async Task<int> StatusWithPolicyAsync(
        IOpenTransportOriginPolicy policy,
        string? origin
    )
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                    MaxHandshakesPerAddress = 0,
                },
                "desk/.well-known/desk",
                [],
                new SessionOptions { OriginPolicy = policy },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: 4
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            return await StatusAsync(listener.LocalEndPoint.Port, hash, origin)
                .Bound()
                .ConfigureAwait(false);
        }
        finally
        {
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    [Test]
    [Arguments(null, 200)]
    [Arguments("", 403)]
    [Arguments("null", 403)]
    [Arguments("https://APP.example", 403)]
    [Arguments("https://app.example:443", 403)]
    [Arguments("capacitor://localhost", 403)]
    [Arguments("https://app.example", 200)]
    public async Task Section5Table_OverTheOneListOnWebTransport(string? origin, int expected)
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddOpenTransportCors(
            (_, policy, _) =>
            {
                policy.WithOrigins("https://app.example");
                return ValueTask.CompletedTask;
            }
        );
        await using var root = services.BuildServiceProvider();
        var policy =
            Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<IOpenTransportOriginPolicy>(
                root
            );
        var status = await StatusWithPolicyAsync(policy, origin).ConfigureAwait(false);
        Expect.That(
            status == expected,
            $"origin '{origin ?? "(none)"}': expected {expected}, got {status}"
        );
    }

    // design section 4: 128 requests may wait for the origin; the 129th is answered 503 while they wait, and no slot leaks.
    [Test]
    public async Task StuckLoad_AtMost128PolicyCallsStart_The129thIs503_AndNoSlotLeaks()
    {
        using var certificate = LoopbackCertificate.Create();
        var hash = SHA256.HashData(certificate.RawData);
        const int waiting = 128;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allJudged = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var judged = 0;
        var policy = new HeldOriginPolicy(
            release.Task,
            () =>
            {
                if (Interlocked.Increment(ref judged) == waiting)
                {
                    allJudged.TrySetResult();
                }
            }
        );
        var host = await WebTransportSessionHost
            .ListenAsync(
                new WebTransportListenerOptions
                {
                    ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                    ServerCertificate = certificate,
                    MaxHandshakesPerAddress = 0,
                },
                "desk/.well-known/desk",
                [],
                new SessionOptions { OriginPolicy = policy },
                new FixtureValidator(),
                new DeskCatalog(),
                maxSessions: waiting
            )
            .Bound()
            .ConfigureAwait(false);
        var listener = host.Listener;
        try
        {
            var connects = new Task<int>[waiting + 1];
            for (var i = 0; i < connects.Length; i++)
            {
                connects[i] = StatusAsync(listener.LocalEndPoint.Port, hash, "https://ok.example");
            }

            await allJudged.Task.Bound().ConfigureAwait(false);
            // While all 128 waiters are held, the only request that can complete is the overflow, answered 503 at the origin.
            var firstDone = await Task.WhenAny(connects).Bound().ConfigureAwait(false);
            var first = await firstDone.ConfigureAwait(false);
            Expect.That(
                first == 503,
                $"expected the overflow request to get 503 while waiting, got {first}"
            );
            Expect.That(
                connects.Count(static connect => connect.IsCompleted) == 1,
                "the 128 waiters must still be held for the origin"
            );
            // The overflow is refused before the origin policy is asked: only the 128 places ever start a policy call.
            Expect.That(
                Volatile.Read(ref judged) == waiting,
                $"the policy must be called {waiting} times, got {Volatile.Read(ref judged)}"
            );

            release.TrySetResult();
            var statuses = await Task.WhenAll(connects).Bound().ConfigureAwait(false);
            Expect.That(
                statuses.All(static status => status is 200 or 503),
                "every waiter must get 200 or a queue 503 once released, got "
                    + string.Join(",", statuses)
            );

            // Take every admitted session out of the accept queue, so its slot is released (OT-SES-005).
            var admitted = statuses.Count(static status => status == 200);
            await using var accepted = host.AcceptAsync().GetAsyncEnumerator();
            for (var i = 0; i < admitted; i++)
            {
                Expect.That(
                    await accepted.MoveNextAsync().Bound(),
                    "an admitted session must be queued"
                );
                await accepted.Current.DisposeAsync().ConfigureAwait(false);
            }

            var after = await StatusAsync(listener.LocalEndPoint.Port, hash, "https://ok.example")
                .Bound()
                .ConfigureAwait(false);
            Expect.That(after == 200, $"expected 200 after the stuck load, got {after}");
        }
        finally
        {
            release.TrySetResult();
            await host.DisposeAsync().Bound().ConfigureAwait(false);
            await listener.DisposeAsync().Bound().ConfigureAwait(false);
        }
    }

    private static async Task<int> StatusAsync(int port, byte[] hash, string? origin)
    {
        var options = new WebTransportClientOptions();
        options.ServerCertificateHashes.Add(hash);
        options.Protocols.Add(ProtocolTokens.MessagePack);
        if (origin is not null)
        {
            options.Headers.Add(new KeyValuePair<string, string>("origin", origin));
        }

        var target = new Uri($"https://127.0.0.1:{port}/desk/.well-known/desk");
        try
        {
            var session = await WebTransportSession
                .ConnectAsync(target, options)
                .Bound()
                .ConfigureAwait(false);
            await session.DisposeAsync().Bound().ConfigureAwait(false);
            return 200;
        }
        catch (WebTransportException ex)
        {
            return ex.StatusCode
                ?? throw new InvalidOperationException(
                    $"CONNECT with Origin '{origin}' failed without a status: {ex.Message}",
                    ex
                );
        }
    }

    private static void ExpectArgumentException(Action action, string label)
    {
        var threw = false;
        try
        {
            action();
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        Expect.That(threw, $"expected ArgumentException for {label}");
    }

    private static async Task ExpectArgumentExceptionAsync(Func<Task> action, string label)
    {
        var threw = false;
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            threw = true;
        }

        Expect.That(threw, $"expected ArgumentException for {label}");
    }

    private static async Task<WebTransportSession> ConnectOpenAsync(
        int port,
        byte[] hash,
        string origin
    )
    {
        var options = new WebTransportClientOptions();
        options.ServerCertificateHashes.Add(hash);
        options.Protocols.Add(ProtocolTokens.MessagePack);
        options.Headers.Add(new KeyValuePair<string, string>("origin", origin));

        var target = new Uri($"https://127.0.0.1:{port}/desk/.well-known/desk");
        return await WebTransportSession
            .ConnectAsync(target, options)
            .Bound()
            .ConfigureAwait(false);
    }

    private static async Task ConnectExpectingServerCloseAsync(int port, byte[] hash, string origin)
    {
        WebTransportSession? session = null;
        try
        {
            session = await ConnectOpenAsync(port, hash, origin).ConfigureAwait(false);
            await session.Closed.Bound().ConfigureAwait(false);
        }
        catch (WebTransportException)
        {
            // The host closed the session before ConnectAsync returned.
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync().Bound().ConfigureAwait(false);
            }
        }
    }

    private static void AssertFaultTelemetry(
        AcceptFaultTelemetryProbe probe,
        Activity activity,
        string expectedStage,
        string expectedMessage
    )
    {
        AssertFaultActivity(activity, expectedStage, expectedMessage);

        var faults = probe.FaultMeasurements;
        Expect.That(faults.Count == 1, $"expected 1 fault measurement, got {faults.Count}");
        var measurement = faults[0];
        Expect.That(measurement.Unit == "{fault}", $"unit {measurement.Unit}");
        Expect.That(measurement.Value == 1, $"value {measurement.Value}");
        Expect.That(measurement.Transport == "webtransport", $"transport {measurement.Transport}");
        Expect.That(measurement.HttpVersion == "3", $"http.version {measurement.HttpVersion}");
        Expect.That(measurement.Stage == expectedStage, $"fault.stage {measurement.Stage}");
    }

    private static void AssertFaultActivity(
        Activity activity,
        string expectedStage,
        string expectedMessage
    )
    {
        Expect.That(
            activity.OperationName == "opentransport.session.accept_fault",
            activity.OperationName
        );
        Expect.That(activity.Status == ActivityStatusCode.Error, $"status {activity.Status}");
        Expect.That(
            (string?)activity.GetTagItem("transport") == "webtransport",
            $"transport {activity.GetTagItem("transport")}"
        );
        Expect.That(
            (string?)activity.GetTagItem("http.version") == "3",
            $"http.version {activity.GetTagItem("http.version")}"
        );
        Expect.That(
            (string?)activity.GetTagItem("fault.stage") == expectedStage,
            $"fault.stage {activity.GetTagItem("fault.stage")}"
        );
        var hasMessage = false;
        foreach (var ev in activity.Events)
        {
            if (ev.Name == "exception")
            {
                foreach (var tag in ev.Tags)
                {
                    if (tag.Key == "exception.message" && tag.Value as string == expectedMessage)
                    {
                        hasMessage = true;
                    }
                }
            }
        }

        Expect.That(hasMessage, $"expected exception event '{expectedMessage}'");
    }

    private sealed class DelegateAsyncDisposable(Func<ValueTask> onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => onDispose();
    }

    private sealed class RawH3Client : IAsyncDisposable
    {
        // HTTP/3 control stream preface (0x00) + SETTINGS frame enabling Extended CONNECT,
        // H3 datagrams, and Draft 13 WebTransport (SETTINGS_WT_MAX_SESSIONS = 1).
        private static readonly byte[] ControlSettingsFrame =
        [
            0x00,
            0x04,
            0x09,
            0x08,
            0x01,
            0x33,
            0x01,
            0x94,
            0xE9,
            0xCD,
            0x29,
            0x01,
        ];

        private readonly QuicConnection _connection;
        private readonly QuicStream _control;
        private readonly List<QuicStream> _connectStreams = [];

        private RawH3Client(QuicConnection connection, QuicStream control)
        {
            _connection = connection;
            _control = control;
        }

        [SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification = "Ownership transfers to the returned RawH3Client; catch disposes on failure."
        )]
        internal static async Task<RawH3Client> ConnectAsync(
            IPEndPoint endPoint,
            byte[] expectedCertHash
        )
        {
            var connection = await QuicConnection
                .ConnectAsync(
                    new QuicClientConnectionOptions
                    {
                        RemoteEndPoint = endPoint,
                        DefaultCloseErrorCode = 0x100,
                        DefaultStreamErrorCode = 0x100,
                        MaxInboundBidirectionalStreams = 16,
                        MaxInboundUnidirectionalStreams = 16,
                        DatagramReceiveEnabled = true,
                        ClientAuthenticationOptions = new SslClientAuthenticationOptions
                        {
                            ApplicationProtocols = [SslApplicationProtocol.Http3],
                            TargetHost = "127.0.0.1",
                            RemoteCertificateValidationCallback = (_, cert, _, _) =>
                                cert is not null
                                && CryptographicOperations.FixedTimeEquals(
                                    SHA256.HashData(cert.GetRawCertData()),
                                    expectedCertHash
                                ),
                        },
                    },
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            QuicStream? control = null;
            try
            {
                control = await connection
                    .OpenOutboundStreamAsync(QuicStreamType.Unidirectional, CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
                await control
                    .WriteAsync(ControlSettingsFrame, completeWrites: false, CancellationToken.None)
                    .Bound()
                    .ConfigureAwait(false);
                return new RawH3Client(connection, control);
            }
            catch
            {
                if (control is not null)
                {
                    await control.DisposeAsync().ConfigureAwait(false);
                }

                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        internal async Task<QuicStream> SendConnectWithoutFinAsync(
            int port,
            string path,
            string origin
        )
        {
            var stream = await _connection
                .OpenOutboundStreamAsync(QuicStreamType.Bidirectional, CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            _connectStreams.Add(stream);
            await stream
                .WriteAsync(
                    BuildConnectHeadersFrame(port, path, origin),
                    completeWrites: false,
                    CancellationToken.None
                )
                .Bound()
                .ConfigureAwait(false);
            return stream;
        }

        public async ValueTask DisposeAsync()
        {
            for (var i = _connectStreams.Count - 1; i >= 0; i--)
            {
                await _connectStreams[i].DisposeAsync().ConfigureAwait(false);
            }

            await _control.DisposeAsync().ConfigureAwait(false);
            await _connection.DisposeAsync().ConfigureAwait(false);
        }

        private static byte[] BuildConnectHeadersFrame(int port, string path, string origin)
        {
            var payload = new List<byte> { 0x00, 0x00 };
            AppendLiteralHeader(payload, ":method", "CONNECT");
            AppendLiteralHeader(payload, ":protocol", "webtransport");
            AppendLiteralHeader(payload, ":scheme", "https");
            AppendLiteralHeader(
                payload,
                ":authority",
                "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)
            );
            AppendLiteralHeader(payload, ":path", path);
            AppendLiteralHeader(payload, "origin", origin);
            AppendLiteralHeader(
                payload,
                "wt-available-protocols",
                $"\"{ProtocolTokens.MessagePack}\""
            );

            var frame = new List<byte>(2 + payload.Count) { 0x01 };
            WriteQuicVarint(frame, payload.Count);
            frame.AddRange(payload);
            return [.. frame];
        }

        private static void AppendLiteralHeader(List<byte> target, string name, string value)
        {
            var nameBytes = Encoding.ASCII.GetBytes(name);
            var valueBytes = Encoding.ASCII.GetBytes(value);
            if (nameBytes.Length < 7)
            {
                target.Add((byte)(0x20 | nameBytes.Length));
            }
            else
            {
                target.Add(0x27);
                WriteQpackIntContinuation(target, nameBytes.Length - 7);
            }

            target.AddRange(nameBytes);
            if (valueBytes.Length < 127)
            {
                target.Add((byte)valueBytes.Length);
            }
            else
            {
                target.Add(0x7F);
                WriteQpackIntContinuation(target, valueBytes.Length - 127);
            }

            target.AddRange(valueBytes);
        }

        private static void WriteQpackIntContinuation(List<byte> target, int remaining)
        {
            while (remaining >= 128)
            {
                target.Add((byte)((remaining & 0x7F) | 0x80));
                remaining >>= 7;
            }

            target.Add((byte)remaining);
        }

        private static void WriteQuicVarint(List<byte> target, long value)
        {
            if (value < 64)
            {
                target.Add((byte)value);
            }
            else if (value < 16_384)
            {
                target.Add((byte)(0x40 | (value >> 8)));
                target.Add((byte)(value & 0xFF));
            }
            else
            {
                target.Add((byte)(0x80 | (value >> 24)));
                target.Add((byte)((value >> 16) & 0xFF));
                target.Add((byte)((value >> 8) & 0xFF));
                target.Add((byte)(value & 0xFF));
            }
        }
    }

    // Counts the STOP_SENDING frames the server has processed. msquic raises PEER_RECEIVE_ABORTED inline when
    // it processes one, and the QUIC layer traces each stream event with its type name. So a count of n means
    // the server has processed n of them, and no ordering is inferred from a later packet.
    // The trace names the server-side stream, which WebTransportSessionHost creates and the test has no handle on,
    // so the count cannot be scoped to this test's stream. It is process-wide and exact only because every test of
    // this project that can raise the event is in the "session-webtransport" NotInParallel group, so none runs
    // alongside this test. The trace text is pinned by OpenTransport.Quic (PeerReceiveAbortedIsTraced) at the
    // commit this project pins.
    private sealed class PeerReceiveAbortedProbe : EventListener
    {
        private const string SourceName = "Private.InternalDiagnostics.OpenTransport.Quic";
        private const string Marker = "Received event PEER_RECEIVE_ABORTED";
        private readonly object _gate = new();
        private readonly List<(int Target, TaskCompletionSource Done)> _waiters = [];
        private int _processed;

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == SourceName)
            {
                EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventSource.Name == SourceName && Mentions(eventData))
            {
                Record();
            }
        }

        // The Quic trace writes its text as a string payload item; the event has no message template, so Message is null.
        private static bool Mentions(EventWrittenEventArgs eventData)
        {
            if (eventData.Payload is null)
            {
                return false;
            }

            foreach (var item in eventData.Payload)
            {
                if (item is string text && text.Contains(Marker, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        // Completes once the server has processed at least count STOP_SENDING frames.
        internal Task WaitForProcessedAsync(int count)
        {
            lock (_gate)
            {
                if (_processed >= count)
                {
                    return Task.CompletedTask;
                }

                var done = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                _waiters.Add((count, done));
                return done.Task;
            }
        }

        private void Record()
        {
            lock (_gate)
            {
                _processed++;
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].Target <= _processed)
                    {
                        _waiters[i].Done.TrySetResult();
                        _waiters.RemoveAt(i);
                    }
                }
            }
        }
    }

    private sealed class AcceptFaultTelemetryProbe : IDisposable
    {
        private readonly ActivityListener _activities;
        private readonly MeterListener _meters;
        private readonly List<Activity> _faultActivities = [];
        private readonly List<FaultMeasurement> _measurements = [];
        private readonly TaskCompletionSource<Activity> _firstFault = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource<Activity> _firstSessionStopped = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal AcceptFaultTelemetryProbe()
        {
            _activities = new ActivityListener
            {
                ShouldListenTo = source => source.Name == SessionTelemetry.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.OperationName == "opentransport.session.accept_fault")
                    {
                        lock (_faultActivities)
                        {
                            _faultActivities.Add(activity);
                        }

                        _firstFault.TrySetResult(activity);
                    }
                    else if (activity.OperationName == "opentransport.session")
                    {
                        _firstSessionStopped.TrySetResult(activity);
                    }
                },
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
                    if (instrument.Name != "opentransport.session.accept_faults")
                    {
                        return;
                    }

                    string? transport = null;
                    string? httpVersion = null;
                    string? stage = null;
                    foreach (var tag in tags)
                    {
                        if (tag.Key == "transport")
                        {
                            transport = tag.Value as string;
                        }
                        else if (tag.Key == "http.version")
                        {
                            httpVersion = tag.Value as string;
                        }
                        else if (tag.Key == "fault.stage")
                        {
                            stage = tag.Value as string;
                        }
                    }

                    lock (_measurements)
                    {
                        _measurements.Add(
                            new FaultMeasurement(
                                instrument.Unit ?? "",
                                value,
                                transport,
                                httpVersion,
                                stage
                            )
                        );
                    }
                }
            );
            _meters.Start();
        }

        internal Task<Activity> FirstFaultActivity => _firstFault.Task;

        internal Task<Activity> FirstSessionActivityStopped => _firstSessionStopped.Task;

        internal IReadOnlyList<Activity> FaultActivities
        {
            get
            {
                lock (_faultActivities)
                {
                    return [.. _faultActivities];
                }
            }
        }

        internal IReadOnlyList<FaultMeasurement> FaultMeasurements
        {
            get
            {
                lock (_measurements)
                {
                    return [.. _measurements];
                }
            }
        }

        public void Dispose()
        {
            _meters.Dispose();
            _activities.Dispose();
        }
    }

    private sealed record FaultMeasurement(
        string Unit,
        long Value,
        string? Transport,
        string? HttpVersion,
        string? Stage
    );

    [Test]
    public async Task CompletesWithin_PropagatesAFaultOfTheTask()
    {
        // A teardown that throws TimeoutException has faulted: it is not a task that is still running.
        var teardown = Task.FromException(new TimeoutException("teardown timed out"));
        var threw = false;
        try
        {
            _ = await CompletesWithin(teardown, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            threw = true;
        }

        Expect.That(
            threw,
            "a TimeoutException from the task must propagate, not read as not completed"
        );
    }

    // True when the task completes within the window. A fault of the task, including a TimeoutException
    // thrown by a teardown, propagates: it is never reported as not completed.
    private static async Task<bool> CompletesWithin(Task task, TimeSpan window)
    {
        using var deadline = new CancellationTokenSource(window);
        var winner = await Task.WhenAny(task, Task.Delay(Timeout.Infinite, deadline.Token))
            .ConfigureAwait(false);
        if (winner != task)
        {
            return false;
        }

        await task.ConfigureAwait(false);
        return true;
    }
}
