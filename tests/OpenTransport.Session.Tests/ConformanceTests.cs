// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class ConformanceTests
{
    private static readonly HashSet<string> SessionInSlice = new(System.StringComparer.Ordinal)
    {
        "client-reads-a-close-with-no-reason-as-going-away",
        "client-reads-a-done-close",
        "client-reads-a-close-whose-reason-is-not-its-name",
        "client-reads-a-code-outside-the-table",
        "terminal-write-deadline-zero-refused",
        "terminal-write-deadline-negative-refused",
        "terminal-write-deadline-above-30-seconds-refused",
        "terminal-write-deadline-at-30-seconds-accepted",
        "ready",
        "connect-json-codec",
        "connect-without-protocol",
        "connect-unknown-protocol",
        "connect-answer-not-offered",
        "connect-query-refused",
        "authorization-header-refused",
        "connect-path-case",
        "connect-origin-refused",
        "hello-version-mismatch",
        "hello-minor-differs",
        "hello-malformed-version",
        "first-stream-not-hello",
        "second-hello-stream",
        "authenticate-refused",
        "handshake-timeout",
        "stream-before-ready",
        "second-authenticate",
        "auth-expired",
        "revoked",
        "drain",
        "control-stream-ended",
        "control-stream-unknown-frame",
        "datagram-refused",
        "server-keep-alive",
        "idle-timeout-below-floor-refused",
        "keep-alive-interval-above-maximum-refused",
        "client-close",
        "handshake-validation-deadline-expires",
        "handshake-validation-deadline-is-the-handshake-budget",
        "handshake-validation-throw-closes",
        "anonymous-session",
        "anonymous-operation",
        "anonymous-operation-on-authenticated-session",
        "anonymous-expiry-from-authenticated",
        "anonymous-hub",
        "anonymous-hub-streams",
        // OT-SES-266: walked in HeldCallTests / RateLimiterTests / transport HeldInputTests.
        "held-input-deadline-zero-refused",
        "held-input-deadline-above-30-seconds-refused",
        "held-input-deadline-30-seconds-accepted",
        "connect-over-the-session-cap-is-503",
        "connect-while-the-host-drains-is-503",
        "max-sessions-below-one-refused",
        "max-sessions-unset-refused",
        "handshake-validation-returns-near-the-deadline-accepted",
        "handshake-validation-returns-near-the-deadline-refused",
        "session-buffer-bytes-above-16-mib-refused",
        "maximum-credential-lifetime-below-30-seconds-refused",
        "maximum-credential-lifetime-above-24-hours-refused",
        "stream-after-authenticated-is-served-when-the-write-completes-late",
        "authenticated-expires-in-at-the-ceiling-is-read",
        "authenticated-expires-in-above-the-ceiling-closes",
        "authenticated-expires-in-zero-closes",
    };

    // Cleared by the WebSocket PR 2c (OT-SES-930, 942, 943), or run in the transport test projects.
    private static readonly HashSet<string> SessionLaterSlice = new(System.StringComparer.Ordinal)
    {
        "unidirectional-stream-refused",
        "server-opened-stream-refused",
    };

    private static readonly HashSet<string> RefreshInSlice = new(System.StringComparer.Ordinal)
    {
        "client-refresh-floor-after-a-short-lifetime",
        "client-refresh-floor-after-a-short-first-lifetime",
        "client-refresh-backoff-after-a-refusal-is-not-the-floor",
        "refresh-keeps-session-hot",
        "expiry-without-refresh",
        "refresh-within-grace",
        "refresh-other-subject-closes",
        "refresh-other-issuer-closes",
        "refresh-stale-token",
        "refresh-replayed-token",
        "refresh-expired-token",
        "refresh-policy-refused",
        "refresh-during-unary",
        "refresh-promotes-roles",
        "refresh-too-soon",
        "refresh-flood",
        "refresh-before-ready",
        "token-without-expiry-gets-the-cap",
        "client-schedules-refresh",
        "client-refresh-failed",
        "refresh-old-iat",
        "client-refresh-backoff",
        "client-new-token-after-stale",
        "refresh-demote-deadline-expires",
        "refresh-hook-throw-closes",
        "refresh-during-record-stream",
        "refresh-demotes-ends-stream",
        "refresh-demotes-keeps-null-roles-stream",
        "refresh-demotes-keeps-inherited-null-roles-stream",
        "refresh-demote-unary-finishes",
        "refresh-websocket-fallback",
        "refresh-validation-deadline-expires",
        "refresh-validation-refusal-keeps-session",
        "refresh-expired-in-tolerance",
        "refresh-zero-lifetime",
        "authenticate-expired-in-tolerance",
        "authenticate-zero-lifetime",
        "client-unsolicited-refreshed",
        "client-unsolicited-control-problem",
        "client-refreshed-on-anonymous-session",
        "client-second-refreshed-after-the-answer",
        "client-refreshed-after-a-refused-refresh",
        "client-refreshed-above-the-ceiling-closes",
        "client-token-provider-throws-on-automatic-refresh",
        "client-loses-its-control-stream-and-ends-the-session",
        "client-refresh-write-fails-ends-the-session",
        "client-refresh-answered-with-a-local-problem-closes",
        "client-automatic-refresh-answered-with-a-local-problem-closes",
    };

    // File-download / REST file-download refresh rows wait for OpenTransport.NET#279 (C34).
    private static readonly HashSet<string> RefreshLaterSlice = new(System.StringComparer.Ordinal)
    {
        "file-download-demoted-ends",
        "file-download-session-expires",
        "refresh-demotes-keeps-null-roles-download",
        "rest-file-download-aborted-at-expiry",
        "rest-file-download-aborted-at-the-capped-expiry",
        "rest-file-download-aborted-on-revocation",
        "rest-file-download-anonymous-operation-with-a-token-aborted-at-expiry",
    };

    private static readonly HashSet<string> HubsInSlice = new(System.StringComparer.Ordinal)
    {
        "client-channel-push",
        "client-channel-push-before-ready",
        "client-channel-second-open",
        "client-channel-cancel-then-reopen",
        "client-channel-forbidden",
        "client-channel-with-role",
        "client-channel-empty-roles-forbidden",
        "client-channel-empty-roles-unauthenticated",
        "client-channel-of-hub-without-push",
        "client-channel-message-refused",
        "client-channel-too-slow",
        "push-of-another-operation",
        "hub-state-per-session",
        "hub-session-only-unary",
        "hub-session-only-server-stream",
        "hub-session-only-client-stream",
        "hub-session-only-needs-a-principal",
    };

    private static readonly HashSet<string> HubsLaterSlice = new(System.StringComparer.Ordinal);

    private static readonly HashSet<string> RecordInSlice = new(System.StringComparer.Ordinal)
    {
        "record-open-refusal-the-peer-never-reads-resets-internal-error",
        "open-update-delete",
        "open-create",
        "open-unknown-id",
        "open-forbidden",
        "client-end-keeps-watching",
        "stale-patch-conflict",
        "refused-patch-kept-open",
        "patch-validation",
        "deleted-by-another-writer",
        "stop-watching",
        "open-race-change-during-the-open",
        "open-race-delete-during-the-open",
        "open-race-refused-open-reveals-nothing",
        "record-client-stops-listening-and-keeps-following",
    };

    // Every scenario of record-hub.json is implemented: the open races run in RecordScenarioTests, the client that stops
    // listening in OpenTransport.ClientGenerator.Tests.

    private static readonly HashSet<string> WebSocketInSlice = new(System.StringComparer.Ordinal)
    {
        "ws-stream-ids",
        "ws-id-gap",
        "ws-new-id-without-open",
        "ws-frame-for-closed-stream",
        "ws-text-message",
        "ws-non-shortest-stream-id",
        "ws-two-frames-in-one-message",
        "ws-reset-answered",
        "ws-reset-stragglers",
        "ws-close-code",
        "ws-unknown-reset-code",
        // OT-SES-923: runs in OpenTransport.Session.WebSocket.Tests (ClientResetRuleTests).
        "ws-client-reset-after-the-terminal-frame-of-an-open-record-holds-no-id",
        "ws-client-reset-awaiting-answer-cap-closes-overloaded",
        "ws-reset-answer-frees-a-place-in-the-count",
        "ws-reset-answers-do-not-accumulate",
        "ws-reset-awaiting-answer-cap-closes-overloaded",
        "ws-reset-that-answers-holds-no-id",
        "ws-reset-after-its-answer-is-dropped",
        "ws-reset-after-the-end-of-the-call-is-dropped",
        "ws-reset-for-an-id-never-opened-closes-the-server",
        "ws-reset-for-an-id-never-opened-closes-the-client",
        // OT-SES-930: run in OpenTransport.Session.WebSocket.Tests (AcceptBackpressureTests, HeldFrameChargeTests). The
        // control queue scenario runs the REFRESH frames of the scenario against the duplex, which the validator that
        // does not return only holds.
        "ws-accept-queue-full-closes-overloaded",
        "ws-control-queue-over-cap-closes-overloaded",
        "ws-small-frames-are-charged-their-overhead",
        // OT-SES-942, OT-SES-943, OT-SES-940: run in OpenTransport.Session.WebSocket.Tests (CloseAcknowledgementTests,
        // CancelUnderWriteTests, KeepAliveTests, WriteBoundTests).
        "ws-close-answered-while-a-frame-write-is-held",
        "ws-frame-the-peer-does-not-take-ends-the-session",
        "ws-cancel-does-not-abandon-a-frame-on-the-wire",
        "ws-partial-message-is-no-activity",
    };

    // OT-SES-266 held-input / close-delivery websocket rows on this pin; walked when that work lands.
    private static readonly HashSet<string> WebSocketLaterSlice = new(System.StringComparer.Ordinal)
    {
        "ws-client-close-after-end-completes-the-request-stream",
        "ws-client-close-cuts-an-upload",
        "ws-client-close-gives-the-handler-the-received-items",
        "ws-close-after-a-complete-response-returns-it",
        "ws-close-after-a-received-problem-keeps-the-problem",
        "ws-close-after-a-response-without-end-fails-the-call",
        "ws-close-after-a-whole-download-returns-the-file",
        "ws-close-before-the-handler-started-still-runs-it",
        "ws-close-cuts-a-download",
        "ws-close-delivers-the-received-items",
        "ws-close-delivers-the-received-pushes",
        "ws-close-delivers-the-received-record",
        "ws-close-does-not-run-a-call-without-its-end",
        "ws-close-does-not-run-a-refused-call",
        "ws-close-during-a-re-judge-gives-the-handler-nothing",
        "ws-expiry-after-the-close-starts-no-handler",
        "ws-handler-write-after-the-client-close-fails",
        "ws-held-input-is-dropped-at-its-deadline",
        "ws-held-input-is-given-before-its-deadline",
        "ws-lost-client-connection-gives-the-handler-the-received-items",
        "ws-lost-connection-delivers-the-received-items",
        "ws-own-protocol-violation-close-delivers-nothing",
        "ws-own-protocol-violation-close-gives-the-handler-nothing",
        "ws-own-revocation-close-gives-the-handler-nothing",
        "ws-own-revocation-close-starts-no-handler",
        "ws-own-stalled-write-close-delivers-nothing",
        "ws-protocol-violation-after-end-fails-the-request-stream",
        "ws-protocol-violation-close-delivers-nothing",
        "ws-protocol-violation-close-gives-the-handler-nothing",
        "ws-re-judge-after-end-fails-the-request-stream",
        "ws-revocation-after-end-fails-the-request-stream",
        "ws-revocation-after-the-close-gives-the-handler-nothing",
        "ws-revocation-after-the-close-starts-no-handler",
        "ws-session-slot-is-free-while-input-is-held",
        "ws-unstarted-call-is-dropped-at-its-deadline",
    };

    // limits.json: the scenario of a MESSAGE over the operation's limit is run against the generated dispatcher, with the
    // length header of the WebTransport framing, in OpenTransport.ClientGenerator.Tests
    // (OtSes101_AMessageOverTheOperationLimitIsRefusedFromItsHeaderWithProblem413). The WebSocket variants of it and of
    // open-frame-too-large run in OpenTransport.Session.WebSocket.Tests (OversizedFrameTests). The others are not run as
    // scenarios yet.
    private static readonly HashSet<string> LimitsInSlice = new(System.StringComparer.Ordinal)
    {
        "message-over-operation-limit",
        // OT-SES-353, OT-SES-354: runs against the generated dispatcher, in OpenTransport.ClientGenerator.Tests
        // (RequestOverTheBudget).
        "message-of-millions-of-values-closes-overloaded",
    };

    // Run in the generated-dispatcher and transport projects; cleared with the WebSocket PR 2c where they are WebSocket rows.
    private static readonly HashSet<string> LimitsLaterSlice = new(System.StringComparer.Ordinal)
    {
        "anonymous-message-over-operation-limit",
        "message-at-operation-limit",
        "open-frame-too-large",
        "frame-over-ceiling",
        "control-frame-too-large",
        "response-over-client-limit",
        "too-many-streams",
        "file-message-limit-at-the-floor-accepted",
        "file-message-limit-below-the-floor-refused",
        "file-upload-message-over-the-operation-limit",
    };

    [Test]
    public void OtSes_LimitsJsonInSliceIdsAreKnown()
    {
        AssertFile("limits.json", LimitsInSlice, LimitsLaterSlice);
    }

    [Test]
    public void OtSes_SessionJsonInSliceIdsAreKnown()
    {
        AssertFile("session.json", SessionInSlice, SessionLaterSlice);
    }

    [Test]
    public void OtSes_RefreshJsonInSliceIdsAreKnown()
    {
        AssertFile("refresh.json", RefreshInSlice, RefreshLaterSlice);
    }

    [Test]
    public void OtSes_HubsJsonInSliceIdsAreKnown()
    {
        AssertFile("hubs.json", HubsInSlice, HubsLaterSlice);
    }

    [Test]
    public void OtSes_RecordHubJsonInSliceIdsAreKnown()
    {
        AssertFile(
            "record-hub.json",
            RecordInSlice,
            new HashSet<string>(System.StringComparer.Ordinal)
        );
    }

    [Test]
    public void OtSes_WebsocketJsonInSliceIdsAreKnown()
    {
        AssertFile("websocket.json", WebSocketInSlice, WebSocketLaterSlice);
    }

    private static void AssertFile(string file, HashSet<string> inSlice, HashSet<string> laterSlice)
    {
        using var document = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(SpecLocator.Find(), "conformance", "scenarios", file))
        );
        var ids = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var scenario in document.RootElement.GetProperty("scenarios").EnumerateArray())
        {
            ids.Add(scenario.GetProperty("id").GetString()!);
        }

        foreach (var id in ids)
        {
            Expect.That(
                inSlice.Contains(id) || laterSlice.Contains(id),
                $"{file}::{id} is not classified for this slice"
            );
        }

        foreach (var id in inSlice)
        {
            Expect.That(ids.Contains(id), $"{file} is missing in-slice id {id}");
        }

        foreach (var id in laterSlice)
        {
            Expect.That(ids.Contains(id), $"{file} is missing later-slice id {id}");
        }
    }

    private static readonly Guid StallBoardId = Guid.Parse("5f0c8a1e-2b3d-4c5e-8f9a-0b1c2d3e4f50");

    private static readonly Guid LaterBoardId = Guid.Parse("c3d4e5f6-a7b8-4c9d-8e0f-112233445566");

    [Test]
    public async Task RefreshDemoteDeadlineExpires_OtSes259()
    {
        var handler = new RecordOpenHandler
        {
            StallOnce = true,
            BoardId = LaterBoardId,
            BoardTitle = "Later",
        };
        await using var harness = SessionHarness.StartReady(handler: handler);
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stalled = await harness
                .OpenOperationAsync(
                    "v1/boards/open/{id}",
                    new OpenParameter("id", new SlotValue.UuidValue(StallBoardId))
                )
                .ConfigureAwait(false);
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var stalledRead = harness.ReadStreamAsync(stalled);
            var rejudge = ArmRejudge(harness);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            await rejudge.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromMilliseconds(4999));
            Expect.That(!stalledRead.IsCompleted, "reset or PROBLEM before rejudgeDeadline");
            Expect.That(stalled.PeerReset is null, $"reset {stalled.PeerReset?.ToReason()}");
            harness.Time.Advance(TimeSpan.FromMilliseconds(1));
            await rejudge.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var abandoned = await stalledRead
                .WaitAsync(TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
            Expect.That(abandoned is null, $"PROBLEM on abandoned stream {abandoned?.Type}");
            Expect.That(
                stalled.PeerReset == StreamResetCode.InternalError,
                $"reset {stalled.PeerReset?.ToReason() ?? "null"}"
            );
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var renewed = await harness.ReadControlAsync().ConfigureAwait(false);
            Expect.That(renewed is { Type: FrameType.Refreshed }, $"got {renewed?.Type}");
            handler.ResetStarted();
            var live = await harness
                .OpenOperationAsync(
                    "v1/boards/open/{id}",
                    new OpenParameter("id", new SlotValue.UuidValue(LaterBoardId))
                )
                .ConfigureAwait(false);
            var message = await harness.ReadStreamAsync(live).ConfigureAwait(false);
            Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
            ExpectBoard(harness, message!, LaterBoardId, "Later", 0);
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            rejudge = ArmRejudge(harness);
            handler.ReturnGate = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            harness.Time.Advance(TimeSpan.FromSeconds(5));
            await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
            var demoted = await harness.ReadControlAsync().ConfigureAwait(false);
            Expect.That(demoted is { Type: FrameType.Refreshed }, $"got {demoted?.Type}");

            // OpenTransport.NET-archive#101: the read starts while the cancelled handler is still out; the PROBLEM waits for its return.
            await handler.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await rejudge.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var pending = harness.ReadStreamAsync(live);
            Expect.That(
                !pending.IsCompleted,
                "a frame arrived before the cancelled handler returned"
            );
            handler.ReturnGate.TrySetResult();
            await handler.Returned.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await rejudge.Finished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var problem = await pending.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
            var body = harness.ReadProblem(problem!);
            Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
            Expect.That(body.Detail is null, body.Detail ?? "null");
            var after = await harness
                .ReadStreamAsync(live)
                .WaitAsync(TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
            Expect.That(after is null, $"a frame followed the PROBLEM: {after?.Type}");
            Expect.That(harness.Server.CloseCode is null, "session closed");
        }
        finally
        {
            handler.ReleaseStall();
            handler.ReturnGate?.TrySetResult();
        }
    }

    [Test]
    public async Task RefreshHookThrowCloses_OtSes260()
    {
        var handler = new RecordOpenHandler { BoardId = StallBoardId, BoardTitle = "Plan" };
        await using var harness = SessionHarness.StartReady(
            onCredentialRefreshed: static _ => throw new InvalidOperationException("hook failed"),
            handler: handler
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(
                "v1/boards/open/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(StallBoardId))
            )
            .ConfigureAwait(false);
        var message = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        ExpectBoard(harness, message!, StallBoardId, "Plan", 0);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await handler.Returned.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        Expect.That(body.Detail is null, body.Detail ?? "null");
        await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
        Expect.That(
            harness.Duplex.Server.CloseCode?.ToReason() == "internal-error",
            harness.Duplex.Server.CloseCode?.ToReason() ?? "null"
        );
    }

    private static RejudgeGate ArmRejudge(SessionHarness harness)
    {
        var gate = new RejudgeGate();
        harness.Server.OnRejudgeWaiting = () => gate.Waiting.TrySetResult();
        harness.Server.OnRejudgeFinished = () => gate.Finished.TrySetResult();
        return gate;
    }

    private static void ExpectBoard(
        SessionHarness harness,
        SessionFrame frame,
        Guid id,
        string title,
        int votes
    )
    {
        var expected = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteBoard(
            harness.Duplex.Client.Codec,
            expected,
            id,
            title,
            votes
        );
        Expect.That(reason == WireReason.None, $"WriteBoard {reason}");
        Expect.That(frame.Payload.Span.SequenceEqual(expected.WrittenSpan), "board payload");
    }
}

