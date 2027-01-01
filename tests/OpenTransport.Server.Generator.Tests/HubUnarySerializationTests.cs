// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class HubUnarySerializationTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public async Task SequentialUnaryCallsTrue_SerializesParallelUnaryCallsAndValidators_AndReleasesOnException()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record WorkRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class GateProbe
            {
                private static int _active;
                private static int _maxActive;
                private static int _validatorOverlaps;
                public static TaskCompletionSource<bool> FirstEntered { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> ReleaseFirst { get; private set; } = NewTcs();
                public static bool ThrowOnFirst { get; set; }

                public static int MaxActive => Volatile.Read(ref _maxActive);

                public static int ValidatorOverlaps => Volatile.Read(ref _validatorOverlaps);

                public static void Reset()
                {
                    Volatile.Write(ref _active, 0);
                    Volatile.Write(ref _maxActive, 0);
                    Volatile.Write(ref _validatorOverlaps, 0);
                    FirstEntered = NewTcs();
                    ReleaseFirst = NewTcs();
                    ThrowOnFirst = false;
                }

                public static void RecordValidatorCheck()
                {
                    if (Volatile.Read(ref _active) > 0)
                    {
                        Interlocked.Increment(ref _validatorOverlaps);
                    }
                }

                public static void Enter()
                {
                    var now = Interlocked.Increment(ref _active);
                    while (true)
                    {
                        var observed = Volatile.Read(ref _maxActive);
                        if (now <= observed || Interlocked.CompareExchange(ref _maxActive, now, observed) == observed)
                        {
                            break;
                        }
                    }
                }

                public static void Exit() => Interlocked.Decrement(ref _active);

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public sealed class WorkRequestValidator : IRequestValidator<WorkRequest>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    WorkRequest request,
                    CancellationToken cancellationToken
                )
                {
                    GateProbe.RecordValidatorCheck();
                    return ValueTask.FromResult<IReadOnlyList<ProblemError>?>(null);
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    GateProbe.Enter();
                    try
                    {
                        if (request.Tag == "first")
                        {
                            GateProbe.FirstEntered.TrySetResult(true);
                            await GateProbe.ReleaseFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                            if (GateProbe.ThrowOnFirst)
                            {
                                throw new InvalidOperationException("boom");
                            }
                        }

                        return new Ack { Message = "done:" + request.Tag };
                    }
                    finally
                    {
                        GateProbe.Exit();
                    }
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.GateProbe")!;

        foreach (var throwOnFirst in new[] { false, true })
        {
            probe.GetMethod("Reset")!.Invoke(null, null);
            probe.GetProperty("ThrowOnFirst")!.SetValue(null, throwOnFirst);

            var services = new ServiceCollection();
            InvokeAddDemo(assembly, services);
            services.AddScoped(
                typeof(IRequestValidator<>).MakeGenericType(assembly.GetType("Demo.WorkRequest")!),
                assembly.GetType("Demo.WorkRequestValidator")!
            );
            var provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
            await using var providerLifetime = provider.ConfigureAwait(false);

            var catalog = (IOperationCatalog)
                Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
            var scope = CreateDiScope(assembly, "Demo.DemoBindings", provider);
            await using var scopeLifetime = scope.ConfigureAwait(false);

            var secondEnteredHandler = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.Json
            );
            var trackingHandler = new TrackingHandler(
                scope.Handler!,
                targetCall: 2,
                targetEntered: secondEnteredHandler,
                targetFinished: null
            );
            var server = new SessionServer(
                pair.Server,
                new SessionOptions(),
                new TestUserValidator(),
                catalog,
                trackingHandler,
                scope.RecordHubs
            );
            await using var serverLifetime = server.ConfigureAwait(false);
            server.Start();

            var client = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                static (_, _) => new ValueTask<string?>("u1")
            );
            await using var clientLifetime = client.ConfigureAwait(false);
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            var firstEntered =
                (TaskCompletionSource<bool>)probe.GetProperty("FirstEntered")!.GetValue(null)!;
            var releaseFirst =
                (TaskCompletionSource<bool>)probe.GetProperty("ReleaseFirst")!.GetValue(null)!;

            var call1 = CallFrameAsync(client, "api/work/run", """{"tag":"first"}""");
            await firstEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

            var call2 = CallFrameAsync(client, "api/work/run", """{"tag":"second"}""");
            await secondEnteredHandler.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(!call2.IsCompleted, "call2 must wait while call1 holds the gate");
            Expect.That(
                (int)probe.GetProperty("MaxActive")!.GetValue(null)! == 1,
                "max concurrent unary handlers must remain 1"
            );
            Expect.That(
                (int)probe.GetProperty("ValidatorOverlaps")!.GetValue(null)! == 0,
                "validator must not overlap active unary handler"
            );

            releaseFirst.TrySetResult(true);
            var frame1 = await call1.WaitAsync(Wait).ConfigureAwait(false);
            var frame2 = await call2.WaitAsync(Wait).ConfigureAwait(false);

            if (throwOnFirst)
            {
                Expect.That(
                    frame1.Type == FrameType.Problem,
                    $"expected PROBLEM for throwing call1, got {frame1.Type}"
                );
            }
            else
            {
                Expect.That(
                    frame1.Type == FrameType.Message
                        && Encoding
                            .UTF8.GetString(frame1.Payload.Span)
                            .Contains("\"done:first\"", StringComparison.Ordinal),
                    "call1 should succeed"
                );
            }

            Expect.That(
                frame2.Type == FrameType.Message
                    && Encoding
                        .UTF8.GetString(frame2.Payload.Span)
                        .Contains("\"done:second\"", StringComparison.Ordinal),
                "call2 should run after call1 releases the gate"
            );
            Expect.That(
                (int)probe.GetProperty("MaxActive")!.GetValue(null)! == 1,
                "parallel unary calls must never overlap"
            );
            Expect.That(
                (int)probe.GetProperty("ValidatorOverlaps")!.GetValue(null)! == 0,
                "validator must never overlap unary handler"
            );
        }
    }

    [Test]
    public async Task SequentialUnaryCallsTrue_CancellationWhileQueued_ExitsPromptlyWithoutRunningHandler()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record WorkRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class CancelProbe
            {
                public static TaskCompletionSource<bool> FirstEntered { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> ReleaseFirst { get; private set; } = NewTcs();
                public static int SecondEntered;

                public static void Reset()
                {
                    FirstEntered = NewTcs();
                    ReleaseFirst = NewTcs();
                    Volatile.Write(ref SecondEntered, 0);
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    if (request.Tag == "first")
                    {
                        CancelProbe.FirstEntered.TrySetResult(true);
                        await CancelProbe.ReleaseFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else if (request.Tag == "second")
                    {
                        Interlocked.Increment(ref CancelProbe.SecondEntered);
                    }

                    return new Ack { Message = "done:" + request.Tag };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.CancelProbe")!;
        probe.GetMethod("Reset")!.Invoke(null, null);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var hub = Activator.CreateInstance(assembly.GetType("Demo.WorkHub")!)!;
        var innerDispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);

        var secondEnteredHandler = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondHandleFinished = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var trackingHandler = new TrackingHandler(
            innerDispatcher,
            targetCall: 2,
            targetEntered: secondEnteredHandler,
            targetFinished: secondHandleFinished
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            trackingHandler
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var firstEntered =
            (TaskCompletionSource<bool>)probe.GetProperty("FirstEntered")!.GetValue(null)!;
        var releaseFirst =
            (TaskCompletionSource<bool>)probe.GetProperty("ReleaseFirst")!.GetValue(null)!;

        var call1 = CallFrameAsync(client, "api/work/run", """{"tag":"first"}""");
        await firstEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Queue call2, wait for it to enter HandleAsync, then cancel it while call1 holds the gate.
        var stream2 = await OpenAndSendUnaryAsync(client, "api/work/run", """{"tag":"second"}""")
            .ConfigureAwait(false);
        await secondEnteredHandler.Task.WaitAsync(Wait).ConfigureAwait(false);
        await stream2
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);

        // Prove call2's HandleAsync exited promptly WHILE call1 still holds the gate.
        await secondHandleFinished.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Now release call1 and verify call2 never ran its handler and call3 completes normally.
        releaseFirst.TrySetResult(true);
        var frame1 = await call1.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame1.Type == FrameType.Message, "call1 must succeed");
        Expect.That(
            (int)probe.GetField("SecondEntered")!.GetValue(null)! == 0,
            "canceled call2 must never enter the handler"
        );

        var frame3 = await CallFrameAsync(client, "api/work/run", """{"tag":"third"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            frame3.Type == FrameType.Message
                && Encoding
                    .UTF8.GetString(frame3.Payload.Span)
                    .Contains("\"done:third\"", StringComparison.Ordinal),
            "call3 must complete without stalling after queued call2 canceled"
        );
    }

    [Test]
    public async Task SequentialUnaryCallsTrue_QueuedLargeRequestsStayChargedToSessionByteBudget()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record BigRequest
            {
                [DataMember]
                public required string Payload { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class BudgetProbe
            {
                public static TaskCompletionSource<bool> FirstEntered { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> ReleaseFirst { get; private set; } = NewTcs();

                public static void Reset()
                {
                    FirstEntered = NewTcs();
                    ReleaseFirst = NewTcs();
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Store", "store", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> StoreAsync(BigRequest request, CancellationToken cancellationToken)
                {
                    if (request.Payload == "hold")
                    {
                        BudgetProbe.FirstEntered.TrySetResult(true);
                        await BudgetProbe.ReleaseFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    return new Ack { Message = "ok" };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.BudgetProbe")!;
        probe.GetMethod("Reset")!.Invoke(null, null);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var hub = Activator.CreateInstance(assembly.GetType("Demo.WorkHub")!)!;
        var dispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            dispatcher
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var firstEntered =
            (TaskCompletionSource<bool>)probe.GetProperty("FirstEntered")!.GetValue(null)!;
        var releaseFirst =
            (TaskCompletionSource<bool>)probe.GetProperty("ReleaseFirst")!.GetValue(null)!;

        // Hold the unary gate with call 1.
        _ = CallFrameAsync(client, "api/work/store", """{"payload":"hold"}""");
        await firstEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Queue 5 x ~3.5 MiB requests (~17.5 MiB > 16 MiB SessionBufferedBytes).
        // Because the gate is acquired before DecodeRequest releases the charge, the session must close overloaded.
        var bigJson = "{\"payload\":\"" + new string('a', 3_500_000) + "\"}";
        for (var i = 0; i < 5 && pair.Server.CloseCode is null; i++)
        {
            try
            {
                _ = await OpenAndSendUnaryAsync(client, "api/work/store", bigJson)
                    .ConfigureAwait(false);
            }
            catch (SessionClosedException)
            {
                break;
            }
            catch (OperationCanceledException) when (pair.Server.CloseCode is not null)
            {
                break;
            }
        }

        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        releaseFirst.TrySetResult(true);
        Expect.That(
            pair.Server.CloseCode == SessionCloseCode.Overloaded,
            $"expected Overloaded close code, got {pair.Server.CloseCode}"
        );
    }

    [Test]
    public async Task SequentialUnaryCallsTrue_NonReadingClientDoesNotStallGate()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> PingAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var hub = Activator.CreateInstance(assembly.GetType("Demo.WorkHub")!)!;
        var dispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);

        var firstWriteStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseFirstWrite = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var blockingServer = new BlockingFirstFrameWriteSession(
            pair.Server,
            FrameType.Message,
            firstWriteStarted,
            releaseFirstWrite
        );
        var server = new SessionServer(
            blockingServer,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            dispatcher
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // Call 1 finishes its handler and blocks in WriteMessageAsync (simulating flow control on a non-reading peer).
        var call1 = CallFrameAsync(client, "api/work/ping", null);
        await firstWriteStarted.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Call 2 must still enter and complete while call 1's response write is blocked.
        var frame2 = await CallFrameAsync(client, "api/work/ping", null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            frame2.Type == FrameType.Message
                && Encoding
                    .UTF8.GetString(frame2.Payload.Span)
                    .Contains("\"ok\"", StringComparison.Ordinal),
            "call2 must complete while call1's response write is blocked"
        );

        releaseFirstWrite.TrySetResult(true);
        var frame1 = await call1.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame1.Type == FrameType.Message, "call1 must complete once write unblocks");
    }

    [Test]
    public async Task SequentialUnaryCallsTrue_BlockedProblemWriteDoesNotStallGate()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record WorkRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public sealed class RejectBadTagValidator : IRequestValidator<WorkRequest>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    WorkRequest request,
                    CancellationToken cancellationToken
                ) =>
                    ValueTask.FromResult<IReadOnlyList<ProblemError>?>(
                        request.Tag == "invalid"
                            ? [new ProblemError("bad tag", "tag")]
                            : null
                    );
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    if (request.Tag == "throw")
                    {
                        throw new InvalidOperationException("boom");
                    }

                    return ValueTask.FromResult(new Ack { Message = "ok:" + request.Tag });
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();

        foreach (var failingTag in new[] { "invalid", "throw" })
        {
            var services = new ServiceCollection();
            InvokeAddDemo(assembly, services);
            services.AddScoped(
                typeof(IRequestValidator<>).MakeGenericType(assembly.GetType("Demo.WorkRequest")!),
                assembly.GetType("Demo.RejectBadTagValidator")!
            );
            var provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
            await using var providerLifetime = provider.ConfigureAwait(false);

            var catalog = (IOperationCatalog)
                Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
            var scope = CreateDiScope(assembly, "Demo.DemoBindings", provider);
            await using var scopeLifetime = scope.ConfigureAwait(false);

            var firstWriteStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var releaseFirstWrite = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.Json
            );
            var blockingServer = new BlockingFirstFrameWriteSession(
                pair.Server,
                FrameType.Problem,
                firstWriteStarted,
                releaseFirstWrite
            );
            var server = new SessionServer(
                blockingServer,
                new SessionOptions(),
                new TestUserValidator(),
                catalog,
                scope.Handler,
                scope.RecordHubs
            );
            await using var serverLifetime = server.ConfigureAwait(false);
            server.Start();

            var client = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                static (_, _) => new ValueTask<string?>("u1")
            );
            await using var clientLifetime = client.ConfigureAwait(false);
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            var call1 = CallFrameAsync(client, "api/work/run", "{\"tag\":\"" + failingTag + "\"}");
            await firstWriteStarted.Task.WaitAsync(Wait).ConfigureAwait(false);

            var frame2 = await CallFrameAsync(client, "api/work/run", """{"tag":"good"}""")
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                frame2.Type == FrameType.Message
                    && Encoding
                        .UTF8.GetString(frame2.Payload.Span)
                        .Contains("\"ok:good\"", StringComparison.Ordinal),
                $"call2 must complete while call1's PROBLEM write ({failingTag}) is blocked"
            );

            releaseFirstWrite.TrySetResult(true);
            var frame1 = await call1.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                frame1.Type == FrameType.Problem,
                $"call1 ({failingTag}) must return PROBLEM"
            );
        }
    }

    [Test]
    public async Task SequentialUnaryCallsTrue_DoesNotBlockStreamingPushOrOtherHubs()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ping
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class UnblockedProbe
            {
                public static TaskCompletionSource<bool> UnaryEntered { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> ReleaseUnary { get; private set; } = NewTcs();

                public static void Reset()
                {
                    UnaryEntered = NewTcs();
                    ReleaseUnary = NewTcs();
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "main", "main", SequentialUnaryCalls = true)]
            public sealed partial class MainHub
            {
                [OpenTransportOperation("Hold", "hold", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> HoldAsync(CancellationToken cancellationToken)
                {
                    UnblockedProbe.UnaryEntered.TrySetResult(true);
                    await UnblockedProbe.ReleaseUnary.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return new Ack { Message = "released" };
                }

                [OpenTransportOperation("Stream", "stream", Transports = OpenTransportTransports.Session)]
                public async IAsyncEnumerable<Ack> StreamAsync(
                    Ping request,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    yield return new Ack { Message = "stream:" + request.Tag };
                    await Task.CompletedTask.ConfigureAwait(false);
                }

                [OpenTransportPush("Alert", "alert")]
                public partial ValueTask<ClientPushResult> AlertAsync(
                    Ack payload,
                    CancellationToken cancellationToken
                );
            }

            [OpenTransportHub(typeof(DemoService), "other", "other", SequentialUnaryCalls = true)]
            public sealed class OtherHub
            {
                [OpenTransportOperation("Quick", "quick", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> QuickAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "quick" });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.UnblockedProbe")!;
        probe.GetMethod("Reset")!.Invoke(null, null);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var mainHub = Activator.CreateInstance(assembly.GetType("Demo.MainHub")!)!;
        var otherHub = Activator.CreateInstance(assembly.GetType("Demo.OtherHub")!)!;
        var scope = CreateScopeFromInstances(assembly, "Demo.DemoBindings", mainHub, otherHub);
        await using var scopeLifetime = scope.ConfigureAwait(false);

        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            scope.Handler,
            scope.RecordHubs
        );
        scope.Attach?.Invoke(server);
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var unaryEntered =
            (TaskCompletionSource<bool>)probe.GetProperty("UnaryEntered")!.GetValue(null)!;
        var releaseUnary =
            (TaskCompletionSource<bool>)probe.GetProperty("ReleaseUnary")!.GetValue(null)!;

        // Hold the unary gate on MainHub.
        var holdCall = CallFrameAsync(client, "api/main/hold", null);
        await unaryEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Server-stream on MainHub must not block.
        var streamFrame = await CallFrameAsync(client, "api/main/stream", """{"tag":"live"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            streamFrame.Type == FrameType.Message
                && Encoding
                    .UTF8.GetString(streamFrame.Payload.Span)
                    .Contains("\"stream:live\"", StringComparison.Ordinal),
            "server-stream must not be blocked by unary gate"
        );

        // Unary on OtherHub must not block.
        var otherFrame = await CallFrameAsync(client, "api/other/quick", null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            otherFrame.Type == FrameType.Message
                && Encoding
                    .UTF8.GetString(otherFrame.Payload.Span)
                    .Contains("\"quick\"", StringComparison.Ordinal),
            "other hub must not be blocked by MainHub's unary gate"
        );

        // Push on MainHub must not block.
        var ackType = assembly.GetType("Demo.Ack")!;
        var ack = Activator.CreateInstance(ackType)!;
        ackType.GetProperty("Message")!.SetValue(ack, "pushed");
        var pushResult = await (
            (ValueTask<ClientPushResult>)
                mainHub
                    .GetType()
                    .GetMethod("AlertAsync")!
                    .Invoke(mainHub, [ack, CancellationToken.None])!
        )
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            pushResult == ClientPushResult.Closed,
            "push must return immediately without blocking on unary gate"
        );

        releaseUnary.TrySetResult(true);
        var holdFrame = await holdCall.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(holdFrame.Type == FrameType.Message, "held unary call must complete");
    }

    [Test]
    public async Task SequentialUnaryCallsFalse_DefaultAllowsConcurrentUnaryCalls()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class ConcurrentProbe
            {
                private static int _entered;
                public static TaskCompletionSource<bool> BothEntered { get; private set; } = NewTcs();

                public static void Reset()
                {
                    Volatile.Write(ref _entered, 0);
                    BothEntered = NewTcs();
                }

                public static Task WaitForBothAsync(CancellationToken ct)
                {
                    if (Interlocked.Increment(ref _entered) >= 2)
                    {
                        BothEntered.TrySetResult(true);
                    }

                    return BothEntered.Task.WaitAsync(ct);
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work")]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> PingAsync(CancellationToken cancellationToken)
                {
                    await ConcurrentProbe.WaitForBothAsync(cancellationToken).ConfigureAwait(false);
                    return new Ack { Message = "ok" };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        assembly.GetType("Demo.ConcurrentProbe")!.GetMethod("Reset")!.Invoke(null, null);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var hub = Activator.CreateInstance(assembly.GetType("Demo.WorkHub")!)!;
        var dispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            dispatcher
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var c1 = CallFrameAsync(client, "api/work/ping", null);
        var c2 = CallFrameAsync(client, "api/work/ping", null);
        var frames = await Task.WhenAll(c1, c2).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            frames[0].Type == FrameType.Message && frames[1].Type == FrameType.Message,
            "default hub must allow concurrent unary calls"
        );
    }

    [Test]
    public async Task SequentialUnaryCallsTrue_FreeGate_LostConnectionStillRunsCompleteUnaryCall()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record WorkRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class FreeGateLostProbe
            {
                public static TaskCompletionSource<bool> HandlerRan { get; private set; } = NewTcs();
                public static bool SawCancelledToken { get; private set; }

                public static void Reset()
                {
                    HandlerRan = NewTcs();
                    SawCancelledToken = false;
                }

                public static void Record(bool cancelled)
                {
                    SawCancelledToken = cancelled;
                    HandlerRan.TrySetResult(true);
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    FreeGateLostProbe.Record(cancellationToken.IsCancellationRequested);
                    return ValueTask.FromResult(new Ack { Message = request.Tag });
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.FreeGateLostProbe")!;
        probe.GetMethod("Reset")!.Invoke(null, null);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var hub = Activator.CreateInstance(assembly.GetType("Demo.WorkHub")!)!;
        var dispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);

        var inAuthorizer = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseAuthorizer = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                Authorizer = new GatedAuthorizer(inAuthorizer, releaseAuthorizer),
            },
            new TestUserValidator(),
            catalog,
            dispatcher
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        _ = await OpenAndSendUnaryAsync(client, "api/work/run", """{"tag":"free"}""")
            .ConfigureAwait(false);
        await inAuthorizer.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Connection drops while the call is in the authorizer and the unary gate is free.
        ((ILostConnection)pair.Client).LoseConnection();
        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        releaseAuthorizer.TrySetResult(true);

        var handlerRan =
            (TaskCompletionSource<bool>)probe.GetProperty("HandlerRan")!.GetValue(null)!;
        await handlerRan.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            (bool)probe.GetProperty("SawCancelledToken")!.GetValue(null)!,
            "OT-SES-266: handler must run with cancellation already signalled"
        );
    }

    [Test]
    public async Task SequentialUnaryCallsTrue_HeldGate_LostConnectionStillRunsQueuedCompleteUnaryCall()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record WorkRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class HeldGateLostProbe
            {
                public static TaskCompletionSource<bool> FirstEntered { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> ReleaseFirst { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> SecondRan { get; private set; } = NewTcs();
                public static bool SecondSawCancelled { get; private set; }

                public static void Reset()
                {
                    FirstEntered = NewTcs();
                    ReleaseFirst = NewTcs();
                    SecondRan = NewTcs();
                    SecondSawCancelled = false;
                }

                public static void RecordSecond(bool cancelled)
                {
                    SecondSawCancelled = cancelled;
                    SecondRan.TrySetResult(true);
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    if (request.Tag == "first")
                    {
                        HeldGateLostProbe.FirstEntered.TrySetResult(true);
                        await HeldGateLostProbe.ReleaseFirst.Task.ConfigureAwait(false);
                    }
                    else if (request.Tag == "second")
                    {
                        HeldGateLostProbe.RecordSecond(cancellationToken.IsCancellationRequested);
                    }

                    return new Ack { Message = request.Tag };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.HeldGateLostProbe")!;
        probe.GetMethod("Reset")!.Invoke(null, null);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var hub = Activator.CreateInstance(assembly.GetType("Demo.WorkHub")!)!;
        var innerDispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);

        var secondEnteredHandler = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondTokenSource = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var trackingHandler = new TrackingHandler(
            innerDispatcher,
            targetCall: 2,
            targetEntered: secondEnteredHandler,
            targetFinished: null,
            targetToken: secondTokenSource
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            trackingHandler
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var firstEntered =
            (TaskCompletionSource<bool>)probe.GetProperty("FirstEntered")!.GetValue(null)!;
        var releaseFirst =
            (TaskCompletionSource<bool>)probe.GetProperty("ReleaseFirst")!.GetValue(null)!;
        var secondRan = (TaskCompletionSource<bool>)probe.GetProperty("SecondRan")!.GetValue(null)!;

        _ = await OpenAndSendUnaryAsync(client, "api/work/run", """{"tag":"first"}""")
            .ConfigureAwait(false);
        await firstEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        _ = await OpenAndSendUnaryAsync(client, "api/work/run", """{"tag":"second"}""")
            .ConfigureAwait(false);
        await secondEnteredHandler.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Connection drops while call 2 is queued behind call 1.
        var call2Token = await secondTokenSource.Task.WaitAsync(Wait).ConfigureAwait(false);
        var call2TokenCancelled = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var call2Reg = call2Token.Register(() => call2TokenCancelled.TrySetResult(true));
        ((ILostConnection)pair.Client).LoseConnection();
        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        await call2TokenCancelled.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Release call 1: queued call 2 must still run its handler with cancellation signalled.
        releaseFirst.TrySetResult(true);
        await secondRan.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            (bool)probe.GetProperty("SecondSawCancelled")!.GetValue(null)!,
            "OT-SES-266: queued call 2 must run with cancellation already signalled"
        );
    }

    [Test]
    public async Task SequentialUnaryCallsTrue_RevocationWhileQueued_ExitsPromptlyWithoutRunningHandler()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record WorkRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class RevokeProbe
            {
                public static TaskCompletionSource<bool> FirstEntered { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> ReleaseFirst { get; private set; } = NewTcs();
                public static int SecondEntered;

                public static void Reset()
                {
                    FirstEntered = NewTcs();
                    ReleaseFirst = NewTcs();
                    Volatile.Write(ref SecondEntered, 0);
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    if (request.Tag == "first")
                    {
                        RevokeProbe.FirstEntered.TrySetResult(true);
                        await RevokeProbe.ReleaseFirst.Task.ConfigureAwait(false);
                    }
                    else if (request.Tag == "second")
                    {
                        Interlocked.Increment(ref RevokeProbe.SecondEntered);
                    }

                    return new Ack { Message = request.Tag };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.RevokeProbe")!;
        probe.GetMethod("Reset")!.Invoke(null, null);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var hub = Activator.CreateInstance(assembly.GetType("Demo.WorkHub")!)!;
        var innerDispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);

        var secondEnteredHandler = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondHandleFinished = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var trackingHandler = new TrackingHandler(
            innerDispatcher,
            targetCall: 2,
            targetEntered: secondEnteredHandler,
            targetFinished: secondHandleFinished
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TestUserValidator(),
            catalog,
            trackingHandler
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var firstEntered =
            (TaskCompletionSource<bool>)probe.GetProperty("FirstEntered")!.GetValue(null)!;
        var releaseFirst =
            (TaskCompletionSource<bool>)probe.GetProperty("ReleaseFirst")!.GetValue(null)!;

        _ = await OpenAndSendUnaryAsync(client, "api/work/run", """{"tag":"first"}""")
            .ConfigureAwait(false);
        await firstEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        _ = await OpenAndSendUnaryAsync(client, "api/work/run", """{"tag":"second"}""")
            .ConfigureAwait(false);
        await secondEnteredHandler.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Revoke while call 2 is queued: InputCancellationToken must cancel immediately while call 1 holds the gate.
        await server.RevokeAsync(CancellationToken.None).ConfigureAwait(false);
        await secondHandleFinished.Task.WaitAsync(Wait).ConfigureAwait(false);

        releaseFirst.TrySetResult(true);
        Expect.That(
            (int)probe.GetField("SecondEntered")!.GetValue(null)! == 0,
            "revoked queued call 2 must never enter the handler"
        );
    }

    [Test]
    public async Task SequentialUnaryCallsTrue_HeldInputDeadlineExpiresWhileQueued_ExitsPromptlyWithoutRunningHandler()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record WorkRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class DeadlineProbe
            {
                public static TaskCompletionSource<bool> FirstEntered { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> ReleaseFirst { get; private set; } = NewTcs();
                public static int SecondEntered;

                public static void Reset()
                {
                    FirstEntered = NewTcs();
                    ReleaseFirst = NewTcs();
                    Volatile.Write(ref SecondEntered, 0);
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    if (request.Tag == "first")
                    {
                        DeadlineProbe.FirstEntered.TrySetResult(true);
                        await DeadlineProbe.ReleaseFirst.Task.ConfigureAwait(false);
                    }
                    else if (request.Tag == "second")
                    {
                        Interlocked.Increment(ref DeadlineProbe.SecondEntered);
                    }

                    return new Ack { Message = request.Tag };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.DeadlineProbe")!;
        probe.GetMethod("Reset")!.Invoke(null, null);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var hub = Activator.CreateInstance(assembly.GetType("Demo.WorkHub")!)!;
        var innerDispatcher = CreateDispatcher(assembly, "Demo.DemoDispatcher", hub);

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero));
        var secondEnteredHandler = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondHandleFinished = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var secondTokenSource = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var trackingHandler = new TrackingHandler(
            innerDispatcher,
            targetCall: 2,
            targetEntered: secondEnteredHandler,
            targetFinished: secondHandleFinished,
            targetToken: secondTokenSource
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                TimeProvider = clock,
                HeldInputDeadline = TimeSpan.FromSeconds(2),
            },
            new TestUserValidator(),
            catalog,
            trackingHandler
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("u1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var firstEntered =
            (TaskCompletionSource<bool>)probe.GetProperty("FirstEntered")!.GetValue(null)!;
        var releaseFirst =
            (TaskCompletionSource<bool>)probe.GetProperty("ReleaseFirst")!.GetValue(null)!;

        _ = await OpenAndSendUnaryAsync(client, "api/work/run", """{"tag":"first"}""")
            .ConfigureAwait(false);
        await firstEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        _ = await OpenAndSendUnaryAsync(client, "api/work/run", """{"tag":"second"}""")
            .ConfigureAwait(false);
        await secondEnteredHandler.Task.WaitAsync(Wait).ConfigureAwait(false);

        var call2Token = await secondTokenSource.Task.WaitAsync(Wait).ConfigureAwait(false);
        var call2TokenCancelled = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using var call2Reg = call2Token.Register(() => call2TokenCancelled.TrySetResult(true));

        ((ILostConnection)pair.Client).LoseConnection();
        await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        await call2TokenCancelled.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Advance past HeldInputDeadline while call 1 still holds the gate: call 2 must exit promptly.
        clock.Advance(TimeSpan.FromSeconds(3));
        await secondHandleFinished.Task.WaitAsync(Wait).ConfigureAwait(false);

        releaseFirst.TrySetResult(true);
        Expect.That(
            (int)probe.GetField("SecondEntered")!.GetValue(null)! == 0,
            "expired queued call 2 must never enter the handler"
        );
    }

    [Test]
    public async Task TokenObservingValidatorsAndSingleScopeInitializer_SurviveLostConnection()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record WorkRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class ValidatorLostProbe
            {
                public static TaskCompletionSource<bool> GatedRan { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> UngatedRan { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> StreamRan { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> SingleRan { get; private set; } = NewTcs();
                public static bool GatedSawCancelled { get; private set; }
                public static bool UngatedSawCancelled { get; private set; }
                public static bool StreamSawItem { get; private set; }
                public static bool SingleSawCancelled { get; private set; }

                public static void Reset()
                {
                    GatedRan = NewTcs();
                    UngatedRan = NewTcs();
                    StreamRan = NewTcs();
                    SingleRan = NewTcs();
                    GatedSawCancelled = false;
                    UngatedSawCancelled = false;
                    StreamSawItem = false;
                    SingleSawCancelled = false;
                }

                public static void RecordGated(bool cancelled)
                {
                    GatedSawCancelled = cancelled;
                    GatedRan.TrySetResult(true);
                }

                public static void RecordUngated(bool cancelled)
                {
                    UngatedSawCancelled = cancelled;
                    UngatedRan.TrySetResult(true);
                }

                public static void RecordStream(bool sawItem)
                {
                    StreamSawItem = sawItem;
                    StreamRan.TrySetResult(true);
                }

                public static void RecordSingle(bool cancelled)
                {
                    SingleSawCancelled = cancelled;
                    SingleRan.TrySetResult(true);
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public sealed class TokenObservingValidator : IRequestValidator<WorkRequest>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    WorkRequest request,
                    CancellationToken cancellationToken
                )
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return ValueTask.FromResult<IReadOnlyList<ProblemError>?>(null);
                }
            }

            public sealed class TokenObservingCallInitializer : IOpenTransportCallScopeInitializer
            {
                public ValueTask InitializeAsync(
                    IServiceProvider services,
                    CallContext context,
                    CancellationToken cancellationToken
                )
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Single", "single", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class SingleEndpoint
            {
                public ValueTask<Ack> HandleAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    ValidatorLostProbe.RecordSingle(cancellationToken.IsCancellationRequested);
                    return ValueTask.FromResult(new Ack { Message = request.Tag });
                }
            }

            [OpenTransportHub(typeof(DemoService), "gated", "gated", SequentialUnaryCalls = true)]
            public sealed class GatedHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    ValidatorLostProbe.RecordGated(cancellationToken.IsCancellationRequested);
                    return ValueTask.FromResult(new Ack { Message = request.Tag });
                }
            }

            [OpenTransportHub(typeof(DemoService), "ungated", "ungated")]
            public sealed class UngatedHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    ValidatorLostProbe.RecordUngated(cancellationToken.IsCancellationRequested);
                    return ValueTask.FromResult(new Ack { Message = request.Tag });
                }

                [OpenTransportOperation("Stream", "stream", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> StreamAsync(
                    IAsyncEnumerable<WorkRequest> requests,
                    CancellationToken cancellationToken
                )
                {
                    var sawItem = false;
                    await foreach (var item in requests.ConfigureAwait(false))
                    {
                        if (item.Tag == "item")
                        {
                            sawItem = true;
                        }
                    }

                    ValidatorLostProbe.RecordStream(sawItem);
                    return new Ack { Message = "done" };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.ValidatorLostProbe")!;

        foreach (
            var (path, body, ranProp, flagProp) in new[]
            {
                ("api/gated/run", """{"tag":"g"}""", "GatedRan", "GatedSawCancelled"),
                ("api/ungated/run", """{"tag":"u"}""", "UngatedRan", "UngatedSawCancelled"),
                ("api/ungated/stream", """{"tag":"item"}""", "StreamRan", "StreamSawItem"),
                ("api/single", """{"tag":"s"}""", "SingleRan", "SingleSawCancelled"),
            }
        )
        {
            probe.GetMethod("Reset")!.Invoke(null, null);
            var services = new ServiceCollection();
            InvokeAddDemo(assembly, services);
            services.AddScoped(
                typeof(IRequestValidator<>).MakeGenericType(assembly.GetType("Demo.WorkRequest")!),
                assembly.GetType("Demo.TokenObservingValidator")!
            );
            services.AddScoped(
                typeof(IOpenTransportCallScopeInitializer),
                assembly.GetType("Demo.TokenObservingCallInitializer")!
            );
            var provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
            await using var providerLifetime = provider.ConfigureAwait(false);

            var catalog = (IOperationCatalog)
                Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
            var scope = CreateDiScope(assembly, "Demo.DemoBindings", provider);
            await using var scopeLifetime = scope.ConfigureAwait(false);

            var inAuthorizer = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var releaseAuthorizer = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.Json
            );
            var server = new SessionServer(
                pair.Server,
                new SessionOptions
                {
                    Authorizer = new GatedAuthorizer(inAuthorizer, releaseAuthorizer),
                },
                new TestUserValidator(),
                catalog,
                scope.Handler,
                scope.RecordHubs
            );
            await using var serverLifetime = server.ConfigureAwait(false);
            server.Start();

            var client = new SessionClient(
                pair.Client,
                new SessionClientOptions
                {
                    CatalogVersion = catalog.Version,
                    EnableAutoRefresh = false,
                },
                static (_, _) => new ValueTask<string?>("u1")
            );
            await using var clientLifetime = client.ConfigureAwait(false);
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            _ = await OpenAndSendUnaryAsync(client, path, body).ConfigureAwait(false);
            await inAuthorizer.Task.WaitAsync(Wait).ConfigureAwait(false);

            ((ILostConnection)pair.Client).LoseConnection();
            await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
            releaseAuthorizer.TrySetResult(true);

            var ran = (TaskCompletionSource<bool>)probe.GetProperty(ranProp)!.GetValue(null)!;
            await ran.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                (bool)probe.GetProperty(flagProp)!.GetValue(null)!,
                $"{path}: expected {flagProp} == true"
            );
        }
    }

    [Test]
    public async Task InputCancellationToken_CancelsOnRefreshRejudgeDemote()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record WorkRequest
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class RejudgeProbe
            {
                public static TaskCompletionSource<bool> ValidatorEntered { get; private set; } = NewTcs();
                public static int HandlerCalls;

                public static void Reset()
                {
                    ValidatorEntered = NewTcs();
                    Volatile.Write(ref HandlerCalls, 0);
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public sealed class BlockingValidator : IRequestValidator<WorkRequest>
            {
                public async ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    WorkRequest request,
                    CancellationToken cancellationToken
                )
                {
                    RejudgeProbe.ValidatorEntered.TrySetResult(true);
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                    return null;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work")]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Stream", "stream", Transports = OpenTransportTransports.Session)]
                public async IAsyncEnumerable<Ack> StreamAsync(
                    WorkRequest request,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    Interlocked.Increment(ref RejudgeProbe.HandlerCalls);
                    yield return new Ack { Message = request.Tag };
                    await Task.CompletedTask.ConfigureAwait(false);
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.RejudgeProbe")!;
        probe.GetMethod("Reset")!.Invoke(null, null);

        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped(
            typeof(IRequestValidator<>).MakeGenericType(assembly.GetType("Demo.WorkRequest")!),
            assembly.GetType("Demo.BlockingValidator")!
        );
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var scope = CreateDiScope(assembly, "Demo.DemoBindings", provider);
        await using var scopeLifetime = scope.ConfigureAwait(false);

        var handleFinished = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var trackingHandler = new TrackingHandler(
            scope.Handler!,
            targetCall: 1,
            targetEntered: null,
            targetFinished: handleFinished
        );
        var currentToken = "user";
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new RoleSwitchValidator(),
            catalog,
            trackingHandler,
            scope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            (_, _) => new ValueTask<string?>(currentToken)
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var validatorEntered =
            (TaskCompletionSource<bool>)probe.GetProperty("ValidatorEntered")!.GetValue(null)!;
        _ = await OpenAndSendUnaryAsync(client, "api/work/stream", """{"tag":"s"}""")
            .ConfigureAwait(false);
        await validatorEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        // Refresh drops the "User" role -> re-judge cancels live.CallCts -> InputCancellationToken cancels.
        currentToken = "guest";
        await client
            .RefreshAuthenticationAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        await handleFinished.Task.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            (int)probe.GetField("HandlerCalls")!.GetValue(null)! == 0,
            "re-judged stream must cancel InputCancellationToken and never invoke handler"
        );
    }

    private static void InvokeAddDemo(Assembly assembly, IServiceCollection services)
    {
        var bindings = assembly.GetType("Demo.DemoBindings")!;
        bindings
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services, null]);
    }

    private static IOperationHandler CreateDispatcher(
        Assembly assembly,
        string typeName,
        params object[] requiredArgs
    )
    {
        var type = assembly.GetType(typeName)!;
        var ctor = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Single();
        var parameters = ctor.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < requiredArgs.Length; i++)
        {
            args[i] = requiredArgs[i];
        }

        for (var i = requiredArgs.Length; i < parameters.Length; i++)
        {
            args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
        }

        return (IOperationHandler)ctor.Invoke(args);
    }

    private static SessionHandlerScope CreateDiScope(
        Assembly assembly,
        string bindingsTypeName,
        IServiceProvider provider
    ) =>
        (SessionHandlerScope)
            assembly
                .GetType(bindingsTypeName)!
                .GetMethod(
                    "CreateScope",
                    BindingFlags.Public | BindingFlags.Static,
                    [typeof(IServiceProvider)]
                )!
                .Invoke(null, [provider])!;

    private static SessionHandlerScope CreateScopeFromInstances(
        Assembly assembly,
        string bindingsTypeName,
        params object[] requiredArgs
    )
    {
        var method = assembly
            .GetType(bindingsTypeName)!
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m =>
                m.Name == "CreateScope"
                && !(
                    m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType == typeof(IServiceProvider)
                )
            );
        var parameters = method.GetParameters();
        var args = new object?[parameters.Length];
        for (var i = 0; i < requiredArgs.Length; i++)
        {
            args[i] = requiredArgs[i];
        }

        for (var i = requiredArgs.Length; i < parameters.Length; i++)
        {
            args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
        }

        return (SessionHandlerScope)method.Invoke(null, args)!;
    }

    private static void AssertClean(ServerRun run)
    {
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join(
                " | ",
                run.GeneratorDiagnostics.Select(d =>
                    d.Id + ": " + d.GetMessage(CultureInfo.InvariantCulture)
                )
            )
        );
        Expect.That(
            run.CompileProblems.Count == 0,
            string.Join(
                " | ",
                run.CompileProblems.Select(d =>
                    d.Id + ": " + d.GetMessage(CultureInfo.InvariantCulture)
                )
            )
        );
    }

    private static async Task<IDuplexStream> OpenAndSendUnaryAsync(
        SessionClient client,
        string path,
        string? jsonBody
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        if (jsonBody is not null)
        {
            var msg = new ArrayBufferWriter<byte>();
            FrameCodec.Write(
                msg,
                new SessionFrame(FrameType.Message, Encoding.UTF8.GetBytes(jsonBody))
            );
            await stream
                .WriteAsync(msg.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
        }

        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
        return stream;
    }

    private static async Task<SessionFrame> CallFrameAsync(
        SessionClient client,
        string path,
        string? jsonBody
    )
    {
        var stream = await OpenAndSendUnaryAsync(client, path, jsonBody).ConfigureAwait(false);
        var frameBytes = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            frameBytes.Span,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(reason == FrameReason.None && frame is not null, $"frame read: {reason}");
        return frame!;
    }

    private sealed class TrackingHandler(
        IOperationHandler inner,
        int targetCall,
        TaskCompletionSource<bool>? targetEntered,
        TaskCompletionSource<bool>? targetFinished,
        TaskCompletionSource<CancellationToken>? targetToken = null
    ) : IOperationHandler
    {
        private int _calls;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            var id = Interlocked.Increment(ref _calls);
            if (id == targetCall)
            {
                targetToken?.TrySetResult(cancellationToken);
                targetEntered?.TrySetResult(true);
            }

            try
            {
                await inner.HandleAsync(operation, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (id == targetCall)
                {
                    targetFinished?.TrySetResult(true);
                }
            }
        }
    }

    private sealed class BlockingFirstFrameWriteSession(
        IDuplexSession inner,
        FrameType blockedFrameType,
        TaskCompletionSource<bool> writeStarted,
        TaskCompletionSource<bool> releaseWrite
    ) : IDuplexSession
    {
        private int _accepted;

        public SessionTransportKind Transport => inner.Transport;
        public SessionCodecKind Codec => inner.Codec;
        public IPAddress? RemoteAddress => inner.RemoteAddress;
        public IDuplexStream Control => inner.Control;
        public SessionCloseCode? CloseCode => inner.CloseCode;
        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner
                    .AcceptStreamsAsync(cancellationToken)
                    .WithCancellation(cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                var index = Interlocked.Increment(ref _accepted);
                yield return index == 1
                    ? new BlockingFrameWriteStream(
                        stream,
                        blockedFrameType,
                        writeStarted,
                        releaseWrite
                    )
                    : stream;
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);
    }

    private sealed class BlockingFrameWriteStream(
        IDuplexStream inner,
        FrameType blockedFrameType,
        TaskCompletionSource<bool> writeStarted,
        TaskCompletionSource<bool> releaseWrite
    ) : IDuplexStream
    {
        public StreamResetCode? PeerReset => inner.PeerReset;

        public async ValueTask WriteAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            if (frame.Length > 0 && frame.Span[0] == (byte)blockedFrameType)
            {
                writeStarted.TrySetResult(true);
                await releaseWrite.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            await inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }

    private sealed class GatedAuthorizer(
        TaskCompletionSource<bool> entered,
        TaskCompletionSource<bool> release
    ) : IOpenTransportAuthorizer
    {
        public async ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            entered.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
            return await DefaultOpenTransportAuthorizer
                .Instance.AuthorizeAsync(principal, operation, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private sealed class RoleSwitchValidator : ICredentialValidator
    {
        private int _sequence;

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            var seq = Interlocked.Increment(ref _sequence);
            IReadOnlyList<string> roles = token == "user" ? ["User"] : ["Guest"];
            return new ValueTask<CredentialValidation>(
                CredentialValidation.Accept(
                    new SessionPrincipal(
                        "u1",
                        "https://issuer.example",
                        roles,
                        now.AddSeconds(seq)
                    ),
                    now.AddMinutes(5 + seq)
                )
            );
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<TestTimer> _timers = [];
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate)
            {
                return _utcNow.UtcTicks;
            }
        }

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = new TestTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        internal void Advance(TimeSpan delta)
        {
            List<TestTimer> due = [];
            lock (_gate)
            {
                _utcNow += delta;
                foreach (var timer in _timers)
                {
                    if (timer.IsDueLocked(_utcNow))
                    {
                        due.Add(timer);
                    }
                }
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class TestTimer(
            TestTimeProvider owner,
            TimerCallback callback,
            object? state
        ) : ITimer
        {
            private DateTimeOffset? _nextDue;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _ = period;
                lock (owner._gate)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    _nextDue = dueTime == Timeout.InfiniteTimeSpan ? null : owner._utcNow + dueTime;
                    return true;
                }
            }

            internal bool IsDueLocked(DateTimeOffset now)
            {
                if (_disposed || _nextDue is not { } due || due > now)
                {
                    return false;
                }

                _nextDue = null;
                return true;
            }

            internal void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner._gate)
                {
                    _disposed = true;
                    _nextDue = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class TestUserValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                CredentialValidation.Accept(
                    new SessionPrincipal("u1", "https://issuer.example", ["User"], now),
                    now.AddMinutes(5)
                )
            );
    }
}
