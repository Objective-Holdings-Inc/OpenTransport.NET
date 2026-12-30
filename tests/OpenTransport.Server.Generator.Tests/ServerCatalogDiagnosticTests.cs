using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenTransport.Serialization.Tests;
using OpenTransport.Server.Generator;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

internal sealed class ServerCatalogDiagnosticTests
{
    private const string BASE_TYPES = """
        namespace Diag;

        [DataContract]
        public sealed record Empty { }

        [DataContract]
        public sealed record Req
        {
            [DataMember]
            public required string Value { get; init; }
        }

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
        """;

    [Test]
    public void NullRolesOnServiceAndHubAreAnonymous_RecordHubAndPushStayRefused()
    {
        var serviceRun = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", Roles = null!)]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class GetEndpoint
                {
                    public Task<Empty> HandleAsync() => throw new NotImplementedException();
                }
                """
        );
        Expect.That(
            !serviceRun.GeneratorDiagnostics.Any(d => d.Id == "OTS0039"),
            string.Join(
                "; ",
                serviceRun.GeneratorDiagnostics.Select(d => d.Id + " " + d.GetMessage(null))
            )
        );

        var hubRun = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s", Roles = ["User"])]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "h", "h", Roles = null)]
                public sealed class Hub
                {
                    [OpenTransportOperation("Op", "op", Transports = OpenTransportTransports.Session)]
                    public Task<Empty> OpAsync() => throw new NotImplementedException();
                }
                """
        );
        Expect.That(
            !hubRun.GeneratorDiagnostics.Any(d => d.Id == "OTS0039"),
            string.Join(
                "; ",
                hubRun.GeneratorDiagnostics.Select(d => d.Id + " " + d.GetMessage(null))
            )
        );

        var pushHubRun = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s", Roles = ["User"])]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "h", "h", Roles = null)]
                public sealed partial class Hub
                {
                    [OpenTransportOperation("Op", "op", Transports = OpenTransportTransports.Session)]
                    public Task<Empty> OpAsync() => throw new NotImplementedException();

