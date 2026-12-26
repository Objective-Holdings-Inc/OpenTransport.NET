using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using OpenTransport.Serialization;
using OpenTransport.Server.Generator;
using OpenTransport.Session;
using OpenTransport.WebTransport;
using TUnit.Core;

namespace OpenTransport.Session.WebTransport.Tests;

[NotInParallel("session-webtransport")]
internal sealed class ClientStreamCancelLoopbackTests
{
    private const string FIXTURE_SOURCE = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;
        using System.Runtime.Serialization;
        using System.Threading;
        using System.Threading.Tasks;
        using OpenTransport.Serialization;
        using OpenTransport.Session;

        namespace StreamCancelFixture;

        [DataContract]
        public sealed record StreamPiece
        {
            [DataMember]
            public required string Data { get; init; }
        }

        [DataContract]
        public sealed record StreamAck
        {
            [DataMember]
            public required int Seen { get; init; }
        }

        [OpenTransportService("stream-cancel", "api", "desk", Roles = ["member"])]
        public sealed class StreamCancelService { }

        [OpenTransportHub(typeof(StreamCancelService), "upload", "upload")]
        public sealed class StreamCancelHub
        {
            private readonly CancellationToken _ownToken;

            public StreamCancelHub(CancellationToken ownToken) => _ownToken = ownToken;

