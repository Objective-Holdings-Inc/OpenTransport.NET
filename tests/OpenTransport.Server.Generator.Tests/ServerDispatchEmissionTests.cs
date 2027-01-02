using System;
using System.Linq;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class ServerDispatchEmissionTests
{
    [Test]
    public void DispatcherCatalogAndBindingsAreEmittedForSessionOps()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record PingRequest
            {
                [DataMember, ClientDefault]
                public required string Tag { get; init; } = "default";
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [422, 400])]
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
        Expect.That(run.Files.ContainsKey("DemoCatalog.g.cs"), "catalog file");
        Expect.That(run.Files.ContainsKey("DemoDispatcher.g.cs"), "dispatcher file");
        Expect.That(run.Files.ContainsKey("DemoBindings.g.cs"), "bindings file");
        var dispatcher = run.Files["DemoDispatcher.g.cs"];
        Expect.That(
            dispatcher.Contains(
                "IRequestValidator<global::Demo.PingRequest>",
                StringComparison.Ordinal
            ),
            "validator resolved per call"
        );
        Expect.That(
            dispatcher.Contains(
                "ValidateAsync(request, operation.InputCancellationToken)",
                StringComparison.Ordinal
            ),
            "validator call"
        );
        Expect.That(
            dispatcher.Contains("CreateAsyncScope", StringComparison.Ordinal),
            "fresh AsyncServiceScope per call"
        );
        Expect.That(
            dispatcher.Contains("callContext", StringComparison.Ordinal),
            "CallContext is passed"
        );
        Expect.That(dispatcher.Contains("TryRetain", StringComparison.Ordinal), "request charge");
        Expect.That(
            dispatcher.Contains("ProblemException", StringComparison.Ordinal),
            "problem filtering"
        );
        var catalog = run.Files["DemoCatalog.g.cs"];
        Expect.That(catalog.Contains("Op_Ping", StringComparison.Ordinal), "ping constant");
        var bindings = run.Files["DemoBindings.g.cs"];
        Expect.That(
            bindings.Contains("string? corsPolicyName = null", StringComparison.Ordinal),
            "generated Add{Service} accepts optional corsPolicyName"
        );
        Expect.That(
            bindings.Contains("BindOpenTransportCorsPolicy", StringComparison.Ordinal),
            "generated Add{Service} binds non-null corsPolicyName"
        );
        Expect.That(bindings.Contains("CreateScope", StringComparison.Ordinal), "CreateScope");
        Expect.That(
            bindings.Contains("IServiceScopeFactory", StringComparison.Ordinal),
            "Bind takes IServiceScopeFactory for per-call single endpoints"
        );
    }

    [Test]
    public void RecordAdapterIsEmittedOnlyWhenTheHubImplementsTheHandler()
    {
        const string withHandler = """
            namespace Demo;

            [DataContract]
            public sealed record Note
            {
                [DataMember]
                public required Guid Id { get; init; }

                [DataMember]
                public required string Title { get; init; }
            }

            [DataContract]
            public sealed record NotePatch
            {
                [DataMember]
                public required string Title { get; init; }
            }

            [OpenTransportService("notes", "v1", "notes/session", Roles = ["Editor"])]
            public sealed class NotesService
            {
            }

            [OpenTransportHub(typeof(NotesService), "board", "board")]
            [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
            public sealed class BoardHub : IRecordHubHandler<NotePatch, Note>
            {
                [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session, Problems = [401, 403, 404])]
                public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<NotePatch> patches, CancellationToken cancellationToken) =>
                    throw new NotImplementedException();

                public ValueTask<RecordOpenResult<Note>> OpenAsync(Guid? id, SessionPrincipal principal, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(RecordOpenResult<Note>.Opened(id ?? Guid.NewGuid(), new Note { Id = id ?? Guid.NewGuid(), Title = "n" }));

                public ValueTask<RecordApplyResult<Note>> ApplyAsync(Guid id, NotePatch request, SessionPrincipal principal, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(RecordApplyResult<Note>.Snapshot(new Note { Id = id, Title = request.Title }));

                public bool MayRead(Guid id, SessionPrincipal principal) => true;
            }
            """;

        var run = ServerHarness.GenerateCatalog(withHandler);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        Expect.That(run.Files.ContainsKey("BoardRecordHub.g.cs"), "record adapter");
        var adapter = run.Files["BoardRecordHub.g.cs"];
        Expect.That(adapter.Contains("RecordApplyKind.Gone", StringComparison.Ordinal), "gone");
        Expect.That(
            adapter.Contains("IRecordHubHandler", StringComparison.Ordinal),
            "typed handler"
        );
    }

    [Test]
    public void PartialPushGetsAGeneratedBody()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record AlertNotice
            {
                [DataMember]
                public required int Code { get; init; }
            }

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("alerts", "v1", "alerts/session", Roles = ["User"])]
            public sealed class AlertsService
            {
            }

            [OpenTransportHub(typeof(AlertsService), "desk", "desk")]
            public sealed partial class DeskHub
            {
                [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                public Task<Ack> PingAsync(CancellationToken cancellationToken) =>
                    Task.FromResult(new Ack { Message = "ok" });

                [OpenTransportPush("Alert", "alert")]
                public partial ValueTask<ClientPushResult> AlertAsync(AlertNotice payload, CancellationToken cancellationToken);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        Expect.That(
            run.Files.Keys.Any(k => k.EndsWith("DeskHub.Push.g.cs", StringComparison.Ordinal)),
            "push partial"
        );
        var push = run
            .Files.Single(f => f.Key.EndsWith("DeskHub.Push.g.cs", StringComparison.Ordinal))
            .Value;
        Expect.That(push.Contains("BindOpenTransportSession", StringComparison.Ordinal), "bind");
        Expect.That(
            push.Contains("Push_Desk_AlertAsync", StringComparison.Ordinal),
            "bindings helper"
        );
    }

    [Test]
    public void CrossAssemblyRequestTypesCompileInTheDispatcher()
    {
        const string externalContracts = """
            namespace External.Contracts;

            [DataContract]
            public sealed record ExternalPing
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [DataContract]
            public sealed record ExternalAck
            {
                [DataMember]
                public required string Message { get; init; }
            }
            """;

        var externalRef = ServerHarness.CompileLibrary(
            externalContracts,
            "ExternalDispatchContracts"
        );
        const string serverSource = """
            using External.Contracts;

            namespace ServerApp;

            [OpenTransportService("items", "api", "items/session", Roles = ["User"])]
            public sealed class ItemsService { }

            [OpenTransportEndpoint(typeof(ItemsService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class PingEndpoint
            {
                public Task<ExternalAck> HandleAsync(ExternalPing request, CancellationToken cancellationToken) =>
                    Task.FromResult(new ExternalAck { Message = request.Tag });
            }
            """;

        var run = ServerHarness.GenerateCatalog(serverSource, extraReferences: [externalRef]);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        Expect.That(
            run.Files["ItemsDispatcher.g.cs"]
                .Contains("External.Contracts.ExternalPing", StringComparison.Ordinal),
            "external request type"
        );
    }

    [Test]
    public void RecordHubWithoutHandlerReportsOtsv0002()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Note
            {
                [DataMember]
                public required Guid Id { get; init; }

                [DataMember]
                public required string Title { get; init; }
            }

            [DataContract]
            public sealed record NotePatch
            {
                [DataMember]
                public required string Title { get; init; }
            }

            [OpenTransportService("notes", "v1", "notes/session", Roles = ["Editor"])]
            public sealed class NotesService
            {
            }

            [OpenTransportHub(typeof(NotesService), "board", "board")]
            [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
            public sealed class BoardHub
            {
                [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session, Problems = [401, 403, 404])]
                public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<NotePatch> patches, CancellationToken cancellationToken) =>
                    throw new NotImplementedException();
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Any(d =>
                d.Id == "OTSV0002"
                && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
                    .Contains("IRecordHubHandler", StringComparison.Ordinal)
            ),
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(!run.Files.ContainsKey("BoardRecordHub.g.cs"), "adapter must not emit");
    }

    [Test]
    public void ClientStreamAndDuplexValidateEachItem()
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

            [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User"])]
            public sealed class DemoService
            {
            }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                [OpenTransportOperation("Upload", "upload", Transports = OpenTransportTransports.Session, Problems = [422, 400])]
                public Task<Ack> UploadAsync(IAsyncEnumerable<Chunk> chunks, CancellationToken cancellationToken) =>
                    Task.FromResult(new Ack { Message = "ok" });

                [OpenTransportOperation("Chat", "chat", Transports = OpenTransportTransports.Session, Problems = [422, 400])]
                public IAsyncEnumerable<Chunk> ChatAsync(IAsyncEnumerable<Chunk> frames, CancellationToken cancellationToken) =>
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
            !dispatcher.Contains("DrainMessagesAsync", StringComparison.Ordinal),
            "client-stream streams incrementally without buffering"
        );
        Expect.That(
            dispatcher.Split("ValidateAsync(item, operation.InputCancellationToken)").Length - 1
                == 2,
            "both client-stream and duplex validate items incrementally"
        );
    }

    [Test]
    public void PushOnlyHubIsBoundSoBindOpenTransportSessionRuns()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record AlertNotice
            {
                [DataMember]
                public required int Code { get; init; }
            }

            [OpenTransportService("alerts", "v1", "alerts/session", Roles = ["User"])]
            public sealed class AlertsService
            {
            }

            [OpenTransportHub(typeof(AlertsService), "desk", "desk")]
            public sealed partial class DeskHub
            {
                [OpenTransportPush("Alert", "alert")]
                public partial ValueTask<ClientPushResult> AlertAsync(AlertNotice payload, CancellationToken cancellationToken);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var bindings = run.Files["AlertsBindings.g.cs"];
        Expect.That(
            bindings.Contains("Bind(global::Demo.DeskHub deskHub)", StringComparison.Ordinal)
                || bindings.Contains(
                    "Bind(global::Demo.DeskHub deskHub,",
                    StringComparison.Ordinal
                ),
            "Bind takes the push-only hub"
        );
        Expect.That(
            bindings.Contains(
                "((global::OpenTransport.Session.IOpenTransportPushHub)deskHub).BindOpenTransportSession(server)",
                StringComparison.Ordinal
            ),
            "CreateScope attaches the push-only hub"
        );
    }

    [Test]
    public void MapRestIsEmittedWhenSessionRestIsReferenced()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400])]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(Ack request, CallContext callContext, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        Expect.That(run.Files.ContainsKey("DemoRest.g.cs"), "rest file");
        var rest = run.Files["DemoRest.g.cs"];
        Expect.That(rest.Contains("MapDemoRest", StringComparison.Ordinal), "MapDemoRest");
        Expect.That(rest.Contains("Invoke_Op_Ping", StringComparison.Ordinal), "invoke");
        Expect.That(
            rest.Contains(
                "GetRequiredService<global::Demo.PingEndpoint>",
                StringComparison.Ordinal
            ),
            "per-request resolve"
        );
    }

    [Test]
    public void MapRestIsNotEmittedWhenSessionRestIsAbsent()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required string Message { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [400])]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(Ack request, CallContext callContext, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source, includeSessionRest: false);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        Expect.That(
            !run.Files.Keys.Any(k => k.EndsWith("Rest.g.cs", StringComparison.Ordinal)),
            "rest file without Session.Rest: " + string.Join(",", run.Files.Keys)
        );
    }

    [Test]
    public void RestOnlyServiceEmitsMapRestWithoutASessionCatalog()
    {
        const string source = """
            namespace Demo;

            [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
            public sealed class PingEndpoint
            {
                public ValueTask<string> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult("pong");
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        Expect.That(!run.Files.ContainsKey("DemoCatalog.g.cs"), "no session catalog");
        Expect.That(run.Files.ContainsKey("DemoRest.g.cs"), "rest file");
        var rest = run.Files["DemoRest.g.cs"];
        Expect.That(rest.Contains("AddDemo(", StringComparison.Ordinal), "REST-only AddDemo");
        Expect.That(rest.Contains("MapDemoRest", StringComparison.Ordinal), "MapDemoRest");
    }

    [Test]
    public void SessionOnlyOperationsAreMappedNotAllowedOnRest()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Chunk
            {
                [DataMember]
                public required string Tag { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User"])]
            public sealed class DemoService
            {
            }

            [OpenTransportHub(typeof(DemoService), "desk", "desk")]
            public sealed class DeskHub
            {
                [OpenTransportOperation("Latest", "latest", Transports = OpenTransportTransports.Session)]
                public ValueTask<Chunk> LatestAsync(CancellationToken cancellationToken) =>
                    throw new NotImplementedException();

                [OpenTransportOperation("Chat", "chat/{id}", Transports = OpenTransportTransports.Session, Problems = [400])]
                public IAsyncEnumerable<Chunk> ChatAsync(Guid id, IAsyncEnumerable<Chunk> frames, CancellationToken cancellationToken) =>
                    throw new NotImplementedException();
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var rest = run.Files["DemoRest.g.cs"];
        Expect.That(
            rest.Contains(
                "MapOpenTransportNotAllowed(endpoints, \"api/desk/latest\", host, boundCorsPolicyName)",
                StringComparison.Ordinal
            ),
            "session-only 405"
        );
        Expect.That(
            rest.Contains(
                "MapOpenTransportNotAllowed(endpoints, \"api/desk/chat/{id}\", host, boundCorsPolicyName)",
                StringComparison.Ordinal
            ),
            "duplex 405"
        );
        Expect.That(
            rest.Contains(
                "MapOpenTransportNotAllowed(endpoints, \"api/desk/client/{**opentransportClientChannel}\", host, boundCorsPolicyName)",
                StringComparison.Ordinal
            ),
            "hub client 405"
        );
        Expect.That(
            run.Files["DemoBindings.g.cs"]
                .Contains("AddOpenTransportRest(services)", StringComparison.Ordinal),
            "AddDemo registers the REST routing policy"
        );
        Expect.That(
            !rest.Contains("Invoke_Op_Desk_Latest", StringComparison.Ordinal),
            "no REST invoke"
        );
    }

    [Test]
    public void GeneratedDispatcher_PassesOperationRemoteAddressToCallContext()
    {
        const string source = """
            namespace Sample;

            [DataContract]
            public sealed record PingRequest { [DataMember] public required string Text { get; init; } }

            [DataContract]
            public sealed record Ack { [DataMember] public required int Code { get; init; } }

            [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(PingRequest request, CallContext callContext, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Code = callContext.RemoteAddress is null ? 0 : 1 });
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
            dispatcher.Contains("operation.RemoteAddress", StringComparison.Ordinal),
            "generated dispatcher must pass operation.RemoteAddress into CallContext"
        );
    }

    [Test]
    public void GeneratedStartWebTransport_FallsBackToDiRateLimiterWhenOptionsRateLimiterIsNull()
    {
        const string source = """
            namespace OpenTransport.WebTransport
            {
                public sealed class WebTransportListenerOptions { }

                public sealed class WebTransportListener : System.IAsyncDisposable
                {
                    public System.Threading.Tasks.ValueTask DisposeAsync() => default;
                }
            }

            namespace OpenTransport.Session.WebTransport
            {
                public sealed class WebTransportServerSession : System.IAsyncDisposable
                {
                    public OpenTransport.Session.IDuplexSession Transport => null!;
                    public System.Threading.Tasks.ValueTask DisposeAsync() => default;
                }

                public sealed class WebTransportSessionHost
                {
                    public bool TakingSessions { get; set; }

                    public OpenTransport.WebTransport.WebTransportListener Listener { get; } = null!;

                    public void AttachSubjectRevoker(OpenTransport.Session.SubjectRevoker revoker) { }

                    public System.Threading.Tasks.ValueTask DisposeAsync() => default;

                    public static System.Threading.Tasks.Task<WebTransportSessionHost> ListenAsync(
                        OpenTransport.WebTransport.WebTransportListenerOptions listenerOptions,
                        string mount,
                        System.Collections.Generic.IReadOnlyList<string> allowedOrigins,
                        OpenTransport.Session.SessionOptions options,
                        OpenTransport.Session.ICredentialValidator validator,
                        OpenTransport.Session.IOperationCatalog catalog,
                        int maxSessions,
                        System.Func<
                            OpenTransport.Session.SessionScopeContext,
                            System.Threading.CancellationToken,
                            System.Threading.Tasks.ValueTask<OpenTransport.Session.SessionHandlerScope>
                        > scopeFactory,
                        System.Threading.CancellationToken cancellationToken
                    ) => System.Threading.Tasks.Task.FromResult(new WebTransportSessionHost());

                    public System.Collections.Generic.IAsyncEnumerable<WebTransportServerSession> AcceptAsync() => null!;
                }
            }

            namespace Sample
            {
                [DataContract]
                public sealed record PingRequest { [DataMember] public required string Text { get; init; } }

                [DataContract]
                public sealed record Ack { [DataMember] public required int Code { get; init; } }

                [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User"])]
                public sealed class DemoService { }

                [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
                public sealed class PingEndpoint
                {
                    public ValueTask<Ack> HandleAsync(PingRequest request, CancellationToken cancellationToken) =>
                        ValueTask.FromResult(new Ack { Code = 1 });
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var bindings = run.Files["DemoBindings.g.cs"];
        Expect.That(
            bindings.Contains("string? corsPolicyName = null", StringComparison.Ordinal),
            "generated Add{Service} accepts optional corsPolicyName"
        );
        Expect.That(
            bindings.Contains("BindOpenTransportCorsPolicy", StringComparison.Ordinal),
            "generated Add{Service} binds non-null corsPolicyName"
        );
        Expect.That(
            bindings.Contains("if (options.RateLimiter is null)", StringComparison.Ordinal),
            "generated StartWebTransport must check options.RateLimiter is null before DI fallback"
        );
        Expect.That(
            bindings.Contains("IOpenTransportRateLimiter", StringComparison.Ordinal),
            "generated StartWebTransport must resolve IOpenTransportRateLimiter from DI"
        );
        Expect.That(
            bindings.Contains("options.WithRateLimiter(", StringComparison.Ordinal),
            "generated StartWebTransport must attach DI limiter via SessionOptions.WithRateLimiter"
        );
        Expect.That(
            bindings.Contains(
                "GetOpenTransportOriginPolicy(services, resolvedCorsPolicyName)",
                StringComparison.Ordinal
            ),
            "generated StartWebTransport must resolve the service's origin policy via GetOpenTransportOriginPolicy"
        );
        Expect.That(
            bindings.Contains("options.WithOriginPolicy(", StringComparison.Ordinal),
            "generated StartWebTransport must attach the DI origin policy via SessionOptions.WithOriginPolicy"
        );
        Expect.That(
            bindings.Contains(
                "GetService<global::OpenTransport.Session.SubjectRevoker>(services)",
                StringComparison.Ordinal
            ),
            "generated StartWebTransport resolves SubjectRevoker before ListenAsync"
        );
        Expect.That(
            bindings.Contains(
                "host.AttachSubjectRevoker(subjectRevoker)",
                StringComparison.Ordinal
            ),
            "generated StartWebTransport attaches SubjectRevoker"
        );
        Expect.That(
            bindings.Contains(
                "await host.DisposeAsync().ConfigureAwait(false);",
                StringComparison.Ordinal
            )
                && bindings.Contains(
                    "await host.Listener.DisposeAsync().ConfigureAwait(false);",
                    StringComparison.Ordinal
                ),
            "generated StartWebTransport disposes host and Listener when attach fails"
        );
    }

    // B3: REST-only services emit Add{Service}(..., string? corsPolicyName = null) with BindOpenTransportCorsPolicy,
    // and Map{Service}Rest resolves GetOpenTransportCorsPolicyName.
    [Test]
    public void RestOnlyServiceEmitsCorsPolicyNameOnAddAndResolvesItInMapRest()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Ack
            {
                [DataMember]
                public required int Code { get; init; }
            }

            [OpenTransportService("billing", "billing", "billing/.well-known/ot")]
            public sealed class BillingService { }

            [OpenTransportEndpoint(typeof(BillingService), "Health", "health", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
            public sealed class HealthEndpoint
            {
                public ValueTask<Ack> HandleAsync(CancellationToken cancellationToken) =>
                    ValueTask.FromResult(new Ack { Code = 1 });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
        var rest = run.Files["BillingRest.g.cs"];
        Expect.That(
            rest.Contains("string? corsPolicyName = null", StringComparison.Ordinal),
            "REST-only Add{Service} must accept optional corsPolicyName"
        );
        Expect.That(
            rest.Contains("BindOpenTransportCorsPolicy", StringComparison.Ordinal),
            "REST-only Add{Service} must bind non-null corsPolicyName"
        );
        Expect.That(
            rest.Contains("GetOpenTransportCorsPolicyName", StringComparison.Ordinal),
            "Map{Service}Rest must resolve the service's bound CORS policy name"
        );
    }
}
