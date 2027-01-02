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
        "anonymous-expiry-from-authenticated",
        "anonymous-hub",
        "anonymous-hub-streams",
        "anonymous-operation",
        "anonymous-operation-on-authenticated-session",
        "anonymous-session",
        "auth-expired",
        "authenticate-refused",
        "authenticated-expires-in-above-the-ceiling-closes",
        "authenticated-expires-in-at-the-ceiling-is-read",
        "authenticated-expires-in-zero-closes",
        "authorization-header-refused",
        "client-close",
        "client-reads-a-close-whose-reason-is-not-its-name",
        "client-reads-a-close-with-no-reason-as-going-away",
        "client-reads-a-code-outside-the-table",
        "client-reads-a-done-close",
        "connect-answer-not-offered",
        "connect-json-codec",
        "connect-origin-refused",
        "connect-over-the-session-cap-is-503",
        "connect-path-case",
        "connect-query-refused",
        "connect-unknown-protocol",
        "connect-while-the-host-drains-is-503",
        "connect-without-protocol",
        "control-stream-ended",
        "control-stream-unknown-frame",
        "datagram-refused",
        "drain",
        "first-stream-not-hello",
        "handshake-timeout",
        "handshake-validation-deadline-expires",
        "handshake-validation-deadline-is-the-handshake-budget",
        "handshake-validation-returns-near-the-deadline-accepted",
        "handshake-validation-returns-near-the-deadline-refused",
        "handshake-validation-throw-closes",
        "hello-malformed-version",
        "hello-minor-differs",
        "hello-version-mismatch",
        "idle-timeout-below-floor-refused",
        "keep-alive-interval-above-maximum-refused",
        "max-sessions-below-one-refused",
        "max-sessions-unset-refused",
        "maximum-credential-lifetime-above-24-hours-refused",
        "maximum-credential-lifetime-below-30-seconds-refused",
        "ready",
        "revoked",
        "second-authenticate",
        "second-hello-stream",
        "server-keep-alive",
        "session-buffer-bytes-above-16-mib-refused",
        "stream-after-authenticated-is-served-when-the-write-completes-late",
        "stream-before-ready",
        "terminal-write-deadline-above-30-seconds-refused",
        "terminal-write-deadline-at-30-seconds-accepted",
        "terminal-write-deadline-negative-refused",
        "terminal-write-deadline-zero-refused",
        "rate-limit-timeout-above-30-seconds-accepted",
        "rate-limit-timeout-negative-refused",
        "rate-limit-timeout-zero-accepted",
    };

    // Cleared by the WebSocket PR 2c (OT-SES-930, 942, 943), or run in the transport test projects.
    private static readonly HashSet<string> SessionLaterSlice = new(System.StringComparer.Ordinal)
    {
        "anonymous-session-ends-at-the-maximum-lifetime",
        "client-handshake-authenticated-after-problem-closes-protocol-violation",
        "client-handshake-budget-ends-on-authenticated-despite-pending-write-completion",
        "client-handshake-problem-before-hello-closes-protocol-violation",
        "client-handshake-problem-with-detail-closes-protocol-violation",
        "client-handshake-refused-reports-problem",
        "client-handshake-timeout-above-max-refused",
        "client-handshake-timeout-at-max-accepted",
        "client-handshake-timeout-configured",
        "client-handshake-timeout-no-authenticated",
        "client-handshake-timeout-no-close-after-problem",
        "client-handshake-timeout-no-hello",
        "client-handshake-timeout-token-provider-stalled",
        "client-handshake-timeout-write-blocked-websocket",
        "client-handshake-timeout-write-blocked-webtransport",
        "client-handshake-timeout-zero-refused",
        "client-handshake-token-provider-empty-fails-at-once",
        "client-handshake-token-provider-null-connects-anonymous",
        "client-handshake-token-provider-null-refused-by-server",
        "client-handshake-token-provider-throws-fails-at-once",
        "client-handshake-version-mismatch-fails-at-once",
        "held-input-deadline-30-seconds-accepted",
        "held-input-deadline-above-30-seconds-refused",
        "held-input-deadline-zero-refused",
        "keep-alive-interval-above-a-third-of-the-idle-timeout-refused",
        "keep-alive-interval-at-a-third-of-the-idle-timeout-accepted",
        "keep-alive-interval-cap-keeps-the-1-s-minimum",
        "keep-alive-interval-default-stays-with-a-raised-idle-timeout",
        "keep-alive-interval-in-use-without-the-timeout-of-the-client",
        "keep-alive-interval-is-capped-by-the-idle-timeout-of-the-client",
        "keep-alive-interval-is-not-capped-by-an-idle-timeout-of-0",
        "server-close-capsule-acked-connect-left-open-with-keepalives-frees-slot",
        "server-close-capsule-unacked-with-send-buffering-resets-connect-frees-slot",
        "server-opened-stream-refused",
        "server-peer-close-capsule-without-fin-with-keepalives-frees-slot",
        "server-stalled-authenticated-write-closes-overloaded",
        "server-stalled-drain-write-closes-overloaded",
        "server-stalled-hello-write-closes-overloaded",
        "server-stalled-refusing-problem-write-closes-overloaded",
        "unidirectional-stream-refused",
        "wt-session-gone-on-control-stream-then-close-keeps-the-close",
        "wt-session-gone-on-control-stream-with-session-open-closes-protocol-violation",
    };

    private static readonly HashSet<string> RefreshInSlice = new(System.StringComparer.Ordinal)
    {
        "authenticate-expired-in-tolerance",
        "authenticate-zero-lifetime",
        "client-automatic-refresh-answered-with-a-local-problem-closes",
        "client-loses-its-control-stream-and-ends-the-session",
        "client-new-token-after-stale",
        "client-refresh-answered-with-a-local-problem-closes",
        "client-refresh-backoff",
        "client-refresh-backoff-after-a-refusal-is-not-the-floor",
        "client-refresh-failed",
        "client-refresh-floor-after-a-short-first-lifetime",
        "client-refresh-floor-after-a-short-lifetime",
        "client-refresh-write-fails-ends-the-session",
        "client-refreshed-above-the-ceiling-closes",
        "client-refreshed-after-a-refused-refresh",
        "client-refreshed-on-anonymous-session",
        "client-schedules-refresh",
        "client-second-refreshed-after-the-answer",
        "client-token-provider-throws-on-automatic-refresh",
        "client-unsolicited-control-problem",
        "client-unsolicited-refreshed",
        "expiry-without-refresh",
        "file-download-demoted-ends",
        "file-download-session-expires",
        "refresh-before-ready",
        "refresh-demote-deadline-expires",
        "refresh-demote-unary-finishes",
        "refresh-demotes-ends-stream",
        "refresh-demotes-keeps-null-roles-download",
        "refresh-demotes-keeps-null-roles-stream",
        "refresh-during-record-stream",
        "refresh-during-unary",
        "refresh-expired-in-tolerance",
        "refresh-expired-token",
        "refresh-flood",
        "refresh-hook-throw-closes",
        // Covered by RefreshTests (MemoryDuplex) and StalledRefreshedHookThrowTests (WebTransport).
        "server-stalled-refreshed-write-hook-throw-cancels-demoted-stream",
        "server-stalled-refreshed-write-hook-throw-closes-internal-error",
        "refresh-keeps-session-hot",
        "refresh-old-iat",
        "refresh-other-issuer-closes",
        "refresh-other-subject-closes",
        "refresh-demotes-keeps-inherited-null-roles-stream",
        "refresh-policy-refused",
        "refresh-promotes-roles",
        "refresh-replayed-token",
        "refresh-stale-token",
        "refresh-too-soon",
        "refresh-validation-deadline-expires",
        "refresh-validation-refusal-keeps-session",
        "refresh-websocket-fallback",
        "refresh-within-grace",
        "refresh-zero-lifetime",
        "rest-file-download-aborted-at-expiry",
        "rest-file-download-aborted-at-the-capped-expiry",
        "rest-file-download-aborted-on-revocation",
        "rest-file-download-anonymous-operation-with-a-token-aborted-at-expiry",
        "token-without-expiry-gets-the-cap",
    };

    private static readonly HashSet<string> RefreshLaterSlice = new(System.StringComparer.Ordinal)
    {
        "client-stalled-automatic-refresh-write-closes-overloaded",
        "client-stalled-refresh-write-closes-overloaded",
        "server-internal-error-close-with-held-close-capsule-resets-connect",
        "server-stalled-refreshed-write-closes-overloaded",
        "server-stalled-refreshed-write-demotes-live-stream",
        "server-stalled-refreshed-write-with-held-close-capsule-resets-connect",
    };

    private static readonly HashSet<string> HubsInSlice = new(System.StringComparer.Ordinal)
    {
        "client-channel-cancel-then-reopen",
        "client-channel-empty-roles-forbidden",
        "client-channel-empty-roles-unauthenticated",
        "client-channel-forbidden",
        "client-channel-message-refused",
        "client-channel-of-hub-without-push",
        "client-channel-push",
        "client-channel-push-before-ready",
        "client-channel-second-open",
        "client-channel-too-slow",
        "client-channel-with-role",
        "hub-session-only-client-stream",
        "hub-session-only-needs-a-principal",
        "hub-session-only-server-stream",
        "hub-session-only-unary",
        "hub-state-per-session",
        "push-of-another-operation",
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
        "ws-accept-queue-full-closes-overloaded",
        "ws-cancel-does-not-abandon-a-frame-on-the-wire",
        "ws-client-reset-after-the-terminal-frame-of-an-open-record-holds-no-id",
        "ws-client-reset-awaiting-answer-cap-closes-overloaded",
        "ws-client-close-cuts-an-upload",
        "ws-close-after-a-whole-download-returns-the-file",
        "ws-close-answered-while-a-frame-write-is-held",
        "ws-close-code",
        "ws-close-cuts-a-download",
        "ws-control-queue-over-cap-closes-overloaded",
        "ws-frame-for-closed-stream",
        "ws-frame-the-peer-does-not-take-ends-the-session",
        "ws-id-gap",
        "ws-new-id-without-open",
        "ws-non-shortest-stream-id",
        "ws-partial-message-is-no-activity",
        "ws-reset-after-its-answer-is-dropped",
        "ws-reset-after-the-end-of-the-call-is-dropped",
        "ws-reset-answer-frees-a-place-in-the-count",
        "ws-reset-answered",
        "ws-reset-answers-do-not-accumulate",
        "ws-reset-awaiting-answer-cap-closes-overloaded",
        "ws-reset-for-an-id-never-opened-closes-the-client",
        "ws-reset-for-an-id-never-opened-closes-the-server",
        "ws-reset-stragglers",
        "ws-reset-that-answers-holds-no-id",
        "ws-small-frames-are-charged-their-overhead",
        "ws-stream-ids",
        "ws-text-message",
        "ws-two-frames-in-one-message",
        "ws-unknown-reset-code",
        "ws-rate-limit-held-channel-does-not-take-pushes-until-open",
        "ws-rate-limit-held-client-closes-held-input-deadline-cancels",
        "ws-rate-limit-held-client-closes-then-allow",
        "ws-rate-limit-held-client-closes-then-deny",
        "ws-rate-limit-held-client-closes-then-throw-allows-by-default",
        "ws-rate-limit-held-client-closes-then-throw-drops-when-failure-mode-deny",
        "ws-rate-limit-held-client-closes-timeout-allows-by-default",
        "ws-rate-limit-held-client-closes-timeout-drops-when-failure-mode-deny",
        "ws-rate-limit-held-client-protocol-violation-cancels-at-once",
        "ws-rate-limit-held-client-unknown-close-code-cancels-at-once",
        "ws-rate-limit-held-client-wrong-close-reason-cancels-at-once",
        "ws-rate-limit-held-does-not-count-in-accept-queue",
        "ws-rate-limit-held-duplex-without-end-does-not-cancel",
        "ws-rate-limit-held-expiry-after-client-close-cancels-at-once",
        "ws-rate-limit-held-lost-connection-does-not-cancel",
        "ws-rate-limit-held-refresh-demotes-then-client-closes-does-not-run-handler",
        "ws-rate-limit-held-revoked-after-client-close-cancels-at-once",
        "ws-rate-limit-held-server-revokes-throw-does-not-invoke-handler",
        // Covered by StalledRefreshedHookThrowTests (WebSocket).
        "ws-stalled-refreshed-write-hook-throw-ends-the-session",
    };

    // OT-SES-266 close-delivery rows other than the three file scenarios (those run in
    // FileTransferScenarioTests on MemoryDuplex WebSocket).
    private static readonly HashSet<string> WebSocketLaterSlice = new(System.StringComparer.Ordinal)
    {
        "ws-client-close-after-end-completes-the-request-stream",
        "ws-client-close-gives-the-handler-the-received-items",
        "ws-close-after-a-complete-response-returns-it",
        "ws-close-after-a-received-problem-keeps-the-problem",
        "ws-close-after-a-response-without-end-fails-the-call",
        "ws-close-before-the-handler-started-still-runs-it",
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
        "ws-anonymous-upload-bytes-of-an-unfinished-message-count",
        "ws-anonymous-upload-pause-for-another-stream-is-not-judged",
        "ws-anonymous-upload-window-stands-still-in-a-pause",
        "ws-browser-buffered-amount-over-the-mark-waits",
        "ws-browser-total-equal-to-the-budget-is-allowed",
        "ws-browser-total-one-byte-over-the-budget-closes-overloaded",
        "ws-browser-waiting-frames-over-the-budget-close-overloaded",
        "ws-browser-waiting-upload-takes-nothing-from-its-source",
        "ws-client-frame-not-taken-by-a-server-that-pings-keeps-the-session",
        "ws-client-stalled-refresh-write-ends-the-session",
        "ws-close-during-a-pause-reads-and-drops",
        "ws-control-frame-writes-ahead-of-queued-operation-data",
        "ws-download-read-slowly-keeps-the-connection",
        "ws-file-download-buffer-full-pauses-reading",
        "ws-file-upload-buffer-full-pauses-reading",
        "ws-frame-not-taken-by-a-peer-that-pings-ends-at-the-close",
        "ws-frame-not-taken-by-a-peer-that-pings-ends-at-the-expiry",
        "ws-frame-not-taken-by-a-peer-that-pings-keeps-the-session",
        "ws-frame-not-taken-by-a-peer-that-sends-only-messages-ends-at-30-s",
        "ws-frame-of-another-stream-is-not-limited-by-a-timed-out-download",
        "ws-frame-outstanding-under-1-s-does-not-defer-the-close",
        "ws-frame-read-slowly-by-a-silent-peer-keeps-the-session",
        "ws-frame-taken-after-1-s-gives-a-silent-peer-a-fresh-30-s",
        "ws-frame-taken-whole-gives-a-silent-peer-a-fresh-30-s",
        "ws-frames-taken-within-1-s-do-not-hide-a-silent-peer",
        "ws-held-download-is-reset-at-60-s-and-the-session-goes-on",
        "ws-held-download-not-taken-30-s-after-its-reset-ends-the-session",
        "ws-own-pause-is-not-counted-by-the-write-limit",
        "ws-partial-message-ends-a-session-whose-frame-is-not-taken",
        "ws-pause-for-another-stream-is-not-counted",
        "ws-paused-client-reads-on-into-the-room-it-has",
        "ws-paused-download-read-slowly-is-not-cancelled",
        "ws-paused-download-without-progress-is-cancelled",
        "ws-paused-upload-without-progress-is-reset",
        "ws-refresh-moves-the-end-of-a-frame-not-taken",
        "ws-small-messages-taken-do-not-hide-a-silent-peer",
        "ws-stalled-hello-before-version-mismatch-ends-at-30-s-although-the-client-pings",
        "ws-stalled-hello-write-ends-at-30-s-although-the-client-pings",
        "ws-stalled-refreshed-write-ends-the-session",
        "ws-stalled-refusing-problem-write-ends-at-30-s-although-the-client-pings",
        "ws-stalled-subject-changed-problem-ends-at-30-s-although-the-client-pings",
        "ws-stream-message-behind-a-held-frame-resets-timeout",
        "ws-stream-message-not-taken-resets-the-stream-only",
        "ws-stream-message-read-slowly-is-not-reset",
        "ws-stream-that-moves-slowly-is-not-reset",
        "ws-subject-changed-problem-behind-a-held-frame-ends-at-30-s",
        "ws-timed-out-download-read-slowly-keeps-the-connection",
    };

    // limits.json: message-over-operation-limit and file-upload-message-over-the-operation-limit run
    // against the generated dispatchers in OpenTransport.ClientGenerator.Tests (ClientProblemTests and
    // FileTransferScenarioTests). FileTransferScenarioTests also runs each operations.json file scenario
    // once per listed session transport (webtransport and websocket). The two fileMessageLimitBytes option
    // steps run in FileMessageLimitOptionTests (SessionOptions.FileMessageLimitBytes, OT-SES-328). The others
    // are not run as scenarios yet.
    private static readonly HashSet<string> LimitsInSlice = new(System.StringComparer.Ordinal)
    {
        "file-message-limit-at-the-floor-accepted",
        "file-message-limit-below-the-floor-refused",
        "file-upload-message-over-the-operation-limit",
        "message-of-millions-of-values-closes-overloaded",
        "message-over-operation-limit",
    };

    private static readonly HashSet<string> LimitsLaterSlice = new(System.StringComparer.Ordinal)
    {
        "anonymous-message-over-operation-limit",
        "control-frame-too-large",
        "frame-over-ceiling",
        "message-at-operation-limit",
        "open-frame-too-large",
        "response-over-client-limit",
        "too-many-streams",
    };

    // All 33 operations.json file scenarios run in OpenTransport.ClientGenerator.Tests
    // (FileTransferScenarioTests.SharedFileScenario_OperationsJson).
    private static readonly HashSet<string> OperationsFileInSlice = new(
        System.StringComparer.Ordinal
    )
    {
        "file-download-anonymous-session",
        "file-download-client-refuses-a-chunk-before-the-head",
        "file-download-client-refuses-a-file-name",
        "file-download-client-refuses-an-unlisted-media-type",
        "file-download-client-refuses-bytes-past-the-length",
        "file-download-client-refuses-framing-faults",
        "file-download-descriptor-broken-after-the-head",
        "file-download-descriptor-broken-before-the-head",
        "file-download-empty-file",
        "file-download-fails-after-the-head",
        "file-download-session",
        "file-download-unknown-length-over-max-bytes",
        "file-download-with-a-request",
        "file-upload-at-the-limits",
        "file-upload-chunk-past-both-limits-is-file-too-long",
        "file-upload-client-fails-inside-the-files-resets-cancel",
        "file-upload-client-fails-on-first-head-fault-order",
        "file-upload-client-fails-on-first-head-media-type",
        "file-upload-client-fails-on-first-head-negative-length",
        "file-upload-client-fails-on-first-head-opens-nothing",
        "file-upload-client-fails-on-request-before-first-head",
        "file-upload-client-fails-past-content-length",
        "file-upload-client-fails-short-of-content-length",
        "file-upload-data-before-the-request",
        "file-upload-declared-total-at-the-limit",
        "file-upload-empty-file-without-a-request",
        "file-upload-handler-fails-early",
        "file-upload-handler-returns-early",
        "file-upload-refuses-names-lengths-and-empty-chunks",
        "file-upload-refuses-order-count-and-type",
        "file-upload-refuses-over-the-byte-limits",
        "file-upload-request-refused-before-the-files",
        "file-upload-session",
        "file-upload-short-last-file-below-min-files-is-file-too-short",
    };

    private static readonly HashSet<string> OperationsFileLaterSlice = new(
        System.StringComparer.Ordinal
    )
    {
        "file-download-a-part-taken-is-progress",
        "file-download-chunk-larger-than-the-budget-is-split",
        "file-download-send-buffering-is-off-by-default",
        "file-download-send-buffering-turned-on-for-the-endpoint",
        "file-download-the-client-does-not-read-resets-timeout",
        "file-download-window-leaves-room-for-an-ordinary-call",
        "file-download-without-progress-resets-timeout",
        "file-limits-above-the-catalog-refused",
        "file-limits-lowered-by-the-server",
        "file-no-progress-timeout-of-one-operation",
        "file-no-progress-timeout-of-zero-or-less-refused",
        "file-upload-anonymous-below-the-minimum-rate-resets-timeout",
        "file-upload-anonymous-bytes-of-an-unfinished-frame-count",
        "file-upload-anonymous-fast-start-then-trickle-ends",
        "file-upload-anonymous-judged-after-its-handler-returned",
        "file-upload-anonymous-short-stalls-inside-the-window",
        "file-upload-one-file-with-a-request",
        "file-upload-progress-restarts-the-timeout",
        "file-upload-send-buffering-is-off-by-default",
        "file-upload-source-stays-open",
        "file-upload-without-progress-resets-timeout",
    };

    // OpenTransport#144 / #314: OT-SES-317 / OT-SES-313 / OT-SES-613 operations scenarios.
    // Covered by OpenTransport.Session.Tests.RateLimiterTests (no silent skips).
    private static readonly HashSet<string> OperationsRateLimitInSlice = new(
        System.StringComparer.Ordinal
    )
    {
        "rate-limit-409-before-429-client-channel",
        "rate-limit-after-roles-403-before-429",
        "rate-limit-channel-denied-429-then-reopens",
        "rate-limit-channel-fault-500-then-reopens",
        "rate-limit-channel-refresh-demotes-403-then-reopens",
        "rate-limit-channel-timeout-500-releases-claim-then-reopens",
        "rate-limit-denies-429-before-body",
        "rate-limit-drain-refused-before-429",
        "rate-limit-fault-500-detail-null",
        "rate-limit-fault-allows-by-default",
        "rate-limit-held-channel-client-closes-cancels-at-once",
        "rate-limit-held-client-resets-channel-then-reopens",
        "rate-limit-held-client-resets-unary-throw-does-not-invoke-handler",
        "rate-limit-held-counts-toward-operation-cap",
        "rate-limit-held-drain-lets-call-finish",
        "rate-limit-held-incomplete-unary-client-closes-cancels-at-once",
        "rate-limit-held-refresh-demotes-then-allow",
        "rate-limit-held-refresh-demotes-then-allow-403-before-body",
        "rate-limit-held-refresh-demotes-then-deny-429",
        "rate-limit-held-refresh-demotes-then-throw-403",
        "rate-limit-held-refresh-demotes-then-timeout-403",
        "rate-limit-held-refresh-renewed-does-not-repeat-check",
        "rate-limit-held-second-channel-open-answers-409",
        "rate-limit-not-rerun-on-refresh-rejudge",
        "rate-limit-operation-cap-refused-before-429",
        "rate-limit-timeout-allows-by-default",
        "rate-limit-timeout-denies-500-when-failure-mode-deny",
        "rate-limit-timeout-zero-disables-timeout",
    };

    // OpenTransport#144 / #314: OT-SES-803 / OT-SES-317 REST scenarios.
    // Covered by OpenTransport.Session.Rest.Tests.RestRateLimiterTests (no silent skips).
    private static readonly HashSet<string> RestRateLimitInSlice = new(
        System.StringComparer.Ordinal
    )
    {
        "rest-drain-403-before-503",
        "rest-drain-503-before-429",
        "rest-drain-starts-while-rate-limit-held-503-before-body",
        "rest-drain-starts-while-rate-limit-held-answers-503",
        "rest-drain-starts-while-rate-limit-held-deny-answers-429",
        "rest-drain-starts-while-rate-limit-held-throw-answers-503",
        "rest-drain-starts-while-rate-limit-held-timeout-answers-503",
        "rest-rate-limit-after-roles-403-before-429",
        "rest-rate-limit-client-abort-cancels-and-does-not-invoke-handler",
        "rest-rate-limit-denies-429-before-body",
        "rest-rate-limit-fault-500-detail-null",
        "rest-rate-limit-fault-allows-by-default",
        "rest-rate-limit-held-expiry-answers-401-at-once",
        "rest-rate-limit-held-revoked-answers-401-at-once",
        "rest-rate-limit-timeout-allows-by-default",
        "rest-rate-limit-timeout-denies-500-when-failure-mode-deny",
        "rest-rate-limit-timeout-zero-disables-timeout",
    };

    // Run in OpenTransport.Session.Rest.Tests (RestFileScenarioTests.SharedFileScenario and ExpiryScenario).
    private static readonly HashSet<string> RestFileInSlice = new(System.StringComparer.Ordinal)
    {
        "rest-file-download-aborted-on-a-fault",
        "rest-file-download-accept",
        "rest-file-download-anonymous-token",
        "rest-file-download-broken-before-the-status",
        "rest-file-download-cors",
        "rest-file-download-empty-roles-denies",
        "rest-file-download-get",
        "rest-file-download-name-outside-ascii",
        "rest-file-download-post",
        "rest-file-download-problems-carry-the-headers",
        "rest-file-download-query-refused",
        "rest-file-download-range-is-ignored",
        "rest-file-download-unknown-length-and-no-name",
        "rest-file-upload",
        "rest-file-upload-ambiguous-part-headers",
        "rest-file-upload-boundary-refusals",
        "rest-file-upload-encodings",
        "rest-file-upload-folded-part-header",
        "rest-file-upload-multipart-at-the-limits",
        "rest-file-upload-multipart-over-the-limits",
        "rest-file-upload-name-that-is-not-utf-8",
        "rest-file-upload-one-file-with-a-request",
        "rest-file-upload-part-headers",
        "rest-file-upload-raw",
        "rest-file-upload-raw-cors",
        "rest-file-upload-raw-refusals",
        "rest-file-upload-raw-without-name-or-length",
        "rest-file-upload-refusals",
        "rest-file-upload-request-part-refusals",
        "rest-file-upload-request-part-with-a-filename",
        "rest-file-upload-space-before-the-colon",
        "rest-file-upload-unknown-disposition-parameter",
        "rest-file-upload-unquoted-parameters",
        "rest-file-download-error-response-being-written-completes-at-expiry",
        "rest-file-download-error-response-being-written-is-aborted-after-expiry",
        "rest-file-download-expires-before-the-status",
        "rest-file-download-revoked-before-the-status",
        "rest-file-upload-expires-before-the-status",
        "rest-file-upload-response-being-written-completes-at-expiry",
        "rest-file-upload-response-being-written-is-aborted-after-expiry",
    };

    // Client scenarios do not apply: this repository has no REST client.
    private static readonly HashSet<string> RestFileClientDoesNotApply = new(
        System.StringComparer.Ordinal
    )
    {
        "rest-file-download-client-reads-a-name-outside-ascii",
        "rest-file-download-client-refuses-a-malformed-name",
        "rest-file-download-client-refuses-the-response",
        "rest-file-upload-client-writes-a-name-outside-ascii",
        "rest-file-upload-raw-client-writes-a-name-outside-ascii",
    };

    // Server-side REST scenarios deferred to #357 (OT-SES-824 send-buffer revocation and OT-SES-329 no-progress).
    private static readonly HashSet<string> RestFileServerLaterSlice = new(
        System.StringComparer.Ordinal
    )
    {
        "rest-file-download-revoked-body-in-send-buffer-is-aborted",
        "rest-file-download-without-progress-is-aborted",
        "rest-file-upload-without-progress-is-503",
    };

    // client.json::client-ipv6-zone-identifier runs in ClientIpv6ZoneIdentifierScenarioTests (OT-SES-032; #315).
    private static readonly HashSet<string> ClientInSlice = new(System.StringComparer.Ordinal)
    {
        "client-ipv6-zone-identifier",
    };

    private static readonly HashSet<string> ClientLaterSlice = new(System.StringComparer.Ordinal)
    {
        "client-asks-no-proxy-for-a-cleartext-loopback-connection",
        "client-channel-reset-internal-error-is-opened-again",
        "client-cleartext-addresses",
        "client-follows-no-redirect-off-its-origin",
    };

    [Test]
    public void OtSes_ClientJsonInSliceIdsAreKnown()
    {
        AssertFile("client.json", ClientInSlice, ClientLaterSlice);
    }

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

    [Test]
    public void OtSes_OperationsJsonFileTransferIdsAreKnown()
    {
        AssertFile(
            "operations.json",
            OperationsFileInSlice,
            OperationsFileLaterSlice,
            idFilter: static id => id.Contains("file", System.StringComparison.Ordinal)
        );
    }

    [Test]
    public void OtSes_OperationsJsonRateLimitIdsAreKnown()
    {
        AssertFile(
            "operations.json",
            OperationsRateLimitInSlice,
            new HashSet<string>(System.StringComparer.Ordinal),
            idFilter: static id => id.Contains("rate-limit", System.StringComparison.Ordinal)
        );
    }

    [Test]
    public void OtSes_RestJsonFileTransferIdsAreKnown()
    {
        var deferred = new HashSet<string>(
            RestFileClientDoesNotApply,
            System.StringComparer.Ordinal
        );
        deferred.UnionWith(RestFileServerLaterSlice);
        AssertFile(
            "rest.json",
            RestFileInSlice,
            deferred,
            idFilter: static id => id.Contains("file", System.StringComparison.Ordinal)
        );
    }

    [Test]
    public void OtSes_RestJsonRateLimitIdsAreKnown()
    {
        AssertFile(
            "rest.json",
            RestRateLimitInSlice,
            new HashSet<string>(System.StringComparer.Ordinal),
            idFilter: static id =>
                id.Contains("rate-limit", System.StringComparison.Ordinal)
                || id.StartsWith("rest-drain-", System.StringComparison.Ordinal)
        );
    }

    private static void AssertFile(
        string file,
        HashSet<string> inSlice,
        HashSet<string> laterSlice,
        System.Func<string, bool>? idFilter = null
    )
    {
        using var document = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(SpecLocator.Find(), "conformance", "scenarios", file))
        );
        var ids = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var scenario in document.RootElement.GetProperty("scenarios").EnumerateArray())
        {
            var id = scenario.GetProperty("id").GetString()!;
            if (idFilter is null || idFilter(id))
            {
                ids.Add(id);
            }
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
