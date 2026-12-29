// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// A <c>unary</c>, <c>server-stream</c> or <c>client-stream</c> operation of a hub that lists the session pair only
/// (OT-CAT-061) is called on the session like any call of its shape. The four scenarios of <c>hubs.json</c> that name the
/// hub <c>local</c> of <c>session.catalog.json</c> (<c>Collect</c>, <c>Follow</c>, <c>Latest</c>), on both session
/// transports and both codecs.
/// </summary>
internal sealed class SessionOnlyHubTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    /// <summary>Scenario <c>hubs.json::hub-session-only-unary</c>.</summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.Json)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.Json)]
    public async Task ASessionOnlyUnaryIsCalledOnTheSession_OtCat061(
        SessionTransportKind transport,
        SessionCodecKind codec
    )
    {
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            codec: codec,
            handler: new LocalHandler()
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/local/latest").ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        await ExpectTicksAsync(harness, stream, 7).ConfigureAwait(false);
        await ExpectEndAsync(harness, stream).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>hubs.json::hub-session-only-server-stream</c>.</summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.Json)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.Json)]
    public async Task ASessionOnlyServerStreamIsCalledOnTheSession_OtCat061(
        SessionTransportKind transport,
        SessionCodecKind codec
    )
    {
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            codec: codec,
            handler: new LocalHandler()
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/local/follow").ConfigureAwait(false);
        await WriteMessageAsync(harness, stream, (c, o) => ProtocolCodec.WriteEmpty(c, o))
            .ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        await ExpectTicksAsync(harness, stream, 1, 2).ConfigureAwait(false);
        await ExpectEndAsync(harness, stream).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>hubs.json::hub-session-only-client-stream</c>.</summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.Json)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.Json)]
    public async Task ASessionOnlyClientStreamIsCalledOnTheSession_OtCat061(
        SessionTransportKind transport,
        SessionCodecKind codec
    )
    {
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            codec: codec,
            handler: new LocalHandler()
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/local/collect").ConfigureAwait(false);
        foreach (var count in new long[] { 1, 2 })
        {
            await WriteMessageAsync(harness, stream, (c, o) => ProtocolCodec.WriteTick(c, o, count))
                .ConfigureAwait(false);
        }

        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        await ExpectTicksAsync(harness, stream, 3).ConfigureAwait(false);
        await ExpectEndAsync(harness, stream).ConfigureAwait(false);
    }

    /// <summary>Scenario <c>hubs.json::hub-session-only-needs-a-principal</c>.</summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.Json)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.Json)]
    public async Task ASessionOnlyOperationNeedsAPrincipalLikeAnyOther_OtSes316(
        SessionTransportKind transport,
        SessionCodecKind codec
    )
    {
        var handler = new LocalHandler();
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            codec: codec,
            handler: handler,
            allowAnonymous: true
        );
        await harness.HandshakeAsync(null).ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/local/latest").ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(
            body.Status == 401 && body.Title == "unauthenticated",
            $"{body.Status} {body.Title}"
        );
        Expect.That(handler.EnteredCount == 0, $"entered {handler.EnteredCount}");
        Expect.That(harness.Server.CloseCode is null, "the refusal closed the session");
    }

    private static async Task WriteMessageAsync(
        SessionHarness harness,
        IDuplexStream stream,
        Func<SessionCodecKind, IBufferWriter<byte>, WireReason> write
    ) =>
        await stream
            .WriteAsync(
                FrameBytes.Encode(FrameType.Message, harness.Duplex.Client.Codec, write),
                CancellationToken.None
            )
            .ConfigureAwait(false);

    private static async Task ExpectTicksAsync(
        SessionHarness harness,
        IDuplexStream stream,
        params long[] counts
    )
    {
        foreach (var count in counts)
        {
            var message = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
            Expect.That(
                message!.Payload.Span.SequenceEqual(Tick(harness.Duplex.Client.Codec, count).Span),
                $"the payload of tick {count}"
            );
        }
    }

    private static async Task ExpectEndAsync(SessionHarness harness, IDuplexStream stream)
    {
        var end = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    private static ReadOnlyMemory<byte> Tick(SessionCodecKind codec, long count)
    {
        var payload = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteTick(codec, payload, count);
        Expect.That(reason == WireReason.None, $"WriteTick: {reason}");
        return payload.WrittenMemory;
    }

    /// <summary>
    /// The handler of the hub <c>local</c>: <c>Latest</c> answers <c>Tick 7</c>, <c>Follow</c> reads its request and answers
    /// <c>Tick 1</c> and <c>Tick 2</c>, <c>Collect</c> reads its requests, which must be <c>Tick 1</c> and <c>Tick 2</c>, and
    /// answers <c>Tick 3</c>.
    /// </summary>
    private sealed class LocalHandler : IOperationHandler
    {
        private int _entered;

        internal int EnteredCount => Volatile.Read(ref _entered);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = Interlocked.Increment(ref _entered);
            var requests = await ReadRequestsAsync(operation, cancellationToken)
                .ConfigureAwait(false);
            switch (operation.Operation.Key)
            {
                case "v1/local/latest":
                    Expect.That(requests.Count == 0, $"latest read {requests.Count} messages");
                    await WriteTicksAsync(operation, cancellationToken, 7).ConfigureAwait(false);
                    break;
                case "v1/local/follow":
                    Expect.That(requests.Count == 1, $"follow read {requests.Count} messages");
                    await WriteTicksAsync(operation, cancellationToken, 1, 2).ConfigureAwait(false);
                    break;
                case "v1/local/collect":
                    Expect.That(requests.Count == 2, $"collect read {requests.Count} messages");
                    Expect.That(
                        requests[0].Span.SequenceEqual(Tick(operation.Codec, 1).Span)
                            && requests[1].Span.SequenceEqual(Tick(operation.Codec, 2).Span),
                        "the requests of collect"
                    );
                    await WriteTicksAsync(operation, cancellationToken, 3).ConfigureAwait(false);
                    break;
                default:
                    throw new InvalidOperationException(operation.Operation.Key);
            }

            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
        }

        private static async Task<List<ReadOnlyMemory<byte>>> ReadRequestsAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            var messages = new List<ReadOnlyMemory<byte>>();
            while (true)
            {
                var raw = await operation.Stream.ReadAsync(cancellationToken).ConfigureAwait(false);
                var reason = FrameCodec.TryRead(
                    raw.Span,
                    operation.Transport,
                    SessionLimits.MessagePayload,
                    out var frame,
                    out _
                );
                Expect.That(reason == FrameReason.None && frame is not null, $"read {reason}");
                if (frame!.Type == FrameType.End)
                {
                    return messages;
                }

                Expect.That(frame.Type == FrameType.Message, $"got {frame.Type}");
                messages.Add(frame.Payload.ToArray());
            }
        }

        private static async Task WriteTicksAsync(
            OperationCall operation,
            CancellationToken cancellationToken,
            params long[] counts
        )
        {
            foreach (var count in counts)
            {
                await operation
                    .WriteMessageAsync(Tick(operation.Codec, count), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }
}
