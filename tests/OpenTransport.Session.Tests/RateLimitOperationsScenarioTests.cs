// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The rate-limit scenarios of <c>conformance/scenarios/operations.json</c> (OT-SES-317), one test per scenario.
/// </summary>
internal sealed partial class RateLimiterTests
{
    private const string GET_KEY = "v1/items/get/{id}";
    private const string WATCH_KEY = "v1/items/watch/{id}";
    private const string ITEMS_KEY = "v1/items";
    private const string AUDIT_KEY = "v1/items/audit";
    private const string CHANNEL_KEY = "v1/items/client";
    private const long EXPIRES_IN_MICROSECONDS = 300_000_000;

    /// <summary>The MessagePack map <c>{"bad":1}</c>, which is not a request of <c>v1/items</c>.</summary>
    private static readonly byte[] InvalidBody =
    [
        0x81,
        0xa3,
        (byte)'b',
        (byte)'a',
        (byte)'d',
        0x01,
    ];

    /// <summary>The MessagePack map <c>{}</c>.</summary>
    private static readonly byte[] EmptyBody = [0x80];

    /// <summary>operations.json::rate-limit-after-roles-403-before-429</summary>
    [Test]
    public async Task Scenario_RateLimitAfterRoles403Before429()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Deny);

        var stream = await OpenRawAsync(rig.Client, AUDIT_KEY, []).ConfigureAwait(false);

        await rig.ExpectProblemAsync(stream, 403, "forbidden").ConfigureAwait(false);
        Expect.That(rig.Limiter.Calls == 0, "the check must not run for a 403");
    }

    /// <summary>operations.json::rate-limit-denies-429-before-body</summary>
    [Test]
    public async Task Scenario_RateLimitDenies429BeforeBody()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Deny);

        var stream = await rig.OpenWithBodyAsync(ITEMS_KEY, [], InvalidBody).ConfigureAwait(false);

        await rig.ExpectTooManyCallsAsync(stream).ConfigureAwait(false);
        Expect.That(rig.Handler.CallsTo(ITEMS_KEY) == 0, "handler must not run");
    }

    /// <summary>operations.json::rate-limit-409-before-429-client-channel</summary>
    [Test]
    public async Task Scenario_RateLimit409Before429ClientChannel()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        var first = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.PushAndReadAsync(first, 1).ConfigureAwait(false);

        rig.Limiter.Arm(ScenarioVerdict.Deny);
        var second = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);

        await rig.ExpectProblemAsync(second, 409, "client-already-open").ConfigureAwait(false);
        Expect.That(rig.Limiter.Calls == 1, "the second OPEN must not reach the check");
    }

    /// <summary>operations.json::rate-limit-held-second-channel-open-answers-409</summary>
    [Test]
    public async Task Scenario_RateLimitHeldSecondChannelOpenAnswers409()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var first = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        var second = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.ExpectProblemAsync(second, 409, "client-already-open").ConfigureAwait(false);

        rig.Limiter.Release(allow: true);
        await rig.PushAndReadAsync(first, 1).ConfigureAwait(false);
        Expect.That(rig.Limiter.Calls == 1, "the second OPEN must not reach the check");
    }

    /// <summary>operations.json::rate-limit-channel-denied-429-then-reopens</summary>
    [Test]
    public async Task Scenario_RateLimitChannelDenied429ThenReopens()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Deny);
        var first = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.ExpectTooManyCallsAsync(first).ConfigureAwait(false);

        var second = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);

        await rig.PushAndReadAsync(second, 1).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-channel-fault-500-then-reopens</summary>
    [Test]
    public async Task Scenario_RateLimitChannelFault500ThenReopens()
    {
        await using var rig = await ScenarioRig
            .StartAsync(failureModeDeny: true)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Throw);
        var first = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.ExpectInternalErrorAsync(first).ConfigureAwait(false);

        var second = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);

        await rig.PushAndReadAsync(second, 1).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-channel-refresh-demotes-403-then-reopens</summary>
    [Test]
    public async Task Scenario_RateLimitChannelRefreshDemotes403ThenReopens()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var first = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await rig.RefreshAsync("member-demoted").ConfigureAwait(false);
        rig.Limiter.Release(allow: true);
        await rig.ExpectProblemAsync(first, 403, "forbidden").ConfigureAwait(false);

        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await rig.RefreshAsync("member-renewed").ConfigureAwait(false);
        var second = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);

        await rig.PushAndReadAsync(second, 1).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-fault-allows-by-default</summary>
    [Test]
    public async Task Scenario_RateLimitFaultAllowsByDefault()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Throw);

        var stream = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);

        await rig.ExpectItemThenEndAsync(stream).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-fault-500-detail-null</summary>
    [Test]
    public async Task Scenario_RateLimitFault500DetailNull()
    {
        await using var rig = await ScenarioRig
            .StartAsync(failureModeDeny: true)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Throw);

        var stream = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);

        await rig.ExpectInternalErrorAsync(stream).ConfigureAwait(false);
        await rig.SettledAsync(0).ConfigureAwait(false);
        Expect.That(rig.Handler.CallsTo(GET_KEY) == 0, "handler must not run");
    }

    /// <summary>operations.json::rate-limit-timeout-allows-by-default</summary>
    [Test]
    public async Task Scenario_RateLimitTimeoutAllowsByDefault()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var stream = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        rig.Time.Advance(TimeSpan.FromMilliseconds(19));
        Expect.That(!rig.Limiter.Cancelled.IsCompleted, "must not time out at 19 ms");
        Expect.That(rig.Handler.CallsTo(GET_KEY) == 0, "handler must not run at 19 ms");
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        await rig.ExpectItemThenEndAsync(stream).ConfigureAwait(false);
        await rig.Limiter.Cancelled.WaitAsync(Wait).ConfigureAwait(false);
        rig.Limiter.Release(allow: false);
        var after = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(after is null, $"the late deny must be discarded, got {after?.Type}");
    }

    /// <summary>operations.json::rate-limit-timeout-denies-500-when-failure-mode-deny</summary>
    [Test]
    public async Task Scenario_RateLimitTimeoutDenies500WhenFailureModeDeny()
    {
        await using var rig = await ScenarioRig
            .StartAsync(failureModeDeny: true)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var stream = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        rig.Time.Advance(TimeSpan.FromMilliseconds(19));
        Expect.That(!rig.Limiter.Cancelled.IsCompleted, "must not time out at 19 ms");
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));

        await rig.ExpectInternalErrorAsync(stream).ConfigureAwait(false);
        await rig.Limiter.Cancelled.WaitAsync(Wait).ConfigureAwait(false);
        rig.Limiter.Release(allow: true);
        await rig.SettledAsync(0).ConfigureAwait(false);
        Expect.That(rig.Handler.CallsTo(GET_KEY) == 0, "handler must not run");
    }

    /// <summary>operations.json::rate-limit-timeout-zero-disables-timeout</summary>
    [Test]
    public async Task Scenario_RateLimitTimeoutZeroDisablesTimeout()
    {
        await using var rig = await ScenarioRig
            .StartAsync(failureModeDeny: true, rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var stream = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        rig.Time.Advance(TimeSpan.FromMilliseconds(5000));
        Expect.That(!rig.Limiter.Cancelled.IsCompleted, "a zero timeout must not cancel");
        rig.Limiter.Release(allow: true);

        await rig.ExpectItemThenEndAsync(stream).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-not-rerun-on-refresh-rejudge</summary>
    [Test]
    public async Task Scenario_RateLimitNotRerunOnRefreshRejudge()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Handler.ValueBeforeHold = 1;
        var stream = await rig.OpenWithBodyAsync(WATCH_KEY, [ItemParameter()], EmptyBody)
            .ConfigureAwait(false);
        await rig.ExpectTickAsync(stream, 1).ConfigureAwait(false);
        await rig.Handler.Held.WaitAsync(Wait).ConfigureAwait(false);

        rig.Limiter.Arm(ScenarioVerdict.Deny);
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await rig.RefreshAsync("member-renewed").ConfigureAwait(false);
        rig.Handler.Return();

        await rig.ExpectEndAsync(stream).ConfigureAwait(false);
        Expect.That(rig.Limiter.Calls == 1, "a re-judge must not repeat the check");
    }

    /// <summary>
    /// operations.json::rate-limit-held-client-resets-channel-then-reopens
    /// </summary>
    /// <remarks>
    /// The step that only the WebSocket transport has (its answering <c>RESET</c>) is not part of a session over the
    /// in-memory WebTransport pair.
    /// </remarks>
    [Test]
    public async Task Scenario_RateLimitHeldClientResetsChannelThenReopens()
    {
        WriteRecordingSession? recording = null;
        await using var rig = await ScenarioRig
            .StartAsync(wrap: inner => recording = new WriteRecordingSession(inner))
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var first = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        await first
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);
        await rig.Limiter.Cancelled.WaitAsync(Wait).ConfigureAwait(false);

        var second = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.PushAndReadAsync(second, 1).ConfigureAwait(false);
        rig.Limiter.Release(allow: true);

        var third = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.ExpectProblemAsync(third, 409, "client-already-open").ConfigureAwait(false);
        await rig.PushAndReadAsync(second, 2).ConfigureAwait(false);
        await rig.SettledAsync(1).ConfigureAwait(false);
        Expect.That(
            recording!.WritesOnAccepted(0) == 0,
            $"the reset stream got {recording.WritesOnAccepted(0)} frames"
        );
    }

    /// <summary>
    /// operations.json::rate-limit-held-client-resets-unary-throw-does-not-invoke-handler
    /// </summary>
    /// <remarks>
    /// The step that only the WebSocket transport has (its answering <c>RESET</c>) is not part of a session over the
    /// in-memory WebTransport pair.
    /// </remarks>
    [Test]
    public async Task Scenario_RateLimitHeldClientResetsUnaryThrowDoesNotInvokeHandler()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var stream = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        await stream
            .ResetAsync(StreamResetCode.Cancel, CancellationToken.None)
            .ConfigureAwait(false);
        await rig.Limiter.Cancelled.WaitAsync(Wait).ConfigureAwait(false);
        rig.Limiter.ReleaseThrow();

        await rig.SettledAsync(0).ConfigureAwait(false);
        Expect.That(rig.Handler.CallsTo(GET_KEY) == 0, "handler must not run");
        Expect.That(rig.Faults == 0, "the cancellation must not be a check failure");
    }

    /// <summary>operations.json::rate-limit-held-refresh-demotes-then-allow</summary>
    [Test]
    public async Task Scenario_RateLimitHeldRefreshDemotesThenAllow()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        var stream = await rig.HoldThenDemoteGetAsync().ConfigureAwait(false);

        rig.Limiter.Release(allow: true);

        await rig.ExpectForbiddenWithoutHandlerAsync(stream, GET_KEY).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-held-refresh-demotes-then-allow-403-before-body</summary>
    [Test]
    public async Task Scenario_RateLimitHeldRefreshDemotesThenAllow403BeforeBody()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var stream = await rig.OpenWithBodyAsync(ITEMS_KEY, [], InvalidBody).ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await rig.RefreshAsync("member-demoted").ConfigureAwait(false);

        rig.Limiter.Release(allow: true);

        await rig.ExpectForbiddenWithoutHandlerAsync(stream, ITEMS_KEY).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-held-refresh-demotes-then-timeout-403</summary>
    [Test]
    public async Task Scenario_RateLimitHeldRefreshDemotesThenTimeout403()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 15_000)
            .ConfigureAwait(false);
        var stream = await rig.HoldThenDemoteGetAsync().ConfigureAwait(false);

        rig.Time.Advance(TimeSpan.FromSeconds(5));

        await rig.ExpectForbiddenWithoutHandlerAsync(stream, GET_KEY).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-held-counts-toward-operation-cap</summary>
    [Test]
    public async Task Scenario_RateLimitHeldCountsTowardOperationCap()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        rig.Handler.ValueBeforeHold = 1;
        _ = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()]).ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);
        await rig.OpenHeldWatchesAsync(SessionLimits.OperationStreams - 1).ConfigureAwait(false);

        var over = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()]).ConfigureAwait(false);

        await ExpectRefusedAsync(over).ConfigureAwait(false);
        Expect.That(rig.Handler.CallsTo(GET_KEY) == 0, "handler must not run");
    }

    /// <summary>operations.json::rate-limit-operation-cap-refused-before-429</summary>
    [Test]
    public async Task Scenario_RateLimitOperationCapRefusedBefore429()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Handler.ValueBeforeHold = 1;
        await rig.OpenHeldWatchesAsync(SessionLimits.OperationStreams).ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Deny);

        var over = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()]).ConfigureAwait(false);

        await ExpectRefusedAsync(over).ConfigureAwait(false);
        Expect.That(rig.Handler.CallsTo(GET_KEY) == 0, "handler must not run");
        Expect.That(
            rig.Limiter.Calls == SessionLimits.OperationStreams,
            $"the refused stream must not reach the check: {rig.Limiter.Calls}"
        );
    }

    /// <summary>operations.json::rate-limit-drain-refused-before-429</summary>
    [Test]
    public async Task Scenario_RateLimitDrainRefusedBefore429()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        var watch = await rig.OpenWithBodyAsync(WATCH_KEY, [ItemParameter()], EmptyBody)
            .ConfigureAwait(false);
        await rig.Handler.Held.WaitAsync(Wait).ConfigureAwait(false);
        var drain = await rig.StartDrainAsync().ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Deny);

        var late = await OpenRawWithoutEndAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);

        await ExpectRefusedAsync(late).ConfigureAwait(false);
        Expect.That(rig.Handler.CallsTo(GET_KEY) == 0, "handler must not run");
        Expect.That(rig.Limiter.Calls == 1, "the refused stream must not reach the check");
        rig.Handler.Return(1);
        await rig.ExpectTickAsync(watch, 1).ConfigureAwait(false);
        await rig.ExpectEndAsync(watch).ConfigureAwait(false);
        await rig.ExpectClosedAsync(SessionCloseCode.GoingAway).ConfigureAwait(false);
        await drain.WaitAsync(Wait).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-held-channel-client-closes-cancels-at-once</summary>
    [Test]
    public async Task Scenario_RateLimitHeldChannelClientClosesCancelsAtOnce()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        _ = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        await rig
            .Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .ConfigureAwait(false);

        await rig.ExpectClosedAsync(SessionCloseCode.Done).ConfigureAwait(false);
        await rig.Limiter.Cancelled.WaitAsync(Wait).ConfigureAwait(false);
        rig.Limiter.ReleaseThrow();
        await rig.SettledAsync(0).ConfigureAwait(false);
        Expect.That(rig.Faults == 0, "the cancellation must not be a check failure");
    }

    /// <summary>operations.json::rate-limit-held-incomplete-unary-client-closes-cancels-at-once</summary>
    [Test]
    public async Task Scenario_RateLimitHeldIncompleteUnaryClientClosesCancelsAtOnce()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        _ = await OpenRawWithoutEndAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        await rig
            .Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .ConfigureAwait(false);

        await rig.ExpectClosedAsync(SessionCloseCode.Done).ConfigureAwait(false);
        await rig.Limiter.Cancelled.WaitAsync(Wait).ConfigureAwait(false);
        rig.Limiter.ReleaseThrow();
        await rig.SettledAsync(0).ConfigureAwait(false);
        Expect.That(rig.Handler.CallsTo(GET_KEY) == 0, "handler must not run");
    }

    /// <summary>operations.json::rate-limit-held-refresh-demotes-then-throw-403</summary>
    [Test]
    public async Task Scenario_RateLimitHeldRefreshDemotesThenThrow403()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        var stream = await rig.HoldThenDemoteGetAsync().ConfigureAwait(false);

        rig.Limiter.ReleaseThrow();

        await rig.ExpectForbiddenWithoutHandlerAsync(stream, GET_KEY).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-held-refresh-demotes-then-deny-429</summary>
    [Test]
    public async Task Scenario_RateLimitHeldRefreshDemotesThenDeny429()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var stream = await rig.OpenWithBodyAsync(WATCH_KEY, [ItemParameter()], EmptyBody)
            .ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await rig.RefreshAsync("member-demoted").ConfigureAwait(false);

        rig.Limiter.Release(allow: false);

        await rig.ExpectTooManyCallsAsync(stream).ConfigureAwait(false);
        await rig.SettledAsync(0).ConfigureAwait(false);
        Expect.That(rig.Handler.CallsTo(WATCH_KEY) == 0, "handler must not run");
    }

    /// <summary>operations.json::rate-limit-held-refresh-renewed-does-not-repeat-check</summary>
    [Test]
    public async Task Scenario_RateLimitHeldRefreshRenewedDoesNotRepeatCheck()
    {
        await using var rig = await ScenarioRig
            .StartAsync(rateLimitTimeoutMs: 0)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var stream = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);
        rig.Time.Advance(TimeSpan.FromSeconds(10));
        await rig.RefreshAsync("member-renewed").ConfigureAwait(false);

        rig.Limiter.Arm(ScenarioVerdict.Deny);
        rig.Limiter.Release(allow: true);

        await rig.ExpectItemThenEndAsync(stream).ConfigureAwait(false);
        Expect.That(rig.Limiter.Calls == 1, "the check must not run twice");
    }

    /// <summary>operations.json::rate-limit-held-drain-lets-call-finish</summary>
    [Test]
    public async Task Scenario_RateLimitHeldDrainLetsCallFinish()
    {
        await using var rig = await ScenarioRig.StartAsync().ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var stream = await OpenRawAsync(rig.Client, GET_KEY, [ItemParameter()])
            .ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);
        var drain = await rig.StartDrainAsync().ConfigureAwait(false);

        rig.Limiter.Release(allow: true);

        await rig.ExpectItemThenEndAsync(stream).ConfigureAwait(false);
        await rig.ExpectClosedAsync(SessionCloseCode.GoingAway).ConfigureAwait(false);
        await drain.WaitAsync(Wait).ConfigureAwait(false);
    }

    /// <summary>operations.json::rate-limit-channel-timeout-500-releases-claim-then-reopens</summary>
    [Test]
    public async Task Scenario_RateLimitChannelTimeout500ReleasesClaimThenReopens()
    {
        await using var rig = await ScenarioRig
            .StartAsync(failureModeDeny: true)
            .ConfigureAwait(false);
        rig.Limiter.Arm(ScenarioVerdict.Hold);
        var first = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);
        await rig.Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);

        rig.Time.Advance(TimeSpan.FromMilliseconds(20));
        await rig.ExpectInternalErrorAsync(first).ConfigureAwait(false);
        var second = await OpenRawAsync(rig.Client, CHANNEL_KEY, []).ConfigureAwait(false);

        await rig.PushAndReadAsync(second, 1).ConfigureAwait(false);
    }

    private static OpenParameter ItemParameter() =>
        new("id", new SlotValue.UuidValue(SessionHarness.ItemId));

    private static async Task ExpectRefusedAsync(IDuplexStream stream)
    {
        var frame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(frame is null, $"expected a reset, got {frame?.Type}");
        Expect.That(
            stream.PeerReset == StreamResetCode.Refused,
            $"expected reset refused, got {stream.PeerReset}"
        );
    }

    private enum ScenarioVerdict
    {
        Allow,
        Deny,
        Throw,
        Hold,
    }

    /// <summary>Allows every call except the next one after <see cref="Arm"/>.</summary>
    private sealed class ScenarioLimiter : IOpenTransportRateLimiter
    {
        private readonly TaskCompletionSource _held = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _cancelled = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource<bool> _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private int _armed;
        private int _calls;

        internal int Calls => Volatile.Read(ref _calls);
        internal Task Held => _held.Task;
        internal Task Cancelled => _cancelled.Task;

        internal void Arm(ScenarioVerdict verdict) => Volatile.Write(ref _armed, (int)verdict);

        internal void Release(bool allow) => _release.TrySetResult(allow);

        internal void ReleaseThrow() =>
            _release.TrySetException(new InvalidOperationException("The check failed."));

        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _ = context;
            Interlocked.Increment(ref _calls);
            switch ((ScenarioVerdict)Interlocked.Exchange(ref _armed, 0))
            {
                case ScenarioVerdict.Deny:
                    return new ValueTask<bool>(false);
                case ScenarioVerdict.Throw:
                    throw new InvalidOperationException("The check failed.");
                case ScenarioVerdict.Hold:
                    cancellationToken.Register(() => _cancelled.TrySetResult());
                    _held.TrySetResult();
                    return new ValueTask<bool>(_release.Task);
                default:
                    return new ValueTask<bool>(true);
            }
        }
    }

    /// <summary>
    /// <c>get</c> answers the item. <c>watch</c> writes <see cref="ValueBeforeHold"/>, then holds until
    /// <see cref="Return"/>.
    /// </summary>
    private sealed class ScenarioHandler : IOperationHandler
    {
        private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _held = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource<long?> _return = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal long? ValueBeforeHold { get; set; }
        internal Task Held => _held.Task;

        internal int CallsTo(string key) => _calls.GetValueOrDefault(key);

        internal void Return(long? value = null) => _return.TrySetResult(value);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            var key = operation.Operation.Key;
            _calls.AddOrUpdate(key, 1, static (_, n) => n + 1);
            if (key == GET_KEY)
            {
                await operation
                    .WriteMessageAsync(ItemPayload(operation.Codec), cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (key == WATCH_KEY)
            {
                if (ValueBeforeHold is { } first)
                {
                    await operation
                        .WriteMessageAsync(TickPayload(operation.Codec, first), cancellationToken)
                        .ConfigureAwait(false);
                }

                _held.TrySetResult();
                var last = await _return.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (last is { } value)
                {
                    await operation
                        .WriteMessageAsync(TickPayload(operation.Codec, value), cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            await operation.WriteEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static ReadOnlyMemory<byte> ItemPayload(SessionCodecKind codec)
    {
        var payload = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteItem(codec, payload, SessionHarness.ItemId, "first");
        Expect.That(reason == WireReason.None, $"WriteItem: {reason}");
        return payload.WrittenMemory;
    }

    private static ReadOnlyMemory<byte> TickPayload(SessionCodecKind codec, long count)
    {
        var payload = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteTick(codec, payload, count);
        Expect.That(reason == WireReason.None, $"WriteTick: {reason}");
        return payload.WrittenMemory;
    }

    /// <summary>Accepts the principals the scenarios name, each for 300 s from the validation.</summary>
    private sealed class ScenarioTokens : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            _ = cancellationToken;
            string[]? roles = token switch
            {
                "member" or "member-renewed" => ["member"],
                "member-demoted" => [],
                _ => null,
            };
            return new ValueTask<CredentialValidation>(
                roles is null
                    ? CredentialValidation.Refused
                    : CredentialValidation.Accept(
                        new SessionPrincipal("member", "iss", roles, now),
                        now.AddMicroseconds(EXPIRES_IN_MICROSECONDS)
                    )
            );
        }
    }

    /// <summary>A ready session on the in-memory pair, with the clock, check and handler a scenario drives.</summary>
    private sealed class ScenarioRig : IAsyncDisposable
    {
        private readonly IDuplexSession _transport;
        private int _faults;

        private ScenarioRig(
            bool failureModeDeny,
            int rateLimitTimeoutMs,
            Func<IDuplexSession, IDuplexSession>? wrap
        )
        {
            var pair = new MemoryDuplexPair(
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack
            );
            Client = pair.Client;
            _transport = wrap?.Invoke(pair.Server) ?? pair.Server;
            Server = new SessionServer(
                _transport,
                new SessionOptions
                {
                    TimeProvider = Time,
                    RateLimiter = Limiter,
                    RateLimitTimeout = TimeSpan.FromMilliseconds(rateLimitTimeoutMs),
                    FailureModeDeny = failureModeDeny,
                    OnRateLimiterFailed = (_, _) => Interlocked.Increment(ref _faults),
                },
                new ScenarioTokens(),
                new DeskCatalog(),
                Handler
            );
        }

        internal ManualTimeProvider Time { get; } = new(SessionHarness.Start);
        internal ScenarioLimiter Limiter { get; } = new();
        internal ScenarioHandler Handler { get; } = new();
        internal IDuplexSession Client { get; }
        internal SessionServer Server { get; }
        internal int Faults => Volatile.Read(ref _faults);

        internal static async Task<ScenarioRig> StartAsync(
            bool failureModeDeny = false,
            int rateLimitTimeoutMs = 20,
            Func<IDuplexSession, IDuplexSession>? wrap = null
        )
        {
            var rig = new ScenarioRig(failureModeDeny, rateLimitTimeoutMs, wrap);
            rig.Server.Start();
            await HandshakeRawAsync(rig.Client, "member").ConfigureAwait(false);
            return rig;
        }

        /// <summary><c>OPEN</c>, one <c>MESSAGE</c>, <c>END</c>.</summary>
        internal async Task<IDuplexStream> OpenWithBodyAsync(
            string key,
            IReadOnlyList<OpenParameter> parameters,
            byte[] body
        )
        {
            var stream = await OpenRawWithoutEndAsync(Client, key, parameters)
                .ConfigureAwait(false);
            await stream
                .WriteAsync(
                    FrameBytes.Encode(new SessionFrame(FrameType.Message, body)),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            await stream
                .WriteAsync(FrameBytes.Encode(SessionFrame.End), CancellationToken.None)
                .ConfigureAwait(false);
            await stream.FinishAsync(CancellationToken.None).ConfigureAwait(false);
            return stream;
        }

        /// <summary>Opens <paramref name="count"/> watches and reads the first value of each.</summary>
        internal async Task OpenHeldWatchesAsync(int count)
        {
            var streams = new List<IDuplexStream>(count);
            for (var i = 0; i < count; i++)
            {
                streams.Add(
                    await OpenWithBodyAsync(WATCH_KEY, [ItemParameter()], EmptyBody)
                        .ConfigureAwait(false)
                );
            }

            foreach (var stream in streams)
            {
                await ExpectTickAsync(stream, 1).ConfigureAwait(false);
            }
        }

        /// <summary>Holds a <c>get</c> in the check, then demotes the principal 10 s later.</summary>
        internal async Task<IDuplexStream> HoldThenDemoteGetAsync()
        {
            Limiter.Arm(ScenarioVerdict.Hold);
            var stream = await OpenRawAsync(Client, GET_KEY, [ItemParameter()])
                .ConfigureAwait(false);
            await Limiter.Held.WaitAsync(Wait).ConfigureAwait(false);
            Time.Advance(TimeSpan.FromSeconds(10));
            await RefreshAsync("member-demoted").ConfigureAwait(false);
            return stream;
        }

        internal async Task RefreshAsync(string token)
        {
            await Client
                .Control.WriteAsync(
                    FrameBytes.Encode(
                        FrameType.Refresh,
                        Client.Codec,
                        (codec, output) =>
                            ProtocolCodec.WriteRefresh(codec, output, new Refresh(token))
                    ),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            var frame = await ReadRawFrameAsync(Client.Control)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(frame is { Type: FrameType.Refreshed }, $"got {frame?.Type}");
            var reason = ProtocolCodec.ReadRefreshed(
                Client.Codec,
                frame!.Payload.Span,
                out var refreshed
            );
            Expect.That(reason == WireReason.None && refreshed is not null, reason.ToString());
            Expect.That(
                refreshed!.ExpiresInMicroseconds == EXPIRES_IN_MICROSECONDS,
                $"expiresIn {refreshed.ExpiresInMicroseconds}"
            );
        }

        /// <summary>Starts the drain and reads the <c>DRAIN</c> frame.</summary>
        internal async Task<Task> StartDrainAsync()
        {
            var drain = Server.DrainAsync(CancellationToken.None).AsTask();
            var frame = await ReadRawFrameAsync(Client.Control)
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(frame is { Type: FrameType.Drain }, $"got {frame?.Type}");
            return drain;
        }

        internal async Task ExpectProblemAsync(IDuplexStream stream, int status, string title) =>
            _ = await ReadExpectedProblemAsync(stream, status, title).ConfigureAwait(false);

        internal Task ExpectTooManyCallsAsync(IDuplexStream stream) =>
            ExpectProblemWithoutDetailAsync(stream, 429, "too-many-calls");

        internal Task ExpectInternalErrorAsync(IDuplexStream stream) =>
            ExpectProblemWithoutDetailAsync(stream, 500, "internal-error");

        internal async Task ExpectForbiddenWithoutHandlerAsync(IDuplexStream stream, string key)
        {
            await ExpectProblemAsync(stream, 403, "forbidden").ConfigureAwait(false);
            await SettledAsync(0).ConfigureAwait(false);
            Expect.That(Handler.CallsTo(key) == 0, "handler must not run");
        }

        internal async Task ExpectItemThenEndAsync(IDuplexStream stream)
        {
            await ExpectMessageAsync(stream, ItemPayload(Client.Codec)).ConfigureAwait(false);
            await ExpectEndAsync(stream).ConfigureAwait(false);
        }

        internal Task ExpectTickAsync(IDuplexStream stream, long count) =>
            ExpectMessageAsync(stream, TickPayload(Client.Codec, count));

        internal async Task ExpectEndAsync(IDuplexStream stream)
        {
            var frame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(frame is { Type: FrameType.End }, $"expected END, got {frame?.Type}");
        }

        /// <summary>Pushes <c>v1/items/notify</c> once the channel is ready and reads it on <paramref name="channel"/>.</summary>
        internal async Task PushAndReadAsync(IDuplexStream channel, long count)
        {
            var ready = await Server
                .WhenClientChannelReadyAsync(ITEMS_KEY, CancellationToken.None)
                .AsTask()
                .WaitAsync(Wait)
                .ConfigureAwait(false);
            Expect.That(ready, "the channel must be ready");
            var pushed = await Server
                .PushAsync(
                    "v1/items/notify",
                    (codec, output) => ProtocolCodec.WriteTick(codec, output, count),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
            Expect.That(pushed == ClientPushResult.Queued, pushed.ToString());
            var frame = await ReadRawFrameAsync(channel).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(frame is { Type: FrameType.Push }, $"expected PUSH, got {frame?.Type}");
            var reason = ProtocolCodec.ReadPush(Client.Codec, frame!.Payload.Span, out var push);
            Expect.That(reason == WireReason.None && push is not null, reason.ToString());
            Expect.That(
                push!.ValuePayload.Span.SequenceEqual(TickPayload(Client.Codec, count).Span),
                "push value"
            );
        }

        internal async Task ExpectClosedAsync(SessionCloseCode code)
        {
            await _transport.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(_transport.CloseCode == code, $"closed {_transport.CloseCode}");
        }

        /// <summary>Waits until exactly <paramref name="open"/> calls are left, so a dropped call has returned.</summary>
        internal async Task SettledAsync(int open)
        {
            var deadline = DateTime.UtcNow + Wait;
            while (Server.OpenOperations != open && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            Expect.That(
                Server.OpenOperations == open,
                $"expected {open} open operations, got {Server.OpenOperations}"
            );
        }

        public async ValueTask DisposeAsync()
        {
            await Server.DisposeAsync().ConfigureAwait(false);
            Limiter.Release(allow: false);
        }

        private async Task ExpectMessageAsync(IDuplexStream stream, ReadOnlyMemory<byte> value)
        {
            var frame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                frame is { Type: FrameType.Message },
                $"expected MESSAGE, got {frame?.Type}"
            );
            Expect.That(frame!.Payload.Span.SequenceEqual(value.Span), "message value");
        }

        private async Task ExpectProblemWithoutDetailAsync(
            IDuplexStream stream,
            int status,
            string title
        )
        {
            var problem = await ReadExpectedProblemAsync(stream, status, title)
                .ConfigureAwait(false);
            Expect.That(problem.Detail is null, "detail must be null");
        }

        private async Task<Problem> ReadExpectedProblemAsync(
            IDuplexStream stream,
            int status,
            string title
        )
        {
            var frame = await ReadRawFrameAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
            Expect.That(
                frame is { Type: FrameType.Problem },
                $"expected PROBLEM, got {frame?.Type}"
            );
            var problem = ReadProblem(Client.Codec, frame!);
            Expect.That(
                problem.Status == status && problem.Title == title,
                $"expected {status} {title}, got {problem.Status} {problem.Title}"
            );
            return problem;
        }
    }

    /// <summary>Counts the frames the server writes on each accepted stream, forwarding everything else.</summary>
    private sealed class WriteRecordingSession(IDuplexSession inner)
        : IDuplexSession,
            IDeliveringSession
    {
        private readonly ConcurrentQueue<WriteRecordingStream> _accepted = new();

        internal int WritesOnAccepted(int index) => _accepted.ToArray()[index].Writes;

        public bool Delivers => ((IDeliveringSession)inner).Delivers;
        public SessionTransportKind Transport => inner.Transport;
        public SessionCodecKind Codec => inner.Codec;
        public IDuplexStream Control => inner.Control;
        public SessionCloseCode? CloseCode => inner.CloseCode;
        public Task WhenClosed => inner.WhenClosed;

        public ValueTask<IDuplexStream> OpenStreamAsync(CancellationToken cancellationToken) =>
            inner.OpenStreamAsync(cancellationToken);

        public async IAsyncEnumerable<IDuplexStream> AcceptStreamsAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            await foreach (
                var stream in inner.AcceptStreamsAsync(cancellationToken).ConfigureAwait(false)
            )
            {
                var recording = new WriteRecordingStream(stream);
                _accepted.Enqueue(recording);
                yield return recording;
            }
        }

        public ValueTask SendDatagramAsync(
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken
        ) => inner.SendDatagramAsync(payload, cancellationToken);

        public event Action<ReadOnlyMemory<byte>>? DatagramReceived
        {
            add => inner.DatagramReceived += value;
            remove => inner.DatagramReceived -= value;
        }

        public void ObservePeerClose(SessionCloseCode code) => inner.ObservePeerClose(code);

        public ValueTask CloseAsync(SessionCloseCode code, CancellationToken cancellationToken) =>
            inner.CloseAsync(code, cancellationToken);
    }

    private sealed class WriteRecordingStream(IDuplexStream inner)
        : IDuplexStream,
            IResetObservable,
            IAtomicFinishStream,
            IPeerEndObservable,
            IDroppableStream
    {
        private int _writes;

        internal int Writes => Volatile.Read(ref _writes);
        public StreamResetCode? PeerReset => inner.PeerReset;
        public bool PeerEndArrived => ((IPeerEndObservable)inner).PeerEndArrived;

        public event Action<StreamResetCode>? ResetObserved
        {
            add => ((IResetObservable)inner).ResetObserved += value;
            remove => ((IResetObservable)inner).ResetObserved -= value;
        }

        public void DropUnread() => ((IDroppableStream)inner).DropUnread();

        public ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _writes);
            return inner.WriteAsync(frame, cancellationToken);
        }

        public ValueTask WriteAndFinishAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _writes);
            return ((IAtomicFinishStream)inner).WriteAndFinishAsync(frame, cancellationToken);
        }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(CancellationToken cancellationToken) =>
            inner.ReadAsync(cancellationToken);

        public ValueTask FinishAsync(CancellationToken cancellationToken) =>
            inner.FinishAsync(cancellationToken);

        public ValueTask ResetAsync(StreamResetCode code, CancellationToken cancellationToken) =>
            inner.ResetAsync(code, cancellationToken);

        public ValueTask StopSendingAsync(
            StreamResetCode code,
            CancellationToken cancellationToken
        ) => inner.StopSendingAsync(code, cancellationToken);
    }
}