            public TaskCompletionSource Entered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource HandlerReturned { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            [OpenTransportOperation(
                "CancelMidFrame",
                "cancel-mid-frame",
                Transports = OpenTransportTransports.Session,
                Problems = [400]
            )]
            public async ValueTask<StreamAck> CancelMidFrameAsync(
                IAsyncEnumerable<StreamPiece> chunks,
                CancellationToken cancellationToken
            )
            {
                _ = cancellationToken;
                Entered.TrySetResult();
                var seen = 0;
                try
                {
                    await foreach (var _ in chunks.WithCancellation(_ownToken).ConfigureAwait(false))
                    {
                        seen++;
                    }
                }
                catch (OperationCanceledException) when (_ownToken.IsCancellationRequested)
                {
                    // Return normally so the generated dispatcher drains remaining frames on the call token.
                }
                finally
                {
                    HandlerReturned.TrySetResult();
                }

                return new StreamAck { Seen = seen };
            }

            [OpenTransportOperation(
                "DuplexCancelMidFrame",
                "duplex-cancel-mid-frame",
                Transports = OpenTransportTransports.Session,
                Problems = [400]
            )]
            public async IAsyncEnumerable<StreamAck> DuplexCancelMidFrameAsync(
                IAsyncEnumerable<StreamPiece> chunks,
                [EnumeratorCancellation] CancellationToken cancellationToken
            )
            {
                _ = cancellationToken;
                Entered.TrySetResult();
                var seen = 0;
                var enumerator = chunks.GetAsyncEnumerator(_ownToken);
                try
                {
                    while (true)
                    {
                        bool moved;
                        try
                        {
                            moved = await enumerator.MoveNextAsync().ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (_ownToken.IsCancellationRequested)
                        {
                            yield break;
                        }

                        if (!moved)
                        {
                            break;
                        }

                        seen++;
                        yield return new StreamAck { Seen = seen };
                    }
                }
                finally
                {
                    HandlerReturned.TrySetResult();
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
            }

            [OpenTransportOperation("Ping", "ping", Transports = OpenTransportTransports.Session)]
            public ValueTask<StreamAck> PingAsync(
                StreamPiece piece,
                CancellationToken cancellationToken
            )
            {
                _ = cancellationToken;
                return new(new StreamAck { Seen = piece.Data.Length });
            }
        }
        """;

    private static readonly Lazy<Assembly> _fixtureAssembly = new(CompileFixtureAssembly);

    [Test]
    public async Task ClientStream_HandlerCancelsOwnTokenMidFrame_RestOfFrameAndEndSucceeds()
    {
        using var ownCts = new CancellationTokenSource();
        var (catalog, dispatcher, entered, handlerReturned) = CreateFixture(ownCts.Token);
        await using var loop = await Loopback
            .StartAsync(handler: dispatcher, catalog: catalog)
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        var partialStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var stream = await connected
            .Client.Session.OpenBidirectionalStreamAsync(CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Open("api/upload/cancel-mid-frame"), CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);

        await entered.Task.Bound().ConfigureAwait(false);
        connected.Server.FrameDeadlineArmed = () => partialStarted.TrySetResult();

        var pieceFrame = BuildPieceFrame(valid: true);
        Expect.That(pieceFrame.Length > 4, $"piece frame too short: {pieceFrame.Length}");
        await stream
            .WriteAsync(pieceFrame.AsMemory(0, 4), completeWrites: false, CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        await partialStarted.Task.Bound().ConfigureAwait(false);

        await ownCts.CancelAsync().ConfigureAwait(false);
        await handlerReturned.Task.Bound().ConfigureAwait(false);

        byte[] rest = [.. pieceFrame.AsSpan(4), .. Frames.End()];
        await stream
            .WriteAsync(rest, completeWrites: true, CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);

        var reader = new FrameReader(stream);
        var reply = await reader.ReadNextFrameAsync().ConfigureAwait(false);
        Expect.That(reply.Type == FrameType.Message, $"expected Message, got {reply.Type}");
        var end = await reader.ReadNextFrameAsync().ConfigureAwait(false);
        Expect.That(end.Type == FrameType.End, $"expected End, got {end.Type}");

        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await AssertPingSucceedsAsync(connected).ConfigureAwait(false);
    }

    [Test]
    public async Task ClientStream_HandlerCancelsOwnTokenMidFrame_BadFrameReturns400()
    {
        using var ownCts = new CancellationTokenSource();
        var (catalog, dispatcher, entered, handlerReturned) = CreateFixture(ownCts.Token);
        await using var loop = await Loopback
            .StartAsync(handler: dispatcher, catalog: catalog)
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        var partialStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var stream = await connected
            .Client.Session.OpenBidirectionalStreamAsync(CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Open("api/upload/cancel-mid-frame"), CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);

        await entered.Task.Bound().ConfigureAwait(false);
        connected.Server.FrameDeadlineArmed = () => partialStarted.TrySetResult();

        var badFrame = BuildPieceFrame(valid: false);
        Expect.That(badFrame.Length > 4, $"bad frame too short: {badFrame.Length}");
        await stream
            .WriteAsync(badFrame.AsMemory(0, 4), completeWrites: false, CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        await partialStarted.Task.Bound().ConfigureAwait(false);

        await ownCts.CancelAsync().ConfigureAwait(false);
        await handlerReturned.Task.Bound().ConfigureAwait(false);

        byte[] rest = [.. badFrame.AsSpan(4), .. Frames.End()];
        await stream
            .WriteAsync(rest, completeWrites: true, CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);

        var reader = new FrameReader(stream);
        var reply = await reader.ReadNextFrameAsync().ConfigureAwait(false);
        Expect.That(reply.Type == FrameType.Problem, $"expected Problem, got {reply.Type}");
        var reason = ProtocolCodec.ReadProblem(
            SessionCodecKind.MessagePack,
            reply.Payload.Span,
            out var problem
        );
        Expect.That(
            reason == WireReason.None && problem is { Status: 400, Title: "invalid-data" },
            $"expected 400 invalid-data, got {reason} / {problem?.Status} / {problem?.Title}"
        );

        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await AssertPingSucceedsAsync(connected).ConfigureAwait(false);
    }

    [Test]
    public async Task Duplex_HandlerCancelsOwnTokenMidFrame_EndsCleanlyAndSessionContinues()
    {
        using var ownCts = new CancellationTokenSource();
        var (catalog, dispatcher, entered, handlerReturned) = CreateFixture(ownCts.Token);
        await using var loop = await Loopback
            .StartAsync(handler: dispatcher, catalog: catalog)
            .ConfigureAwait(false);
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        var partialStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var stream = await connected
            .Client.Session.OpenBidirectionalStreamAsync(CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        await stream
            .WriteAsync(Frames.Open("api/upload/duplex-cancel-mid-frame"), CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);

        await entered.Task.Bound().ConfigureAwait(false);
        connected.Server.FrameDeadlineArmed = () => partialStarted.TrySetResult();

        var pieceFrame = BuildPieceFrame(valid: true);
        Expect.That(pieceFrame.Length > 4, $"piece frame too short: {pieceFrame.Length}");
        await stream
            .WriteAsync(pieceFrame.AsMemory(0, 4), completeWrites: false, CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        await partialStarted.Task.Bound().ConfigureAwait(false);

        await ownCts.CancelAsync().ConfigureAwait(false);
        await handlerReturned.Task.Bound().ConfigureAwait(false);

        var reader = new FrameReader(stream);
        var end = await reader.ReadNextFrameAsync().ConfigureAwait(false);
        Expect.That(end.Type == FrameType.End, $"expected End, got {end.Type}");

        Expect.That(connected.Client.Client.CloseCode is null, "client closed");
        Expect.That(connected.Server.Server.CloseCode is null, "server closed");
        await AssertPingSucceedsAsync(connected).ConfigureAwait(false);
    }

    private static (
        IOperationCatalog Catalog,
        IOperationHandler Dispatcher,
        TaskCompletionSource Entered,
        TaskCompletionSource HandlerReturned
    ) CreateFixture(CancellationToken ownToken)
    {
        var assembly = _fixtureAssembly.Value;
        var catalog = (IOperationCatalog)
            Activator.CreateInstance(assembly.GetType("StreamCancelFixture.StreamCancelCatalog")!)!;
        var hubType = assembly.GetType("StreamCancelFixture.StreamCancelHub")!;
        var hub = Activator.CreateInstance(hubType, ownToken)!;
        var dispatcherType = assembly.GetType("StreamCancelFixture.StreamCancelDispatcher")!;
        var ctor = dispatcherType.GetConstructors().Single();
        var args = new object?[ctor.GetParameters().Length];
        args[0] = hub;
        var dispatcher = (IOperationHandler)ctor.Invoke(args);
        var entered = (TaskCompletionSource)hubType.GetProperty("Entered")!.GetValue(hub)!;
        var handlerReturned = (TaskCompletionSource)
            hubType.GetProperty("HandlerReturned")!.GetValue(hub)!;
        return (catalog, dispatcher, entered, handlerReturned);
    }

    private static Assembly CompileFixtureAssembly()
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(FIXTURE_SOURCE, parse);
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(
            Path.PathSeparator
        );
        var refs = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in tpa)
        {
            refs[path] = MetadataReference.CreateFromFile(path);
        }

        foreach (
            var type in new[]
            {
                typeof(DataContractAttribute),
                typeof(WireReason),
                typeof(OpenTransportServiceAttribute),
            }
        )
        {
            var location = type.Assembly.Location;
            if (!string.IsNullOrEmpty(location))
            {
                refs[location] = MetadataReference.CreateFromFile(location);
            }
        }

        var compilation = CSharpCompilation.Create(
            "StreamCancelFixture_" + Guid.NewGuid().ToString("N"),
            [tree],
            refs.Values,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        var generator = new ServerCatalogGenerator().AsSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator], parseOptions: parse);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var output,
            out var generatorDiagnostics
        );
        Expect.That(generatorDiagnostics.Length == 0, string.Join("\n", generatorDiagnostics));
        var problems = output
            .GetDiagnostics()
            .Where(static d => d.Severity >= DiagnosticSeverity.Warning)
            .ToList();
        Expect.That(problems.Count == 0, string.Join("\n", problems));

        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        Expect.That(
            emit.Success,
            string.Join(
                "\n",
                emit.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error)
            )
        );
        stream.Position = 0;
        var context = new AssemblyLoadContext(
            "StreamCancelFixture_" + Guid.NewGuid().ToString("N"),
            isCollectible: true
        );
        return context.LoadFromStream(stream);
    }

    private static async Task AssertPingSucceedsAsync(Connected connected)
    {
        await using var stream = await connected
            .Client.Session.OpenBidirectionalStreamAsync(CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        byte[] request =
        [
            .. Frames.Open("api/upload/ping"),
            .. BuildPieceFrame(valid: true),
            .. Frames.End(),
        ];
        await stream
            .WriteAsync(request, completeWrites: true, CancellationToken.None)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);

        var reader = new FrameReader(stream);
        var reply = await reader.ReadNextFrameAsync().ConfigureAwait(false);
        Expect.That(reply.Type == FrameType.Message, $"ping expected Message, got {reply.Type}");
        var end = await reader.ReadNextFrameAsync().ConfigureAwait(false);
        Expect.That(end.Type == FrameType.End, $"ping expected End, got {end.Type}");
    }

    private static byte[] BuildPieceFrame(bool valid)
    {
        var payload = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(payload);
        Expect.That(writer.WriteArrayHeader(1) == WireReason.None, "object array header");
        if (valid)
        {
            Expect.That(writer.WriteString("hello") == WireReason.None, "data value");
        }
        else
        {
            writer.WriteInt32(123_456);
        }

        writer.EndContainer();
        var frame = new ArrayBufferWriter<byte>();
        FrameCodec.Write(frame, new SessionFrame(FrameType.Message, payload.WrittenMemory));
        return frame.WrittenMemory.ToArray();
    }

    private sealed class FrameReader(WebTransportStream stream)
    {
        private byte[] _buffered = [];

        internal async Task<SessionFrame> ReadNextFrameAsync()
        {
            var chunk = new byte[4096];
            while (true)
            {
                if (_buffered.Length > 0)
                {
                    var reason = FrameCodec.TryRead(
                        _buffered,
                        SessionTransportKind.WebTransport,
                        SessionLimits.MessagePayload,
                        out var frame,
                        out var consumed
                    );
                    if (reason == FrameReason.None && frame is not null)
                    {
                        var copy = frame.Payload.ToArray();
                        _buffered = _buffered[consumed..];
                        return new SessionFrame(frame.Type, copy);
                    }

                    if (reason != FrameReason.UnderRead)
                    {
                        throw new InvalidOperationException($"unexpected frame {reason}");
                    }
                }

                var read = await stream
                    .ReadAsync(chunk, CancellationToken.None)
                    .AsTask()
                    .Bound()
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    throw new InvalidOperationException("stream ended before next frame");
                }

                _buffered = [.. _buffered, .. chunk.AsSpan(0, read)];
            }
        }
    }
}