internal sealed class RejudgeGate
{
    internal readonly TaskCompletionSource Waiting = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal readonly TaskCompletionSource Finished = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
}

/// <summary>
/// A record-hub stand-in for the refresh scenarios: the first call may stall (ignore cancel until
/// released); later calls write one board <c>MESSAGE</c> and return when cancelled.
/// </summary>
internal sealed class RecordOpenHandler : IOperationHandler
{
    internal bool StallOnce { get; set; }

    internal Guid BoardId { get; set; }

    internal string BoardTitle { get; set; } = "";

    internal int BoardVotes { get; set; }

    internal TaskCompletionSource Started { get; private set; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal readonly TaskCompletionSource Returned = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal readonly TaskCompletionSource Cancelled = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>When set, the cancelled handler waits for it before it returns.</summary>
    internal TaskCompletionSource? ReturnGate { get; set; }

    private readonly TaskCompletionSource _stallHold = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    internal void ResetStarted() =>
        Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void ReleaseStall() => _stallHold.TrySetResult();

    public async ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
    {
        if (StallOnce)
        {
            StallOnce = false;
            Started.TrySetResult();
            await _stallHold.Task.ConfigureAwait(false);
            return;
        }

        var payload = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteBoard(
            operation.Codec,
            payload,
            BoardId,
            BoardTitle,
            BoardVotes
        );
        Expect.That(reason == WireReason.None, $"WriteBoard {reason}");
        await operation
            .WriteMessageAsync(payload.WrittenMemory, cancellationToken)
            .ConfigureAwait(false);
        Started.TrySetResult();
        try
        {
            await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                .Task.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Cancelled.TrySetResult();
            if (ReturnGate is { } gate)
            {
                await gate.Task.ConfigureAwait(false);
            }

            Returned.TrySetResult();
        }
    }
}
