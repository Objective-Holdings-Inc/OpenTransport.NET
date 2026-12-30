using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class EndpointPerCallScopeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public void ServiceClassOperationIsRefusedWithOtsv0002()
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
            public sealed class DemoService
            {
                [OpenTransportOperation("Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public ValueTask<Ack> PingAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "pong" });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        AssertHasDiagnostic(run, "OTSV0002", "OpenTransportEndpoint");
    }

    [Test]
    public void EndpointClassValidationReportsOtsvDiagnostics()
    {
        const string baseSource = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }
            """;

        // Missing HandleAsync
        var missing = ServerHarness.GenerateCatalog(
            baseSource
                + """
                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class MissingHandleEndpoint { }
                """
        );
        AssertHasDiagnostic(missing, "OTSV0003", "HandleAsync");

        // Multiple public HandleAsync methods
        var multiple = ServerHarness.GenerateCatalog(
            baseSource
                + """
                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class MultiHandleEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
                    public Task<Ack> HandleAsync(int x, CancellationToken cancellationToken) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(multiple, "OTSV0003", "HandleAsync");

        // Non-public endpoint class
        var hidden = ServerHarness.GenerateCatalog(
            baseSource
                + """
                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                internal sealed class HiddenEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(hidden, "OTSV0002", "only valid on a public type");

        // Abstract endpoint class
        var abstractEp = ServerHarness.GenerateCatalog(
            baseSource
                + """
                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public abstract class AbstractEndpoint
                {
                    public abstract Task<Ack> HandleAsync(CancellationToken cancellationToken);
                }
                """
        );
        AssertHasDiagnostic(abstractEp, "OTSV0002", "invalid-server-attribute");

        // Generic endpoint class
        var genericEp = ServerHarness.GenerateCatalog(
            baseSource
                + """
                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class GenericEndpoint<T>
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(genericEp, "OTSV0002", "invalid-server-attribute");

        // Endpoint nested inside a generic outer class (Arity == 0, IsGenericType == true)
        var nestedGenericEp = ServerHarness.GenerateCatalog(
            baseSource
                + """
                public sealed class Outer<T>
                {
                    [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                    public sealed class NestedEndpoint
                    {
                        public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
                    }
                }
                """
        );
        AssertHasDiagnostic(nestedGenericEp, "OTSV0002", "invalid-server-attribute");

        // References non-service class
        var badService = ServerHarness.GenerateCatalog(
            baseSource
                + """
                public sealed class NotAService { }

                [OpenTransportEndpoint(typeof(NotAService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class BadServiceEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(badService, "OTSV0002", "OpenTransportService");

        // Endpoint also marked as hub (including when [OpenTransportHub] itself is invalid)
        var hubAndEp = ServerHarness.GenerateCatalog(
            baseSource
                + """
                [OpenTransportHub(typeof(DemoService), "hub", "hub")]
                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class DualEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(hubAndEp, "OTSV0002", "invalid-server-attribute");

        var invalidHubAndEp = ServerHarness.GenerateCatalog(
            baseSource
                + """
                public sealed class NotAServiceForHub { }

                [OpenTransportHub(typeof(NotAServiceForHub), "hub", "hub")]
                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class InvalidHubDualEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(
            invalidHubAndEp,
            "OTSV0002",
            "cannot be combined with [OpenTransportService], [OpenTransportHub] or [OpenTransportRecordHub]"
        );

        // [OpenTransportOperation] inside endpoint class
        var opInEp = ServerHarness.GenerateCatalog(
            baseSource
                + """
                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class OpInEndpoint
                {
                    [OpenTransportOperation("Inner", "inner", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(opInEp, "OTSV0002", "invalid-server-attribute");

        // [OpenTransportPush] inside endpoint class
        var pushInEp = ServerHarness.GenerateCatalog(
            baseSource
                + """
                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
                public sealed class PushInEndpoint
                {
                    public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();

                    [OpenTransportPush("Alert", "alert")]
                    public ValueTask<ClientPushResult> AlertAsync(Ack payload, CancellationToken cancellationToken) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(pushInEp, "OTSV0002", "invalid-server-attribute");
    }

    [Test]
    public void GeneratedCodeRegistersEndpointsNotServiceAndUsesScopeFactoryPerCall()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record PingRequest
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

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(PingRequest request, CallContext callContext, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = request.Tag });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var bindings = run.Files["DemoBindings.g.cs"];
        var dispatcher = run.Files["DemoDispatcher.g.cs"];
        var rest = run.Files["DemoRest.g.cs"];

        Expect.That(
            bindings.Contains("AddScoped<global::Demo.PingEndpoint>", StringComparison.Ordinal),
            "AddDemo must register PingEndpoint"
        );
        Expect.That(
            !bindings.Contains("AddScoped<global::Demo.DemoService>", StringComparison.Ordinal),
            "AddDemo must not register DemoService"
        );
        Expect.That(
            bindings.Contains("IServiceScopeFactory", StringComparison.Ordinal),
            "CreateScope must pass IServiceScopeFactory"
        );
        Expect.That(
            !bindings.Contains(
                "GetRequiredService<global::Demo.DemoService>",
                StringComparison.Ordinal
            ),
            "CreateScope must not resolve DemoService"
        );
        Expect.That(
            dispatcher.Contains("CreateAsyncScope", StringComparison.Ordinal),
            "Dispatcher must create a fresh AsyncServiceScope per call"
        );
        Expect.That(
            dispatcher.Contains(
                "GetRequiredService<global::Demo.PingEndpoint>",
                StringComparison.Ordinal
            ),
            "Dispatcher must resolve PingEndpoint from per-call scope"
        );
        Expect.That(
            rest.Contains(
                "GetRequiredService<global::Demo.PingEndpoint>",
                StringComparison.Ordinal
            ),
            "REST must resolve PingEndpoint from per-request scope"
        );
        Expect.That(
            !rest.Contains("DemoService", StringComparison.Ordinal),
            "REST must not reference DemoService"
        );
        Expect.That(
            !bindings.Contains("CreateAsyncScope(services)", StringComparison.Ordinal),
            "hubless service must not allocate an empty session scope"
        );
    }

    [Test]
    public void StreamingEndpointsUseFreshScopePerCall()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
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

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class UploadEndpoint
            {
                public Task<Ack> HandleAsync(IAsyncEnumerable<Chunk> chunks, CancellationToken cancellationToken) =>
                    Task.FromResult(new Ack { Message = "ok" });
            }

            [OpenTransportEndpoint(typeof(DemoService), "Stream", "stream", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class StreamEndpoint
            {
                public IAsyncEnumerable<Chunk> HandleAsync(Chunk request, CancellationToken cancellationToken) =>
                    throw new NotImplementedException();
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var dispatcher = run.Files["DemoDispatcher.g.cs"];
        Expect.That(
            dispatcher.Split("CreateAsyncScope(_serviceScopeFactory)").Length - 1 == 2,
            "both client-stream and server-stream endpoints must open a fresh AsyncServiceScope per call"
        );
        Expect.That(
            dispatcher.Contains(
                "otValidator.ValidateAsync(item, cancellationToken)",
                StringComparison.Ordinal
            ),
            "client-stream validates items with per-call validator"
        );
        Expect.That(
            dispatcher.Contains(
                "otValidator.ValidateAsync(request, cancellationToken)",
                StringComparison.Ordinal
            ),
            "server-stream validates request with per-call validator"
        );
    }

    [Test]
    public void EndpointWithoutDiReferenceUsesFactoryPerCall()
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

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All)]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ok" });
            }
            """;

        var run = ServerHarness.GenerateCatalog(
            source,
            includeSessionRest: false,
            includeDi: false
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var bindings = run.Files["DemoBindings.g.cs"];
        var dispatcher = run.Files["DemoDispatcher.g.cs"];
        Expect.That(
            bindings.Contains("Func<global::Demo.PingEndpoint>", StringComparison.Ordinal),
            "non-DI Bind must take a factory per single endpoint"
        );
        Expect.That(
            dispatcher.Contains("DisposeEndpointAsync", StringComparison.Ordinal),
            "non-DI dispatcher must dispose single endpoints after each call"
        );
    }

    [Test]
    public void PartialRecordHubWithPushAndNoOtherDispatchableOperationsCompilesCleanly()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Note
            {
                [DataMember]
                public required Guid Id { get; init; }

                [DataMember]
                public required string Text { get; init; }
            }

            [DataContract]
            public sealed record NotePatch
            {
                [DataMember]
                public required string Text { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "notes", "notes")]
            [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
            public sealed partial class NotesHub : IRecordHubHandler<NotePatch, Note>
            {
                [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session)]
                public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<NotePatch> patches) =>
                    throw new NotImplementedException();

                [OpenTransportPush("Updated", "updated")]
                public partial ValueTask<ClientPushResult> NotifyUpdatedAsync(
                    Note payload,
                    CancellationToken cancellationToken
                );

                public ValueTask<RecordOpenResult<Note>> OpenAsync(
                    Guid? id,
                    SessionPrincipal principal,
                    CancellationToken cancellationToken
                ) => throw new NotImplementedException();

                public ValueTask<RecordApplyResult<Note>> ApplyAsync(
                    Guid id,
                    NotePatch request,
                    SessionPrincipal principal,
                    CancellationToken cancellationToken
                ) => throw new NotImplementedException();

                public bool MayRead(Guid id, SessionPrincipal principal) => true;
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
    }

    [Test]
    public async Task NonDiPathUsesPerCallValidatorFactoryAndRoutesFactoryFaultThroughStubFaults()
    {
        const string source = """
            namespace Demo;

            public static class NonDiTracker
            {
                private static int _nextId;
                private static int _endpointCreated;
                private static int _endpointLive;
                private static int _endpointDisposed;
                private static int _validatorCreated;
                private static int _validatorDisposed;
                private static int _entered;
                private static int _lastValidatorId;
                private static TaskCompletionSource _bothEntered = NewTcs();
                private static TaskCompletionSource _gate = NewTcs();
                private static readonly object _waitLock = new();
                private static int _targetEp;
                private static int _targetVal;
                private static TaskCompletionSource? _disposalWaiter;

                public static int NextId() => Interlocked.Increment(ref _nextId);
                public static int EndpointCreated => Volatile.Read(ref _endpointCreated);
                public static int EndpointLive => Volatile.Read(ref _endpointLive);
                public static int EndpointDisposed => Volatile.Read(ref _endpointDisposed);
                public static int ValidatorCreated => Volatile.Read(ref _validatorCreated);
                public static int ValidatorDisposed => Volatile.Read(ref _validatorDisposed);
                public static int LastValidatorId => Volatile.Read(ref _lastValidatorId);
                public static Func<PingEndpoint>? FactoryOverride { get; set; }
                public static Func<IRequestValidator<PingRequest>>? ValidatorFactoryOverride { get; set; }

                public static void Reset()
                {
                    _nextId = 0;
                    _endpointCreated = 0;
                    _endpointLive = 0;
                    _endpointDisposed = 0;
                    _validatorCreated = 0;
                    _validatorDisposed = 0;
                    _entered = 0;
                    _lastValidatorId = 0;
                    _bothEntered = NewTcs();
                    _gate = NewTcs();
                    FactoryOverride = null;
                    ValidatorFactoryOverride = null;
                    lock (_waitLock)
                    {
                        _disposalWaiter = null;
                    }
                }

                public static PingEndpoint CreateEndpoint()
                {
                    if (FactoryOverride is { } f)
                    {
                        return f();
                    }

                    return new PingEndpoint();
                }

                public static IRequestValidator<PingRequest> CreateValidator()
                {
                    if (ValidatorFactoryOverride is { } vf)
                    {
                        return vf();
                    }

                    return new PingValidator();
                }

                public static void OnEndpointCreated()
                {
                    Interlocked.Increment(ref _endpointCreated);
                    Interlocked.Increment(ref _endpointLive);
                }

                public static void OnEndpointDisposed()
                {
                    Interlocked.Decrement(ref _endpointLive);
                    Interlocked.Increment(ref _endpointDisposed);
                    CheckWaiter();
                }

                public static void OnValidatorCreated() => Interlocked.Increment(ref _validatorCreated);

                public static void OnValidatorValidated(int id) => Volatile.Write(ref _lastValidatorId, id);

                public static void OnValidatorDisposed()
                {
                    Interlocked.Increment(ref _validatorDisposed);
                    CheckWaiter();
                }

                public static Task WaitForDisposalAsync(int endpointCount, int validatorCount)
                {
                    lock (_waitLock)
                    {
                        if (
                            Volatile.Read(ref _endpointDisposed) >= endpointCount
                            && Volatile.Read(ref _validatorDisposed) >= validatorCount
                        )
                        {
                            return Task.CompletedTask;
                        }

                        _targetEp = endpointCount;
                        _targetVal = validatorCount;
                        _disposalWaiter = NewTcs();
                        return _disposalWaiter.Task;
                    }
                }

                private static void CheckWaiter()
                {
                    lock (_waitLock)
                    {
                        if (
                            _disposalWaiter is not null
                            && Volatile.Read(ref _endpointDisposed) >= _targetEp
                            && Volatile.Read(ref _validatorDisposed) >= _targetVal
                        )
                        {
                            _disposalWaiter.TrySetResult();
                        }
                    }
                }

                public static async Task EnterAndWaitAsync(CancellationToken ct)
                {
                    if (Interlocked.Increment(ref _entered) == 2)
                    {
                        _bothEntered.TrySetResult();
                    }

                    await _gate.Task.WaitAsync(ct).ConfigureAwait(false);
                }

                public static Task WaitForBothEntered() => _bothEntered.Task;
                public static void ReleaseGate() => _gate.TrySetResult();

                private static TaskCompletionSource NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            [DataContract]
            public sealed record PingRequest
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

            public sealed class PingValidator : IRequestValidator<PingRequest>, IAsyncDisposable
            {
                private readonly int _id = NonDiTracker.NextId();
                public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> TagToValidatorId = new();

                public PingValidator()
                {
                    NonDiTracker.OnValidatorCreated();
                }

                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    PingRequest request,
                    CancellationToken cancellationToken
                )
                {
                    TagToValidatorId[request.Tag] = _id;
                    NonDiTracker.OnValidatorValidated(_id);
                    return ValueTask.FromResult<IReadOnlyList<ProblemError>?>(
                        request.Tag == "invalid" ? [new ProblemError("tag", "invalid")] : null
                    );
                }

                public ValueTask DisposeAsync()
                {
                    NonDiTracker.OnValidatorDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 409, 422])]
            public sealed class PingEndpoint : IAsyncDisposable
            {
                private readonly int _id = NonDiTracker.NextId();

                public PingEndpoint()
                {
                    NonDiTracker.OnEndpointCreated();
                }

                public async ValueTask<Ack> HandleAsync(PingRequest request, CancellationToken cancellationToken)
                {
                    if (request.Tag is "first" or "second")
                    {
                        await NonDiTracker.EnterAndWaitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    return new Ack { Message = $"{_id}:{PingValidator.TagToValidatorId[request.Tag]}:0" };
                }

                public ValueTask DisposeAsync()
                {
                    NonDiTracker.OnEndpointDisposed();
                    return ValueTask.CompletedTask;
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(
            source,
            includeSessionRest: false,
            includeDi: false
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var bindingsText = run.Files["DemoBindings.g.cs"];
        Expect.That(
            bindingsText.Contains(
                "Func<global::OpenTransport.Session.IRequestValidator<global::Demo.PingRequest>>?",
                StringComparison.Ordinal
            ),
            "non-DI Bind must take Func<IRequestValidator<T>>? for single endpoints"
        );

        var assembly = run.Load();
        var tracker = assembly.GetType("Demo.NonDiTracker")!;
        tracker.GetMethod("Reset")!.Invoke(null, null);

        var endpointType = assembly.GetType("Demo.PingEndpoint")!;
        var reqType = assembly.GetType("Demo.PingRequest")!;
        var epFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(endpointType),
            tracker.GetMethod("CreateEndpoint")!
        );
        var valFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(typeof(IRequestValidator<>).MakeGenericType(reqType)),
            tracker.GetMethod("CreateValidator")!
        );
        var bindingsType = assembly.GetType("Demo.DemoBindings")!;
        var bindMethod = bindingsType.GetMethod("Bind", BindingFlags.Public | BindingFlags.Static)!;
        var bound = bindMethod.Invoke(null, [epFactory, valFactory])!;
        var catalog = (IOperationCatalog)bound.GetType().GetField("Item1")!.GetValue(bound)!;
        var handler = (IOperationHandler)bound.GetType().GetField("Item2")!.GetValue(bound)!;
        var records =
            (IReadOnlyList<IRecordHub>)bound.GetType().GetField("Item3")!.GetValue(bound)!;

        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            handler,
            records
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
            static (_, _) => new ValueTask<string>("user-token")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // 1. Overlapping parallel calls: distinct endpoint and validator per call, both disposed.
        var call1 = CallJsonAsync(client, "api/ping", """{"tag":"first"}""");
        var call2 = CallJsonAsync(client, "api/ping", """{"tag":"second"}""");
        var bothEntered = (Task)tracker.GetMethod("WaitForBothEntered")!.Invoke(null, null)!;
        await bothEntered.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(GetInt(tracker, "EndpointLive") == 2, "two live non-DI endpoints");
        tracker.GetMethod("ReleaseGate")!.Invoke(null, null);

        var reply1 = await call1.WaitAsync(Wait).ConfigureAwait(false);
        var reply2 = await call2.WaitAsync(Wait).ConfigureAwait(false);
        await ((Task)tracker.GetMethod("WaitForDisposalAsync")!.Invoke(null, [2, 2])!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var (ep1, val1, _) = ParseTriplet(reply1);
        var (ep2, val2, _) = ParseTriplet(reply2);
        Expect.That(ep1 != ep2, $"non-DI parallel calls shared endpoint: {ep1}");
        Expect.That(val1 != val2, $"non-DI parallel calls shared validator: {val1}");
        Expect.That(GetInt(tracker, "EndpointDisposed") == 2, "both non-DI endpoints disposed");
        Expect.That(GetInt(tracker, "ValidatorDisposed") == 2, "both non-DI validators disposed");

        // 2. Throwing non-DI factory hits StubFaults (ProblemException -> 409, unhandled -> 500) and still disposes validator.
        tracker.GetMethod("Reset")!.Invoke(null, null);
        var problemFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(endpointType),
            typeof(EndpointPerCallScopeTests)
                .GetMethod(
                    nameof(ThrowProblemFactory),
                    BindingFlags.NonPublic | BindingFlags.Static
                )!
                .MakeGenericMethod(endpointType)
        );
        tracker.GetProperty("FactoryOverride")!.SetValue(null, problemFactory);
        var problem409 = await CallJsonExpectProblemAsync(client, "api/ping", """{"tag":"p"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            problem409.Status == 409,
            $"expected 409 from factory ProblemException, got {problem409.Status}"
        );
        await ((Task)tracker.GetMethod("WaitForDisposalAsync")!.Invoke(null, [0, 1])!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            GetInt(tracker, "EndpointCreated") == 0,
            "throwing factory created no endpoint"
        );
        Expect.That(
            GetInt(tracker, "ValidatorDisposed") == 1,
            "validator disposed on factory ProblemException"
        );

        tracker.GetMethod("Reset")!.Invoke(null, null);
        var boomFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(endpointType),
            typeof(EndpointPerCallScopeTests)
                .GetMethod(
                    nameof(ThrowUnhandledFactory),
                    BindingFlags.NonPublic | BindingFlags.Static
                )!
                .MakeGenericMethod(endpointType)
        );
        tracker.GetProperty("FactoryOverride")!.SetValue(null, boomFactory);
        var problem500 = await CallJsonExpectProblemAsync(client, "api/ping", """{"tag":"u"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            problem500.Status == 500,
            $"expected 500 from factory exception, got {problem500.Status}"
        );
        await ((Task)tracker.GetMethod("WaitForDisposalAsync")!.Invoke(null, [0, 1])!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            GetInt(tracker, "ValidatorDisposed") == 1,
            "validator disposed on factory exception"
        );

        // 3. Non-DI 422 validation refusal: endpoint never created, validator disposed once.
        tracker.GetMethod("Reset")!.Invoke(null, null);
        var problem422 = await CallJsonExpectProblemAsync(
                client,
                "api/ping",
                """{"tag":"invalid"}"""
            )
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(problem422.Status == 422, $"expected 422, got {problem422.Status}");
        await ((Task)tracker.GetMethod("WaitForDisposalAsync")!.Invoke(null, [0, 1])!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            GetInt(tracker, "EndpointCreated") == 0,
            "non-DI validation refusal must not construct endpoint"
        );
        Expect.That(
            GetInt(tracker, "ValidatorDisposed") == 1,
            "non-DI validator must dispose on validation refusal"
        );

        // 4. Throwing non-DI validator factory hits StubFaults (409 and 500) with EndpointCreated == 0.
        var validatorIfaceType = typeof(IRequestValidator<>).MakeGenericType(reqType);
        tracker.GetMethod("Reset")!.Invoke(null, null);
        var problemValFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(validatorIfaceType),
            typeof(EndpointPerCallScopeTests)
                .GetMethod(
                    nameof(ThrowProblemFactory),
                    BindingFlags.NonPublic | BindingFlags.Static
                )!
                .MakeGenericMethod(validatorIfaceType)
        );
        tracker.GetProperty("ValidatorFactoryOverride")!.SetValue(null, problemValFactory);
        var valFactory409 = await CallJsonExpectProblemAsync(client, "api/ping", """{"tag":"vp"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            valFactory409.Status == 409,
            $"expected 409 from validator factory ProblemException, got {valFactory409.Status}"
        );
        Expect.That(
            GetInt(tracker, "EndpointCreated") == 0,
            "throwing validator factory must not construct endpoint"
        );

        tracker.GetMethod("Reset")!.Invoke(null, null);
        var boomValFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(validatorIfaceType),
            typeof(EndpointPerCallScopeTests)
                .GetMethod(
                    nameof(ThrowUnhandledFactory),
                    BindingFlags.NonPublic | BindingFlags.Static
                )!
                .MakeGenericMethod(validatorIfaceType)
        );
        tracker.GetProperty("ValidatorFactoryOverride")!.SetValue(null, boomValFactory);
        var valFactory500 = await CallJsonExpectProblemAsync(client, "api/ping", """{"tag":"vu"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            valFactory500.Status == 500,
            $"expected 500 from validator factory exception, got {valFactory500.Status}"
        );
        Expect.That(
            GetInt(tracker, "EndpointCreated") == 0,
            "throwing validator factory must not construct endpoint"
        );
    }

    [Test]
    public async Task NonDiStreamingAndDuplexDisposeSyncAndAsyncEndpoints()
    {
        const string source = """
            using System.Runtime.CompilerServices;

            namespace Demo;

            public static class NonDiStreamTracker
            {
                private static int _syncEndpointDisposed;
                private static int _asyncEndpointDisposed;
                private static int _validatorDisposed;
                private static readonly object _waitLock = new();
                private static int _targetSync;
                private static int _targetAsync;
                private static int _targetVal;
                private static TaskCompletionSource? _waiter;

                public static int SyncEndpointDisposed => Volatile.Read(ref _syncEndpointDisposed);
                public static int AsyncEndpointDisposed => Volatile.Read(ref _asyncEndpointDisposed);
                public static int ValidatorDisposed => Volatile.Read(ref _validatorDisposed);

                public static void Reset()
                {
                    _syncEndpointDisposed = 0;
                    _asyncEndpointDisposed = 0;
                    _validatorDisposed = 0;
                    lock (_waitLock)
                    {
                        _waiter = null;
                    }
                }

                public static StreamEndpoint CreateStream() => new();
                public static UploadEndpoint CreateUpload() => new();
                public static ChatEndpoint CreateChat() => new();
                public static IRequestValidator<Chunk> CreateValidator() => new SyncChunkValidator();

                public static void OnSyncEndpointDisposed()
                {
                    Interlocked.Increment(ref _syncEndpointDisposed);
                    CheckWaiter();
                }

                public static void OnAsyncEndpointDisposed()
                {
                    Interlocked.Increment(ref _asyncEndpointDisposed);
                    CheckWaiter();
                }

                public static void OnValidatorDisposed()
                {
                    Interlocked.Increment(ref _validatorDisposed);
                    CheckWaiter();
                }

                public static Task WaitForDisposalAsync(int syncEp, int asyncEp, int val)
                {
                    lock (_waitLock)
                    {
                        if (
                            Volatile.Read(ref _syncEndpointDisposed) >= syncEp
                            && Volatile.Read(ref _asyncEndpointDisposed) >= asyncEp
                            && Volatile.Read(ref _validatorDisposed) >= val
                        )
                        {
                            return Task.CompletedTask;
                        }

                        _targetSync = syncEp;
                        _targetAsync = asyncEp;
                        _targetVal = val;
                        _waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        return _waiter.Task;
                    }
                }

                private static void CheckWaiter()
                {
                    lock (_waitLock)
                    {
                        if (
                            _waiter is not null
                            && Volatile.Read(ref _syncEndpointDisposed) >= _targetSync
                            && Volatile.Read(ref _asyncEndpointDisposed) >= _targetAsync
                            && Volatile.Read(ref _validatorDisposed) >= _targetVal
                        )
                        {
                            _waiter.TrySetResult();
                        }
                    }
                }
            }

            [DataContract]
            public sealed record Chunk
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

            public sealed class SyncChunkValidator : IRequestValidator<Chunk>, IDisposable
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    Chunk request,
                    CancellationToken cancellationToken
                ) => ValueTask.FromResult<IReadOnlyList<ProblemError>?>(null);

                public void Dispose() => NonDiStreamTracker.OnValidatorDisposed();
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Stream", "stream", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class StreamEndpoint : IDisposable
            {
                public async IAsyncEnumerable<Chunk> HandleAsync(
                    Chunk request,
                    [EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    await Task.Yield();
                    yield return new Chunk { Tag = request.Tag };
                }

                public void Dispose() => NonDiStreamTracker.OnSyncEndpointDisposed();
            }

            [OpenTransportEndpoint(typeof(DemoService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class UploadEndpoint : IAsyncDisposable
            {
                public async Task<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        count++;
                    }

                    return new Ack { Message = count.ToString(System.Globalization.CultureInfo.InvariantCulture) };
                }

                public ValueTask DisposeAsync()
                {
                    NonDiStreamTracker.OnAsyncEndpointDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "Chat", "chat", Transports = OpenTransportTransports.Session, Problems = [400, 422])]
            public sealed class ChatEndpoint : IDisposable
            {
                public async IAsyncEnumerable<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> incoming,
                    [EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    await foreach (var item in incoming.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        yield return new Ack { Message = item.Tag };
                    }
                }

                public void Dispose() => NonDiStreamTracker.OnSyncEndpointDisposed();
            }
            """;

        var run = ServerHarness.GenerateCatalog(
            source,
            includeSessionRest: false,
            includeDi: false
        );
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var assembly = run.Load();
        var tracker = assembly.GetType("Demo.NonDiStreamTracker")!;
        tracker.GetMethod("Reset")!.Invoke(null, null);

        var chatType = assembly.GetType("Demo.ChatEndpoint")!;
        var streamType = assembly.GetType("Demo.StreamEndpoint")!;
        var uploadType = assembly.GetType("Demo.UploadEndpoint")!;
        var chunkType = assembly.GetType("Demo.Chunk")!;
        var chatFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(chatType),
            tracker.GetMethod("CreateChat")!
        );
        var streamFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(streamType),
            tracker.GetMethod("CreateStream")!
        );
        var uploadFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(uploadType),
            tracker.GetMethod("CreateUpload")!
        );
        var valFactory = Delegate.CreateDelegate(
            typeof(Func<>).MakeGenericType(typeof(IRequestValidator<>).MakeGenericType(chunkType)),
            tracker.GetMethod("CreateValidator")!
        );

        var bindingsType = assembly.GetType("Demo.DemoBindings")!;
        var bindMethod = bindingsType.GetMethod("Bind", BindingFlags.Public | BindingFlags.Static)!;
        // Ordinal order of singleOps: Chat, Stream, Upload, then chunkValidatorFactory.
        var bound = bindMethod.Invoke(
            null,
            [chatFactory, streamFactory, uploadFactory, valFactory]
        )!;
        var catalog = (IOperationCatalog)bound.GetType().GetField("Item1")!.GetValue(bound)!;
        var handler = (IOperationHandler)bound.GetType().GetField("Item2")!.GetValue(bound)!;
        var records =
            (IReadOnlyList<IRecordHub>)bound.GetType().GetField("Item3")!.GetValue(bound)!;

        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            handler,
            records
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
            static (_, _) => new ValueTask<string>("user-token")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // 1. Server-stream (IDisposable-only endpoint + IDisposable-only validator)
        var ssReply = await CallJsonAsync(client, "api/stream", """{"tag":"s1"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(ssReply.Contains("\"s1\"", StringComparison.Ordinal), $"ss reply {ssReply}");
        await ((Task)tracker.GetMethod("WaitForDisposalAsync")!.Invoke(null, [1, 0, 1])!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // 2. Client-stream (IAsyncDisposable endpoint + IDisposable-only validator)
        var csReply = await CallJsonAsync(client, "api/upload", """{"tag":"c1"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(csReply.Contains("\"1\"", StringComparison.Ordinal), $"cs reply {csReply}");
        await ((Task)tracker.GetMethod("WaitForDisposalAsync")!.Invoke(null, [1, 1, 2])!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // 3. Duplex (IDisposable-only endpoint + IDisposable-only validator)
        var dup = await client
            .OpenCallAsync(new Open("api/chat", []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(dup, """{"tag":"d1"}""").WaitAsync(Wait).ConfigureAwait(false);
        var dupMsg = await ReadFrameAsync(dup, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(dupMsg.Type == FrameType.Message, $"dup reply {dupMsg.Type}");
        await WriteEndAsync(dup).WaitAsync(Wait).ConfigureAwait(false);
        var dupEnd = await ReadFrameAsync(dup, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(dupEnd.Type == FrameType.End, $"dup end {dupEnd.Type}");
        await ((Task)tracker.GetMethod("WaitForDisposalAsync")!.Invoke(null, [2, 1, 3])!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            GetInt(tracker, "SyncEndpointDisposed") == 2,
            "both IDisposable-only endpoints must dispose"
        );
        Expect.That(
            GetInt(tracker, "AsyncEndpointDisposed") == 1,
            "IAsyncDisposable endpoint must dispose"
        );
        Expect.That(
            GetInt(tracker, "ValidatorDisposed") == 3,
            "all 3 IDisposable-only validators must dispose"
        );
    }

    [Test]
    public void CollidingClosedGenericValidatorsDisambiguateDeterministically()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record PayloadA
            {
                [DataMember]
                public required string Name { get; init; }
            }

            [DataContract]
            public sealed record PayloadB
            {
                [DataMember]
                public required int Count { get; init; }
            }

            [DataContract]
            public sealed record Envelope<T>
            {
                [DataMember]
                public required T Value { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "SendB", "send-b", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class SendBEndpoint
            {
                public ValueTask<Ack> HandleAsync(Envelope<PayloadB> request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "b" });
            }

            [OpenTransportEndpoint(typeof(DemoService), "SendA", "send-a", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class SendAEndpoint
            {
                public ValueTask<Ack> HandleAsync(Envelope<PayloadA> request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "a" });
            }

            [OpenTransportHub(typeof(DemoService), "hub", "hub")]
            public sealed class EnvelopeHub
            {
                [OpenTransportOperation("HubB", "hub-b", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> HubBAsync(Envelope<PayloadB> request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "hb" });

                [OpenTransportOperation("HubA", "hub-a", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> HubAAsync(Envelope<PayloadA> request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "ha" });
            }
            """;

        // 1. DI compilation (hub validators disambiguate in Bind, CreateScope, WriteDiCreateScope, and Dispatcher).
        var diRun = ServerHarness.GenerateCatalog(
            source,
            includeSessionRest: true,
            includeDi: true
        );
        Expect.That(
            diRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", diRun.GeneratorDiagnostics)
        );
        Expect.That(diRun.CompileProblems.Count == 0, string.Join("\n", diRun.CompileProblems));
        var diBindings = diRun.Files["DemoBindings.g.cs"];
        Expect.That(
            diBindings.Contains(
                "IRequestValidator<global::Demo.Envelope<global::Demo.PayloadA>>? envelopeValidator1 = null",
                StringComparison.Ordinal
            ),
            "Envelope<PayloadA> must deterministically bind to envelopeValidator1"
        );
        Expect.That(
            diBindings.Contains(
                "IRequestValidator<global::Demo.Envelope<global::Demo.PayloadB>>? envelopeValidator2 = null",
                StringComparison.Ordinal
            ),
            "Envelope<PayloadB> must deterministically bind to envelopeValidator2"
        );

        // 2. Non-DI compilation (both hub validators and single-endpoint validator factories disambiguate cleanly).
        var nonDiRun = ServerHarness.GenerateCatalog(
            source,
            includeSessionRest: false,
            includeDi: false
        );
        Expect.That(
            nonDiRun.GeneratorDiagnostics.Length == 0,
            string.Join("\n", nonDiRun.GeneratorDiagnostics)
        );
        Expect.That(
            nonDiRun.CompileProblems.Count == 0,
            string.Join("\n", nonDiRun.CompileProblems)
        );
        var nonDiBindings = nonDiRun.Files["DemoBindings.g.cs"];
        Expect.That(
            nonDiBindings.Contains(
                "Func<global::OpenTransport.Session.IRequestValidator<global::Demo.Envelope<global::Demo.PayloadA>>>? envelopeValidatorFactory1 = null",
                StringComparison.Ordinal
            ),
            "non-DI Envelope<PayloadA> must deterministically bind to envelopeValidatorFactory1"
        );
        Expect.That(
            nonDiBindings.Contains(
                "Func<global::OpenTransport.Session.IRequestValidator<global::Demo.Envelope<global::Demo.PayloadB>>>? envelopeValidatorFactory2 = null",
                StringComparison.Ordinal
            ),
            "non-DI Envelope<PayloadB> must deterministically bind to envelopeValidatorFactory2"
        );
    }

    private static T ThrowProblemFactory<T>() =>
        throw new ProblemException(ProblemCodes.Create(409, "conflict"));

    private static T ThrowUnhandledFactory<T>() =>
        throw new InvalidOperationException("factory-boom");

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task SessionCreatesFreshScopePerCallAndKeepsHubPerSession(
        SessionTransportKind transport
    )
    {
        var run = CompileRuntimeScenario();
        var assembly = run.Load();
        var state = assembly.GetType("Demo.ScopeTrackerState")!;
        state.GetMethod("Reset")!.Invoke(null, null);

        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        RegisterScopedDependencies(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerScope = provider.ConfigureAwait(false);

        var catalog = CreateCatalog(assembly);
        var scopeFactory = CreateScopeFactoryDelegate(assembly);

        var pair = new MemoryDuplexPair(transport, SessionCodecKind.Json);
        var handlerScope = scopeFactory(provider);
        await using var handlerLifetime = handlerScope.ConfigureAwait(false);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            handlerScope.Handler,
            handlerScope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        handlerScope.Attach?.Invoke(server);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("user-token")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // Before any single-endpoint call: zero endpoints created, one hub created for the session (OT-SES-600).
        Expect.That(
            GetInt(state, "EndpointCreated") == 0,
            "endpoint must not build at session start"
        );
        Expect.That(GetInt(state, "HubCreated") == 1, "hub must build once per session");
        Expect.That(GetInt(state, "HubDisposed") == 0, "hub must stay alive during session");

        // Launch two overlapping parallel calls to the single endpoint on the SAME session.
        var call1 = CallJsonAsync(client, "api/ping", """{"tag":"first"}""");
        var call2 = CallJsonAsync(client, "api/ping", """{"tag":"second"}""");

        // Wait until both calls are concurrently inside HandleAsync.
        var bothEntered = (Task)state.GetMethod("WaitForBothEntered")!.Invoke(null, null)!;
        await bothEntered.WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            GetInt(state, "EndpointLive") == 2,
            "two parallel calls must hold two endpoints"
        );
        state.GetMethod("ReleaseGate")!.Invoke(null, null);

        var reply1 = await call1.WaitAsync(Wait).ConfigureAwait(false);
        var reply2 = await call2.WaitAsync(Wait).ConfigureAwait(false);
        var bothDisposed = (Task)state.GetMethod("WaitForBothDisposed")!.Invoke(null, null)!;
        await bothDisposed.WaitAsync(Wait).ConfigureAwait(false);

        var (ep1, dep1, val1) = ParseTriplet(reply1);
        var (ep2, dep2, val2) = ParseTriplet(reply2);
        Expect.That(ep1 != ep2, $"parallel calls shared endpoint instance: {ep1}");
        Expect.That(dep1 != dep2, $"parallel calls shared scoped dependency: {dep1}");
        Expect.That(val1 != val2, $"parallel calls shared scoped validator: {val1}");
        Expect.That(GetInt(state, "EndpointCreated") == 2, "expected 2 endpoint instances");
        Expect.That(
            GetInt(state, "EndpointDisposed") == 2,
            "endpoints must dispose after each call"
        );
        Expect.That(
            GetInt(state, "ValidatorDisposed") == 2,
            "validators must dispose after each call"
        );
        Expect.That(GetInt(state, "DepDisposed") == 2, "scoped deps must dispose after each call");

        // Hub calls on the SAME session reuse the exact same hub instance (OT-SES-600).
        var hubReply1 = await CallJsonAsync(client, "api/room/touch", null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var hubReply2 = await CallJsonAsync(client, "api/room/touch", null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var (hub1, hdep1, _) = ParseTriplet(hubReply1);
        var (hub2, hdep2, _) = ParseTriplet(hubReply2);
        Expect.That(hub1 == hub2, $"session hub changed between calls: {hub1} vs {hub2}");
        Expect.That(hdep1 == hdep2, $"session hub dep changed between calls: {hdep1} vs {hdep2}");
        Expect.That(
            hdep1 != dep1 && hdep1 != dep2,
            "hub dep must be distinct from single-call deps"
        );
        Expect.That(GetInt(state, "HubDisposed") == 0, "hub must not dispose before session ends");

        // Closing the session disposes the session handler scope (and therefore the hub).
        await handlerScope.DisposeAsync().ConfigureAwait(false);
        Expect.That(GetInt(state, "HubDisposed") == 1, "hub must dispose when session ends");
    }

    [Test]
    public async Task RestCreatesFreshScopePerCallAndSupportsAnonymousDownloadWebhookAndDenyAll()
    {
        var run = CompileRuntimeScenario();
        var assembly = run.Load();
        var state = assembly.GetType("Demo.ScopeTrackerState")!;
        state.GetMethod("Reset")!.Invoke(null, null);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddDemo(assembly, builder.Services);
        RegisterScopedDependencies(assembly, builder.Services);
        var app = builder.Build();
        var options = RestHost.Start(
            new RestHostOptions(["https://app.example"], new AllowUserValidator())
        );
        InvokeMapDemoRest(assembly, app, options);
        await app.StartAsync().ConfigureAwait(false);

        try
        {
            using var client = app.GetTestClient();

            // Two overlapping parallel role-gated POST calls to the single endpoint.
            var gateTask = Task.Run(async () =>
            {
                var bothEntered = (Task)state.GetMethod("WaitForBothEntered")!.Invoke(null, null)!;
                await bothEntered.WaitAsync(Wait).ConfigureAwait(false);
                var live = GetInt(state, "EndpointLive");
                state.GetMethod("ReleaseGate")!.Invoke(null, null);
                return live;
            });
            var responses = await Task.WhenAll(
                    SendJsonPostAsync(client, "/api/ping", """{"tag":"first"}""", "user-token"),
                    SendJsonPostAsync(client, "/api/ping", """{"tag":"second"}""", "user-token")
                )
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            using var resp1 = responses[0];
            using var resp2 = responses[1];
            var liveDuringOverlap = await gateTask.ConfigureAwait(false);
            Expect.That(liveDuringOverlap == 2, "two REST calls must hold two endpoints");
            Expect.That(resp1.StatusCode == HttpStatusCode.OK, $"resp1 {resp1.StatusCode}");
            Expect.That(resp2.StatusCode == HttpStatusCode.OK, $"resp2 {resp2.StatusCode}");
            var bothDisposed = (Task)state.GetMethod("WaitForBothDisposed")!.Invoke(null, null)!;
            await bothDisposed.WaitAsync(Wait).ConfigureAwait(false);

            var (ep1, dep1, val1) = ParseTriplet(
                await resp1.Content.ReadAsStringAsync().ConfigureAwait(false)
            );
            var (ep2, dep2, val2) = ParseTriplet(
                await resp2.Content.ReadAsStringAsync().ConfigureAwait(false)
            );
            Expect.That(ep1 != ep2, $"parallel REST calls shared endpoint: {ep1}");
            Expect.That(dep1 != dep2, $"parallel REST calls shared dep: {dep1}");
            Expect.That(val1 != val2, $"parallel REST calls shared validator: {val1}");
            Expect.That(
                GetInt(state, "EndpointDisposed") == 2,
                "REST endpoints must dispose per call"
            );
            Expect.That(GetInt(state, "DepDisposed") == 2, "REST deps must dispose per call");

            // Anonymous download single endpoint (no Authorization header).
            using var dlReq = new HttpRequestMessage(HttpMethod.Get, "/api/download");
            dlReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var dlResp = await client.SendAsync(dlReq).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(dlResp.StatusCode == HttpStatusCode.OK, $"download {dlResp.StatusCode}");
            using var dlDoc = JsonDocument.Parse(
                await dlResp.Content.ReadAsStringAsync().ConfigureAwait(false)
            );
            Expect.That(
                dlDoc.RootElement.GetProperty("fileName").GetString() == "report.txt",
                "download filename"
            );

            // Anonymous webhook single endpoint (no Authorization header).
            using var whResp = await SendJsonPostAsync(
                    client,
                    "/api/webhook",
                    """{"event":"paid"}""",
                    token: null
                )
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(whResp.StatusCode == HttpStatusCode.OK, $"webhook {whResp.StatusCode}");

            // Deny-all single endpoint without principal -> 401.
            using var anonLockReq = new HttpRequestMessage(HttpMethod.Delete, "/api/locked");
            anonLockReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var anonLockResp = await client
                .SendAsync(anonLockReq)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                anonLockResp.StatusCode == HttpStatusCode.Unauthorized,
                $"locked without principal {anonLockResp.StatusCode}"
            );

            // Deny-all single endpoint (even with valid bearer token -> 403).
            using var lockReq = new HttpRequestMessage(HttpMethod.Delete, "/api/locked");
            lockReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            lockReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "user-token");
            using var lockResp = await client
                .SendAsync(lockReq)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                lockResp.StatusCode == HttpStatusCode.Forbidden,
                $"locked {lockResp.StatusCode}"
            );
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task RestInvalidRequestsDoNotConstructEndpoint()
    {
        var run = CompileRuntimeScenario();
        var assembly = run.Load();
        var state = assembly.GetType("Demo.ScopeTrackerState")!;
        state.GetMethod("Reset")!.Invoke(null, null);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddDemo(assembly, builder.Services);
        RegisterScopedDependencies(assembly, builder.Services);
        var app = builder.Build();
        var options = RestHost.Start(
            new RestHostOptions(["https://app.example"], new AllowUserValidator())
        );
        InvokeMapDemoRest(assembly, app, options);
        await app.StartAsync().ConfigureAwait(false);

        try
        {
            using var client = app.GetTestClient();

            // Decode failure -> 400 without constructing endpoint or validator.
            using var badJsonResp = await SendJsonPostAsync(
                    client,
                    "/api/ping",
                    """{"tag":123}""",
                    "user-token"
                )
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                badJsonResp.StatusCode == HttpStatusCode.BadRequest,
                $"bad json {badJsonResp.StatusCode}"
            );
            Expect.That(
                GetInt(state, "EndpointCreated") == 0,
                "invalid JSON REST request must not construct endpoint"
            );

            // Validation refusal -> 422 without constructing endpoint; validator and scoped dep dispose.
            using var invalidResp = await SendJsonPostAsync(
                    client,
                    "/api/ping",
                    """{"tag":"invalid"}""",
                    "user-token"
                )
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(
                invalidResp.StatusCode == HttpStatusCode.UnprocessableEntity,
                $"validation refusal {invalidResp.StatusCode}"
            );
            await WaitForDisposalAsync(state, 0, 1, 1).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                GetInt(state, "EndpointCreated") == 0,
                "validation-refused REST request must not construct endpoint"
            );
            Expect.That(GetInt(state, "ValidatorDisposed") == 1, "validator disposed");
            Expect.That(GetInt(state, "DepDisposed") == 1, "scoped dep disposed");
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task SessionDisposesPerCallScopeOnValidationProblemUnhandledCancellationAndPeerReset(
        SessionTransportKind transport
    )
    {
        var run = CompileRuntimeScenario();
        var assembly = run.Load();
        var state = assembly.GetType("Demo.ScopeTrackerState")!;

        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        RegisterScopedDependencies(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerScope = provider.ConfigureAwait(false);

        var catalog = CreateCatalog(assembly);
        var scopeFactory = CreateScopeFactoryDelegate(assembly);

        var pair = new MemoryDuplexPair(transport, SessionCodecKind.Json);
        var handlerScope = scopeFactory(provider);
        await using var handlerLifetime = handlerScope.ConfigureAwait(false);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            handlerScope.Handler,
            handlerScope.RecordHubs
        );
        await using var serverLifetime = server.ConfigureAwait(false);
        handlerScope.Attach?.Invoke(server);
        server.Start();

        var client = new SessionClient(
            pair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("user-token")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // 1. Validation refusal (422): endpoint not constructed; validator & dep disposed once.
        state.GetMethod("Reset")!.Invoke(null, null);
        var valProblem = await CallJsonExpectProblemAsync(
                client,
                "api/ping",
                """{"tag":"invalid"}"""
            )
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(valProblem.Status == 422, $"expected 422, got {valProblem.Status}");
        await WaitForDisposalAsync(state, 0, 1, 1).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(GetInt(state, "EndpointCreated") == 0, "validation refusal skipped endpoint");
        Expect.That(GetInt(state, "EndpointDisposed") == 0, "no endpoint to dispose");
        Expect.That(GetInt(state, "ValidatorDisposed") == 1, "validator disposed once");
        Expect.That(GetInt(state, "DepDisposed") == 1, "dep disposed once");

        // 2. ProblemException (409): endpoint, validator & dep disposed once.
        state.GetMethod("Reset")!.Invoke(null, null);
        var appProblem = await CallJsonExpectProblemAsync(
                client,
                "api/ping",
                """{"tag":"problem"}"""
            )
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(appProblem.Status == 409, $"expected 409, got {appProblem.Status}");
        await WaitForDisposalAsync(state, 1, 1, 1).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(GetInt(state, "EndpointCreated") == 1, "endpoint created once");
        Expect.That(GetInt(state, "EndpointDisposed") == 1, "endpoint disposed once");
        Expect.That(GetInt(state, "ValidatorDisposed") == 1, "validator disposed once");
        Expect.That(GetInt(state, "DepDisposed") == 1, "dep disposed once");

        // 3. Unhandled exception (500): endpoint, validator & dep disposed once.
        state.GetMethod("Reset")!.Invoke(null, null);
        var unhandledProblem = await CallJsonExpectProblemAsync(
                client,
                "api/ping",
                """{"tag":"throw"}"""
            )
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(unhandledProblem.Status == 500, $"expected 500, got {unhandledProblem.Status}");
        await WaitForDisposalAsync(state, 1, 1, 1).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(GetInt(state, "EndpointCreated") == 1, "endpoint created once");
        Expect.That(GetInt(state, "EndpointDisposed") == 1, "endpoint disposed once");
        Expect.That(GetInt(state, "ValidatorDisposed") == 1, "validator disposed once");
        Expect.That(GetInt(state, "DepDisposed") == 1, "dep disposed once");

        // 4. Peer reset mid-call: endpoint, validator & dep disposed once.
        state.GetMethod("Reset")!.Invoke(null, null);
        var resetStream = await OpenAndSendUnaryAsync(client, "api/ping", """{"tag":"wait"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await ((Task)state.GetMethod("WaitForSingleEntered")!.Invoke(null, null)!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await resetStream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WaitForDisposalAsync(state, 1, 1, 1).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(GetInt(state, "EndpointCreated") == 1, "peer-reset endpoint created once");
        Expect.That(GetInt(state, "EndpointDisposed") == 1, "peer-reset endpoint disposed once");
        Expect.That(GetInt(state, "ValidatorDisposed") == 1, "peer-reset validator disposed once");
        Expect.That(GetInt(state, "DepDisposed") == 1, "peer-reset dep disposed once");

        // 5. Server cancellation mid-call: endpoint, validator & dep disposed once.
        state.GetMethod("Reset")!.Invoke(null, null);
        _ = await OpenAndSendUnaryAsync(client, "api/ping", """{"tag":"wait"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await ((Task)state.GetMethod("WaitForSingleEntered")!.Invoke(null, null)!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await server.DisposeAsync().AsTask().WaitAsync(Wait).ConfigureAwait(false);
        await WaitForDisposalAsync(state, 1, 1, 1).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(GetInt(state, "EndpointCreated") == 1, "cancelled endpoint created once");
        Expect.That(GetInt(state, "EndpointDisposed") == 1, "cancelled endpoint disposed once");
        Expect.That(GetInt(state, "ValidatorDisposed") == 1, "cancelled validator disposed once");
        Expect.That(GetInt(state, "DepDisposed") == 1, "cancelled dep disposed once");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task StreamingAndDuplexSingleEndpointsUseAndDisposePerCallScope(
        SessionTransportKind transport
    )
    {
        const string source = """
            using System.Runtime.CompilerServices;
            using Microsoft.Extensions.DependencyInjection;

            namespace Demo;

            public static class StreamTracker
            {
                private static int _nextId;
                private static int _endpointCreated;
                private static int _endpointDisposed;
                private static int _validatorDisposed;
                private static int _depDisposed;
                private static TaskCompletionSource _streamEntered = NewTcs();
                private static readonly object _waitLock = new();
                private static int _targetEp;
                private static int _targetVal;
                private static int _targetDep;
                private static TaskCompletionSource? _disposalWaiter;

                public static int NextId() => Interlocked.Increment(ref _nextId);
                public static int EndpointCreated => Volatile.Read(ref _endpointCreated);
                public static int EndpointDisposed => Volatile.Read(ref _endpointDisposed);
                public static int ValidatorDisposed => Volatile.Read(ref _validatorDisposed);
                public static int DepDisposed => Volatile.Read(ref _depDisposed);

                public static void Reset()
                {
                    _nextId = 0;
                    _endpointCreated = 0;
                    _endpointDisposed = 0;
                    _validatorDisposed = 0;
                    _depDisposed = 0;
                    _streamEntered = NewTcs();
                    lock (_waitLock)
                    {
                        _disposalWaiter = null;
                    }
                }

                public static void OnEndpointCreated() => Interlocked.Increment(ref _endpointCreated);

                public static void OnEndpointDisposed()
                {
                    Interlocked.Increment(ref _endpointDisposed);
                    CheckWaiter();
                }

                public static void OnValidatorDisposed()
                {
                    Interlocked.Increment(ref _validatorDisposed);
                    CheckWaiter();
                }

                public static void OnDepDisposed()
                {
                    Interlocked.Increment(ref _depDisposed);
                    CheckWaiter();
                }

                public static void OnStreamEntered() => _streamEntered.TrySetResult();
                public static Task WaitForStreamEntered() => _streamEntered.Task;

                public static Task WaitForDisposalAsync(int ep, int val, int dep)
                {
                    lock (_waitLock)
                    {
                        if (
                            Volatile.Read(ref _endpointDisposed) >= ep
                            && Volatile.Read(ref _validatorDisposed) >= val
                            && Volatile.Read(ref _depDisposed) >= dep
                        )
                        {
                            return Task.CompletedTask;
                        }

                        _targetEp = ep;
                        _targetVal = val;
                        _targetDep = dep;
                        _disposalWaiter = NewTcs();
                        return _disposalWaiter.Task;
                    }
                }

                private static void CheckWaiter()
                {
                    lock (_waitLock)
                    {
                        if (
                            _disposalWaiter is not null
                            && Volatile.Read(ref _endpointDisposed) >= _targetEp
                            && Volatile.Read(ref _validatorDisposed) >= _targetVal
                            && Volatile.Read(ref _depDisposed) >= _targetDep
                        )
                        {
                            _disposalWaiter.TrySetResult();
                        }
                    }
                }

                private static TaskCompletionSource NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public sealed class ScopedDep : IAsyncDisposable
            {
                public int Id { get; } = StreamTracker.NextId();
                public ValueTask DisposeAsync()
                {
                    StreamTracker.OnDepDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            [DataContract]
            public sealed record Chunk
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

            public sealed class ChunkValidator : IRequestValidator<Chunk>, IAsyncDisposable
            {
                public int Id { get; } = StreamTracker.NextId();
                public ScopedDep Dep { get; }

                public ChunkValidator(ScopedDep dep)
                {
                    Dep = dep;
                }

                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    Chunk request,
                    CancellationToken cancellationToken
                ) =>
                    ValueTask.FromResult<IReadOnlyList<ProblemError>?>(
                        request.Tag == "invalid" ? [new ProblemError("tag", "invalid")] : null
                    );

                public ValueTask DisposeAsync()
                {
                    StreamTracker.OnValidatorDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Stream", "stream", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class StreamEndpoint : IAsyncDisposable
            {
                private readonly ScopedDep _dep;
                private readonly IRequestValidator<Chunk> _validator;

                public StreamEndpoint(ScopedDep dep, IRequestValidator<Chunk> validator)
                {
                    _dep = dep;
                    _validator = validator;
                    StreamTracker.OnEndpointCreated();
                }

                public async IAsyncEnumerable<Chunk> HandleAsync(
                    Chunk request,
                    [EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    yield return new Chunk { Tag = $"first:{_dep.Id}:{((ChunkValidator)_validator).Id}" };
                    StreamTracker.OnStreamEntered();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                }

                public ValueTask DisposeAsync()
                {
                    StreamTracker.OnEndpointDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 422])]
            public sealed class UploadEndpoint : IAsyncDisposable
            {
                private readonly ScopedDep _dep;
                private readonly IRequestValidator<Chunk> _validator;

                public UploadEndpoint(ScopedDep dep, IRequestValidator<Chunk> validator)
                {
                    _dep = dep;
                    _validator = validator;
                    StreamTracker.OnEndpointCreated();
                }

                public async Task<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> chunks,
                    CancellationToken cancellationToken
                )
                {
                    var count = 0;
                    await foreach (var _ in chunks.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        count++;
                        StreamTracker.OnStreamEntered();
                    }

                    return new Ack { Message = $"{count}:{_dep.Id}:{((ChunkValidator)_validator).Id}" };
                }

                public ValueTask DisposeAsync()
                {
                    StreamTracker.OnEndpointDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "Chat", "chat", Transports = OpenTransportTransports.Session, Problems = [400, 422])]
            public sealed class ChatEndpoint : IAsyncDisposable
            {
                private readonly int _id = StreamTracker.NextId();
                private readonly ScopedDep _dep;
                private readonly IRequestValidator<Chunk> _validator;

                public ChatEndpoint(ScopedDep dep, IRequestValidator<Chunk> validator)
                {
                    _dep = dep;
                    _validator = validator;
                    StreamTracker.OnEndpointCreated();
                }

                public async IAsyncEnumerable<Ack> HandleAsync(
                    IAsyncEnumerable<Chunk> incoming,
                    [EnumeratorCancellation] CancellationToken cancellationToken
                )
                {
                    await foreach (var item in incoming.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        yield return new Ack
                        {
                            Message = $"{_id}:{_dep.Id}:{((ChunkValidator)_validator).Id}",
                        };
                    }
                }

                public ValueTask DisposeAsync()
                {
                    StreamTracker.OnEndpointDisposed();
                    return ValueTask.CompletedTask;
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var dispatcher = run.Files["DemoDispatcher.g.cs"];
        Expect.That(
            dispatcher.Split("CreateAsyncScope(_serviceScopeFactory)").Length - 1 == 3,
            "server-stream, client-stream, and duplex must each open a fresh per-call AsyncServiceScope"
        );
        Expect.That(
            dispatcher.Contains(
                "otValidator.ValidateAsync(item, cancellationToken)",
                StringComparison.Ordinal
            ),
            "duplex must validate incoming items with per-call otValidator"
        );

        var assembly = run.Load();
        var tracker = assembly.GetType("Demo.StreamTracker")!;
        tracker.GetMethod("Reset")!.Invoke(null, null);

        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        var dep = assembly.GetType("Demo.ScopedDep")!;
        var chunk = assembly.GetType("Demo.Chunk")!;
        var validator = assembly.GetType("Demo.ChunkValidator")!;
        services.AddScoped(dep);
        services.AddScoped(typeof(IRequestValidator<>).MakeGenericType(chunk), validator);

        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerScope = provider.ConfigureAwait(false);

        var catalog = CreateCatalog(assembly);
        var scopeFactory = CreateScopeFactoryDelegate(assembly);
        var pair = new MemoryDuplexPair(transport, SessionCodecKind.Json);
        var handlerScope = scopeFactory(provider);
        await using var handlerLifetime = handlerScope.ConfigureAwait(false);
        var server = new SessionServer(
            pair.Server,
            new OpenTransport.Session.SessionOptions(),
            new AllowUserValidator(),
            catalog,
            handlerScope.Handler,
            handlerScope.RecordHubs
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
            static (_, _) => new ValueTask<string>("user-token")
        );
        await using var clientLifetime = client.ConfigureAwait(false);
        await client
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        // 1. Server-stream early cancellation via peer reset after first item.
        var ssStream = await OpenAndSendUnaryAsync(client, "api/stream", """{"tag":"go"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var firstFrame = await ReadFrameAsync(ssStream, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            firstFrame.Type == FrameType.Message,
            $"expected first item, got {firstFrame.Type}"
        );
        await ((Task)tracker.GetMethod("WaitForStreamEntered")!.Invoke(null, null)!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await ssStream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WaitForDisposalAsync(tracker, 1, 1, 1).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(GetInt(tracker, "EndpointDisposed") == 1, "server-stream endpoint disposed");
        Expect.That(GetInt(tracker, "ValidatorDisposed") == 1, "server-stream validator disposed");
        Expect.That(GetInt(tracker, "DepDisposed") == 1, "server-stream dep disposed");

        // 2. Client-stream abort before End (zero leaked instances) followed by valid client-stream call.
        tracker.GetMethod("Reset")!.Invoke(null, null);
        var csAbort = await client
            .OpenCallAsync(new Open("api/upload", []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(csAbort, """{"tag":"part1"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await ((Task)tracker.GetMethod("WaitForStreamEntered")!.Invoke(null, null)!)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await csAbort
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WaitForDisposalAsync(tracker, 1, 1, 1).WaitAsync(Wait).ConfigureAwait(false);
        var csOk = await CallJsonAsync(client, "api/upload", """{"tag":"part1"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WaitForDisposalAsync(tracker, 2, 2, 2).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            GetInt(tracker, "EndpointCreated") == 2,
            "incremental client-stream constructed endpoint for both calls"
        );
        Expect.That(
            GetInt(tracker, "EndpointDisposed") == 2,
            "both client-stream endpoints disposed"
        );
        Expect.That(
            GetInt(tracker, "ValidatorDisposed") == 2,
            "both client-stream validators disposed"
        );
        Expect.That(GetInt(tracker, "DepDisposed") == 2, "both client-stream deps disposed");
        Expect.That(ParseTriplet(csOk).First == 1, "client-stream received 1 chunk");

        // 3. Single-endpoint duplex: normal call + validation-refused call have distinct per-call scopes and both dispose.
        tracker.GetMethod("Reset")!.Invoke(null, null);
        var dup1 = await client
            .OpenCallAsync(new Open("api/chat", []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(dup1, """{"tag":"hello"}""").WaitAsync(Wait).ConfigureAwait(false);
        var dup1Reply = await ReadFrameAsync(dup1, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(dup1Reply.Type == FrameType.Message, $"duplex reply {dup1Reply.Type}");
        var (dEp1, dDep1, dVal1) = ParseTriplet(Encoding.UTF8.GetString(dup1Reply.Payload.Span));
        await WriteEndAsync(dup1).WaitAsync(Wait).ConfigureAwait(false);
        var dup1End = await ReadFrameAsync(dup1, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(dup1End.Type == FrameType.End, $"duplex end {dup1End.Type}");
        await WaitForDisposalAsync(tracker, 1, 1, 1).WaitAsync(Wait).ConfigureAwait(false);

        var dup2 = await client
            .OpenCallAsync(new Open("api/chat", []), CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        await WriteMessageAsync(dup2, """{"tag":"ok"}""").WaitAsync(Wait).ConfigureAwait(false);
        var dup2Reply = await ReadFrameAsync(dup2, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(dup2Reply.Type == FrameType.Message, $"duplex2 reply {dup2Reply.Type}");
        var (dEp2, dDep2, dVal2) = ParseTriplet(Encoding.UTF8.GetString(dup2Reply.Payload.Span));
        Expect.That(dEp1 != dEp2, "duplex calls must get distinct endpoints");
        Expect.That(dDep1 != dDep2, "duplex calls must get distinct scoped deps");
        Expect.That(dVal1 != dVal2, "duplex calls must get distinct scoped validators");

        await WriteMessageAsync(dup2, """{"tag":"invalid"}""")
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var dup2ProbFrame = await ReadFrameAsync(dup2, client.Transport)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            dup2ProbFrame.Type == FrameType.Problem,
            $"duplex invalid {dup2ProbFrame.Type}"
        );
        var probReason = ProtocolCodec.ReadProblem(
            client.Codec,
            dup2ProbFrame.Payload.Span,
            out var dup2Prob
        );
        Expect.That(
            probReason == WireReason.None && dup2Prob is { Status: 422 },
            "duplex validation 422"
        );
        await WaitForDisposalAsync(tracker, 2, 2, 2).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(GetInt(tracker, "EndpointDisposed") == 2, "both duplex endpoints disposed");
        Expect.That(GetInt(tracker, "ValidatorDisposed") == 2, "both duplex validators disposed");
        Expect.That(GetInt(tracker, "DepDisposed") == 2, "both duplex deps disposed");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task SessionSupportsAnonymousAndDenyAllSingleEndpoints(
        SessionTransportKind transport
    )
    {
        var run = CompileRuntimeScenario();
        var assembly = run.Load();
        var services = new ServiceCollection();
        InvokeAddDemo(assembly, services);
        RegisterScopedDependencies(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerScope = provider.ConfigureAwait(false);

        var catalog = CreateCatalog(assembly);
        var scopeFactory = CreateScopeFactoryDelegate(assembly);

        // 1. Anonymous session (no principal): Roles = null succeeds; Roles = [] -> 401.
        var anonPair = new MemoryDuplexPair(transport, SessionCodecKind.Json);
        var anonScope = scopeFactory(provider);
        await using var anonScopeLifetime = anonScope.ConfigureAwait(false);
        var anonServer = new SessionServer(
            anonPair.Server,
            new OpenTransport.Session.SessionOptions { AllowAnonymous = true },
            new AllowUserValidator(),
            catalog,
            anonScope.Handler,
            anonScope.RecordHubs
        );
        await using var anonServerLifetime = anonServer.ConfigureAwait(false);
        anonScope.Attach?.Invoke(anonServer);
        anonServer.Start();

        var anonClient = new SessionClient(
            anonPair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            tokens: null
        );
        await using var anonClientLifetime = anonClient.ConfigureAwait(false);
        await anonClient
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var anonReply = await CallJsonAsync(anonClient, "api/public/ping", null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        using (var anonDoc = JsonDocument.Parse(anonReply))
        {
            Expect.That(
                anonDoc.RootElement.GetProperty("message").GetString() == "anon",
                $"expected anon, got {anonReply}"
            );
        }

        var lockedAnon = await CallJsonExpectProblemAsync(anonClient, "api/locked", null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            lockedAnon.Status == 401,
            $"deny-all without principal expected 401, got {lockedAnon.Status}"
        );

        // 2. Authenticated session: Roles = null succeeds with principal; Roles = [] -> 403.
        var authPair = new MemoryDuplexPair(transport, SessionCodecKind.Json);
        var authScope = scopeFactory(provider);
        await using var authScopeLifetime = authScope.ConfigureAwait(false);
        var authServer = new SessionServer(
            authPair.Server,
            new OpenTransport.Session.SessionOptions { AllowAnonymous = true },
            new AllowUserValidator(),
            catalog,
            authScope.Handler,
            authScope.RecordHubs
        );
        await using var authServerLifetime = authServer.ConfigureAwait(false);
        authScope.Attach?.Invoke(authServer);
        authServer.Start();

        var authClient = new SessionClient(
            authPair.Client,
            new SessionClientOptions
            {
                CatalogVersion = catalog.Version,
                EnableAutoRefresh = false,
            },
            static (_, _) => new ValueTask<string>("user-token")
        );
        await using var authClientLifetime = authClient.ConfigureAwait(false);
        await authClient
            .HandshakeAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var authReply = await CallJsonAsync(authClient, "api/public/ping", null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        using (var authDoc = JsonDocument.Parse(authReply))
        {
            Expect.That(
                authDoc.RootElement.GetProperty("message").GetString() == "alice",
                $"expected alice, got {authReply}"
            );
        }

        var lockedAuth = await CallJsonExpectProblemAsync(authClient, "api/locked", null)
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(
            lockedAuth.Status == 403,
            $"deny-all with principal expected 403, got {lockedAuth.Status}"
        );
    }

    private static ServerRun CompileRuntimeScenario()
    {
        const string source = """
            using Microsoft.Extensions.DependencyInjection;

            namespace Demo;

            public static class ScopeTrackerState
            {
                private static int _nextId;
                private static int _endpointCreated;
                private static int _endpointLive;
                private static int _endpointDisposed;
                private static int _depDisposed;
                private static int _validatorDisposed;
                private static int _hubCreated;
                private static int _hubDisposed;
                private static int _entered;
                private static TaskCompletionSource _bothEntered = NewTcs();
                private static TaskCompletionSource _singleEntered = NewTcs();
                private static TaskCompletionSource _bothDisposed = NewTcs();
                private static TaskCompletionSource _gate = NewTcs();
                private static readonly object _waitLock = new();
                private static int _targetEp;
                private static int _targetVal;
                private static int _targetDep;
                private static TaskCompletionSource? _disposalWaiter;

                public static int NextId() => Interlocked.Increment(ref _nextId);
                public static int EndpointCreated => Volatile.Read(ref _endpointCreated);
                public static int EndpointLive => Volatile.Read(ref _endpointLive);
                public static int EndpointDisposed => Volatile.Read(ref _endpointDisposed);
                public static int DepDisposed => Volatile.Read(ref _depDisposed);
                public static int ValidatorDisposed => Volatile.Read(ref _validatorDisposed);
                public static int HubCreated => Volatile.Read(ref _hubCreated);
                public static int HubDisposed => Volatile.Read(ref _hubDisposed);

                public static void Reset()
                {
                    _nextId = 0;
                    _endpointCreated = 0;
                    _endpointLive = 0;
                    _endpointDisposed = 0;
                    _depDisposed = 0;
                    _validatorDisposed = 0;
                    _hubCreated = 0;
                    _hubDisposed = 0;
                    _entered = 0;
                    _bothEntered = NewTcs();
                    _singleEntered = NewTcs();
                    _bothDisposed = NewTcs();
                    _gate = NewTcs();
                    lock (_waitLock)
                    {
                        _disposalWaiter = null;
                    }
                }

                public static void OnEndpointCreated()
                {
                    Interlocked.Increment(ref _endpointCreated);
                    Interlocked.Increment(ref _endpointLive);
                }

                public static void OnEndpointDisposed()
                {
                    Interlocked.Decrement(ref _endpointLive);
                    Interlocked.Increment(ref _endpointDisposed);
                    SignalIfAllDisposed();
                }

                public static void OnDepDisposed()
                {
                    Interlocked.Increment(ref _depDisposed);
                    SignalIfAllDisposed();
                }

                public static void OnValidatorDisposed()
                {
                    Interlocked.Increment(ref _validatorDisposed);
                    SignalIfAllDisposed();
                }

                private static void SignalIfAllDisposed()
                {
                    if (
                        Volatile.Read(ref _endpointDisposed) >= 2
                        && Volatile.Read(ref _validatorDisposed) >= 2
                        && Volatile.Read(ref _depDisposed) >= 2
                    )
                    {
                        _bothDisposed.TrySetResult();
                    }

                    lock (_waitLock)
                    {
                        if (
                            _disposalWaiter is not null
                            && Volatile.Read(ref _endpointDisposed) >= _targetEp
                            && Volatile.Read(ref _validatorDisposed) >= _targetVal
                            && Volatile.Read(ref _depDisposed) >= _targetDep
                        )
                        {
                            _disposalWaiter.TrySetResult();
                        }
                    }
                }

                public static Task WaitForDisposalAsync(int ep, int val, int dep)
                {
                    lock (_waitLock)
                    {
                        if (
                            Volatile.Read(ref _endpointDisposed) >= ep
                            && Volatile.Read(ref _validatorDisposed) >= val
                            && Volatile.Read(ref _depDisposed) >= dep
                        )
                        {
                            return Task.CompletedTask;
                        }

                        _targetEp = ep;
                        _targetVal = val;
                        _targetDep = dep;
                        _disposalWaiter = NewTcs();
                        return _disposalWaiter.Task;
                    }
                }

                public static void OnSingleEntered() => _singleEntered.TrySetResult();
                public static Task WaitForSingleEntered() => _singleEntered.Task;
                public static void OnHubCreated() => Interlocked.Increment(ref _hubCreated);
                public static void OnHubDisposed() => Interlocked.Increment(ref _hubDisposed);

                public static async Task EnterAndWaitAsync(CancellationToken ct)
                {
                    if (Interlocked.Increment(ref _entered) == 2)
                    {
                        _bothEntered.TrySetResult();
                    }

                    await _gate.Task.WaitAsync(ct).ConfigureAwait(false);
                }

                public static Task WaitForBothEntered() => _bothEntered.Task;
                public static Task WaitForBothDisposed() => _bothDisposed.Task;
                public static void ReleaseGate() => _gate.TrySetResult();

                private static TaskCompletionSource NewTcs() =>
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public sealed class ScopedDep : IAsyncDisposable
            {
                public int Id { get; } = ScopeTrackerState.NextId();
                public ValueTask DisposeAsync()
                {
                    ScopeTrackerState.OnDepDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            public sealed class PingValidator : IRequestValidator<PingRequest>, IAsyncDisposable
            {
                public int Id { get; } = ScopeTrackerState.NextId();
                public ScopedDep Dep { get; }

                public PingValidator(ScopedDep dep)
                {
                    Dep = dep;
                }

                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    PingRequest request,
                    CancellationToken cancellationToken
                ) =>
                    ValueTask.FromResult<IReadOnlyList<ProblemError>?>(
                        request.Tag == "invalid" ? [new ProblemError("tag", "invalid")] : null
                    );

                public ValueTask DisposeAsync()
                {
                    ScopeTrackerState.OnValidatorDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            [DataContract]
            public sealed record PingRequest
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

            [DataContract]
            public sealed record FileResult
            {
                [DataMember]
                public required string FileName { get; init; }

                [DataMember]
                public required byte[] Content { get; init; }
            }

            [DataContract]
            public sealed record WebhookPayload
            {
                [DataMember]
                public required string Event { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400, 409, 422])]
            public sealed class PingEndpoint : IAsyncDisposable
            {
                private readonly int _id = ScopeTrackerState.NextId();
                private readonly ScopedDep _dep;
                private readonly IRequestValidator<PingRequest> _validator;

                public PingEndpoint(ScopedDep dep, IRequestValidator<PingRequest> validator)
                {
                    _dep = dep;
                    _validator = validator;
                    ScopeTrackerState.OnEndpointCreated();
                }

                public async ValueTask<Ack> HandleAsync(PingRequest request, CallContext callContext, CancellationToken cancellationToken)
                {
                    if (request.Tag == "problem")
                    {
                        throw new ProblemException(ProblemCodes.Create(409, "conflict"));
                    }

                    if (request.Tag == "throw")
                    {
                        throw new InvalidOperationException("boom");
                    }

                    if (request.Tag == "wait")
                    {
                        ScopeTrackerState.OnSingleEntered();
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                    }

                    await ScopeTrackerState.EnterAndWaitAsync(cancellationToken).ConfigureAwait(false);
                    var valId = ((PingValidator)_validator).Id;
                    return new Ack { Message = $"{_id}:{_dep.Id}:{valId}" };
                }

                public ValueTask DisposeAsync()
                {
                    ScopeTrackerState.OnEndpointDisposed();
                    return ValueTask.CompletedTask;
                }
            }

            [OpenTransportEndpoint(typeof(DemoService), "PublicPing", "public/ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.All, Roles = null)]
            public sealed class PublicPingEndpoint
            {
                public ValueTask<Ack> HandleAsync(CallContext callContext, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(
                        new Ack
                        {
                            Message = callContext.Principal is null ? "anon" : callContext.Principal.Subject,
                        }
                    );
            }

            [OpenTransportEndpoint(typeof(DemoService), "Download", "download", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest, Roles = null)]
            public sealed class DownloadEndpoint
            {
                public ValueTask<FileResult> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new FileResult { FileName = "report.txt", Content = [1, 2, 3] });
            }

            [OpenTransportEndpoint(typeof(DemoService), "Webhook", "webhook", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.Rest, Roles = null)]
            public sealed class WebhookEndpoint
            {
                public ValueTask<Ack> HandleAsync(WebhookPayload request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = request.Event });
            }

            [OpenTransportEndpoint(typeof(DemoService), "Locked", "locked", Method = OpenTransportMethod.Delete, Transports = OpenTransportTransports.All, Roles = [])]
            public sealed class LockedEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = "nope" });
            }

            [OpenTransportHub(typeof(DemoService), "room", "room")]
            public sealed class RoomHub : IAsyncDisposable
            {
                private readonly int _id = ScopeTrackerState.NextId();
                private readonly ScopedDep _dep;

                public RoomHub(ScopedDep dep)
                {
                    _dep = dep;
                    ScopeTrackerState.OnHubCreated();
                }

                [OpenTransportOperation("Touch", "touch", Transports = OpenTransportTransports.Session)]
                public ValueTask<Ack> TouchAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Message = $"{_id}:{_dep.Id}:0" });

                public ValueTask DisposeAsync()
                {
                    ScopeTrackerState.OnHubDisposed();
                    return ValueTask.CompletedTask;
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        return run;
    }

    private static void InvokeAddDemo(Assembly assembly, IServiceCollection services)
    {
        var bindings = assembly.GetType("Demo.DemoBindings")!;
        var add = bindings.GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!;
        add.Invoke(null, [services]);
    }

    private static void RegisterScopedDependencies(Assembly assembly, IServiceCollection services)
    {
        var dep = assembly.GetType("Demo.ScopedDep")!;
        var req = assembly.GetType("Demo.PingRequest")!;
        var validator = assembly.GetType("Demo.PingValidator")!;
        services.AddScoped(dep);
        services.AddScoped(typeof(IRequestValidator<>).MakeGenericType(req), validator);
    }

    private static IOperationCatalog CreateCatalog(Assembly assembly) =>
        (IOperationCatalog)Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;

    private static Func<IServiceProvider, SessionHandlerScope> CreateScopeFactoryDelegate(
        Assembly assembly
    )
    {
        var bindings = assembly.GetType("Demo.DemoBindings")!;
        var method = bindings.GetMethod(
            "CreateScope",
            BindingFlags.Public | BindingFlags.Static,
            [typeof(IServiceProvider)]
        )!;
        return method.CreateDelegate<Func<IServiceProvider, SessionHandlerScope>>();
    }

    private static void InvokeMapDemoRest(
        Assembly assembly,
        IEndpointRouteBuilder endpoints,
        RestHost options
    )
    {
        var rest = assembly.GetType("Demo.DemoRest")!;
        var map = rest.GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!;
        map.Invoke(null, [endpoints, options, true]);
    }

    private static async Task<string> CallJsonAsync(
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
            var msg = new System.Buffers.ArrayBufferWriter<byte>();
            FrameCodec.Write(
                msg,
                new SessionFrame(FrameType.Message, Encoding.UTF8.GetBytes(jsonBody))
            );
            await stream
                .WriteAsync(msg.WrittenMemory, CancellationToken.None)
                .ConfigureAwait(false);
        }

        var end = new System.Buffers.ArrayBufferWriter<byte>();
        FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        var frame = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            frame.Span,
            client.Transport,
            SessionLimits.MessagePayload,
            out var decoded,
            out _
        );
        Expect.That(
            reason == FrameReason.None && decoded is { Type: FrameType.Message },
            $"unexpected frame {reason} {decoded?.Type}"
        );
        var endFrame = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        var endReason = FrameCodec.TryRead(
            endFrame.Span,
            client.Transport,
            SessionLimits.MessagePayload,
            out var endDecoded,
            out _
        );
        Expect.That(
            endReason == FrameReason.None && endDecoded is { Type: FrameType.End },
            $"unexpected end frame {endReason} {endDecoded?.Type}"
        );
        return Encoding.UTF8.GetString(decoded!.Payload.Span);
    }

    private static (int First, int Second, int Third) ParseTriplet(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var text = doc.RootElement.GetProperty("message").GetString()!;
        var parts = text.Split(':');
        return (
            int.Parse(parts[0], CultureInfo.InvariantCulture),
            int.Parse(parts[1], CultureInfo.InvariantCulture),
            int.Parse(parts[2], CultureInfo.InvariantCulture)
        );
    }

    private static async Task<HttpResponseMessage> SendJsonPostAsync(
        HttpClient client,
        string path,
        string body,
        string? token
    )
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (token is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(req).ConfigureAwait(false);
    }

    private static Task WaitForDisposalAsync(Type state, int ep, int val, int dep) =>
        (Task)state.GetMethod("WaitForDisposalAsync")!.Invoke(null, [ep, val, dep])!;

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
            await WriteMessageAsync(stream, jsonBody).ConfigureAwait(false);
        }

        await WriteEndAsync(stream).ConfigureAwait(false);
        return stream;
    }

    private static async Task WriteMessageAsync(IDuplexStream stream, string jsonBody)
    {
        var msg = new System.Buffers.ArrayBufferWriter<byte>();
        FrameCodec.Write(
            msg,
            new SessionFrame(FrameType.Message, Encoding.UTF8.GetBytes(jsonBody))
        );
        await stream.WriteAsync(msg.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task WriteEndAsync(IDuplexStream stream)
    {
        var end = new System.Buffers.ArrayBufferWriter<byte>();
        FrameCodec.Write(end, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
        await stream.WriteAsync(end.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<SessionFrame> ReadFrameAsync(
        IDuplexStream stream,
        SessionTransportKind transport
    )
    {
        var frame = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            frame.Span,
            transport,
            SessionLimits.MessagePayload,
            out var decoded,
            out _
        );
        Expect.That(
            reason == FrameReason.None && decoded is not null,
            $"unexpected frame {reason}"
        );
        return decoded!;
    }

    private static async Task<Problem> CallJsonExpectProblemAsync(
        SessionClient client,
        string path,
        string? jsonBody
    )
    {
        var stream = await OpenAndSendUnaryAsync(client, path, jsonBody).ConfigureAwait(false);
        var frame = await ReadFrameAsync(stream, client.Transport).ConfigureAwait(false);
        Expect.That(frame.Type == FrameType.Problem, $"expected Problem frame, got {frame.Type}");
        var reason = ProtocolCodec.ReadProblem(client.Codec, frame.Payload.Span, out var problem);
        Expect.That(reason == WireReason.None && problem is not null, $"PROBLEM decode {reason}");
        return problem!;
    }

    private static int GetInt(Type state, string property) =>
        (int)state.GetProperty(property)!.GetValue(null)!;

    private static void AssertHasDiagnostic(ServerRun run, string id, string contains)
    {
        var match = run.GeneratorDiagnostics.FirstOrDefault(d =>
            d.Id == id
            && d.GetMessage(CultureInfo.InvariantCulture)
                .Contains(contains, StringComparison.Ordinal)
        );
        Expect.That(
            match is not null,
            $"Expected {id} containing '{contains}', got: "
                + string.Join(
                    " | ",
                    run.GeneratorDiagnostics.Select(d =>
                        $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}"
                    )
                )
        );
    }

    private sealed class AllowUserValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) =>
            new(
                token == "user-token"
                    ? CredentialValidation.Accept(
                        new SessionPrincipal("alice", "https://issuer.example", ["User"], now),
                        now.AddMinutes(30)
                    )
                    : CredentialValidation.Refused
            );
    }
}
