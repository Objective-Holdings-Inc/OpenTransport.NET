// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Concurrent;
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
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class HubOperationHookTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public async Task ExecutionOrder_AuthAndRateLimit_ThenSerializationGate_ThenHook_ThenHandler()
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

            public static class OrderProbe
            {
                private static readonly object Gate = new();
                private static readonly List<string> Events = [];
                public static TaskCompletionSource<bool> FirstInHandler { get; private set; } = NewTcs();
                public static TaskCompletionSource<bool> ReleaseFirst { get; private set; } = NewTcs();

                public static void Reset()
                {
                    lock (Gate)
                    {
                        Events.Clear();
                    }

                    FirstInHandler = NewTcs();
                    ReleaseFirst = NewTcs();
                }

                public static void Record(string entry)
                {
                    lock (Gate)
                    {
                        Events.Add(entry);
                    }
                }

                public static string[] Snapshot()
                {
                    lock (Gate)
                    {
                        return [.. Events];
                    }
                }

                private static TaskCompletionSource<bool> NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public sealed class OrderHook : IOpenTransportHubOperationHook
            {
                public ValueTask BeforeOperationAsync(
                    IServiceProvider services,
                    CallContext context,
                    OperationDescriptor operation,
                    CancellationToken cancellationToken
                )
                {
                    OrderProbe.Record("hook:" + operation.Key);
                    return ValueTask.CompletedTask;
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
                    OrderProbe.Record("handler-enter:" + request.Tag);
                    if (request.Tag == "first")
                    {
                        OrderProbe.FirstInHandler.TrySetResult(true);
                        await OrderProbe.ReleaseFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    OrderProbe.Record("handler-exit:" + request.Tag);
                    return new Ack { Message = request.Tag };
                }

                [OpenTransportOperation("AdminOnly", "admin", Transports = OpenTransportTransports.Session, Roles = ["Admin"])]
                public ValueTask<Ack> AdminOnlyAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "admin" });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.OrderProbe")!;
        probe.GetMethod("Reset")!.Invoke(null, null);

        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped(
            typeof(IOpenTransportHubOperationHook),
            assembly.GetType("Demo.OrderHook")!
        );
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;

        var rateLimitDeny = false;
        var secondRateLimited = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                Authorizer = new RecordingAuthorizer(entry =>
                {
                    probe.GetMethod("Record")!.Invoke(null, [entry]);
                }),
                RateLimiter = new RecordingRateLimiter(
                    () => !rateLimitDeny,
                    (entry, count) =>
                    {
                        probe.GetMethod("Record")!.Invoke(null, [entry]);
                        if (count >= 2)
                        {
                            secondRateLimited.TrySetResult(true);
                        }
                    }
                ),
            },
            new TierClaimValidator(),
            catalog,
            (context, ct) =>
                (ValueTask<SessionHandlerScope>)
                    createScopeAsync.Invoke(null, [provider, context, ct])!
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
            static (_, _) => new ValueTask<string?>("t1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // Unauthorized call must not invoke the hook.
        var forbidden = await CallProblemAsync(client, "api/work/admin", null)
            .ConfigureAwait(false);
        Expect.That(forbidden.Status == 403, $"expected 403, got {forbidden.Status}");

        // Rate-limited call must not invoke the hook.
        rateLimitDeny = true;
        var limited = await CallProblemAsync(client, "api/work/run", """{"tag":"denied"}""")
            .ConfigureAwait(false);
        Expect.That(limited.Status == 429, $"expected 429, got {limited.Status}");
        rateLimitDeny = false;

        var beforeAccepted = (string[])probe.GetMethod("Snapshot")!.Invoke(null, null)!;
        Expect.That(
            !beforeAccepted.Any(static e => e.StartsWith("hook:", StringComparison.Ordinal)),
            "denied/rate-limited calls must not run the hook: " + string.Join(", ", beforeAccepted)
        );

        // Reset and verify parallel serialized calls run: auth -> rate-limit -> gate -> hook -> handler.
        probe.GetMethod("Reset")!.Invoke(null, null);
        var firstInHandler =
            (TaskCompletionSource<bool>)probe.GetProperty("FirstInHandler")!.GetValue(null)!;
        var releaseFirst =
            (TaskCompletionSource<bool>)probe.GetProperty("ReleaseFirst")!.GetValue(null)!;

        var call1 = CallUnaryAsync(client, "api/work/run", """{"tag":"first"}""");
        await firstInHandler.Task.WaitAsync(Wait).ConfigureAwait(false);

        var call2 = CallUnaryAsync(client, "api/work/run", """{"tag":"second"}""");
        await secondRateLimited.Task.WaitAsync(Wait).ConfigureAwait(false);

        // While call1 is inside its handler, call2's hook must NOT have run yet (it waits on the gate).
        var midSnapshot = (string[])probe.GetMethod("Snapshot")!.Invoke(null, null)!;
        Expect.That(
            midSnapshot.Count(static e => e.StartsWith("hook:", StringComparison.Ordinal)) == 1,
            "call2 hook must wait inside the serialization gate: " + string.Join(", ", midSnapshot)
        );

        releaseFirst.TrySetResult(true);
        _ = await call1.WaitAsync(Wait).ConfigureAwait(false);
        _ = await call2.WaitAsync(Wait).ConfigureAwait(false);

        var finalEvents = (string[])probe.GetMethod("Snapshot")!.Invoke(null, null)!;
        var hook1 = Array.IndexOf(finalEvents, "hook:api/work/run");
        var enter1 = Array.IndexOf(finalEvents, "handler-enter:first");
        var exit1 = Array.IndexOf(finalEvents, "handler-exit:first");
        var hook2 = Array.LastIndexOf(finalEvents, "hook:api/work/run");
        var enter2 = Array.IndexOf(finalEvents, "handler-enter:second");
        Expect.That(
            hook1 >= 0 && hook1 < enter1 && enter1 < exit1 && exit1 < hook2 && hook2 < enter2,
            "expected strict ordering gate -> hook1 -> handler1 -> hook2 -> handler2, got: "
                + string.Join(" -> ", finalEvents)
        );
    }

    [Test]
    public async Task RepeatedCallsAcrossAllFourShapesAndRefresh_ResetStateAndObserveRefreshedClaims()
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

            public sealed class ScopedSessionState
            {
                public int ResetCount { get; set; }
                public int RefreshCount { get; set; }
                public string? LastHookOperation { get; set; }
                public string? LastHookTier { get; set; }
            }

            public sealed class SessionInit(ScopedSessionState state) : IOpenTransportSessionScopeInitializer
            {
                public ValueTask InitializeAsync(
                    IServiceProvider services,
                    SessionScopeContext context,
                    CancellationToken cancellationToken
                )
                {
                    state.LastHookTier = context.Claims.TryGetValue("tier", out var vals) && vals.Count > 0 ? vals[0] : null;
                    return ValueTask.CompletedTask;
                }

                public ValueTask OnCredentialRefreshedAsync(
                    IServiceProvider services,
                    SessionScopeContext context,
                    CancellationToken cancellationToken
                )
                {
                    state.RefreshCount++;
                    return ValueTask.CompletedTask;
                }
            }

            public sealed class ResetBudgetHook(ScopedSessionState state) : IOpenTransportHubOperationHook
            {
                public ValueTask BeforeOperationAsync(
                    IServiceProvider services,
                    CallContext context,
                    OperationDescriptor operation,
                    CancellationToken cancellationToken
                )
                {
                    if (!ReferenceEquals(services.GetService(typeof(ScopedSessionState)), state))
                    {
                        throw new InvalidOperationException("wrong-service-provider");
                    }

                    state.ResetCount++;
                    state.LastHookOperation = operation.Key + ":" + operation.Shape;
                    state.LastHookTier = context.Claims.TryGetValue("tier", out var vals) && vals.Count > 0 ? vals[0] : null;
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "chat", "chat")]
            public sealed class ChatHub(ScopedSessionState state)
            {
                [OpenTransportOperation("Echo", "echo", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> EchoAsync(Ping request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(
                        new Ack
                        {
                            Message =
                                state.ResetCount
                                + "|"
                                + state.RefreshCount
                                + "|"
                                + state.LastHookTier
                                + "|"
                                + state.LastHookOperation
                                + "|"
                                + request.Tag,
                        }
                    );

                [OpenTransportOperation("ServerStream", "sstream", Transports = OpenTransportTransports.Session)]
                public async IAsyncEnumerable<Ack> ServerStreamAsync(
                    Ping request,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    yield return new Ack
                    {
                        Message = state.ResetCount + "|" + state.LastHookOperation + "|" + request.Tag,
                    };
                    await Task.CompletedTask.ConfigureAwait(false);
                }

                [OpenTransportOperation("ClientStream", "cstream", Transports = OpenTransportTransports.Session)]
                public async ValueTask<Ack> ClientStreamAsync(
                    IAsyncEnumerable<Ping> requests,
                    CancellationToken cancellationToken
                )
                {
                    var last = string.Empty;
                    await foreach (var item in requests.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        last = item.Tag;
                    }

                    return new Ack
                    {
                        Message = state.ResetCount + "|" + state.LastHookOperation + "|" + last,
                    };
                }

                [OpenTransportOperation("Duplex", "duplex", Transports = OpenTransportTransports.Session)]
                public async IAsyncEnumerable<Ack> DuplexAsync(
                    IAsyncEnumerable<Ping> requests,
                    [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    await foreach (var item in requests.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        yield return new Ack
                        {
                            Message = state.ResetCount + "|" + state.LastHookOperation + "|" + item.Tag,
                        };
                    }
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();

        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped(assembly.GetType("Demo.ScopedSessionState")!);
        services.AddScoped(
            typeof(IOpenTransportSessionScopeInitializer),
            assembly.GetType("Demo.SessionInit")!
        );
        services.AddScoped(
            typeof(IOpenTransportHubOperationHook),
            assembly.GetType("Demo.ResetBudgetHook")!
        );
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;

        var currentToken = "tier-1";
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions(),
            new TierClaimValidator(),
            catalog,
            (context, ct) =>
                (ValueTask<SessionHandlerScope>)
                    createScopeAsync.Invoke(null, [provider, context, ct])!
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

        var r1 = await CallUnaryAsync(client, "api/chat/echo", """{"tag":"a"}""")
            .ConfigureAwait(false);
        Expect.That(
            r1.Contains("1|0|tier-1|api/chat/echo:Unary|a", StringComparison.Ordinal),
            $"r1={r1}"
        );

        var r2 = await CallUnaryAsync(client, "api/chat/sstream", """{"tag":"b"}""")
            .ConfigureAwait(false);
        Expect.That(
            r2.Contains("2|api/chat/sstream:ServerStream|b", StringComparison.Ordinal),
            $"r2={r2}"
        );

        var r3 = await CallUnaryAsync(client, "api/chat/cstream", """{"tag":"c"}""")
            .ConfigureAwait(false);
        Expect.That(
            r3.Contains("3|api/chat/cstream:ClientStream|c", StringComparison.Ordinal),
            $"r3={r3}"
        );

        var r4 = await CallUnaryAsync(client, "api/chat/duplex", """{"tag":"d"}""")
            .ConfigureAwait(false);
        Expect.That(
            r4.Contains("4|api/chat/duplex:Duplex|d", StringComparison.Ordinal),
            $"r4={r4}"
        );

        // Refresh keeping the same subject ("u1") while updating the "tier" claim.
        currentToken = "tier-2";
        await client
            .RefreshAuthenticationAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var r5 = await CallUnaryAsync(client, "api/chat/echo", """{"tag":"e"}""")
            .ConfigureAwait(false);
        Expect.That(
            r5.Contains("5|1|tier-2|api/chat/echo:Unary|e", StringComparison.Ordinal),
            $"r5={r5}"
        );
    }

    [Test]
    public async Task MultipleHooksRunInOrder_ShortCircuitOnThrow_FailClosedAndReleaseGate()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class FaultProbe
            {
                public static int HandlerCalls;
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session, Problems = [409])]
                public ValueTask<Ack> PingAsync(CancellationToken cancellationToken)
                {
                    Interlocked.Increment(ref FaultProbe.HandlerCalls);
                    return ValueTask.FromResult(new Ack { Message = "ok" });
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var faultProbe = assembly.GetType("Demo.FaultProbe")!;
        faultProbe.GetField("HandlerCalls")!.SetValue(null, 0);

        var hookLog = new List<string>();
        Exception? firstHookFault = new InvalidOperationException(
            "secret-database-connection-string"
        );
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped<IOpenTransportHubOperationHook>(_ => new OrderedHook(
            "first",
            hookLog,
            () => firstHookFault
        ));
        services.AddScoped<IOpenTransportHubOperationHook>(_ => new OrderedHook(
            "second",
            hookLog,
            static () => null
        ));
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;

        var mapper = new ConflictMapper();
        var reports =
            new ConcurrentQueue<(
                CallContext Context,
                Exception Exception,
                ExceptionMappingOutcome Outcome
            )>();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (ctx, ex, outcome) => reports.Enqueue((ctx, ex, outcome)),
            },
            new TierClaimValidator(),
            catalog,
            (context, ct) =>
                (ValueTask<SessionHandlerScope>)
                    createScopeAsync.Invoke(null, [provider, context, ct])!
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
            static (_, _) => new ValueTask<string?>("t1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // 1) Plain exception fails closed with 500 internal-error, no detail leak, second hook not run.
        var p1 = await CallProblemAsync(client, "api/work/ping", null).ConfigureAwait(false);
        Expect.That(
            p1.Status == 500 && p1.Title == "internal-error" && p1.Detail is null,
            $"p1: {p1.Status} {p1.Title} {p1.Detail}"
        );
        Expect.That(
            hookLog.SequenceEqual(["first"]),
            "second hook must not run after first throws: " + string.Join(", ", hookLog)
        );

        // 2) ProblemException from hook also fails closed with 500 internal-error (not 409).
        firstHookFault = new ProblemException(
            new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
        );
        var p2 = await CallProblemAsync(client, "api/work/ping", null).ConfigureAwait(false);
        Expect.That(
            p2.Status == 500 && p2.Title == "internal-error",
            $"p2: {p2.Status} {p2.Title}"
        );
        Expect.That(mapper.Calls == 0, $"mapper must not be consulted, calls={mapper.Calls}");
        Expect.That(
            (int)faultProbe.GetField("HandlerCalls")!.GetValue(null)! == 0,
            "handler must not run when hook throws"
        );
        Expect.That(
            reports.Count == 2
                && reports.All(r =>
                    r.Outcome.HubOperationHookFault && !r.Outcome.CallScopeInitializerFault
                ),
            $"expected 2 HubOperationHookFault reports, got {reports.Count}"
        );

        // 3) Clear fault: both hooks run in registration order and gate was released so call succeeds.
        hookLog.Clear();
        firstHookFault = null;
        var ok = await CallUnaryAsync(client, "api/work/ping", null).ConfigureAwait(false);
        Expect.That(ok.Contains("\"ok\"", StringComparison.Ordinal), $"ok={ok}");
        Expect.That(
            hookLog.SequenceEqual(["first", "second"]),
            "hooks must run in registration order: " + string.Join(", ", hookLog)
        );
        Expect.That(
            (int)faultProbe.GetField("HandlerCalls")!.GetValue(null)! == 1,
            "handler should run once hooks succeed"
        );
    }

    [Test]
    public async Task CallerCancellationInsideHook_IsNotReportedAndReleasesGate()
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

        var hookEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var blockFirstCall = true;
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped<IOpenTransportHubOperationHook>(_ => new BlockingOnceHook(
            () => blockFirstCall,
            hookEntered
        ));
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;

        var reports =
            new ConcurrentQueue<(
                CallContext Context,
                Exception Exception,
                ExceptionMappingOutcome Outcome
            )>();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                OnExceptionMapped = (ctx, ex, outcome) => reports.Enqueue((ctx, ex, outcome)),
            },
            new TierClaimValidator(),
            catalog,
            (context, ct) =>
                (ValueTask<SessionHandlerScope>)
                    createScopeAsync.Invoke(null, [provider, context, ct])!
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
            static (_, _) => new ValueTask<string?>("t1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var stream1 = await client
            .OpenCallAsync(new Open("api/work/ping", []), CancellationToken.None)
            .ConfigureAwait(false);
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream1.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream1.FinishAsync(CancellationToken.None).ConfigureAwait(false);

        await hookEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        blockFirstCall = false;
        await stream1
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);

        // Next call must acquire the gate and succeed, with zero failure reports from the canceled hook.
        var ok = await CallUnaryAsync(client, "api/work/ping", null).ConfigureAwait(false);
        Expect.That(ok.Contains("\"ok\"", StringComparison.Ordinal), $"ok={ok}");
        Expect.That(
            reports.IsEmpty,
            $"caller cancellation in hook must not report failure, got {reports.Count}"
        );
    }

    [Test]
    public void NullHookEntryInDispatcherConstructor_ThrowsArgumentException()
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

            [OpenTransportHub(typeof(DemoService), "work", "work")]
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
        var hub = Activator.CreateInstance(assembly.GetType("Demo.WorkHub")!)!;
        var services = new ServiceCollection().BuildServiceProvider();
        var dispatcherType = assembly.GetType("Demo.DemoDispatcher")!;
        var ctor = dispatcherType
            .GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Single();
        var hooks = new IOpenTransportHubOperationHook[] { null! };

        Exception? caught = null;
        try
        {
            _ = ctor.Invoke([hub, services, hooks]);
        }
        catch (TargetInvocationException ex)
        {
            caught = ex.InnerException;
        }

        Expect.That(
            caught is ArgumentException,
            $"expected ArgumentException for null hook entry, got {caught?.GetType().Name ?? "none"}"
        );
    }

    [Test]
    public async Task ThrowingHook_BlockedProblemWriteDoesNotStallGate()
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

        var throwOnFirst = true;
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped<IOpenTransportHubOperationHook>(_ => new OrderedHook(
            "hook",
            [],
            () =>
            {
                if (throwOnFirst)
                {
                    throwOnFirst = false;
                    return new InvalidOperationException("hook-boom");
                }

                return null;
            }
        ));
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;

        var firstProblemWriteStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseFirstProblemWrite = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var blockingServer = new BlockingFirstProblemWriteSession(
            pair.Server,
            firstProblemWriteStarted,
            releaseFirstProblemWrite
        );
        var server = new SessionServer(
            blockingServer,
            new SessionOptions(),
            new TierClaimValidator(),
            catalog,
            (context, ct) =>
                (ValueTask<SessionHandlerScope>)
                    createScopeAsync.Invoke(null, [provider, context, ct])!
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
            static (_, _) => new ValueTask<string?>("t1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var call1 = CallProblemAsync(client, "api/work/ping", null);
        await firstProblemWriteStarted.Task.WaitAsync(Wait).ConfigureAwait(false);

        var ok = await CallUnaryAsync(client, "api/work/ping", null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            ok.Contains("\"ok\"", StringComparison.Ordinal),
            $"call2 must complete while call1's hook-failure PROBLEM write is blocked: {ok}"
        );

        releaseFirstProblemWrite.TrySetResult(true);
        var p1 = await call1.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(p1.Status == 500 && p1.Title == "internal-error", $"p1={p1.Status} {p1.Title}");
    }

    [Test]
    public async Task TokenObservingHook_GatedAndUngated_RunsHandlerAfterLostConnection()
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

            public static class HookLostProbe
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

            public sealed class TokenObservingHook : IOpenTransportHubOperationHook
            {
                public ValueTask BeforeOperationAsync(
                    IServiceProvider services,
                    CallContext context,
                    OperationDescriptor operation,
                    CancellationToken cancellationToken
                )
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "gated", "gated", SequentialUnaryCalls = true)]
            public sealed class GatedHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    HookLostProbe.Record(cancellationToken.IsCancellationRequested);
                    return ValueTask.FromResult(new Ack { Message = request.Tag });
                }
            }

            [OpenTransportHub(typeof(DemoService), "ungated", "ungated")]
            public sealed class UngatedHub
            {
                [OpenTransportOperation("Run", "run", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> RunAsync(WorkRequest request, CancellationToken cancellationToken)
                {
                    HookLostProbe.Record(cancellationToken.IsCancellationRequested);
                    return ValueTask.FromResult(new Ack { Message = request.Tag });
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.HookLostProbe")!;

        foreach (var path in new[] { "api/gated/run", "api/ungated/run" })
        {
            probe.GetMethod("Reset")!.Invoke(null, null);
            var services = new ServiceCollection();
            InvokeAddDemo(assembly, services);
            services.AddScoped(
                typeof(IOpenTransportHubOperationHook),
                assembly.GetType("Demo.TokenObservingHook")!
            );
            var provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
            await using var providerLifetime = provider.ConfigureAwait(false);

            var catalog = (IOperationCatalog)
                Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
            var createScopeAsync = assembly
                .GetType("Demo.DemoBindings")!
                .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;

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
                new TierClaimValidator(),
                catalog,
                (context, ct) =>
                    (ValueTask<SessionHandlerScope>)
                        createScopeAsync.Invoke(null, [provider, context, ct])!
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
                static (_, _) => new ValueTask<string?>("t1")
            );
            await using var clientLifetime = client.ConfigureAwait(false);
            await client
                .HandshakeAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);

            var stream = await client
                .OpenCallAsync(new Open(path, []), CancellationToken.None)
                .ConfigureAwait(false);
            var msg = new ArrayBufferWriter<byte>();
            FrameCodec.Write(
                msg,
                new SessionFrame(FrameType.Message, Encoding.UTF8.GetBytes("""{"tag":"x"}"""))
            );
            await stream
                .WriteAsync(msg.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
            var end = new ArrayBufferWriter<byte>();
            FrameCodec.Write(end, SessionFrame.End);
            await stream
                .WriteAsync(end.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
            await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);

            await inAuthorizer.Task.WaitAsync(Wait).ConfigureAwait(false);
            ((ILostConnection)pair.Client).LoseConnection();
            await pair.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
            releaseAuthorizer.TrySetResult(true);

            var ran = (TaskCompletionSource<bool>)probe.GetProperty("HandlerRan")!.GetValue(null)!;
            await ran.Task.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                (bool)probe.GetProperty("SawCancelledToken")!.GetValue(null)!,
                $"{path}: handler must run with cancellation already signalled"
            );
        }
    }

    [Test]
    public async Task RevocationWhileHookRuns_CancelsHookAndDoesNotRunHandler()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class HookRevokeProbe
            {
                public static int HandlerCalls;
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> PingAsync(CancellationToken cancellationToken)
                {
                    Interlocked.Increment(ref HookRevokeProbe.HandlerCalls);
                    return ValueTask.FromResult(new Ack { Message = "ok" });
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var probe = assembly.GetType("Demo.HookRevokeProbe")!;
        probe.GetField("HandlerCalls")!.SetValue(null, 0);

        var hookEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handleFinished = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped<IOpenTransportHubOperationHook>(_ => new ObservableBlockingHook(
            hookEntered
        ));
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;

        var reports =
            new ConcurrentQueue<(
                CallContext Context,
                Exception Exception,
                ExceptionMappingOutcome Outcome
            )>();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                OnExceptionMapped = (ctx, ex, outcome) => reports.Enqueue((ctx, ex, outcome)),
            },
            new TierClaimValidator(),
            catalog,
            async (context, ct) =>
            {
                var innerScope = await (
                    (ValueTask<SessionHandlerScope>)
                        createScopeAsync.Invoke(null, [provider, context, ct])!
                ).ConfigureAwait(false);
                return new SessionHandlerScope(
                    new TrackingHandler(innerScope.Handler!, 1, handleFinished),
                    innerScope.RecordHubs,
                    innerScope.Owner,
                    innerScope.Attach
                )
                {
                    OnCredentialRefreshed = innerScope.OnCredentialRefreshed,
                };
            }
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
            static (_, _) => new ValueTask<string?>("t1")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var stream = await client
            .OpenCallAsync(new Open("api/work/ping", []), CancellationToken.None)
            .ConfigureAwait(false);
        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);

        await hookEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        await server.RevokeAsync(CancellationToken.None).ConfigureAwait(false);
        await handleFinished.Task.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            (int)probe.GetField("HandlerCalls")!.GetValue(null)! == 0,
            "handler must not run after revocation cancels hook"
        );
        Expect.That(
            reports.IsEmpty,
            $"revocation cancelling hook must not report failure, got {reports.Count}"
        );
    }

    [Test]
    public async Task FileDownloadAndUpload_HookRunsBeforeHandler_FailClosed()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class FaultProbe
            {
                public static int HandlerCalls;
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "files", "files")]
            public sealed class FilesHub
            {
                [OpenTransportOperation("Fetch", "fetch", Transports = OpenTransportTransports.Session)]
                [OpenTransportFile("application/pdf", MaxBytes = 1024)]
                public ValueTask<TransferFile> FetchAsync(CancellationToken cancellationToken)
                {
                    Interlocked.Increment(ref FaultProbe.HandlerCalls);
                    return ValueTask.FromResult(
                        new TransferFile(new System.IO.MemoryStream("x"u8.ToArray()), "application/pdf")
                    );
                }

                [OpenTransportOperation("Put", "put", Transports = OpenTransportTransports.Session)]
                [OpenTransportFile("application/pdf", MaxFileBytes = 1024, MaxTotalBytes = 1024, MinFiles = 1, MaxFiles = 1)]
                public ValueTask<Ack> PutAsync(TransferFile file, CancellationToken cancellationToken)
                {
                    Interlocked.Increment(ref FaultProbe.HandlerCalls);
                    return ValueTask.FromResult(new Ack { Message = "ok" });
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var dispatcher = run.Files["DemoDispatcher.g.cs"];
        Expect.That(
            dispatcher.Contains("RunHubOperationHooksAsync", StringComparison.Ordinal)
                && dispatcher.Contains("WriteDownloadAsync", StringComparison.Ordinal)
                && dispatcher.Contains("SessionFileStream.OpenUpload", StringComparison.Ordinal),
            "file-download and file-upload must invoke hub operation hooks"
        );
        var assembly = run.Load();
        var faultProbe = assembly.GetType("Demo.FaultProbe")!;
        faultProbe.GetField("HandlerCalls")!.SetValue(null, 0);

        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped<IOpenTransportHubOperationHook>(_ => new OrderedHook(
            "file",
            [],
            static () => new InvalidOperationException("file-hook-secret")
        ));
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;

        var mapper = new ConflictMapper();
        var reports =
            new ConcurrentQueue<(
                CallContext Context,
                Exception Exception,
                ExceptionMappingOutcome Outcome
            )>();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (ctx, ex, outcome) => reports.Enqueue((ctx, ex, outcome)),
            },
            new TierClaimValidator(),
            catalog,
            (context, ct) =>
                (ValueTask<SessionHandlerScope>)
                    createScopeAsync.Invoke(null, [provider, context, ct])!
        );
        await using var serverDispose = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("t1")
        );
        await using var clientDispose = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var download = await CallProblemAsync(client, "api/files/fetch", null)
            .ConfigureAwait(false);
        Expect.That(
            download.Status == 500 && download.Title == "internal-error" && download.Detail is null,
            $"download: {download.Status} {download.Title} {download.Detail}"
        );

        var upload = await CallFileUploadProblemAsync(client, "api/files/put")
            .ConfigureAwait(false);
        Expect.That(
            upload.Status == 500 && upload.Title == "internal-error" && upload.Detail is null,
            $"upload: {upload.Status} {upload.Title} {upload.Detail}"
        );

        Expect.That(mapper.Calls == 0, $"mapper must not be consulted, calls={mapper.Calls}");
        Expect.That(
            (int)faultProbe.GetField("HandlerCalls")!.GetValue(null)! == 0,
            "handler must not run when file-shape hooks throw"
        );
        Expect.That(
            reports.Count == 2
                && reports.All(r =>
                    r.Outcome.HubOperationHookFault && !r.Outcome.CallScopeInitializerFault
                ),
            $"expected 2 HubOperationHookFault reports, got {reports.Count}"
        );
    }

    [Test]
    public async Task UnrelatedOperationCanceledExceptionFromHook_FailsClosedAndReleasesGate()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            public static class FaultProbe
            {
                public static int HandlerCalls;
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "work", "work", SequentialUnaryCalls = true)]
            public sealed class WorkHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session, Problems = [409])]
                public ValueTask<Ack> PingAsync(CancellationToken cancellationToken)
                {
                    Interlocked.Increment(ref FaultProbe.HandlerCalls);
                    return ValueTask.FromResult(new Ack { Message = "ok" });
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertClean(run);
        var assembly = run.Load();
        var faultProbe = assembly.GetType("Demo.FaultProbe")!;
        faultProbe.GetField("HandlerCalls")!.SetValue(null, 0);

        Exception? hookFault = new OperationCanceledException("internal-timeout");
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        services.AddScoped<IOpenTransportHubOperationHook>(_ => new OrderedHook(
            "oce",
            [],
            () => hookFault
        ));
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerDispose = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;
        var createScopeAsync = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("CreateScopeAsync", BindingFlags.Public | BindingFlags.Static)!;

        var mapper = new ConflictMapper();
        var reports =
            new ConcurrentQueue<(
                CallContext Context,
                Exception Exception,
                ExceptionMappingOutcome Outcome
            )>();
        var pair = new MemoryDuplexPair(SessionTransportKind.WebTransport, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new SessionOptions
            {
                ExceptionMapper = mapper,
                OnExceptionMapped = (ctx, ex, outcome) => reports.Enqueue((ctx, ex, outcome)),
            },
            new TierClaimValidator(),
            catalog,
            (context, ct) =>
                (ValueTask<SessionHandlerScope>)
                    createScopeAsync.Invoke(null, [provider, context, ct])!
        );
        await using var serverDispose = server.ConfigureAwait(false);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string?>("t1")
        );
        await using var clientDispose = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var problem = await CallProblemAsync(client, "api/work/ping", null).ConfigureAwait(false);
        Expect.That(
            problem.Status == 500 && problem.Title == "internal-error" && problem.Detail is null,
            $"oce: {problem.Status} {problem.Title} {problem.Detail}"
        );
        Expect.That(mapper.Calls == 0, $"mapper must not be consulted, calls={mapper.Calls}");
        Expect.That(
            (int)faultProbe.GetField("HandlerCalls")!.GetValue(null)! == 0,
            "handler must not run when an unrelated OperationCanceledException escapes the hook"
        );
        Expect.That(
            reports.Count == 1
                && reports.All(r =>
                    r.Outcome.HubOperationHookFault && !r.Outcome.CallScopeInitializerFault
                ),
            $"expected HubOperationHookFault report, got {reports.Count}"
        );

        hookFault = null;
        var ok = await CallUnaryAsync(client, "api/work/ping", null).ConfigureAwait(false);
        Expect.That(ok.Contains("\"ok\"", StringComparison.Ordinal), $"ok={ok}");
        Expect.That(
            (int)faultProbe.GetField("HandlerCalls")!.GetValue(null)! == 1,
            "gate must release so a following unary call can run"
        );
    }

    private static void InvokeAddDemo(Assembly assembly, IServiceCollection services)
    {
        var bindings = assembly.GetType("Demo.DemoBindings")!;
        bindings
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services, null]);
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

    private static async Task<string> CallUnaryAsync(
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
        Expect.That(
            reason == FrameReason.None && frame is { Type: FrameType.Message },
            $"expected MESSAGE, got {reason} / {frame?.Type}"
        );
        return Encoding.UTF8.GetString(frame!.Payload.Span);
    }

    private static async Task<Problem> CallFileUploadProblemAsync(SessionClient client, string path)
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);

        var headPayload = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WriteFilePart(
                SessionCodecKind.Json,
                headPayload,
                new FilePart.Head(5, "application/pdf", "a.pdf")
            ) == WireReason.None,
            "write FileHead"
        );
        var headFrame = new ArrayBufferWriter<byte>();
        FrameCodec.Write(
            headFrame,
            new SessionFrame(FrameType.Message, headPayload.WrittenMemory.ToArray())
        );
        await stream
            .WriteAsync(headFrame.WrittenMemory, CancellationToken.None)
            .ConfigureAwait(false);

        var dataFrame = new ArrayBufferWriter<byte>();
        FrameCodec.Write(dataFrame, new SessionFrame(FrameType.Data, "hello"u8.ToArray()));
        await stream
            .WriteAsync(dataFrame.WrittenMemory, CancellationToken.None)
            .ConfigureAwait(false);

        var end = new ArrayBufferWriter<byte>();
        FrameCodec.Write(end, SessionFrame.End);
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);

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
        Expect.That(
            reason == FrameReason.None && frame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {reason} / {frame?.Type}"
        );
        var problemReason = ProtocolCodec.ReadProblem(
            SessionCodecKind.Json,
            frame!.Payload.Span,
            out var problem
        );
        Expect.That(
            problemReason == WireReason.None && problem is not null,
            $"problem decode: {problemReason}"
        );
        return problem!;
    }

    private static async Task<Problem> CallProblemAsync(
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
        Expect.That(
            reason == FrameReason.None && frame is { Type: FrameType.Problem },
            $"expected PROBLEM, got {reason} / {frame?.Type}"
        );
        var problemReason = ProtocolCodec.ReadProblem(
            SessionCodecKind.Json,
            frame!.Payload.Span,
            out var problem
        );
        Expect.That(
            problemReason == WireReason.None && problem is not null,
            $"problem decode: {problemReason}"
        );
        return problem!;
    }

    private sealed class BlockingFirstProblemWriteSession(
        IDuplexSession inner,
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
                    ? new BlockingProblemWriteStream(stream, writeStarted, releaseWrite)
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

    private sealed class BlockingProblemWriteStream(
        IDuplexStream inner,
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
            if (frame.Length > 0 && frame.Span[0] == (byte)FrameType.Problem)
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

    private sealed class RecordingAuthorizer(Action<string> record) : IOpenTransportAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(
            SessionPrincipal? principal,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            record("auth:" + operation.Key);
            return DefaultOpenTransportAuthorizer.Instance.AuthorizeAsync(
                principal,
                operation,
                cancellationToken
            );
        }
    }

    private sealed class RecordingRateLimiter(Func<bool> allow, Action<string, int> record)
        : IOpenTransportRateLimiter
    {
        private int _allowedCount;

        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            var ok = allow();
            var count = ok
                ? Interlocked.Increment(ref _allowedCount)
                : Volatile.Read(ref _allowedCount);
            record("rate:" + context.OperationKey, count);
            return new ValueTask<bool>(ok);
        }
    }

    private sealed class OrderedHook(string name, List<string> log, Func<Exception?> nextFault)
        : IOpenTransportHubOperationHook
    {
        public ValueTask BeforeOperationAsync(
            IServiceProvider services,
            CallContext context,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            log.Add(name);
            var fault = nextFault();
            return fault is null ? ValueTask.CompletedTask : ValueTask.FromException(fault);
        }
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

    private sealed class TrackingHandler(
        IOperationHandler inner,
        int targetCall,
        TaskCompletionSource<bool> targetFinished
    ) : IOperationHandler
    {
        private int _calls;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            var id = Interlocked.Increment(ref _calls);
            try
            {
                await inner.HandleAsync(operation, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (id == targetCall)
                {
                    targetFinished.TrySetResult(true);
                }
            }
        }
    }

    private sealed class ObservableBlockingHook(TaskCompletionSource<bool> entered)
        : IOpenTransportHubOperationHook
    {
        public async ValueTask BeforeOperationAsync(
            IServiceProvider services,
            CallContext context,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            entered.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class BlockingOnceHook(
        Func<bool> shouldBlock,
        TaskCompletionSource<bool> entered
    ) : IOpenTransportHubOperationHook
    {
        public async ValueTask BeforeOperationAsync(
            IServiceProvider services,
            CallContext context,
            OperationDescriptor operation,
            CancellationToken cancellationToken
        )
        {
            if (shouldBlock())
            {
                entered.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class ConflictMapper : IOpenTransportExceptionMapper
    {
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _calls);
            return new ValueTask<Problem?>(
                new Problem(null, [], 409, "conflict", "https://app.example/problems/conflict")
            );
        }
    }

    // Keeps subject constant ("u1") across refresh while exposing the token in the "tier" claim.
    private sealed class TierClaimValidator : ICredentialValidator
    {
        private int _sequence;

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            var seq = Interlocked.Increment(ref _sequence);
            return new ValueTask<CredentialValidation>(
                CredentialValidation.Accept(
                    new SessionPrincipal(
                        "u1",
                        "https://issuer.example",
                        ["User"],
                        now.AddSeconds(seq),
                        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                        {
                            ["tier"] = [token],
                        }
                    ),
                    now.AddMinutes(5 + seq)
                )
            );
        }
    }
}
