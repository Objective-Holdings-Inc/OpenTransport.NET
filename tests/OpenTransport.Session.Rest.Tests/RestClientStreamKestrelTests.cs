using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestClientStreamKestrelTests
{
    [Test]
    public async Task Http1ChunkedExactClientStreamLimitSucceedsAndExceedingReturns413()
    {
        var chunk = new byte[256];
        Array.Fill(chunk, (byte)'k');
        var exactBody = BuildFrames(chunk, 4);
        var streamLimit = exactBody.Length;

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.Limits.ConfigureOpenTransportKestrelLimits();
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });

        var app = builder.Build();
        try
        {
            MapUpload(app, messageLimit: 4096, clientStreamLimit: streamLimit);
            await app.StartAsync().ConfigureAwait(false);
            var address = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            using var client = new HttpClient { BaseAddress = new Uri(address) };

            // 1. Exact ClientStreamLimit decoded bytes sent in 16-byte HTTP/1.1 chunks:
            // chunk headers push total wire bytes well above ClientStreamLimit + 1, yet this must succeed (200).
            using (var exactStream = new NonSeekableChunkStream(exactBody, maxChunk: 16))
            using (var exactContent = new StreamContent(exactStream))
            using (var exactRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/items/upload"))
            {
                exactRequest.Headers.TransferEncodingChunked = true;
                exactRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
                exactRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
                exactContent.Headers.ContentType = MediaTypeHeaderValue.Parse(
                    "application/vnd.opentransport.json-frames"
                );
                exactRequest.Content = exactContent;

                using var exactResponse = await client
                    .SendAsync(exactRequest)
                    .ConfigureAwait(false);
                var exactBytes = await exactResponse
                    .Content.ReadAsByteArrayAsync()
                    .ConfigureAwait(false);
                Expect.That(
                    (int)exactResponse.StatusCode == 200,
                    $"HTTP/1.1 exact chunked limit: status {(int)exactResponse.StatusCode}"
                );
                Expect.That(
                    BytesEqual.Of(exactBytes, Wires.Tick(SessionCodecKind.Json, 4 * 256)),
                    "HTTP/1.1 exact chunked payload count mismatch"
                );
            }

            // 2. Chunked body exceeding ClientStreamLimit -> 413 payload-too-large (not 400 or 500).
            var overBody = BuildFrames(chunk, 5);
            using (var overStream = new NonSeekableChunkStream(overBody, maxChunk: 16))
            using (var overContent = new StreamContent(overStream))
            using (var overRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/items/upload"))
            {
                overRequest.Headers.TransferEncodingChunked = true;
                overRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
                overRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
                overContent.Headers.ContentType = MediaTypeHeaderValue.Parse(
                    "application/vnd.opentransport.json-frames"
                );
                overRequest.Content = overContent;

                using var overResponse = await client.SendAsync(overRequest).ConfigureAwait(false);
                var overBytes = await overResponse
                    .Content.ReadAsByteArrayAsync()
                    .ConfigureAwait(false);
                Expect.That(
                    (int)overResponse.StatusCode == 413,
                    $"HTTP/1.1 over chunked limit: status {(int)overResponse.StatusCode}"
                );
                var problem = RestHttp.ReadProblem(overBytes);
                Expect.That(
                    problem.Status == 413 && problem.Title == "payload-too-large",
                    $"HTTP/1.1 over chunked limit problem: {problem.Status} {problem.Title}"
                );
            }
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Http2ExceedingClientStreamLimitReturns413()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.Limits.ConfigureOpenTransportKestrelLimits();
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
        });

        var app = builder.Build();
        try
        {
            MapUpload(app, messageLimit: 4096, clientStreamLimit: 2048);
            await app.StartAsync().ConfigureAwait(false);
            var address = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            using var client = new HttpClient
            {
                BaseAddress = new Uri(address),
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };

            var overBody = BuildFrames(new byte[1024], 3);
            using var stream = new NonSeekableChunkStream(overBody, maxChunk: 256);
            using var content = new StreamContent(stream);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/items/upload")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = content,
            };
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(
                "application/vnd.opentransport.json-frames"
            );

            using var response = await client.SendAsync(request).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            Expect.That(
                (int)response.StatusCode == 413,
                $"HTTP/2 over limit: status {(int)response.StatusCode}"
            );
            var problem = RestHttp.ReadProblem(bytes);
            Expect.That(
                problem.Status == 413 && problem.Title == "payload-too-large",
                $"HTTP/2 over limit problem: {problem.Status} {problem.Title}"
            );
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Http1ChunkedExactUnaryMessageLimitSucceedsAndExceedingReturns413()
    {
        const int messageLimit = 1024;
        var exactBody = new byte[messageLimit];
        Array.Fill(exactBody, (byte)'u');
        var overBody = new byte[messageLimit + 1];
        Array.Fill(overBody, (byte)'u');

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.Limits.ConfigureOpenTransportKestrelLimits();
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });

        var app = builder.Build();
        try
        {
            var options = new RestHostOptions(
                ["https://app.example"],
                new RestValidator(),
                messageLimit: messageLimit,
                clientStreamLimit: 4096
            );
            app.MapOpenTransportRest(
                new RestOperation(
                    "POST",
                    "v1/items/echo",
                    new OperationDescriptor(
                        "v1/items/echo",
                        CallShape.Unary,
                        [],
                        ["member"],
                        problems: [400, 413]
                    ),
                    (invocation, _) =>
                    {
                        invocation.CompleteUnary(
                            Wires.Tick(invocation.Codec, invocation.RequestBody.Length)
                        );
                        return ValueTask.CompletedTask;
                    }
                ),
                RestHost.Start(options)
            );
            await app.StartAsync().ConfigureAwait(false);
            var address = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.First();

            using var client = new HttpClient { BaseAddress = new Uri(address) };

            // 1. Exact MessageLimit decoded bytes sent in 16-byte HTTP/1.1 chunks:
            // chunk headers push total wire bytes well above MessageLimit + 1, yet this must succeed (200).
            using (var exactStream = new NonSeekableChunkStream(exactBody, maxChunk: 16))
            using (var exactContent = new StreamContent(exactStream))
            using (var exactRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/items/echo"))
            {
                exactRequest.Headers.TransferEncodingChunked = true;
                exactRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
                exactRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
                exactContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
                exactRequest.Content = exactContent;

                using var exactResponse = await client
                    .SendAsync(exactRequest)
                    .ConfigureAwait(false);
                var exactBytes = await exactResponse
                    .Content.ReadAsByteArrayAsync()
                    .ConfigureAwait(false);
                Expect.That(
                    (int)exactResponse.StatusCode == 200,
                    $"HTTP/1.1 unary exact chunked limit: status {(int)exactResponse.StatusCode}"
                );
                Expect.That(
                    BytesEqual.Of(exactBytes, Wires.Tick(SessionCodecKind.Json, messageLimit)),
                    "HTTP/1.1 unary exact chunked payload count mismatch"
                );
            }

            // 2. MessageLimit + 1 decoded bytes sent in 16-byte HTTP/1.1 chunks -> 413 payload-too-large.
            using (var overStream = new NonSeekableChunkStream(overBody, maxChunk: 16))
            using (var overContent = new StreamContent(overStream))
            using (var overRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/items/echo"))
            {
                overRequest.Headers.TransferEncodingChunked = true;
                overRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer member");
                overRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
                overContent.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
                overRequest.Content = overContent;

                using var overResponse = await client.SendAsync(overRequest).ConfigureAwait(false);
                var overBytes = await overResponse
                    .Content.ReadAsByteArrayAsync()
                    .ConfigureAwait(false);
                Expect.That(
                    (int)overResponse.StatusCode == 413,
                    $"HTTP/1.1 unary over chunked limit: status {(int)overResponse.StatusCode}"
                );
                var problem = RestHttp.ReadProblem(overBytes);
                Expect.That(
                    problem.Status == 413 && problem.Title == "payload-too-large",
                    $"HTTP/1.1 unary over chunked limit problem: {problem.Status} {problem.Title}"
                );
            }
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void MapUpload(WebApplication app, int messageLimit, long clientStreamLimit)
    {
        var options = new RestHostOptions(
            ["https://app.example"],
            new RestValidator(),
            messageLimit: messageLimit,
            clientStreamLimit: clientStreamLimit
        );
        app.MapOpenTransportRest(
            new RestOperation(
                "POST",
                "v1/items/upload",
                new OperationDescriptor(
                    "v1/items/upload",
                    CallShape.ClientStream,
                    [],
                    ["member"],
                    problems: [400, 413]
                ),
                async (invocation, cancellation) =>
                {
                    long totalBytes = 0;
                    await foreach (
                        var frame in invocation
                            .RequestFrames.WithCancellation(cancellation)
                            .ConfigureAwait(false)
                    )
                    {
                        totalBytes += frame.Length;
                    }

                    invocation.CompleteUnary(Wires.Tick(invocation.Codec, totalBytes));
                }
            ),
            RestHost.Start(options)
        );
    }

    private static byte[] BuildFrames(byte[] singlePayload, int repeat)
    {
        var writer = new ArrayBufferWriter<byte>();
        for (var i = 0; i < repeat; i++)
        {
            FrameCodec.Write(writer, new SessionFrame(FrameType.Message, singlePayload));
        }

        FrameCodec.Write(writer, SessionFrame.End);
        return writer.WrittenMemory.ToArray();
    }

    private sealed class NonSeekableChunkStream(byte[] data, int maxChunk) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var take = Math.Min(Math.Min(remaining, maxChunk), buffer.Length);
            data.AsSpan(_position, take).CopyTo(buffer);
            _position += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => new(Read(buffer.Span));

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => Task.FromResult(Read(buffer, offset, count));

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