                    [OpenTransportPush("Notify", "notify")]
                    public partial ValueTask<ClientPushResult> NotifyAsync(Empty payload, CancellationToken cancellationToken);
                }
                """
        );
        AssertHasDiagnostic(pushHubRun, "OTS0039", "anonymous-on-push");

        var recordRun = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "notes", "notes")]
                [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
                public sealed class NotesHub : IRecordHubHandler<NotePatch, Note>
                {
                    [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session, Roles = null)]
                    public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<NotePatch> patches) => throw new NotImplementedException();

                    public ValueTask<RecordOpenResult<Note>> OpenAsync(Guid? id, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public ValueTask<RecordApplyResult<Note>> ApplyAsync(Guid id, NotePatch request, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public bool MayRead(Guid id, SessionPrincipal principal) => true;
                }
                """
        );
        AssertHasDiagnostic(recordRun, "OTS0039", "anonymous-on-record");

        var nullRecordHubRun = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s", Roles = ["User"])]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "notes", "notes", Roles = null)]
                [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
                public sealed class NotesHub : IRecordHubHandler<NotePatch, Note>
                {
                    [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session)]
                    public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<NotePatch> patches) => throw new NotImplementedException();

                    public ValueTask<RecordOpenResult<Note>> OpenAsync(Guid? id, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public ValueTask<RecordApplyResult<Note>> ApplyAsync(Guid id, NotePatch request, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public bool MayRead(Guid id, SessionPrincipal principal) => true;
                }
                """
        );
        AssertHasDiagnostic(nullRecordHubRun, "OTS0039", "anonymous-on-record");
    }

    [Test]
    public void MethodAndRequestRulesAreEnforced()
    {
        // Missing Method on REST op
        var missingMethod = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "Get", "x", Transports = OpenTransportTransports.Rest)]
                public sealed class GetEndpoint
                {
                    public Task<Empty> HandleAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(missingMethod, "OTS0038", "invalid-method");

        // Disallowed Method on session-only hub op
        var disallowedMethod = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed class Hub
                {
                    [OpenTransportOperation("Op", "op", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Session)]
                    public Task<Empty> OpAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(disallowedMethod, "OTS0038", "invalid-method");

        // GET with request body
        var getWithReq = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class GetEndpoint
                {
                    public Task<Empty> HandleAsync(Req req) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(getWithReq, "OTS0038", "request-not-allowed");

        // POST without request body
        var postWithoutReq = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "Create", "x", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.Rest)]
                public sealed class CreateEndpoint
                {
                    public Task<Empty> HandleAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(postWithoutReq, "OTS0038", "request-required");
    }

    [Test]
    public void PathParameterTypeMismatchAndDuplicatesAreRefused()
    {
        var badType = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "Get", "items/{value}", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class GetEndpoint
                {
                    public Task<Empty> HandleAsync(double value) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(badType, "OTS0038", "invalid-parameter-type");

        var mismatch = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "Get", "items/{itemId}", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class GetEndpoint
                {
                    public Task<Empty> HandleAsync(Guid otherName) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(mismatch, "OTS0038", "path-parameter-mismatch");

        var duplicateParam = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "Get", "a/{id}/b/{id}", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class GetEndpoint
                {
                    public Task<Empty> HandleAsync(Guid id, Guid id2) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(duplicateParam, "OTS0038", "duplicate-path-parameter");
    }

    [Test]
    public void RouteMountClientReservationAndIdCollisionsAreRefused()
    {
        // Reserved <hub>/client route
        var reservedClient = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed class Hub
                {
                    [OpenTransportOperation("Bad", "client/sub", Transports = OpenTransportTransports.Session)]
                    public Task<Empty> BadAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(reservedClient, "OTS0037", "reserved-pattern");

        // Mount -ws collision against composed path
        var mountCollision = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "live")]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "Collide", "live-ws", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class CollideEndpoint
                {
                    public Task<Empty> HandleAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(mountCollision, "OTS0037", "duplicate-mount");

        // Duplicate composed path (different param names)
        var duplicatePath = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "One", "items/{id}", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class OneEndpoint
                {
                    public Task<Empty> HandleAsync(Guid id) => throw new NotImplementedException();
                }

                [OpenTransportEndpoint(typeof(Svc), "Two", "items/{itemId}", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class TwoEndpoint
                {
                    public Task<Empty> HandleAsync(Guid itemId) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(duplicatePath, "OTS0037", "duplicate-path");

        // Duplicate service id
        var dupService = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc1 { }

                [OpenTransportService("svc")]
                public sealed class Svc2 { }
                """
        );
        AssertHasDiagnostic(dupService, "OTS0037", "duplicate-service-id");
    }

    [Test]
    public void InvalidProblemsAreRefused()
    {
        foreach (var status in new[] { 405, 500, 418 })
        {
            var run = ServerHarness.GenerateCatalog(
                BASE_TYPES
                    + $$"""
                    [OpenTransportService("svc")]
                    public sealed class Svc { }

                    [OpenTransportEndpoint(typeof(Svc), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest, Problems = [{{status}}])]
                    public sealed class GetEndpoint
                    {
                        public Task<Empty> HandleAsync() => throw new NotImplementedException();
                    }
                    """
            );
            AssertHasDiagnostic(run, "OTS0038", "schema");
        }
    }

    [Test]
    public void ClientDefaultReachabilityIsEnforced()
    {
        var onRead = ServerHarness.GenerateCatalog(
            """
            namespace Diag;

            [DataContract]
            public sealed record BadResponse
            {
                [DataMember, ClientDefault]
                public required int Count { get; init; } = 1;
            }

            [OpenTransportService("svc")]
            public sealed class Svc { }

            [OpenTransportEndpoint(typeof(Svc), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
            public sealed class GetEndpoint
            {
                public Task<BadResponse> HandleAsync() => throw new NotImplementedException();
            }
            """
        );
        AssertHasDiagnostic(onRead, "OTS0036", "client-default-on-read");

        var notRequest = ServerHarness.GenerateCatalog(
            """
            namespace Diag;

            [DataContract]
            public sealed record Empty { }

            [DataContract]
            public sealed record OrphanDefault
            {
                [DataMember, ClientDefault]
                public required int Count { get; init; } = 1;
            }

            [OpenTransportService("svc")]
            public sealed class Svc { }

            [OpenTransportEndpoint(typeof(Svc), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
            public sealed class GetEndpoint
            {
                public Task<Empty> HandleAsync() => throw new NotImplementedException();
            }
            """
        );
        AssertHasDiagnostic(notRequest, "OTS0036", "client-default-not-request");
    }

    [Test]
    public void UnanalyzableSignaturesAndMisplacedAttributesEmitOtsvDiagnostics()
    {
        var badReturn = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportEndpoint(typeof(Svc), "Bad", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class BadEndpoint
                {
                    public void HandleAsync() { }
                }
                """
        );
        AssertHasDiagnostic(badReturn, "OTSV0003", "invalid-operation-signature");

        var badPushReturn = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed class Hub
                {
                    [OpenTransportPush("Alert", "alert")]
                    public Task<Empty> AlertAsync(Empty payload) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(badPushReturn, "OTSV0003", "invalid-operation-signature");

        var orphanRecordHub = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
                public sealed class NotAHub { }
                """
        );
        AssertHasDiagnostic(orphanRecordHub, "OTSV0002", "invalid-server-attribute");

        var orphanOp = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                public sealed class PlainClass
                {
                    [OpenTransportOperation("Op", "op", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                    public Task<Empty> OpAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(orphanOp, "OTSV0002", "invalid-server-attribute");
    }

    [Test]
    public void RecordClassServiceIsDiscoveredAndNonClassKindsAreRefused()
    {
        var recordClass = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed record SvcRecord { }

                [OpenTransportEndpoint(typeof(SvcRecord), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed record GetEndpoint
                {
                    public Task<Empty> HandleAsync() => throw new NotImplementedException();
                }
                """
        );
        Expect.That(
            recordClass.GeneratorDiagnostics.Length == 0,
            string.Join(
                " | ",
                recordClass.GeneratorDiagnostics.Select(d =>
                    d.Id + ": " + d.GetMessage(CultureInfo.InvariantCulture)
                )
            )
        );
        using var doc = System.Text.Json.JsonDocument.Parse(recordClass.ReadCatalogJson());
        Expect.That(
            doc.RootElement.GetProperty("services")[0].GetProperty("id").GetString() == "svc",
            "record class service must appear in the catalog"
        );

        var onInterface = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public interface ISvc
                {
                    [OpenTransportOperation("Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                    Task<Empty> GetAsync();
                }
                """
        );
        AssertHasDiagnostic(onInterface, "OTSV0002", "only valid on a class");
    }

    [Test]
    public void NonPublicTypesAndMethodsEmitOtsv0002()
    {
        var internalService = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                internal sealed class HiddenSvc { }

                [OpenTransportEndpoint(typeof(HiddenSvc), "Get", "x", Method = OpenTransportMethod.Get, Transports = OpenTransportTransports.Rest)]
                public sealed class GetEndpoint
                {
                    public Task<Empty> HandleAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(internalService, "OTSV0002", "only valid on a public type");

        var internalMethod = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed class Hub
                {
                    [OpenTransportOperation("Get", "x", Transports = OpenTransportTransports.Session)]
                    internal Task<Empty> GetAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(internalMethod, "OTSV0002", "only valid on a public method");

        var internalHub = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                internal sealed class HiddenHub
                {
                    [OpenTransportOperation("Op", "op", Transports = OpenTransportTransports.Session)]
                    public Task<Empty> OpAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(internalHub, "OTSV0002", "only valid on a public type");
    }

    [Test]
    public void IncompleteConstructorArgumentsEmitOtsv0002()
    {
        var shortService = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService]
                public sealed class Svc { }
                """
        );
        AssertHasDiagnostic(
            shortService,
            "OTSV0002",
            "requires a compile-time constant id argument"
        );

        var shortHub = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc))]
                public sealed class Hub
                {
                    [OpenTransportOperation("Op", "op", Transports = OpenTransportTransports.Session)]
                    public Task<Empty> OpAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(
            shortHub,
            "OTSV0002",
            "requires a service type, id and pattern arguments"
        );

        var shortRecordHub = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "notes", "notes")]
                [OpenTransportRecordHub(typeof(Note))]
                public sealed class NotesHub
                {
                    [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session)]
                    public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<NotePatch> patches) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(shortRecordHub, "OTSV0002", "requires record and patch type arguments");

        var recordHubWithoutHandler = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "notes", "notes")]
                [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
                public sealed class NotesHub
                {
                    [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session, Problems = [401, 403, 404])]
                    public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<NotePatch> patches, CancellationToken cancellationToken) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(recordHubWithoutHandler, "OTSV0002", "requires IRecordHubHandler");

        var shortOp = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed class Hub
                {
                    [OpenTransportOperation("Get")]
                    public Task<Empty> GetAsync() => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(shortOp, "OTSV0002", "requires name and pattern arguments");

        var shortPush = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "h", "h")]
                public sealed class Hub
                {
                    [OpenTransportPush("Alert")]
                    public ValueTask<ClientPushResult> AlertAsync(Empty payload) => throw new NotImplementedException();
                }
                """
        );
        AssertHasDiagnostic(shortPush, "OTSV0002", "requires name and pattern arguments");
    }

    [Test]
    public void RecordHubValidationRefusesMissingOpenAndInvalidTypes()
    {
        var missingOpen = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "notes", "notes")]
                [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
                public sealed class NotesHub : IRecordHubHandler<NotePatch, Note>
                {
                    [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
                    public Task<Empty> PingAsync() => throw new NotImplementedException();

                    public ValueTask<RecordOpenResult<Note>> OpenAsync(Guid? id, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public ValueTask<RecordApplyResult<Note>> ApplyAsync(Guid id, NotePatch request, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public bool MayRead(Guid id, SessionPrincipal principal) => true;
                }
                """
        );
        AssertHasDiagnostic(missingOpen, "OTS0040", "record-operation-missing");

        var sameType = ServerHarness.GenerateCatalog(
            BASE_TYPES
                + """
                [OpenTransportService("svc", mount: "svc/s")]
                public sealed class Svc { }

                [OpenTransportHub(typeof(Svc), "notes", "notes")]
                [OpenTransportRecordHub(typeof(Note), typeof(Note))]
                public sealed class NotesHub : IRecordHubHandler<Note, Note>
                {
                    [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session)]
                    public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<Note> patches) => throw new NotImplementedException();

                    public ValueTask<RecordOpenResult<Note>> OpenAsync(Guid? id, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public ValueTask<RecordApplyResult<Note>> ApplyAsync(Guid id, Note request, SessionPrincipal principal, CancellationToken cancellationToken) => throw new NotImplementedException();

                    public bool MayRead(Guid id, SessionPrincipal principal) => true;
                }
                """
        );
        AssertHasDiagnostic(sameType, "OTS0040", "invalid-record-type");
    }

    [Test]
    public void DoubleGeneratorReferenceEmitsOtsv0001InMsBuild()
    {
        var repoRoot = FindRepoRoot();
        var serTargets = Path.Combine(
            repoRoot,
            "src",
            "OpenTransport.Serialization.Generator",
            "build",
            "OpenTransport.Serialization.Generator.targets"
        );
        var srvTargets = Path.Combine(
            repoRoot,
            "src",
            "OpenTransport.Server.Generator",
            "build",
            "OpenTransport.Server.Generator.targets"
        );

        var tempDir = Path.Combine(
            Path.GetTempPath(),
            "ot-otsv0001-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(tempDir);
        try
        {
            var projPath = Path.Combine(tempDir, "DoubleRef.csproj");
            File.WriteAllText(
                projPath,
                $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                  </PropertyGroup>
                  <Import Project="{{serTargets}}" />
                  <Import Project="{{srvTargets}}" />
                </Project>
                """
            );
            File.WriteAllText(
                Path.Combine(tempDir, "Class1.cs"),
                "public sealed class Class1 { }\n"
            );

            var psi = new ProcessStartInfo(
                "dotnet",
                $"build \"{projPath}\" --no-restore -t:OpenTransportGeneratorConflictCheck -nologo"
            )
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();

            var combined = stdout + "\n" + stderr;
            Expect.That(
                proc.ExitCode != 0,
                "Expected non-zero exit code for double generator reference."
            );
            Expect.That(
                combined.Contains("OTSV0001", StringComparison.Ordinal),
                "Expected OTSV0001 in MSBuild output, got:\n" + combined
            );
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Test]
    public void EveryOtsvDiagnosticIsDocumentedInDiagnosticsMd()
    {
        var docs = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "diagnostics.md.txt"));
        Expect.That(
            docs.Contains("### OTSV0001", StringComparison.Ordinal),
            "OTSV0001 missing from docs/diagnostics.md"
        );
        foreach (var descriptor in OtsvDiagnostics.All)
        {
            Expect.That(
                docs.Contains("### " + descriptor.Id, StringComparison.Ordinal),
                descriptor.Id + " missing from docs/diagnostics.md"
            );
        }
    }

    private static void AssertHasDiagnostic(ServerRun run, string id, string codePrefix)
    {
        var match = run.GeneratorDiagnostics.FirstOrDefault(d =>
            d.Id == id
            && d.GetMessage(CultureInfo.InvariantCulture)
                .Contains(codePrefix, StringComparison.Ordinal)
        );
        Expect.That(
            match is not null,
            $"Expected diagnostic {id} containing '{codePrefix}', got: "
                + string.Join(
                    " | ",
                    run.GeneratorDiagnostics.Select(d =>
                        $"{d.Id}: {d.GetMessage(CultureInfo.InvariantCulture)}"
                    )
                )
        );
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenTransport.NET.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate OpenTransport.NET.slnx.");
    }
}
