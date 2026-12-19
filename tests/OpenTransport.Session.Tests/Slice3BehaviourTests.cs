using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Slice 3 runtime contracts on <see cref="SessionServer"/>: per-session hubs (OT-SES-600), 422 validation,
/// push delivery, and typed record open/apply/gone.
/// </summary>
internal sealed class Slice3BehaviourTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    [Test]
    public async Task OtSes600_TwoConcurrentInMemorySessionsHaveDistinctHubs()
    {
        var live = new ConcurrentBag<TrackingRecordHub>();
        await using var first = SessionHarness.StartReady(recordHubs: [NewHub(live)]);
        await using var second = SessionHarness.StartReady(recordHubs: [NewHub(live)]);
        await first.HandshakeAsync().ConfigureAwait(false);
        await second.HandshakeAsync().ConfigureAwait(false);
        Expect.That(live.Count == 2, $"live {live.Count}");
        var hubs = live.ToArray();
        Expect.That(!ReferenceEquals(hubs[0], hubs[1]), "the two sessions shared a record hub");
        await first.DisposeAsync().ConfigureAwait(false);
        await second.DisposeAsync().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes315_RequestValidatorRefusesWith422()
    {
        var handler = new ValidatingHandler(new RejectingValidator());
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/public/welcome").ConfigureAwait(false);
        var frame = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Problem }, $"got {frame?.Type}");
        var body = harness.ReadProblem(frame!);
        Expect.That(body.Status == 422 && body.Title == "validation", body.Title);
        Expect.That(body.Errors.Count == 1 && body.Errors[0].Path == "/tag", "validation errors");
        Expect.That(handler.HandlerRan == 0, "the authored handler must not run");
    }

    [Test]
    public async Task OtSes611_PushDeliversOnTheClientChannel()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/items/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Wait).ConfigureAwait(false), "channel not ready");
        var result = await harness
            .Server.PushAsync(
                "v1/items/notify",
                (codec, output) => ProtocolCodec.WriteTick(codec, output, 4),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(result == ClientPushResult.Queued, result.ToString());
        var frame = await harness.ReadStreamAsync(channel).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Push }, $"got {frame?.Type}");
        var reason = ProtocolCodec.ReadPush(
            harness.Duplex.Client.Codec,
            frame!.Payload.Span,
            out var push
        );
        Expect.That(reason == WireReason.None && push is not null, reason.ToString());
        Expect.That(push!.Operation == "v1/items/notify", push.Operation);
    }

    [Test]
    public async Task OtSes700_701_704_TypedRecordHandlerOpenApplyGone()
    {
        var inner = new ByteBoardHandler();
        inner.Seed(BoardHub.PlanId, "Plan", 0);
        var adapter = new TypedRecordAdapter(inner);
        await using var harness = SessionHarness.StartReady(recordHubs: [adapter]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await LongLivedTests
            .OpenBoardAsync(harness, BoardHub.PlanId)
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan", 0)
            .ConfigureAwait(false);

        await LongLivedTests
            .WriteMessageAsync(stream, LongLivedTests.Patch("Plan B", null))
            .ConfigureAwait(false);
        await LongLivedTests
            .ExpectBoardAsync(harness, stream, BoardHub.PlanId, "Plan B", 0)
            .ConfigureAwait(false);

        await LongLivedTests
            .WriteMessageAsync(stream, LongLivedTests.Delete())
            .ConfigureAwait(false);
        var deleted = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(deleted is { Type: FrameType.Message }, $"got {deleted?.Type}");
        Expect.That(
            deleted!.Payload.Span.SequenceEqual(LongLivedTests.Deleted(BoardHub.PlanId)),
            "gone payload"
        );
        var end = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    [Test]
    public void FromSessionMapsEveryDefinedSessionTransport()
    {
        Expect.That(
            CallContext.FromSession(SessionTransportKind.WebSocket) == CallTransportKind.WebSocket,
            "websocket"
        );
        Expect.That(
            CallContext.FromSession(SessionTransportKind.WebTransport)
                == CallTransportKind.WebTransport,
            "webtransport"
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            CallContext.FromSession((SessionTransportKind)255)
        );
    }

    private static TrackingRecordHub NewHub(ConcurrentBag<TrackingRecordHub> live)
    {
        var hub = new TrackingRecordHub();
        live.Add(hub);
        return hub;
    }

    private sealed class RejectingValidator : IRequestValidator<string>
    {
        public ValueTask<IReadOnlyList<ProblemError>?> ValidateAsync(
            string request,
            CancellationToken cancellationToken
        ) => new([new ProblemError("tag is refused", "/tag")]);
    }

    private sealed class ValidatingHandler(IRequestValidator<string> validator) : IOperationHandler
    {
        internal int HandlerRan;

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            var errors = await validator
                .ValidateAsync("ignored", cancellationToken)
                .ConfigureAwait(false);
            if (errors is { Count: > 0 })
            {
                await operation
                    .WriteProblemAsync(
                        ProblemCodes.Create(422, "validation", errors: errors),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                return;
            }

            Interlocked.Increment(ref HandlerRan);
        }
    }

    private sealed class TrackingRecordHub : IRecordHub
    {
        public string OperationKey => BoardHub.Key;

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => new(RecordOpenResult.NotFound());

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        ) => new(RecordApplyResult.Fault(ProblemCodes.InvalidData));

        public bool MayRead(Guid id, SessionPrincipal principal) => true;
    }

    /// <summary>The generated record-hub adapter shape: typed handler in, session <see cref="IRecordHub"/> out.</summary>
    private sealed class TypedRecordAdapter(IRecordHubHandler<byte[], byte[]> handler) : IRecordHub
    {
        public string OperationKey => BoardHub.Key;

        public async ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            _ = codec;
            var opened = await handler
                .OpenAsync(id, principal, cancellationToken)
                .ConfigureAwait(false);
            return opened.Kind switch
            {
                RecordOpenKind.NotFound => RecordOpenResult.NotFound(),
                RecordOpenKind.Forbidden => RecordOpenResult.Forbidden(),
                _ => RecordOpenResult.Opened(opened.Id, opened.Value!),
            };
        }

        public async ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            _ = codec;
            var applied = await handler
                .ApplyAsync(id, message.ToArray(), principal, cancellationToken)
                .ConfigureAwait(false);
            return applied.Kind switch
            {
                RecordApplyKind.Fault => RecordApplyResult.Fault(applied.Problem!),
                RecordApplyKind.Gone => RecordApplyResult.Gone(
                    applied.Value is null ? ReadOnlyMemory<byte>.Empty : applied.Value
                ),
                RecordApplyKind.InBand => RecordApplyResult.InBand(applied.Value!),
                _ => RecordApplyResult.Snapshot(applied.Value!),
            };
        }

        public bool MayRead(Guid id, SessionPrincipal principal) => handler.MayRead(id, principal);
    }

    private sealed class ByteBoardHandler : IRecordHubHandler<byte[], byte[]>
    {
        private readonly BoardHub _hub = new(SessionCodecKind.MessagePack);

        internal void Seed(Guid id, string title, int votes) => _hub.Seed(id, title, votes);

        public async ValueTask<RecordOpenResult<byte[]>> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            CancellationToken cancellationToken
        )
        {
            var opened = await _hub.OpenAsync(
                    id,
                    principal,
                    SessionCodecKind.MessagePack,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return opened.Kind switch
            {
                RecordOpenKind.NotFound => RecordOpenResult<byte[]>.NotFound(),
                RecordOpenKind.Forbidden => RecordOpenResult<byte[]>.Forbidden(),
                _ => RecordOpenResult<byte[]>.Opened(opened.Id, opened.Payload.ToArray()),
            };
        }

        public async ValueTask<RecordApplyResult<byte[]>> ApplyAsync(
            Guid id,
            byte[] request,
            SessionPrincipal principal,
            CancellationToken cancellationToken
        )
        {
            var applied = await _hub.ApplyAsync(
                    id,
                    request,
                    principal,
                    SessionCodecKind.MessagePack,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return applied.Kind switch
            {
                RecordApplyKind.Fault => RecordApplyResult<byte[]>.Fault(applied.Problem!),
                RecordApplyKind.Gone => RecordApplyResult<byte[]>.Gone(
                    applied.Payload.Length == 0 ? null : applied.Payload.ToArray()
                ),
                RecordApplyKind.InBand => RecordApplyResult<byte[]>.InBand(
                    applied.Payload.ToArray()
                ),
                _ => RecordApplyResult<byte[]>.Snapshot(applied.Payload.ToArray()),
            };
        }

        public bool MayRead(Guid id, SessionPrincipal principal) => _hub.MayRead(id, principal);
    }
}
