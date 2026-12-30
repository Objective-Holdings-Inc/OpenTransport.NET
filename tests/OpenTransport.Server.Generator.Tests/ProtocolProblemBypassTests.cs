using System;
using System.Buffers;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using OpenTransport.Session.Rest;
using TUnit.Core;

namespace OpenTransport.Server.Generator.Tests;

/// <summary>
/// The protocol problems of generated code are not judged against the declared statuses of an operation: each operation
/// here declares none (<c>Problems = []</c>).
/// </summary>
internal sealed class ProtocolProblemBypassTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    public async Task GeneratedRestDecodeAndValidationFailuresPassWithNoDeclaredProblems()
    {
        const string source = """
            namespace Demo;

            [DataContract]
            public sealed record Item
            {
                [DataMember]
                public required string Name { get; init; }
            }

            public sealed class ItemValidator : IRequestValidator<Item>
            {
                public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
                    Item request,
                    CancellationToken cancellationToken
                ) =>
                    new(
                        request.Name == "bad"
                            ? new ProblemError[] { new("bad name", "/name") }
                            : null
                    );
            }

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportEndpoint(typeof(DemoService), "Create", "create", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [])]
            public sealed class CreateEndpoint
            {
                public ValueTask<Item> HandleAsync(Item request, CancellationToken cancellationToken) =>
                    new(request);
            }

            [OpenTransportEndpoint(typeof(DemoService), "Upload", "upload", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All, Problems = [])]
            public sealed class UploadEndpoint
            {
                public async ValueTask<Item> HandleAsync(IAsyncEnumerable<Item> items, CancellationToken cancellationToken)
                {
                    Item? last = null;
                    await foreach (var item in items.WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        last = item;
                    }

                    return last ?? new Item { Name = "empty" };
                }
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var assembly = run.Load();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        AddDemo(assembly, builder.Services);
        builder.Services.AddScoped(
            typeof(IRequestValidator<>).MakeGenericType(assembly.GetType("Demo.Item")!),
            assembly.GetType("Demo.ItemValidator")!
        );

        var app = builder.Build();
        await using var appLifetime = app.ConfigureAwait(false);
        var options = RestHost.Start(
            new RestHostOptions(["https://app.example"], new AllowUserValidator())
        );
        assembly
            .GetType("Demo.DemoRest")!
            .GetMethod("MapDemoRest", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [app, options, false]);
        await app.StartAsync().ConfigureAwait(false);
        using var http = app.GetTestClient();

        var decode = await PostAsync(http, "{\"name\":1}").ConfigureAwait(false);
        Expect.That(
            decode is { Status: 400, Title: "invalid-data" },
            $"decode: {decode.Status} {decode.Title}"
        );

        var validation = await PostAsync(http, "{\"name\":\"bad\"}").ConfigureAwait(false);
        Expect.That(
            validation is { Status: 422, Title: "validation" },
            $"validation: {validation.Status} {validation.Title}"
        );

        var streamDecode = await PostFramesAsync(http, "/api/upload", "{\"name\":1}")
            .ConfigureAwait(false);
        Expect.That(
            streamDecode is { Status: 400, Title: "invalid-data" },
            $"stream decode: {streamDecode.Status} {streamDecode.Title}"
        );

        var streamValidation = await PostFramesAsync(http, "/api/upload", "{\"name\":\"bad\"}")
            .ConfigureAwait(false);
        Expect.That(
            streamValidation is { Status: 422, Title: "validation" },
            $"stream validation: {streamValidation.Status} {streamValidation.Title}"
        );
    }

    [Test]
    public async Task GeneratedRecordHubBadPatchIsInvalidDataWithNoDeclaredProblems()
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

            [OpenTransportService("demo", "api", "demo/session", Roles = ["User"])]
            public sealed class DemoService { }

            [OpenTransportHub(typeof(DemoService), "board", "board")]
            [OpenTransportRecordHub(typeof(Note), typeof(NotePatch))]
            public sealed class BoardHub : IRecordHubHandler<NotePatch, Note>
            {
                [OpenTransportOperation("Open", "open/{id}", Transports = OpenTransportTransports.Session, Problems = [])]
                public IAsyncEnumerable<Note> OpenAsync(Guid id, IAsyncEnumerable<NotePatch> patches, CancellationToken cancellationToken) =>
                    throw new NotImplementedException();

                public ValueTask<RecordOpenResult<Note>> OpenAsync(Guid? id, SessionPrincipal principal, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(RecordOpenResult<Note>.Opened(Guid.NewGuid(), new Note { Id = Guid.NewGuid(), Title = "n" }));

                public ValueTask<RecordApplyResult<Note>> ApplyAsync(Guid id, NotePatch request, SessionPrincipal principal, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(RecordApplyResult<Note>.Snapshot(new Note { Id = id, Title = request.Title }));

                public bool MayRead(Guid id, SessionPrincipal principal) => true;
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));

        var assembly = run.Load();
        var services = new ServiceCollection();
        AddDemo(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerLifetime = provider.ConfigureAwait(false);
        var createScope = assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod(
                "CreateScope",
                BindingFlags.Public | BindingFlags.Static,
                [typeof(IServiceProvider)]
            )!;
        var handlerScope = (SessionHandlerScope)createScope.Invoke(null, [provider])!;
        await using var handlerLifetime = handlerScope.ConfigureAwait(false);
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("Demo.DemoCatalog")!)!;

        var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, SessionCodecKind.Json);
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

        var stream = await client
            .OpenCallAsync(
                new Open(
                    "api/board/open/{id}",
                    [new OpenParameter("id", SlotValue.NullValue.Instance)]
                ),
                CancellationToken.None
            )
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var snapshot = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        Expect.That(snapshot.Span[0] == (byte)FrameType.Message, "expected the record first");

        var patch = new ArrayBufferWriter<byte>();
        FrameCodec.Write(
            patch,
            new SessionFrame(FrameType.Message, "{\"other\":\"x\"}"u8.ToArray())
        );
        await stream
            .WriteAsync(patch.WrittenMemory, CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);

        var raw = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Wait)
            .ConfigureAwait(false);
        var frameReason = FrameCodec.TryRead(
            raw.Span,
            client.Transport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(
            frameReason == FrameReason.None && frame is { Type: FrameType.Problem },
            $"expected Problem frame, got {frameReason} / {frame?.Type}"
        );
        var wireReason = ProtocolCodec.ReadProblem(
            client.Codec,
            frame!.Payload.Span,
            out var problem
        );
        Expect.That(
            wireReason == WireReason.None && problem is { Status: 400, Title: "invalid-data" },
            $"expected 400 invalid-data, got {wireReason} {problem?.Status} {problem?.Title}"
        );
    }

    private static void AddDemo(Assembly assembly, IServiceCollection services) =>
        assembly
            .GetType("Demo.DemoBindings")!
            .GetMethod("AddDemo", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [services]);

    private static async Task<Problem> PostAsync(HttpClient http, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/create");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "user-token");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
        request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        using var response = await http.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        var reason = ProtocolCodec.ReadProblem(SessionCodecKind.Json, body, out var problem);
        Expect.That(reason == WireReason.None && problem is not null, $"problem decode {reason}");
        Expect.That((int)response.StatusCode == problem!.Status, "HTTP status != problem status");
        return problem;
    }

    private static async Task<Problem> PostFramesAsync(
        HttpClient http,
        string path,
        string itemJson
    )
    {
        var writer = new ArrayBufferWriter<byte>();
        FrameCodec.Write(
            writer,
            new SessionFrame(FrameType.Message, Encoding.UTF8.GetBytes(itemJson))
        );
        FrameCodec.Write(writer, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "user-token");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Content = new ByteArrayContent(writer.WrittenSpan.ToArray());
        request.Content.Headers.TryAddWithoutValidation(
            "Content-Type",
            "application/vnd.opentransport.json-frames"
        );
        using var response = await http.SendAsync(request).ConfigureAwait(false);
        var body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        var reason = ProtocolCodec.ReadProblem(SessionCodecKind.Json, body, out var problem);
        Expect.That(reason == WireReason.None && problem is not null, $"problem decode {reason}");
        Expect.That((int)response.StatusCode == problem!.Status, "HTTP status != problem status");
        return problem;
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
