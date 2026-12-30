using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Numerics;
using System.Reflection;
using System.Text;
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

internal sealed class RootScalarWireTests
{
    private delegate WireReason WriteDelegate<T>(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        T value
    );

    private delegate WireReason ReadDelegate<T>(
        SessionCodecKind codec,
        ReadOnlySpan<byte> input,
        out T value
    );

    private static readonly SessionCodecKind[] Codecs =
    [
        SessionCodecKind.MessagePack,
        SessionCodecKind.Json,
    ];

    private static readonly byte[] SampleBytes = [0x00, 0x01, 0x7f, 0x80, 0xff];

    private static readonly TimeSpan LoopbackWait = TimeSpan.FromSeconds(5);

    [Test]
    public void ByteArrayUnaryAndDuplexOperationsRoundTripAndRefuseWrongWireForms()
    {
        const string source = """
            namespace Demo;

            [OpenTransportService("blobs", "api", "blobs/.well-known/ot", Roles = ["User"])]
            public sealed class BlobsService { }

            [OpenTransportEndpoint(typeof(BlobsService), "Echo", "echo", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class EchoEndpoint
            {
                public ValueTask<byte[]> HandleAsync(byte[] request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportHub(typeof(BlobsService), "pipe", "pipe")]
            public sealed class PipeHub
            {
                [OpenTransportOperation("Stream", "stream", Transports = OpenTransportTransports.Session)]
                public IAsyncEnumerable<byte[]> StreamAsync(IAsyncEnumerable<byte[]> chunks, CancellationToken cancellationToken) =>
                    chunks;
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        ExpectClean(run);
        Expect.That(run.Files.ContainsKey("BlobsDispatcher.g.cs"), "dispatcher file");
        Expect.That(run.Files.ContainsKey("BlobsRest.g.cs"), "rest file");

        _ = ServerHarness.ValidateCatalogAndOpenApi(run.ReadCatalogJson());

        var assembly = run.Load();
        var dispatcher = RequireType(assembly, "Demo.BlobsDispatcher");
        var write = BindWrite<byte[]>(dispatcher);
        var read = BindRead<byte[]>(dispatcher);

        foreach (var codec in Codecs)
        {
            AssertBytesRoundTrip(codec, write, read, []);
            AssertBytesRoundTrip(codec, write, read, SampleBytes);

            var nullBuffer = new ArrayBufferWriter<byte>();
            Expect.That(
                write(codec, nullBuffer, null!) == WireReason.NullNotAllowed,
                $"null byte[] write must be refused ({codec})"
            );
        }

        // MessagePack refusals: integer, nil, trailing byte after valid bin.
        Expect.That(
            read(SessionCodecKind.MessagePack, [0x2a], out _) == WireReason.WrongType,
            "msgpack int in bytes slot"
        );
        Expect.That(
            read(SessionCodecKind.MessagePack, [0xc0], out _) == WireReason.NullNotAllowed,
            "msgpack nil in bytes slot"
        );
        Expect.That(
            read(SessionCodecKind.MessagePack, [0xc4, 0x01, 0xaa, 0x00], out _)
                == WireReason.TrailingBytes,
            "msgpack trailing bytes in bytes slot"
        );

        // JSON refusals: integer, null, invalid base64, trailing tokens.
        Expect.That(
            read(SessionCodecKind.Json, "42"u8, out _) == WireReason.WrongType,
            "json number in bytes slot"
        );
        Expect.That(
            read(SessionCodecKind.Json, "null"u8, out _) == WireReason.NullNotAllowed,
            "json null in bytes slot"
        );
        Expect.That(
            read(SessionCodecKind.Json, "\"!!!\""u8, out _) == WireReason.NonCanonicalText,
            "json invalid base64 in bytes slot"
        );
        Expect.That(
            read(SessionCodecKind.Json, "\"AA==\" 1"u8, out _) == WireReason.Syntax,
            "json trailing token in bytes slot"
        );
    }

    [Test]
    public void ReadOnlyMemoryOfByteIsRefusedByTypeWalkerAsNoSlot()
    {
        const string source = """
            namespace Demo;

            [OpenTransportService("blobs", "api", "blobs/.well-known/ot", Roles = ["User"])]
            public sealed class BlobsService { }

            [OpenTransportEndpoint(typeof(BlobsService), "Echo", "echo", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class EchoEndpoint
            {
                public ValueTask<ReadOnlyMemory<byte>> HandleAsync(ReadOnlyMemory<byte> request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        Expect.That(
            run.GeneratorDiagnostics.Any(d =>
                d.Id == "OTS0013"
                && d.GetMessage(CultureInfo.InvariantCulture)
                    .Contains("use byte[]", StringComparison.Ordinal)
            ),
            "expected OTS0013 suggesting byte[]; got: "
                + string.Join("\n", run.GeneratorDiagnostics)
        );
    }

    [Test]
    public void DecimalAndDecimal128AndDecimal32AndDecimal64RootsRoundTripAndRefuseInvalidForms()
    {
        const string source = """
            using System.Numerics;

            namespace Demo;

            [OpenTransportService("ledger", "api", "ledger/.well-known/ot", Roles = ["User"])]
            public sealed class LedgerService { }

            [OpenTransportEndpoint(typeof(LedgerService), "SystemDecimal", "sys-dec", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class SystemDecimalEndpoint
            {
                public ValueTask<decimal> HandleAsync(decimal request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportEndpoint(typeof(LedgerService), "Dec128", "dec128", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class Dec128Endpoint
            {
                public ValueTask<Decimal128> HandleAsync(Decimal128 request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportEndpoint(typeof(LedgerService), "Dec64", "dec64", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class Dec64Endpoint
            {
                public ValueTask<Decimal64> HandleAsync(Decimal64 request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportEndpoint(typeof(LedgerService), "Dec32", "dec32", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class Dec32Endpoint
            {
                public ValueTask<Decimal32> HandleAsync(Decimal32 request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        ExpectClean(run);
        Expect.That(run.Files.ContainsKey("LedgerDispatcher.g.cs"), "dispatcher file");
        Expect.That(run.Files.ContainsKey("LedgerRest.g.cs"), "rest file");

        _ = ServerHarness.ValidateCatalogAndOpenApi(run.ReadCatalogJson());

        var assembly = run.Load();
        var dispatcher = RequireType(assembly, "Demo.LedgerDispatcher");

        var writeSysDec = BindWrite<decimal>(dispatcher);
        var readSysDec = BindRead<decimal>(dispatcher);
        var writeDec128 = BindWrite<Decimal128>(dispatcher);
        var readDec128 = BindRead<Decimal128>(dispatcher);
        var writeDec64 = BindWrite<Decimal64>(dispatcher);
        var readDec64 = BindRead<Decimal64>(dispatcher);
        var writeDec32 = BindWrite<Decimal32>(dispatcher);
        var readDec32 = BindRead<Decimal32>(dispatcher);

        Expect.That(
            OtDecimal.TryCreateDecimal128(false, (UInt128)12345678901234567890UL, -4, out var d128)
                == WireReason.None,
            "create Decimal128"
        );
        Expect.That(
            OtDecimal.TryCreateDecimal64(true, 987654321UL, -3, out var d64) == WireReason.None,
            "create Decimal64"
        );
        Expect.That(
            OtDecimal.TryCreateDecimal32(false, 12345U, -2, out var d32) == WireReason.None,
            "create Decimal32"
        );

        foreach (var codec in Codecs)
        {
            var decOut = RoundTrip(codec, writeSysDec, readSysDec, 12.340m);
            Expect.That(decOut == 12.340m, $"decimal value ({codec})");

            var d128Out = RoundTrip(codec, writeDec128, readDec128, d128);
            Expect.That(d128Out == d128, $"Decimal128 value ({codec})");

            var d64Out = RoundTrip(codec, writeDec64, readDec64, d64);
            Expect.That(d64Out == d64, $"Decimal64 value ({codec})");

            var d32Out = RoundTrip(codec, writeDec32, readDec32, d32);
            Expect.That(d32Out == d32, $"Decimal32 value ({codec})");
        }

        // Refusals: stringified number, negative zero, System.Decimal range overflow from Decimal128.
        Expect.That(
            readSysDec(SessionCodecKind.Json, "\"12.34\""u8, out _) == WireReason.WrongType,
            "json string in decimal slot"
        );
        Expect.That(
            readDec128(SessionCodecKind.Json, "-0.0"u8, out _) == WireReason.NegativeZero,
            "json negative zero in Decimal128 slot"
        );
        Expect.That(
            readSysDec(SessionCodecKind.Json, "1000000000000000000000000000000"u8, out _)
                == WireReason.Range,
            "json out-of-range decimal128 in System.Decimal slot"
        );
        Expect.That(
            readDec128(SessionCodecKind.MessagePack, [0xa4, 0x31, 0x32, 0x2e, 0x33], out _)
                == WireReason.WrongType,
            "msgpack str in Decimal128 slot"
        );
    }

    [Test]
    public void DurationUriAndJsonRootsRoundTripAndRefuseInvalidForms()
    {
        const string source = """
            namespace Demo;

            [OpenTransportService("scalars", "api", "scalars/.well-known/ot", Roles = ["User"])]
            public sealed class ScalarsService { }

            [OpenTransportEndpoint(typeof(ScalarsService), "Delay", "delay", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class DelayEndpoint
            {
                public ValueTask<TimeSpan> HandleAsync(TimeSpan request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportEndpoint(typeof(ScalarsService), "Link", "link", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class LinkEndpoint
            {
                public ValueTask<Uri> HandleAsync(Uri request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportEndpoint(typeof(ScalarsService), "Document", "doc", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class DocumentEndpoint
            {
                public ValueTask<JsonNode> HandleAsync(JsonNode request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        ExpectClean(run);
        Expect.That(run.Files.ContainsKey("ScalarsDispatcher.g.cs"), "dispatcher file");
        Expect.That(run.Files.ContainsKey("ScalarsRest.g.cs"), "rest file");

        _ = ServerHarness.ValidateCatalogAndOpenApi(run.ReadCatalogJson());

        var assembly = run.Load();
        var dispatcher = RequireType(assembly, "Demo.ScalarsDispatcher");

        var writeDuration = BindWrite<TimeSpan>(dispatcher);
        var readDuration = BindRead<TimeSpan>(dispatcher);
        var writeUri = BindWrite<Uri>(dispatcher);
        var readUri = BindRead<Uri>(dispatcher);
        var writeJson = BindWrite<JsonNode>(dispatcher);
        var readJson = BindRead<JsonNode>(dispatcher);

        var positiveDuration = TimeSpan.FromMicroseconds(1_234_567);
        var negativeDuration = -TimeSpan.FromSeconds(42);
        var sampleUri = new Uri("https://example.com/a/b?x=1#frag", UriKind.Absolute);
        var objectReason = JsonNode.TryFromObject(
            [
                new KeyValuePair<string, JsonNode>("a", JsonNode.FromInteger(7)),
                new KeyValuePair<string, JsonNode>("b", JsonNode.FromString("ok")),
            ],
            out var sampleJson
        );
        Expect.That(objectReason == WireReason.None && sampleJson is not null, "build JsonNode");

        foreach (var codec in Codecs)
        {
            Expect.That(
                RoundTrip(codec, writeDuration, readDuration, positiveDuration) == positiveDuration,
                $"positive duration ({codec})"
            );
            Expect.That(
                RoundTrip(codec, writeDuration, readDuration, negativeDuration) == negativeDuration,
                $"negative duration ({codec})"
            );

            var subMicroBuffer = new ArrayBufferWriter<byte>();
            Expect.That(
                writeDuration(codec, subMicroBuffer, TimeSpan.FromTicks(1))
                    == WireReason.SubMicrosecond,
                $"sub-microsecond duration write must be refused ({codec})"
            );

            var uriOut = RoundTrip(codec, writeUri, readUri, sampleUri);
            Expect.That(
                string.Equals(
                    uriOut.OriginalString,
                    sampleUri.OriginalString,
                    StringComparison.Ordinal
                ),
                $"uri OriginalString ({codec})"
            );

            var nullUriBuffer = new ArrayBufferWriter<byte>();
            Expect.That(
                writeUri(codec, nullUriBuffer, null!) == WireReason.NullNotAllowed,
                $"null uri write must be refused ({codec})"
            );
            var relativeUriBuffer = new ArrayBufferWriter<byte>();
            Expect.That(
                writeUri(codec, relativeUriBuffer, new Uri("/relative", UriKind.Relative))
                    == WireReason.NonCanonicalText,
                $"relative uri write must be refused ({codec})"
            );

            var jsonOut = RoundTrip(codec, writeJson, readJson, sampleJson!);
            Expect.That(jsonOut.Equals(sampleJson), $"json object ({codec})");

            var nullJsonOut = RoundTrip(codec, writeJson, readJson, JsonNode.Null);
            Expect.That(nullJsonOut.Kind == JsonKind.Null, $"json null ({codec})");
        }

        // Wrong wire form refusals.
        Expect.That(
            readDuration(SessionCodecKind.Json, "\"PT1S\""u8, out _) == WireReason.WrongType,
            "json string in duration slot"
        );
        Expect.That(
            readDuration(SessionCodecKind.MessagePack, [0xa1, 0x31], out _) == WireReason.WrongType,
            "msgpack str in duration slot"
        );
        Expect.That(
            readDuration(SessionCodecKind.MessagePack, [0x01, 0x00], out _)
                == WireReason.TrailingBytes,
            "msgpack trailing bytes in duration slot"
        );
        Expect.That(
            readDuration(SessionCodecKind.Json, "9223372036854775807"u8, out _) == WireReason.Range,
            "json overflow in duration slot"
        );
        Expect.That(
            readUri(SessionCodecKind.Json, "42"u8, out _) == WireReason.WrongType,
            "json number in uri slot"
        );
        Expect.That(
            readUri(SessionCodecKind.MessagePack, [0xc0], out _) == WireReason.NullNotAllowed,
            "msgpack nil in uri slot"
        );
        Expect.That(
            readUri(SessionCodecKind.Json, "null"u8, out _) == WireReason.NullNotAllowed,
            "json null in uri slot"
        );
        Expect.That(
            readUri(SessionCodecKind.Json, "\"/relative\""u8, out _) == WireReason.NonCanonicalText,
            "json relative uri in uri slot"
        );
        Expect.That(
            readJson(SessionCodecKind.Json, "{\"a\":1,\"a\":2}"u8, out _)
                == WireReason.DuplicateKey,
            "json duplicate key in json slot"
        );
        Expect.That(
            readJson(SessionCodecKind.Json, "{\"b\":1,\"a\":2}"u8, out _) == WireReason.UnsortedKey,
            "json unsorted key in json slot"
        );
        Expect.That(
            readJson(SessionCodecKind.Json, "null 1"u8, out _) == WireReason.Syntax,
            "json trailing token in json slot"
        );

        var deepMsgPack = new byte[65];
        Array.Fill(deepMsgPack, (byte)0x91, 0, 64);
        deepMsgPack[64] = 0x90;
        Expect.That(
            readJson(SessionCodecKind.MessagePack, deepMsgPack, out _) == WireReason.Depth,
            "msgpack 65-level depth in json slot"
        );
        var deepJson = Encoding.UTF8.GetBytes(new string('[', 65) + new string(']', 65));
        Expect.That(
            readJson(SessionCodecKind.Json, deepJson, out _) == WireReason.Depth,
            "json 65-level depth in json slot"
        );
    }

    [Test]
    public void BinaryFloatAndEscapedStringRootsRoundTripAndRefuseInvalidForms()
    {
        const string source = """
            namespace Demo;

            [OpenTransportService("floats", "api", "floats/.well-known/ot", Roles = ["User"])]
            public sealed class FloatsService { }

            [OpenTransportEndpoint(typeof(FloatsService), "F16", "f16", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class F16Endpoint
            {
                public ValueTask<Half> HandleAsync(Half request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportEndpoint(typeof(FloatsService), "F32", "f32", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class F32Endpoint
            {
                public ValueTask<float> HandleAsync(float request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportEndpoint(typeof(FloatsService), "F64", "f64", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class F64Endpoint
            {
                public ValueTask<double> HandleAsync(double request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportEndpoint(typeof(FloatsService), "F128", "f128", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class F128Endpoint
            {
                public ValueTask<Binary128> HandleAsync(Binary128 request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }

            [OpenTransportEndpoint(typeof(FloatsService), "Text", "text", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
            public sealed class TextEndpoint
            {
                public ValueTask<string> HandleAsync(string request, CancellationToken cancellationToken) =>
                    ValueTask.FromResult(request);
            }
            """;

        var run = ServerHarness.GenerateCatalog(source);
        ExpectClean(run);
        Expect.That(run.Files.ContainsKey("FloatsDispatcher.g.cs"), "dispatcher file");
        Expect.That(run.Files.ContainsKey("FloatsRest.g.cs"), "rest file");

        _ = ServerHarness.ValidateCatalogAndOpenApi(run.ReadCatalogJson());

        var assembly = run.Load();
        var dispatcher = RequireType(assembly, "Demo.FloatsDispatcher");

        var writeF16 = BindWrite<Half>(dispatcher);
        var readF16 = BindRead<Half>(dispatcher);
        var writeF32 = BindWrite<float>(dispatcher);
        var readF32 = BindRead<float>(dispatcher);
        var writeF64 = BindWrite<double>(dispatcher);
        var readF64 = BindRead<double>(dispatcher);
        var writeF128 = BindWrite<Binary128>(dispatcher);
        var readF128 = BindRead<Binary128>(dispatcher);
        var writeText = BindWrite<string>(dispatcher);
        var readText = BindRead<string>(dispatcher);

        var halfValue = (Half)1.5f;
        const float singleValue = -3.25f;
        const double doubleValue = 2.718281828459045;
        var bin128Value = Binary128.FromDouble(6.25);
        const string escapedText = "line1\nline2\t\"quoted\"\\slash";

        foreach (var codec in Codecs)
        {
            Expect.That(
                RoundTrip(codec, writeF16, readF16, halfValue) == halfValue,
                $"Half ({codec})"
            );
            Expect.That(
                RoundTrip(codec, writeF32, readF32, singleValue) == singleValue,
                $"float ({codec})"
            );
            Expect.That(
                RoundTrip(codec, writeF64, readF64, doubleValue) == doubleValue,
                $"double ({codec})"
            );
            Expect.That(
                RoundTrip(codec, writeF128, readF128, bin128Value).Equals(bin128Value),
                $"Binary128 ({codec})"
            );
            Expect.That(
                string.Equals(
                    RoundTrip(codec, writeText, readText, escapedText),
                    escapedText,
                    StringComparison.Ordinal
                ),
                $"escaped string ({codec})"
            );

            var nanBuffer = new ArrayBufferWriter<byte>();
            Expect.That(
                writeF16(codec, nanBuffer, Half.NaN) == WireReason.NonFinite,
                $"Half NaN write ({codec})"
            );
            Expect.That(
                writeF32(codec, nanBuffer, float.PositiveInfinity) == WireReason.NonFinite,
                $"float Inf write ({codec})"
            );
            Expect.That(
                writeF64(codec, nanBuffer, double.NaN) == WireReason.NonFinite,
                $"double NaN write ({codec})"
            );
            Expect.That(
                writeF128(codec, nanBuffer, Binary128.FromDouble(double.NaN))
                    == WireReason.NonFinite,
                $"Binary128 NaN write ({codec})"
            );
            Expect.That(
                writeText(codec, nanBuffer, null!) == WireReason.NullNotAllowed,
                $"null string write ({codec})"
            );
        }

        Expect.That(
            readF32(SessionCodecKind.MessagePack, [0xca, 0x7f, 0x80, 0x00, 0x00], out _)
                == WireReason.NonFinite,
            "msgpack non-finite float32 in binary32 slot"
        );
        Expect.That(
            readF64(SessionCodecKind.Json, "\"1.5\""u8, out _) == WireReason.WrongType,
            "json string in binary64 slot"
        );
        Expect.That(
            readText(SessionCodecKind.MessagePack, [0xc0], out _) == WireReason.NullNotAllowed,
            "msgpack nil in string slot"
        );
        Expect.That(
            readText(SessionCodecKind.Json, "null"u8, out _) == WireReason.NullNotAllowed,
            "json null in string slot"
        );
        Expect.That(
            readText(SessionCodecKind.Json, "\"a\\nb\""u8, out var decoded) == WireReason.None
                && string.Equals(decoded, "a\nb", StringComparison.Ordinal),
            "json escaped root string"
        );
    }

    [Test]
    public async Task SessionLoopbackRoundTripsRootByteArrayAndScalarsAndRejectsMalformedRoots()
    {
        var run = ServerHarness.GenerateCatalog(LoopbackServiceSource);
        ExpectClean(run);
        var assembly = run.Load();

        var services = new ServiceCollection();
        InvokeAddLoop(assembly, services);
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var providerScope = provider.ConfigureAwait(false);

        var catalog = (IOperationCatalog)
            Activator.CreateInstance(RequireType(assembly, "Demo.LoopCatalog"))!;
        var bindingsType = RequireType(assembly, "Demo.LoopBindings");
        var createScope = bindingsType.GetMethod(
            "CreateScope",
            BindingFlags.Public | BindingFlags.Static,
            [typeof(IServiceProvider)]
        )!;

        foreach (var codec in Codecs)
        {
            var handlerScope = (SessionHandlerScope)createScope.Invoke(null, [provider])!;
            await using var handlerLifetime = handlerScope.ConfigureAwait(false);

            var pair = new MemoryDuplexPair(SessionTransportKind.WebSocket, codec);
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
                .WaitAsync(LoopbackWait)
                .ConfigureAwait(false);

            foreach (var (path, payload) in BuildLoopbackCases(codec))
            {
                var reply = await CallSessionUnaryAsync(client, path, payload)
                    .WaitAsync(LoopbackWait)
                    .ConfigureAwait(false);
                Expect.That(
                    reply.AsSpan().SequenceEqual(payload),
                    $"session unary mismatch on {path} ({codec})"
                );
            }

            // Duplex byte[] stream: two chunks echoed in order, followed by End.
            var chunk1 = EncodeWireBytes(codec, SampleBytes);
            var chunk2 = EncodeWireBytes(codec, []);
            var stream = await client
                .OpenCallAsync(new Open("api/pipe/stream", []), CancellationToken.None)
                .AsTask()
                .WaitAsync(LoopbackWait)
                .ConfigureAwait(false);
            await WriteSessionMessageAsync(stream, chunk1).ConfigureAwait(false);
            await WriteSessionMessageAsync(stream, chunk2).ConfigureAwait(false);
            await WriteSessionEndAsync(stream).ConfigureAwait(false);

            var echo1 = await ReadSessionFrameAsync(stream, client.Transport)
                .WaitAsync(LoopbackWait)
                .ConfigureAwait(false);
            Expect.That(
                echo1.Type == FrameType.Message && echo1.Payload.Span.SequenceEqual(chunk1),
                $"session duplex chunk 1 mismatch ({codec})"
            );
            var echo2 = await ReadSessionFrameAsync(stream, client.Transport)
                .WaitAsync(LoopbackWait)
                .ConfigureAwait(false);
            Expect.That(
                echo2.Type == FrameType.Message && echo2.Payload.Span.SequenceEqual(chunk2),
                $"session duplex chunk 2 mismatch ({codec})"
            );
            var endFrame = await ReadSessionFrameAsync(stream, client.Transport)
                .WaitAsync(LoopbackWait)
                .ConfigureAwait(false);
            Expect.That(
                endFrame.Type == FrameType.End,
                $"session duplex expected End, got {endFrame.Type} ({codec})"
            );

            // Malformed root payloads on session unary and duplex byte[] operations -> 400 invalid-data + exact reason.
            foreach (var (badPayload, expectedDetail) in MalformedByteRootCases(codec))
            {
                var problem = await CallSessionExpectProblemAsync(client, "api/bytes", badPayload)
                    .WaitAsync(LoopbackWait)
                    .ConfigureAwait(false);
                AssertInvalidDataProblem(problem, expectedDetail, $"session ({codec})");

                var duplexProblem = await CallSessionExpectProblemAsync(
                        client,
                        "api/pipe/stream",
                        badPayload
                    )
                    .WaitAsync(LoopbackWait)
                    .ConfigureAwait(false);
                AssertInvalidDataProblem(
                    duplexProblem,
                    expectedDetail,
                    $"session duplex ({codec})"
                );
            }
        }
    }

    [Test]
    public async Task RestLoopbackRoundTripsRootByteArrayAndScalarsAndRejectsMalformedRoots()
    {
        var run = ServerHarness.GenerateCatalog(LoopbackServiceSource);
        ExpectClean(run);
        var assembly = run.Load();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        InvokeAddLoop(assembly, builder.Services);
        var app = builder.Build();
        var options = RestHost.Start(
            new RestHostOptions(["https://app.example"], new AllowUserValidator())
        );
        var restType = RequireType(assembly, "Demo.LoopRest");
        var mapMethod = restType.GetMethod(
            "MapLoopRest",
            BindingFlags.Public | BindingFlags.Static,
            [typeof(IEndpointRouteBuilder), typeof(RestHost), typeof(bool)]
        )!;
        _ = mapMethod.Invoke(null, [app, options, false]);
        await app.StartAsync().ConfigureAwait(false);

        try
        {
            using var client = app.GetTestClient();

            foreach (var codec in Codecs)
            {
                var mediaType =
                    codec == SessionCodecKind.MessagePack
                        ? "application/msgpack"
                        : "application/json";

                foreach (var (path, payload) in BuildLoopbackCases(codec))
                {
                    using var response = await SendRestPostAsync(
                            client,
                            "/" + path,
                            payload,
                            mediaType
                        )
                        .WaitAsync(LoopbackWait)
                        .ConfigureAwait(false);
                    Expect.That(
                        response.StatusCode == HttpStatusCode.OK,
                        $"REST {path} ({codec}) expected 200, got {response.StatusCode}"
                    );
                    var body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    Expect.That(
                        body.AsSpan().SequenceEqual(payload),
                        $"REST {path} ({codec}) payload mismatch"
                    );
                }

                foreach (var (badPayload, expectedDetail) in MalformedByteRootCases(codec))
                {
                    using var response = await SendRestPostAsync(
                            client,
                            "/api/bytes",
                            badPayload,
                            mediaType
                        )
                        .WaitAsync(LoopbackWait)
                        .ConfigureAwait(false);
                    Expect.That(
                        response.StatusCode == HttpStatusCode.BadRequest,
                        $"REST malformed ({codec}, {expectedDetail}) expected 400, got {response.StatusCode}"
                    );
                    var problemBytes = await response
                        .Content.ReadAsByteArrayAsync()
                        .ConfigureAwait(false);
                    var decodeReason = ProtocolCodec.ReadProblem(
                        codec,
                        problemBytes,
                        out var problem
                    );
                    Expect.That(
                        decodeReason == WireReason.None && problem is not null,
                        $"REST problem decode failed ({codec}): {decodeReason}"
                    );
                    AssertInvalidDataProblem(problem!, expectedDetail, $"REST ({codec})");
                }
            }
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private const string LoopbackServiceSource = """
        using System.Numerics;

        namespace Demo;

        [OpenTransportService("loop", "api", "loop/.well-known/ot", Roles = ["User"])]
        public sealed class LoopService { }

        [OpenTransportEndpoint(typeof(LoopService), "Bytes", "bytes", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
        public sealed class BytesEndpoint
        {
            public ValueTask<byte[]> HandleAsync(byte[] request, CancellationToken cancellationToken) =>
                ValueTask.FromResult(request);
        }

        [OpenTransportEndpoint(typeof(LoopService), "SysDec", "sys-dec", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
        public sealed class SysDecEndpoint
        {
            public ValueTask<decimal> HandleAsync(decimal request, CancellationToken cancellationToken) =>
                ValueTask.FromResult(request);
        }

        [OpenTransportEndpoint(typeof(LoopService), "Dec128", "dec128", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
        public sealed class Dec128Endpoint
        {
            public ValueTask<Decimal128> HandleAsync(Decimal128 request, CancellationToken cancellationToken) =>
                ValueTask.FromResult(request);
        }

        [OpenTransportEndpoint(typeof(LoopService), "Duration", "duration", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
        public sealed class DurationEndpoint
        {
            public ValueTask<TimeSpan> HandleAsync(TimeSpan request, CancellationToken cancellationToken) =>
                ValueTask.FromResult(request);
        }

        [OpenTransportEndpoint(typeof(LoopService), "Uri", "uri", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
        public sealed class UriEndpoint
        {
            public ValueTask<Uri> HandleAsync(Uri request, CancellationToken cancellationToken) =>
                ValueTask.FromResult(request);
        }

        [OpenTransportEndpoint(typeof(LoopService), "Json", "json", Method = OpenTransportMethod.Post, Transports = OpenTransportTransports.All)]
        public sealed class JsonEndpoint
        {
            public ValueTask<JsonNode> HandleAsync(JsonNode request, CancellationToken cancellationToken) =>
                ValueTask.FromResult(request);
        }

        [OpenTransportHub(typeof(LoopService), "pipe", "pipe")]
        public sealed class PipeHub
        {
            [OpenTransportOperation("Stream", "stream", Transports = OpenTransportTransports.Session)]
            public IAsyncEnumerable<byte[]> StreamAsync(IAsyncEnumerable<byte[]> chunks, CancellationToken cancellationToken) =>
                chunks;
        }
        """;

    private static (string Path, byte[] Payload)[] BuildLoopbackCases(SessionCodecKind codec)
    {
        Expect.That(
            OtDecimal.TryCreateDecimal128(false, (UInt128)12345678901234567890UL, -4, out var d128)
                == WireReason.None,
            "create loopback Decimal128"
        );
        var duration = TimeSpan.FromMicroseconds(1_234_567);
        var uri = new Uri("https://example.com/a/b?x=1#frag", UriKind.Absolute);
        var jsonReason = JsonNode.TryFromObject(
            [
                new KeyValuePair<string, JsonNode>("a", JsonNode.FromInteger(7)),
                new KeyValuePair<string, JsonNode>("b", JsonNode.FromString("ok")),
            ],
            out var json
        );
        Expect.That(jsonReason == WireReason.None && json is not null, "create loopback JsonNode");

        return
        [
            ("api/bytes", EncodeWireBytes(codec, SampleBytes)),
            (
                "api/sys-dec",
                EncodeWith(
                    codec,
                    (ref MessagePackWriter w) => w.WriteSystemDecimal(12.340m),
                    (ref JsonWriter w) => w.WriteSystemDecimal(12.340m)
                )
            ),
            (
                "api/dec128",
                EncodeWith(
                    codec,
                    (ref MessagePackWriter w) => w.WriteDecimal128(d128),
                    (ref JsonWriter w) => w.WriteDecimal128(d128)
                )
            ),
            (
                "api/duration",
                EncodeWith(
                    codec,
                    (ref MessagePackWriter w) =>
                    {
                        var r = WireDuration.TryFromTimeSpan(duration, out var us);
                        if (r != WireReason.None)
                        {
                            return r;
                        }

                        w.WriteInt64(us);
                        return WireReason.None;
                    },
                    (ref JsonWriter w) =>
                    {
                        var r = WireDuration.TryFromTimeSpan(duration, out var us);
                        if (r != WireReason.None)
                        {
                            return r;
                        }

                        w.WriteInt64(us);
                        return WireReason.None;
                    }
                )
            ),
            (
                "api/uri",
                EncodeWith(
                    codec,
                    (ref MessagePackWriter w) => w.WriteUri(uri),
                    (ref JsonWriter w) => w.WriteUri(uri)
                )
            ),
            (
                "api/json",
                EncodeWith(
                    codec,
                    (ref MessagePackWriter w) => w.WriteJsonValue(json!),
                    (ref JsonWriter w) => w.WriteJsonValue(json!)
                )
            ),
        ];
    }

    private static (byte[] Payload, string ExpectedDetail)[] MalformedByteRootCases(
        SessionCodecKind codec
    ) =>
        codec == SessionCodecKind.MessagePack
            ? [([0xc0], "null-not-allowed"), ([0xc4, 0x01, 0xaa, 0x00], "trailing-bytes")]
            : [("null"u8.ToArray(), "null-not-allowed"), ("\"AA==\" 1"u8.ToArray(), "syntax")];

    private static byte[] EncodeWireBytes(SessionCodecKind codec, byte[] raw)
    {
        var buffer = new ArrayBufferWriter<byte>();
        if (codec == SessionCodecKind.MessagePack)
        {
            new MessagePackWriter(buffer).WriteBytes(raw);
        }
        else
        {
            new JsonWriter(buffer).WriteBytes(raw);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private delegate WireReason MsgPackWriteAction(ref MessagePackWriter writer);

    private delegate WireReason JsonWriteAction(ref JsonWriter writer);

    private static byte[] EncodeWith(
        SessionCodecKind codec,
        MsgPackWriteAction writeMsgPack,
        JsonWriteAction writeJson
    )
    {
        var buffer = new ArrayBufferWriter<byte>();
        WireReason reason;
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(buffer);
            reason = writeMsgPack(ref writer);
        }
        else
        {
            var writer = new JsonWriter(buffer);
            reason = writeJson(ref writer);
        }

        Expect.That(
            reason == WireReason.None,
            $"encode loopback payload failed ({codec}): {reason}"
        );
        return buffer.WrittenSpan.ToArray();
    }

    private static void InvokeAddLoop(Assembly assembly, IServiceCollection services)
    {
        var bindings = RequireType(assembly, "Demo.LoopBindings");
        var addMethod = bindings.GetMethod(
            "AddLoop",
            BindingFlags.Public | BindingFlags.Static,
            [typeof(IServiceCollection)]
        )!;
        _ = addMethod.Invoke(null, [services]);
    }

    private static async Task<byte[]> CallSessionUnaryAsync(
        SessionClient client,
        string path,
        byte[] payload
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        await WriteSessionMessageAsync(stream, payload).ConfigureAwait(false);
        await WriteSessionEndAsync(stream).ConfigureAwait(false);
        var reply = await ReadSessionFrameAsync(stream, client.Transport).ConfigureAwait(false);
        Expect.That(
            reply.Type == FrameType.Message,
            $"expected Message frame on {path}, got {reply.Type}"
        );
        var end = await ReadSessionFrameAsync(stream, client.Transport).ConfigureAwait(false);
        Expect.That(end.Type == FrameType.End, $"expected End frame on {path}, got {end.Type}");
        return reply.Payload.ToArray();
    }

    private static async Task<Problem> CallSessionExpectProblemAsync(
        SessionClient client,
        string path,
        byte[] payload
    )
    {
        var stream = await client
            .OpenCallAsync(new Open(path, []), CancellationToken.None)
            .ConfigureAwait(false);
        await WriteSessionMessageAsync(stream, payload).ConfigureAwait(false);
        await WriteSessionEndAsync(stream).ConfigureAwait(false);
        var frame = await ReadSessionFrameAsync(stream, client.Transport).ConfigureAwait(false);
        Expect.That(frame.Type == FrameType.Problem, $"expected Problem frame, got {frame.Type}");
        var reason = ProtocolCodec.ReadProblem(client.Codec, frame.Payload.Span, out var problem);
        Expect.That(reason == WireReason.None && problem is not null, $"PROBLEM decode {reason}");
        return problem!;
    }

    private static async Task WriteSessionMessageAsync(IDuplexStream stream, byte[] payload)
    {
        var buffer = new ArrayBufferWriter<byte>();
        FrameCodec.Write(buffer, new SessionFrame(FrameType.Message, payload));
        await stream.WriteAsync(buffer.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task WriteSessionEndAsync(IDuplexStream stream)
    {
        var buffer = new ArrayBufferWriter<byte>();
        FrameCodec.Write(buffer, new SessionFrame(FrameType.End, ReadOnlyMemory<byte>.Empty));
        await stream.WriteAsync(buffer.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<SessionFrame> ReadSessionFrameAsync(
        IDuplexStream stream,
        SessionTransportKind transport
    )
    {
        var raw = await stream.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        var reason = FrameCodec.TryRead(
            raw.Span,
            transport,
            SessionLimits.MessagePayload,
            out var frame,
            out _
        );
        Expect.That(
            reason == FrameReason.None && frame is not null,
            $"unexpected session frame {reason}"
        );
        return frame!;
    }

    private static async Task<HttpResponseMessage> SendRestPostAsync(
        HttpClient client,
        string path,
        byte[] payload,
        string mediaType
    )
    {
        var content = new ByteArrayContent(payload);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "user-token");
        return await client.SendAsync(request).ConfigureAwait(false);
    }

    private static void AssertInvalidDataProblem(
        Problem problem,
        string expectedDetail,
        string context
    )
    {
        Expect.That(problem.Status == 400, $"{context}: expected status 400, got {problem.Status}");
        Expect.That(
            string.Equals(problem.Title, "invalid-data", StringComparison.Ordinal),
            $"{context}: expected title 'invalid-data', got '{problem.Title}'"
        );
        Expect.That(
            string.Equals(problem.Detail, expectedDetail, StringComparison.Ordinal),
            $"{context}: expected detail '{expectedDetail}', got '{problem.Detail}'"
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

    private static void ExpectClean(ServerRun run)
    {
        Expect.That(
            run.GeneratorDiagnostics.Length == 0,
            string.Join("\n", run.GeneratorDiagnostics)
        );
        Expect.That(run.CompileProblems.Count == 0, string.Join("\n", run.CompileProblems));
    }

    private static Type RequireType(Assembly assembly, string fullName) =>
        assembly.GetType(fullName)
        ?? throw new InvalidOperationException($"Generated type '{fullName}' was not found.");

    private static WriteDelegate<T> BindWrite<T>(Type dispatcher)
    {
        var method =
            dispatcher.GetMethod(
                "Write",
                BindingFlags.NonPublic | BindingFlags.Static,
                [typeof(SessionCodecKind), typeof(IBufferWriter<byte>), typeof(T)]
            )
            ?? throw new InvalidOperationException(
                $"Write overload for {typeof(T).FullName} was not emitted."
            );
        return method.CreateDelegate<WriteDelegate<T>>();
    }

    private static ReadDelegate<T> BindRead<T>(Type dispatcher)
    {
        var method =
            dispatcher.GetMethod(
                "Read",
                BindingFlags.NonPublic | BindingFlags.Static,
                [typeof(SessionCodecKind), typeof(ReadOnlySpan<byte>), typeof(T).MakeByRefType()]
            )
            ?? throw new InvalidOperationException(
                $"Read overload for {typeof(T).FullName} was not emitted."
            );
        return method.CreateDelegate<ReadDelegate<T>>();
    }

    private static T RoundTrip<T>(
        SessionCodecKind codec,
        WriteDelegate<T> write,
        ReadDelegate<T> read,
        T input
    )
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writeReason = write(codec, buffer, input);
        Expect.That(
            writeReason == WireReason.None,
            $"write {typeof(T).Name} ({codec}): {writeReason}"
        );
        var readReason = read(codec, buffer.WrittenSpan, out var output);
        Expect.That(
            readReason == WireReason.None,
            $"read {typeof(T).Name} ({codec}): {readReason}"
        );
        return output;
    }

    private static void AssertBytesRoundTrip(
        SessionCodecKind codec,
        WriteDelegate<byte[]> write,
        ReadDelegate<byte[]> read,
        byte[] input
    )
    {
        var output = RoundTrip(codec, write, read, input);
        Expect.That(
            output.AsSpan().SequenceEqual(input),
            $"byte[] round-trip mismatch ({codec}): expected {input.Length} bytes, got {output.Length}"
        );
    }
}
