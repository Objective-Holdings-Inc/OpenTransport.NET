// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

/// <summary>
/// The <c>websocket.json</c> scenarios <c>ws-rate-limit-held-*</c> (OT-SES-317): what ends, or does not end, a per-call
/// rate-limit check that is waiting. The client is a raw RFC 6455 peer, so stream numbers and close frames are the
/// scenario's own.
/// </summary>
internal sealed partial class RateLimiterTests
{
    private const string ItemsHub = "v1/items";
    private const string ItemsNotify = "v1/items/notify";

    /// <summary><c>websocket.json::ws-rate-limit-held-client-closes-then-allow</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientClosesThenAllow()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);
                    held.ExpectNotCancelled();

                    await held.ReleaseAsync(CheckOutcome.Allow).ConfigureAwait(false);

                    await handler.ExpectStartedCancelledAsync().ConfigureAwait(false);
                }
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-client-closes-then-deny</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientClosesThenDeny()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);
                    held.ExpectNotCancelled();

                    await held.ReleaseAsync(CheckOutcome.Deny).ConfigureAwait(false);

                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                }
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-client-closes-then-throw-allows-by-default</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientClosesThenThrowAllowsByDefault()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);
                    held.ExpectNotCancelled();

                    await held.ReleaseAsync(CheckOutcome.Throw).ConfigureAwait(false);

                    await handler.ExpectStartedCancelledAsync().ConfigureAwait(false);
                }
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-client-closes-then-throw-drops-when-failure-mode-deny</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientClosesThenThrowDropsWhenFailureModeDeny()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);
                    held.ExpectNotCancelled();

                    await held.ReleaseAsync(CheckOutcome.Throw).ConfigureAwait(false);

                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                },
                failureModeDeny: true
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-server-revokes-throw-does-not-invoke-handler</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldServerRevokesThrowDoesNotInvokeHandler()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);

                    var revoke = held
                        .Loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer)
                        .AsTask();
                    var close = await held
                        .Raw.ReceiveCloseAsync(CancellationToken.None)
                        .Bound()
                        .ConfigureAwait(false);
                    Expect.That(
                        close.Code
                            == (int)WebSocketCloseCodes.ToSocket(SessionCloseCode.AuthExpired)
                            && close.Reason == SessionCloseCode.AuthExpired.ToReason(),
                        $"close {close.Code} {close.Reason}"
                    );
                    await held.SendCloseAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
                    Expect.That(
                        await revoke.Bound().ConfigureAwait(false) == 1,
                        "the session was not revoked"
                    );
                    await held.ExpectSessionClosedAsync(SessionCloseCode.AuthExpired)
                        .ConfigureAwait(false);
                    await held.ExpectCancelledAsync().ConfigureAwait(false);

                    await held.ReleaseAsync(CheckOutcome.Throw).ConfigureAwait(false);

                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                }
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-client-closes-held-input-deadline-cancels</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientClosesHeldInputDeadlineCancels()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);

                    held.Loop.Time.Advance(TimeSpan.FromMilliseconds(4999));
                    held.ExpectNotCancelled();
                    held.Loop.Time.Advance(TimeSpan.FromMilliseconds(1));
                    await held.ExpectCancelledAsync().ConfigureAwait(false);

                    await held.ReleaseAsync(CheckOutcome.Allow).ConfigureAwait(false);

                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                },
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-client-closes-timeout-allows-by-default</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientClosesTimeoutAllowsByDefault()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);

                    held.Loop.Time.Advance(TimeSpan.FromMilliseconds(20));

                    await held.ExpectCancelledAsync().ConfigureAwait(false);
                    await handler.ExpectStartedCancelledAsync().ConfigureAwait(false);
                }
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-client-closes-timeout-drops-when-failure-mode-deny</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientClosesTimeoutDropsWhenFailureModeDeny()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);

                    held.Loop.Time.Advance(TimeSpan.FromMilliseconds(20));
                    await held.ExpectCancelledAsync().ConfigureAwait(false);
                    await held.ReleaseAsync(CheckOutcome.Allow).ConfigureAwait(false);

                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                },
                failureModeDeny: true
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-channel-does-not-take-pushes-until-open</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldChannelDoesNotTakePushesUntilOpen()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    var ready = held
                        .Server.Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
                        .AsTask();
                    await held.SendAsync(1, Frames.Open("v1/items/client")).ConfigureAwait(false);
                    await held.SendAsync(1, Frames.End()).ConfigureAwait(false);
                    await held.ExpectHeldAsync().ConfigureAwait(false);
                    // The push is sent once the server has read the END of the channel, which the check still holds.
                    await held
                        .Raw.PingRoundTripAsync(CancellationToken.None)
                        .Bound()
                        .ConfigureAwait(false);

                    var early = await PushTickAsync(held.Server.Server, 1).ConfigureAwait(false);
                    Expect.That(early == ClientPushResult.Closed, early.ToString());
                    await held.ReleaseAsync(CheckOutcome.Allow).ConfigureAwait(false);
                    Expect.That(
                        await ready.Bound().ConfigureAwait(false),
                        "the channel did not open"
                    );
                    var queued = await PushTickAsync(held.Server.Server, 2).ConfigureAwait(false);
                    Expect.That(queued == ClientPushResult.Queued, queued.ToString());

                    var (stream, frame) = await held.ReceiveAsync().ConfigureAwait(false);
                    Expect.That(
                        stream == 1 && frame.Type == FrameType.Push,
                        $"{stream} {frame.Type}"
                    );
                    var reason = ProtocolCodec.ReadPush(
                        SessionCodecKind.MessagePack,
                        frame.Payload.Span,
                        out var push
                    );
                    Expect.That(reason == WireReason.None && push is not null, reason.ToString());
                    Expect.That(push!.Operation == ItemsNotify, push.Operation);
                    var expected = new ArrayBufferWriter<byte>();
                    Expect.That(
                        ProtocolCodec.WriteTick(SessionCodecKind.MessagePack, expected, 2)
                            == WireReason.None,
                        "tick"
                    );
                    Expect.That(
                        push.ValuePayload.Span.SequenceEqual(expected.WrittenSpan),
                        "the first push delivered is not the one sent after the channel opened"
                    );
                }
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-client-protocol-violation-cancels-at-once</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientProtocolViolationCancelsAtOnce() =>
        await ExpectViolatingCloseCancelsAsync(
                (ushort)WebSocketCloseCodes.ToSocket(SessionCloseCode.ProtocolViolation),
                SessionCloseCode.ProtocolViolation.ToReason()
            )
            .ConfigureAwait(false);

    /// <summary><c>websocket.json::ws-rate-limit-held-client-unknown-close-code-cancels-at-once</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientUnknownCloseCodeCancelsAtOnce() =>
        await ExpectViolatingCloseCancelsAsync(4999, "").ConfigureAwait(false);

    /// <summary><c>websocket.json::ws-rate-limit-held-client-wrong-close-reason-cancels-at-once</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldClientWrongCloseReasonCancelsAtOnce() =>
        await ExpectViolatingCloseCancelsAsync(
                (ushort)WebSocketCloseCodes.ToSocket(SessionCloseCode.Done),
                SessionCloseCode.GoingAway.ToReason()
            )
            .ConfigureAwait(false);

    /// <summary><c>websocket.json::ws-rate-limit-held-revoked-after-client-close-cancels-at-once</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldRevokedAfterClientCloseCancelsAtOnce()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);
                    held.ExpectNotCancelled();

                    var counted = await held
                        .Loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer)
                        .Bound()
                        .ConfigureAwait(false);
                    Expect.That(counted == 0, $"an ended session was counted: {counted}");
                    await held.ExpectCancelledAsync().ConfigureAwait(false);
                    await held.ReleaseAsync(CheckOutcome.Throw).ConfigureAwait(false);

                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                },
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-expiry-after-client-close-cancels-at-once</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldExpiryAfterClientCloseCancelsAtOnce()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    held.Loop.Time.Advance(TimeSpan.FromMilliseconds(303_000));
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);
                    held.ExpectNotCancelled();

                    held.Loop.Time.Advance(TimeSpan.FromMilliseconds(3000));
                    await held.ExpectCancelledAsync().ConfigureAwait(false);
                    await held.ReleaseAsync(CheckOutcome.Throw).ConfigureAwait(false);

                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                },
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-lost-connection-does-not-cancel</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldLostConnectionDoesNotCancel()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);

                    await held.Raw.DisposeAsync().ConfigureAwait(false);
                    await held.ExpectSessionClosedAsync(SessionCloseCode.GoingAway)
                        .ConfigureAwait(false);
                    held.ExpectNotCancelled();
                    await held.ReleaseAsync(CheckOutcome.Allow).ConfigureAwait(false);

                    await handler.ExpectStartedCancelledAsync().ConfigureAwait(false);
                }
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-duplex-without-end-does-not-cancel</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldDuplexWithoutEndDoesNotCancel()
    {
        var handler = new HeldInputHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    var value = new ArrayBufferWriter<byte>();
                    Expect.That(
                        ProtocolCodec.WriteItem(
                            SessionCodecKind.MessagePack,
                            value,
                            Frames.ItemId,
                            "one"
                        ) == WireReason.None,
                        "item"
                    );
                    await held.SendAsync(1, Frames.Chat()).ConfigureAwait(false);
                    await held.SendAsync(
                            1,
                            FrameBytes.Encode(
                                new SessionFrame(FrameType.Message, value.WrittenMemory)
                            )
                        )
                        .ConfigureAwait(false);
                    await held.ExpectHeldAsync().ConfigureAwait(false);
                    await held.CloseDoneAsync().ConfigureAwait(false);
                    held.ExpectNotCancelled();

                    await held.ReleaseAsync(CheckOutcome.Allow).ConfigureAwait(false);
                    await handler.Entered.Task.Bound().ConfigureAwait(false);
                    handler.Release.TrySetResult();
                    var delivery = await handler.Delivered.Task.Bound().ConfigureAwait(false);

                    Expect.That(
                        delivery.Messages.Count == 1
                            && delivery.Messages[0].AsSpan().SequenceEqual(value.WrittenSpan),
                        $"the handler got {delivery.Messages.Count} messages"
                    );
                    Expect.That(delivery.Failed, "a request stream without END completed");
                }
            )
            .ConfigureAwait(false);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-does-not-count-in-accept-queue</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldDoesNotCountInAcceptQueue()
    {
        var check = new HeldCheck();
        await using var host = await GatedAcceptHost.StartAsync(check).ConfigureAwait(false);
        await using var raw = await Rfc6455Client
            .ConnectReadyAsync(host.Port, GatedAcceptHost.Path)
            .ConfigureAwait(false);
        var session = await host.Session.Bound().ConfigureAwait(false);
        await SendToAsync(raw, 1, Frames.Get()).ConfigureAwait(false);
        await SendToAsync(raw, 1, Frames.End()).ConfigureAwait(false);
        await check.Entered.Task.Bound().ConfigureAwait(false);

        session.StopAccepting();
        for (ulong id = 2; id <= 101; id++)
        {
            await SendToAsync(raw, id, Frames.Get()).ConfigureAwait(false);
        }

        // All 100 are read and queued, and none closed the session overloaded.
        await raw.PingRoundTripAsync(CancellationToken.None).Bound().ConfigureAwait(false);
        Expect.That(session.CloseCode is null, $"closed {session.CloseCode}");
        session.ResumeAccepting();

        for (ulong id = 99; id <= 101; id++)
        {
            var (stream, frame) = await ReceiveFromAsync(raw).ConfigureAwait(false);
            Expect.That(
                stream == id
                    && frame.Type == FrameType.Reset
                    && frame.ResetCode == (byte)StreamResetCode.Refused,
                $"expected RESET refused of stream {id}, got {frame.Type} of stream {stream}"
            );
        }

        check.Release(CheckOutcome.Deny);
    }

    /// <summary><c>websocket.json::ws-rate-limit-held-refresh-demotes-then-client-closes-does-not-run-handler</c></summary>
    [Test]
    public async Task Scenario_WsRateLimitHeldRefreshDemotesThenClientClosesDoesNotRunHandler()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);
                    held.Loop.Time.Advance(TimeSpan.FromMilliseconds(10_000));
                    await held.SendAsync(
                            0,
                            FrameBytes.Encode(
                                FrameType.Refresh,
                                SessionCodecKind.MessagePack,
                                (codec, output) =>
                                    ProtocolCodec.WriteRefresh(
                                        codec,
                                        output,
                                        new Refresh("member-demoted")
                                    )
                            )
                        )
                        .ConfigureAwait(false);
                    var (stream, frame) = await held.ReceiveAsync().ConfigureAwait(false);
                    Expect.That(
                        stream == 0 && frame.Type == FrameType.Refreshed,
                        $"{stream} {frame.Type}"
                    );
                    var reason = ProtocolCodec.ReadRefreshed(
                        SessionCodecKind.MessagePack,
                        frame.Payload.Span,
                        out var refreshed
                    );
                    Expect.That(
                        reason == WireReason.None
                            && refreshed?.ExpiresInMicroseconds == 300_000_000,
                        $"{reason} {refreshed?.ExpiresInMicroseconds}"
                    );
                    await held.CloseDoneAsync().ConfigureAwait(false);

                    await held.ReleaseAsync(CheckOutcome.Allow).ConfigureAwait(false);

                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                },
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// operations.json::rate-limit-held-client-resets-channel-then-reopens (WebSocket-only answering RESET step).
    /// </summary>
    [Test]
    public async Task Scenario_OperationsRateLimitHeldClientResetsChannelThenReopens_AnswersReset()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.SendAsync(1, Frames.Open("v1/items/client")).ConfigureAwait(false);
                    await held.SendAsync(1, Frames.End()).ConfigureAwait(false);
                    await held.ExpectHeldAsync().ConfigureAwait(false);

                    await held.SendAsync(1, Frames.Reset(StreamResetCode.Cancel))
                        .ConfigureAwait(false);
                    var (resetStream, resetFrame) = await held.ReceiveAsync().ConfigureAwait(false);
                    Expect.That(
                        resetStream == 1
                            && resetFrame.Type == FrameType.Reset
                            && resetFrame.ResetCode == (byte)StreamResetCode.Cancel,
                        $"expected answering RESET cancel on stream 1, got {resetFrame.Type} of stream {resetStream} code={resetFrame.ResetCode}"
                    );
                    await held.ExpectCancelledAsync().ConfigureAwait(false);
                    await held.ReleaseAsync(CheckOutcome.Allow).ConfigureAwait(false);

                    var ready = held
                        .Server.Server.WhenClientChannelReadyAsync(ItemsHub, CancellationToken.None)
                        .AsTask();
                    await held.SendAsync(2, Frames.Open("v1/items/client")).ConfigureAwait(false);
                    await held.SendAsync(2, Frames.End()).ConfigureAwait(false);
                    Expect.That(
                        await ready.WaitAsync(TestBounds.Limit).ConfigureAwait(false),
                        "channel reopen"
                    );
                    var queued = await PushTickAsync(held.Server.Server, 1).ConfigureAwait(false);
                    Expect.That(queued == ClientPushResult.Queued, queued.ToString());
                    var (stream, frame) = await held.ReceiveAsync().ConfigureAwait(false);
                    Expect.That(
                        stream == 2 && frame.Type == FrameType.Push,
                        $"{stream} {frame.Type}"
                    );

                    // A third OPEN while the second channel is live answers 409, proving the first claim was released.
                    await held.SendAsync(3, Frames.Open("v1/items/client")).ConfigureAwait(false);
                    await held.SendAsync(3, Frames.End()).ConfigureAwait(false);
                    var (problemStream, problemFrame) = await held.ReceiveAsync()
                        .ConfigureAwait(false);
                    Expect.That(
                        problemStream == 3 && problemFrame.Type == FrameType.Problem,
                        $"{problemStream} {problemFrame.Type}"
                    );
                    var problem = Frames.ReadProblem(problemFrame);
                    Expect.That(
                        problem.Status == 409 && problem.Title == "client-already-open",
                        $"{problem.Status} {problem.Title}"
                    );
                },
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// operations.json::rate-limit-held-client-resets-unary-throw-does-not-invoke-handler (WebSocket-only answering RESET).
    /// </summary>
    [Test]
    public async Task Scenario_OperationsRateLimitHeldClientResetsUnaryThrowDoesNotInvokeHandler_AnswersReset()
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);

                    await held.SendAsync(1, Frames.Reset(StreamResetCode.Cancel))
                        .ConfigureAwait(false);
                    var (resetStream, resetFrame) = await held.ReceiveAsync().ConfigureAwait(false);
                    Expect.That(
                        resetStream == 1
                            && resetFrame.Type == FrameType.Reset
                            && resetFrame.ResetCode == (byte)StreamResetCode.Cancel,
                        $"expected answering RESET cancel on stream 1, got {resetFrame.Type} of stream {resetStream} code={resetFrame.ResetCode}"
                    );
                    await held.ExpectCancelledAsync().ConfigureAwait(false);
                    await held.ReleaseAsync(CheckOutcome.Throw).ConfigureAwait(false);
                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                },
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);
    }

    // A complete unary call is held with no rate-limit timeout and the client closes with a frame that OT-SES-242 reads
    // as protocol-violation.
    private static async Task ExpectViolatingCloseCancelsAsync(ushort code, string reason)
    {
        var handler = new CancellationObservingHandler();
        await HeldSession
            .RunAsync(
                handler,
                async held =>
                {
                    await held.OpenCompleteGetAsync().ConfigureAwait(false);

                    await held
                        .Raw.SendCloseAsync(code, reason, CancellationToken.None)
                        .Bound()
                        .ConfigureAwait(false);
                    await held.ExpectSessionClosedAsync(SessionCloseCode.ProtocolViolation)
                        .ConfigureAwait(false);
                    await held.ExpectCancelledAsync().ConfigureAwait(false);
                    await held.ReleaseAsync(CheckOutcome.Throw).ConfigureAwait(false);

                    await held.ExpectNotCalledAsync(handler).ConfigureAwait(false);
                },
                rateLimitTimeout: TimeSpan.Zero
            )
            .ConfigureAwait(false);
    }

    private static async Task<ClientPushResult> PushTickAsync(SessionServer server, long count) =>
        await server
            .PushAsync(
                ItemsNotify,
                (codec, output) => ProtocolCodec.WriteTick(codec, output, count),
                CancellationToken.None
            )
            .Bound()
            .ConfigureAwait(false);

    private static Task SendToAsync(Rfc6455Client raw, ulong stream, byte[] frame) =>
        raw.SendBinaryAsync(Frames.SocketMessage(stream, frame), CancellationToken.None).Bound();

    private static async Task<(ulong Stream, SessionFrame Frame)> ReceiveFromAsync(
        Rfc6455Client raw
    )
    {
        var message = await raw.ReceiveBinaryAsync(CancellationToken.None)
            .Bound()
            .ConfigureAwait(false);
        var reason = WebsocketMessage.TryRead(
            message,
            SessionLimits.MessagePayload,
            out var stream,
            out var frame
        );
        Expect.That(reason == FrameReason.None && frame is not null, $"message {reason}");
        return (stream, frame!);
    }

    private enum CheckOutcome
    {
        Allow,
        Deny,
        Throw,
    }

    /// <summary>
    /// <c>hold-rate-limit</c>: the next check yields, records its cancellation and does not return until released; every
    /// later check allows.
    /// </summary>
    private sealed class HeldCheck : IOpenTransportRateLimiter
    {
        private readonly TaskCompletionSource<CheckOutcome> _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _calls;

        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Cancelled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Returned { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Release(CheckOutcome outcome) => _release.TrySetResult(outcome);

        public async ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = context;
            if (Interlocked.Increment(ref _calls) != 1)
            {
                return true;
            }

            await Task.Yield();
            try
            {
                using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
                Entered.TrySetResult();
                var outcome = await _release.Task.ConfigureAwait(false);
                return outcome == CheckOutcome.Throw
                    ? throw new InvalidOperationException("ws-held-check-throw")
                    : outcome == CheckOutcome.Allow;
            }
            finally
            {
                Returned.TrySetResult();
            }
        }
    }

    private sealed class CancellationObservingHandler : IOperationHandler
    {
        private readonly TaskCompletionSource<bool> _started = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);

        internal async Task ExpectStartedCancelledAsync() =>
            Expect.That(
                await _started.Task.Bound().ConfigureAwait(false),
                "the handler started without its cancellation signalled"
            );

        public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
        {
            _ = operation;
            Interlocked.Increment(ref _calls);
            _started.TrySetResult(cancellationToken.IsCancellationRequested);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary><c>hold-input</c>: takes no message of its request stream until released.</summary>
    private sealed class HeldInputHandler : IOperationHandler
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<(List<byte[]> Messages, bool Failed)> Delivered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);

            var messages = new List<byte[]>();
            var failed = false;
            try
            {
                while (true)
                {
                    var frame = Frames.Read(
                        await operation
                            .Stream.ReadAsync(CancellationToken.None)
                            .ConfigureAwait(false)
                    );
                    if (frame.Type != FrameType.Message)
                    {
                        break;
                    }

                    messages.Add(frame.Payload.ToArray());
                }
            }
            catch (OperationCanceledException)
            {
                failed = true;
            }

            Delivered.TrySetResult((messages, failed));
        }
    }

    /// <summary>A ready session whose first rate-limit check is held, and the raw client of it.</summary>
    private sealed class HeldSession
    {
        private readonly HeldCheck _check;

        private HeldSession(
            Loopback loop,
            HeldCheck check,
            Rfc6455Client raw,
            WebSocketServerSession server
        )
        {
            Loop = loop;
            _check = check;
            Raw = raw;
            Server = server;
        }

        internal Loopback Loop { get; }

        internal Rfc6455Client Raw { get; }

        internal WebSocketServerSession Server { get; }

        /// <summary>
        /// Owns loop/raw/server for the body so CA2000 sees <c>await using</c> disposal with no suppressions.
        /// </summary>
        internal static async Task RunAsync(
            IOperationHandler handler,
            Func<HeldSession, Task> body,
            TimeSpan? rateLimitTimeout = null,
            bool failureModeDeny = false
        )
        {
            var check = new HeldCheck();
            await using var loop = await Loopback
                .StartAsync(
                    handler,
                    rateLimiter: check,
                    rateLimitTimeout: rateLimitTimeout,
                    failureModeDeny: failureModeDeny
                )
                .ConfigureAwait(false);
            var pending = loop.AcceptServerAsync();
            await using var raw = await Rfc6455Client.ConnectReadyAsync(loop).ConfigureAwait(false);
            var server = await pending.Bound().ConfigureAwait(false);
            try
            {
                // The raw client can read AUTHENTICATED before the server's write of it has returned, and a clock step
                // would then fire the bound of that write.
                await BudgetTests
                    .WaitUntil(
                        () => ((WebSocketDuplex)server.Transport).WriteUsers == 0,
                        "the server's handshake writes ended"
                    )
                    .ConfigureAwait(false);
                await body(new HeldSession(loop, check, raw, server)).ConfigureAwait(false);
            }
            finally
            {
                check.Release(CheckOutcome.Deny);
                await raw.DisposeAsync().ConfigureAwait(false);
                await server.DisposeAsync().Within("server dispose").ConfigureAwait(false);
            }
        }

        internal Task SendAsync(ulong stream, byte[] frame) => SendToAsync(Raw, stream, frame);

        internal Task<(ulong Stream, SessionFrame Frame)> ReceiveAsync() => ReceiveFromAsync(Raw);

        internal Task ExpectHeldAsync() => _check.Entered.Task.Bound();

        internal async Task OpenCompleteGetAsync()
        {
            await SendAsync(1, Frames.Get()).ConfigureAwait(false);
            await SendAsync(1, Frames.End()).ConfigureAwait(false);
            await ExpectHeldAsync().ConfigureAwait(false);
        }

        internal Task SendCloseAsync(SessionCloseCode code) =>
            Raw.SendCloseAsync(
                    (ushort)WebSocketCloseCodes.ToSocket(code),
                    code.ToReason(),
                    CancellationToken.None
                )
                .Bound();

        /// <summary>The client closes <c>done</c>; the server answers the close and writes no frame (OT-SES-241).</summary>
        internal async Task CloseDoneAsync()
        {
            await SendCloseAsync(SessionCloseCode.Done).ConfigureAwait(false);
            var (messages, _) = await Raw.ReceiveToCloseAsync(CancellationToken.None)
                .Bound()
                .ConfigureAwait(false);
            Expect.That(messages.Count == 0, $"{messages.Count} frames before the close");
            await ExpectSessionClosedAsync(SessionCloseCode.Done).ConfigureAwait(false);
        }

        internal async Task ExpectSessionClosedAsync(SessionCloseCode code)
        {
            await LoopbackTests
                .WaitForClose(Server.Transport, code, "server")
                .ConfigureAwait(false);
            if (code is SessionCloseCode.Done or SessionCloseCode.GoingAway)
            {
                // An end that delivers has armed its heldInputDeadline: a clock step after this reaches that timer.
                await BudgetTests
                    .WaitUntil(() => Server.Server.Holding, "the ended session holds its calls")
                    .ConfigureAwait(false);
            }
        }

        internal Task ExpectCancelledAsync() => _check.Cancelled.Task.Bound();

        internal void ExpectNotCancelled() =>
            Expect.That(!_check.Cancelled.Task.IsCompleted, "the held check was cancelled");

        /// <summary>Releases the check and goes on once it has returned.</summary>
        internal async Task ReleaseAsync(CheckOutcome outcome)
        {
            _check.Release(outcome);
            await _check.Returned.Task.Bound().ConfigureAwait(false);
        }

        /// <summary>The server has finished with the call, and no handler ran for it.</summary>
        internal async Task ExpectNotCalledAsync(CancellationObservingHandler handler)
        {
            await BudgetTests
                .WaitUntil(() => Server.Server.OpenOperations == 0, "the held call ended")
                .ConfigureAwait(false);
            Expect.That(handler.Calls == 0, $"the handler ran {handler.Calls} times");
        }
    }

    /// <summary>
    /// <c>stop-accepting</c>, <c>resume-accepting</c>: the server's transport, with the take from its accept queue
    /// (OT-SES-930) stopped on request.
    /// </summary>
    private sealed class GatedSession(WebSocketDuplex inner)
        : IDuplexSession,
            IDeliveringSession,
            IDisposable
    {
        private readonly Lock _gate = new();
        private CancellationTokenSource _stop = new();
        private TaskCompletionSource? _resume;

        public SessionTransportKind Transport => inner.Transport;

        public SessionCodecKind Codec => inner.Codec;

        public IPAddress? RemoteAddress => inner.RemoteAddress;

        public IDuplexStream Control => inner.Control;

        public bool Delivers => inner.Delivers;

        public SessionCloseCode? CloseCode => inner.CloseCode;

        public Task WhenClosed => inner.WhenClosed;

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            while (true)
            {
                Task? resume;
                CancellationToken stop;
                lock (_gate)
                {
                    resume = _resume?.Task;
                    stop = _stop.Token;
                }

                if (resume is not null)
                {
                    await resume.WaitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                using var take = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    stop
                );
                IDuplexStream? next = null;
                try
                {
                    await foreach (
                        var stream in inner.AcceptStreamsAsync(take.Token).ConfigureAwait(false)
                    )
                    {
                        next = stream;
                        break;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Stopped while it waited for a stream: nothing was taken.
                    continue;
                }

                if (next is null)
                {
                    yield break;
                }

                yield return next;
            }
        }

        internal void StopAccepting()
        {
            CancellationTokenSource stop;
            lock (_gate)
            {
                _resume = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                stop = _stop;
            }

            stop.Cancel();
        }

        internal void ResumeAccepting()
        {
            TaskCompletionSource? resume;
            lock (_gate)
            {
                resume = _resume;
                _resume = null;
                _stop.Dispose();
                _stop = new CancellationTokenSource();
            }

            resume?.TrySetResult();
        }

        public void Dispose() => _stop.Dispose();
    }

    /// <summary>One Kestrel host serving one session over a <see cref="GatedSession"/>.</summary>
    private sealed class GatedAcceptHost : IAsyncDisposable
    {
        internal const string Path = "/gated-ws";

        private readonly WebApplication _app;
        private readonly TaskCompletionSource<GatedSession> _session;

        private GatedAcceptHost(
            WebApplication app,
            int port,
            TaskCompletionSource<GatedSession> session
        )
        {
            _app = app;
            Port = port;
            _session = session;
        }

        internal int Port { get; }

        internal Task<GatedSession> Session => _session.Task;

        internal static async Task<GatedAcceptHost> StartAsync(IOpenTransportRateLimiter limiter)
        {
            var session = new TaskCompletionSource<GatedSession>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var builder = WebApplication.CreateBuilder(
                new WebApplicationOptions
                {
                    ApplicationName = "OpenTransport.Session.WebSocket.Tests",
                    EnvironmentName = "Development",
                    ContentRootPath = AppContext.BaseDirectory,
                }
            );
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var time = new ManualTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
            );
            app.Map(
                Path,
                async context =>
                {
                    var wire = await WebSocketWire
                        .AcceptAsync(context, ProtocolTokens.MessagePack)
                        .ConfigureAwait(false);
                    var duplex = WebSocketDuplex.ForServer(
                        wire,
                        SessionCodecKind.MessagePack,
                        time,
                        TimeSpan.FromSeconds(SessionOptions.DefaultStreamResetDisposeSeconds),
                        time,
                        pingInterval: null,
                        SessionLimits.SessionBufferedBytes
                    );
                    using var gated = new GatedSession(duplex);
                    await using (duplex.ConfigureAwait(false))
                    {
                        var server = new SessionServer(
                            gated,
                            new SessionOptions
                            {
                                TimeProvider = time,
                                RateLimiter = limiter,
                                RateLimitTimeout = TimeSpan.Zero,
                            },
                            new FixtureValidator(),
                            new DeskCatalog(),
                            new ItemHandler()
                        );
                        await using (server.ConfigureAwait(false))
                        {
                            server.UseSessionBuffer(duplex.Budget);
                            server.Start();
                            session.TrySetResult(gated);
                            await duplex.WhenClosed.ConfigureAwait(false);
                        }
                    }
                }
            );
            try
            {
                await app.StartAsync().Within("kestrel start").ConfigureAwait(false);
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var addresses = app
                .Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>();
            if (addresses is null || addresses.Addresses.Count == 0)
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw new InvalidOperationException("Kestrel bound no address.");
            }

            return new GatedAcceptHost(app, new Uri(addresses.Addresses.First()).Port, session);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync().Within("kestrel stop").ConfigureAwait(false);
            await _app.DisposeAsync().Within("kestrel dispose").ConfigureAwait(false);
        }
    }
}
