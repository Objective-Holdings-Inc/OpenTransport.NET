using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class ServerCatalogEmissionTests
{
    [Test]
    public void DuplexHubWithPushAndServiceOpsValidatesAgainstSpecAndOpenApi()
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

            [DataContract]
            public sealed record ChatFrame
            {
                [DataMember]
                public required string Text { get; init; }
            }

            [DataContract]
            public sealed record AlertNotice
            {
                [DataMember]
                public required int Code { get; init; }
            }

            [OpenTransportService("demo", "api", "demo/.well-known/ot", Roles = ["User", "Admin"], Description = "Demo service.")]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Health", "health", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest, Roles = null, Summary = "Health check.")]
            public sealed class HealthEndpoint
            {
                public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
            }

            [OpenTransportEndpoint(typeof(DemoService), "Ping", "ping", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [422, 400], Roles = ["Ops"])]
            public sealed class PingEndpoint
            {
                public ValueTask<Ack> HandleAsync(PingRequest request, CancellationToken cancellationToken) => throw new NotImplementedException();
            }

            [OpenTransportEndpoint(typeof(DemoService), "Locked", "locked", Method = OpenTransportMethod.Delete, Transports = OpenTransportTransports.Rest, Roles = [])]
            public sealed class LockedEndpoint
            {
                public Task<Ack> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
            }

            [OpenTransportHub(typeof(DemoService), "chat", "chat")]
            public sealed class ChatHub
            {
                [OpenTransportOperation("Stream", "stream/{roomId}", Transports = OpenTransportTransports.Session, Problems = [404, 401])]
                public IAsyncEnumerable<ChatFrame> StreamAsync(Guid roomId, IAsyncEnumerable<ChatFrame> input, CancellationToken cancellationToken) => throw new NotImplementedException();

                [OpenTransportOperation("SessionOnlyUnary", "info/{roomId}", Transports = OpenTransportTransports.Session)]
                public Task<Ack> SessionOnlyUnaryAsync(Guid roomId, CancellationToken cancellationToken) => throw new NotImplementedException();

                [OpenTransportPush("Alert", "alert", Summary = "Server alert.")]
                public ValueTask<ClientPushResult> AlertAsync(AlertNotice payload, CancellationToken cancellationToken) => throw new NotImplementedException();
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var json = run.ReadCatalogJson();
        var (model, openApiJson) = ServerHarness.ValidateCatalogAndOpenApi(json);
        Expect.That(model.Version == "1.0", "catalog version " + model.Version);

        using var doc = JsonDocument.Parse(json);
        var service = doc.RootElement.GetProperty("services")[0];
        Expect.That(service.GetProperty("id").GetString() == "demo", "service id");
        // Roles sorted ascending by UTF-8 bytes: Admin before User
        var serviceRoles = service
            .GetProperty("security")
            .GetProperty("roles")
            .EnumerateArray()
            .Select(e => e.GetString())
            .ToArray();
        Expect.That(serviceRoles[0] == "Admin", "first role " + serviceRoles[0]);
        Expect.That(serviceRoles[1] == "User", "second role " + serviceRoles[1]);

        // Problems sorted ascending: [400, 422]
        var pingOp = service
            .GetProperty("operations")
            .EnumerateArray()
            .Single(o => o.GetProperty("name").GetString() == "Ping");
        var pingProblems = pingOp
            .GetProperty("problems")
            .EnumerateArray()
            .Select(e => e.GetInt32())
            .ToArray();
        Expect.That(pingProblems[0] == 400, "first problem " + pingProblems[0]);
        Expect.That(pingProblems[1] == 422, "second problem " + pingProblems[1]);

        // Anonymous Health op has security: { "roles": null }
        var healthOp = service
            .GetProperty("operations")
            .EnumerateArray()
            .Single(o => o.GetProperty("name").GetString() == "Health");
        Expect.That(
            healthOp.GetProperty("security").GetProperty("roles").ValueKind == JsonValueKind.Null,
            "health roles must be JSON null"
        );

        // Deny-all Locked op has security: { "roles": [] }
        var lockedOp = service
            .GetProperty("operations")
            .EnumerateArray()
            .Single(o => o.GetProperty("name").GetString() == "Locked");
        Expect.That(
            lockedOp.GetProperty("security").GetProperty("roles").GetArrayLength() == 0,
            "locked roles must be empty"
        );

        // OpenAPI 3.2 output is valid JSON with 3.2.0 version and expected security projections
        using var oas = JsonDocument.Parse(openApiJson);
        Expect.That(
            oas.RootElement.GetProperty("openapi").GetString() == "3.2.0",
            "openapi version"
        );
        var healthOas = oas
            .RootElement.GetProperty("paths")
            .GetProperty("/api/health")
            .GetProperty("get");
        Expect.That(
            healthOas.GetProperty("security").GetArrayLength() == 0,
            "health OpenAPI security must be empty"
        );
    }

    [Test]
    public void RecordHubExactAndUnionTypesValidateAgainstSpec()
    {
        const string cleanSource = """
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

            [DataContract]
            [KnownType(typeof(DocRecord))]
            [KnownType(typeof(DocClosed))]
            public abstract record DocServerFrame
            {
                [DataMember]
                public required Guid Id { get; init; }
            }

            [DataContract]
            public sealed record DocRecord : DocServerFrame
            {
                [DataMember]
                public required string Content { get; init; }
            }

            [DataContract]
            public sealed record DocClosed : DocServerFrame
            {
                [DataMember]
                public required string Reason { get; init; }
            }

            [DataContract]
            [KnownType(typeof(DocPatch))]
            [KnownType(typeof(DocAck))]
            public abstract record DocClientFrame;

            [DataContract]
            public sealed record DocPatch : DocClientFrame
            {
                [DataMember]
                public required string Content { get; init; }
            }

            [DataContract]
            public sealed record DocAck : DocClientFrame
            {
                [DataMember]
                public required int Sequence { get; init; }
            }

            [OpenTransportService("records", "v1", "records/session", Roles = ["Editor"])]
            public sealed class RecordsService
            {
            }

            [OpenTransportHub(typeof(RecordsService), "notes", "notes")]
            [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
            public sealed class NotesHub : IRecordHubHandler<NotePatch, Note>
            {
                [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session, Problems = [401, 403, 404])]
                public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<NotePatch> patches, CancellationToken cancellationToken) => throw new NotImplementedException();

                public ValueTask<RecordOpenResult<Note>> OpenAsync(Guid? id, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                public ValueTask<RecordApplyResult<Note>> ApplyAsync(Guid id, NotePatch request, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                public bool MayRead(Guid id, SessionPrincipal principal) => true;
            }

            [OpenTransportHub(typeof(RecordsService), "docs", "docs")]
            [OpenTransportRecordHub(typeof(DocRecord), typeof(DocPatch))]
            public sealed class DocsHub : IRecordHubHandler<DocPatch, DocRecord>
            {
                [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session, Problems = [401, 403, 404])]
                public IAsyncEnumerable<DocServerFrame> OpenAsync(Guid id, IAsyncEnumerable<DocClientFrame> frames, CancellationToken cancellationToken) => throw new NotImplementedException();

                public ValueTask<RecordOpenResult<DocRecord>> OpenAsync(Guid? id, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                public ValueTask<RecordApplyResult<DocRecord>> ApplyAsync(Guid id, DocPatch request, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                public bool MayRead(Guid id, SessionPrincipal principal) => true;
            }
            """;

        var run = ServerHarness.GenerateCatalog(cleanSource);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var json = run.ReadCatalogJson();
        ServerHarness.ValidateCatalogAndOpenApi(json);

        using var doc = JsonDocument.Parse(json);
        var hubs = doc.RootElement.GetProperty("services")[0].GetProperty("hubs");
        Expect.That(hubs.GetArrayLength() == 2, "hub count " + hubs.GetArrayLength());
        Expect.That(hubs[0].GetProperty("id").GetString() == "docs", "first hub id");
        Expect.That(
            hubs[0].GetProperty("record").GetProperty("type").GetString() == "Demo.DocRecord",
            "docs record type"
        );
        Expect.That(
            hubs[0].GetProperty("record").GetProperty("patch").GetString() == "Demo.DocPatch",
            "docs patch type"
        );
        Expect.That(hubs[1].GetProperty("id").GetString() == "notes", "second hub id");
        Expect.That(
            hubs[1].GetProperty("record").GetProperty("type").GetString() == "Demo.Note",
            "notes record type"
        );
        Expect.That(
            hubs[1].GetProperty("record").GetProperty("patch").GetString() == "Demo.NotePatch",
            "notes patch type"
        );
    }

    [Test]
    public void CrossAssemblyDtosAndMinimalClosedUsesAreEmitted()
    {
        const string externalContracts = """
            namespace External.Contracts;

            [DataContract]
            public sealed record Page<T>
            {
                [DataMember]
                public required IReadOnlyList<T> Items { get; init; }
            }

            [DataContract]
            public sealed record ExternalItem
            {
                [DataMember]
                public required Guid Id { get; init; }

                [DataMember]
                public required string Name { get; init; }
            }
            """;

        var externalRef = ServerHarness.CompileLibrary(externalContracts, "ExternalContractsLib");

        const string serverSource = """
            using External.Contracts;
            using OpenTransport.Serialization.Generated;

            namespace ServerApp;

            [OpenTransportService("items", "api")]
            public sealed class ItemsService
            {
                [WireRoots]
                public static void ExtraRoots(Page<int> extraPage) { }
            }

            [OpenTransportEndpoint(typeof(ItemsService), "List", "items", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
            public sealed class ListEndpoint
            {
                public Task<Page<ExternalItem>> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
            }
            """;

        var run = ServerHarness.GenerateCatalog(serverSource, extraReferences: [externalRef]);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var json = run.ReadCatalogJson();
        ServerHarness.ValidateCatalogAndOpenApi(json);

        using var doc = JsonDocument.Parse(json);
        // Page<ExternalItem> is named by List operation -> MUST NOT be in closedUses (OT-CAT-004).
        // Page<int> is only from [WireRoots] -> MUST be in closedUses as Page<int32>.
        var closedUses = doc
            .RootElement.GetProperty("closedUses")
            .EnumerateArray()
            .Select(e => e.GetString())
            .ToArray();
        Expect.That(closedUses.Length == 1, "closedUses count " + closedUses.Length);
        Expect.That(
            closedUses[0] == "External.Contracts.Page<int32>",
            "closedUses[0] " + closedUses[0]
        );
    }

    [Test]
    public void EmissionIsDeterministicRegardlessOfDeclarationOrder()
    {
        const string fileA = """
            namespace OrderTest;

            [DataContract]
            public sealed record Alpha
            {
                [DataMember]
                public required string Value { get; init; }
            }

            [OpenTransportService("zeta", "z", "z/s", Roles = ["ZRole", "ARole"])]
            public sealed class ZetaService { }

            [OpenTransportEndpoint(typeof(ZetaService), "Second", "b", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest, Problems = [404, 400])]
            public sealed class SecondEndpoint
            {
                public Task<Alpha> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
            }

            [OpenTransportEndpoint(typeof(ZetaService), "First", "a", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
            public sealed class FirstEndpoint
            {
                public Task<Alpha> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
            }
            """;

        const string fileB = """
            namespace OrderTest;

            [OpenTransportService("alpha", "a", "a/s")]
            public sealed class AlphaService { }

            [OpenTransportEndpoint(typeof(AlphaService), "Get", "item", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
            public sealed class GetEndpoint
            {
                public Task<Alpha> HandleAsync(CancellationToken cancellationToken) => throw new NotImplementedException();
            }
            """;

        var run1 = ServerHarness.GenerateCatalogFiles([fileA, fileB]);
        var run2 = ServerHarness.GenerateCatalogFiles([fileB, fileA]);

        Expect.That(run1.GeneratorDiagnostics.Length == 0, "run1 diagnostics");
        Expect.That(run2.GeneratorDiagnostics.Length == 0, "run2 diagnostics");

        var json1 = run1.ReadCatalogJson();
        var json2 = run2.ReadCatalogJson();
        Expect.That(json1 == json2, "catalog JSON must be declaration-order independent");
        ServerHarness.ValidateCatalogAndOpenApi(json1);
    }

    [Test]
    public void AwaitPathParameterCompilesOnServerDispatch()
    {
        const string source = """
            namespace AwaitTest;

            [DataContract]
            public sealed record Reply
            {
                [DataMember]
                public required string Value { get; init; }
            }

            [OpenTransportService("words", "v1", "words/session")]
            public sealed class WordsService { }

            [OpenTransportEndpoint(typeof(WordsService), "Echo", "echo/{await}", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest | OpenTransportTransports.Session)]
            public sealed class EchoEndpoint
            {
                public Task<Reply> HandleAsync(string @await, CancellationToken cancellationToken) =>
                    Task.FromResult(new Reply { Value = @await });
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
    }
}
