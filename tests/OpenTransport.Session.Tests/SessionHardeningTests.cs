// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Must-fix session hardening: credential faults stay inside the deadline (OpenTransport.NET-archive#30), a record re-judge
/// cannot hold the control loop (OpenTransport.NET-archive#59), a hub throw is a problem and releases the writer (OpenTransport.NET-archive#58), and a
/// client refuses a bad lifetime or problem status before the refresh schedule (OpenTransport.NET-archive#35).
/// </summary>
internal sealed class SessionHardeningTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    private const string Secret = "opaque-credential-value";

    /// <summary>
    /// Scenario <c>handshake-validation-deadline-expires</c> (OT-SES-227): <c>HELLO</c> and <c>AUTHENTICATE</c> arrive
    /// at once, the validator does not return and does not observe cancellation (<c>stall-validation</c>). The close is
    /// absent after 9999 ms and present after the remaining 1 ms, <c>internal-error</c> and not
    /// <c>handshake-timeout</c>, with no <c>PROBLEM</c> and no <c>AUTHENTICATED</c>.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task HandshakeValidationDeadlineExpires_OtSes227(SessionTransportKind transport)
    {
        var validator = new ScriptedValidator { Hang = true };
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        try
        {
            await harness.WriteHelloAsync().ConfigureAwait(false);
            await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
            await ExpectServerHelloAsync(harness).ConfigureAwait(false);
            await validator.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromMilliseconds(9999));
            Expect.That(harness.Server.CloseCode is null, "closed before the handshake budget");
            harness.Time.Advance(TimeSpan.FromMilliseconds(1));
            await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
            ExpectCloseReasonIsTheCodeName(harness);
            validator.Release.TrySetResult();
            await validator.Finished.Task.WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(harness.Server.Principal is null, "a late accept was applied");
            Expect.That(!harness.Server.IsReady, "the session became ready after the deadline");
            var next = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(next is null, $"the close was preceded by {next?.Type}");
        }
        finally
        {
            validator.Release.TrySetResult();
        }
    }

    /// <summary>
    /// Scenario <c>handshake-validation-deadline-is-the-handshake-budget</c> (OT-SES-227): <c>AUTHENTICATE</c> arrives
    /// 4000 ms after the session was established and the validator stalls. The deadline is 10 s after the session was
    /// established, so the close is absent after 5999 more milliseconds and present after the remaining 1 ms.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task HandshakeValidationDeadlineIsTheHandshakeBudget_OtSes227(
        SessionTransportKind transport
    )
    {
        var validator = new ScriptedValidator { Hang = true };
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        try
        {
            await harness.WriteHelloAsync().ConfigureAwait(false);
            await ExpectServerHelloAsync(harness).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromMilliseconds(4000));
            await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
            await validator.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromMilliseconds(5999));
            Expect.That(
                harness.Server.CloseCode is null,
                "closed before the handshake budget measured from the session start"
            );
            harness.Time.Advance(TimeSpan.FromMilliseconds(1));
            await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
            ExpectCloseReasonIsTheCodeName(harness);
            validator.Release.TrySetResult();
            await validator.Finished.Task.WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(harness.Server.Principal is null, "a late accept was applied");
            var next = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(next is null, $"the close was preceded by {next?.Type}");
        }
        finally
        {
            validator.Release.TrySetResult();
        }
    }

    /// <summary>
    /// Scenario <c>handshake-validation-throw-closes</c> (OT-SES-227): the validator throws (<c>throw-validation</c>)
    /// and the server closes <c>internal-error</c> at once, without advancing the clock, with the code name only, no
    /// <c>PROBLEM</c> and no <c>AUTHENTICATED</c>.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task HandshakeValidationThrowCloses_OtSes227(SessionTransportKind transport)
    {
        var validator = new ScriptedValidator { Throw = true };
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync(Secret).ConfigureAwait(false);
        await ExpectServerHelloAsync(harness).ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
        ExpectCloseReasonIsTheCodeName(harness);
        var next = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(next is null, $"a fault wrote {next?.Type}");
        Expect.That(harness.Server.Principal is null, "the throw was applied");
        Expect.That(!harness.Server.IsReady, "the session became ready after a throw");
    }

    private static async Task ExpectServerHelloAsync(SessionHarness harness)
    {
        var hello = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"expected HELLO, got {hello?.Type}");
    }

    [Test]
    public async Task RefreshValidatorThrowClosesWithoutReplacingThePrincipal()
    {
        var validator = new ScriptedValidator { ThrowOnCall = 2 };
        await using var harness = SessionHarness.StartReady(validator: validator);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.Principal;
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
        ExpectCloseReasonIsTheCodeName(harness);
        Expect.That(ReferenceEquals(harness.Server.Principal, before), "the refresh was applied");
        var next = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(next is null, $"a fault wrote {next?.Type}");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task RefreshValidatorNeverAnswersClosesInternalError(
        SessionTransportKind transport
    )
    {
        var validator = new ScriptedValidator { HangOnCall = 2 };
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var before = harness.Server.Principal;
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            await validator.HungCall.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(
                TimeSpan.FromMilliseconds(SessionLimits.RefreshValidationDeadlineSeconds * 1000 - 1)
            );
            Expect.That(
                harness.Server.CloseCode is null,
                "closed before refreshValidationDeadline"
            );
            harness.Time.Advance(TimeSpan.FromMilliseconds(1));
            await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
            ExpectCloseReasonIsTheCodeName(harness);
            validator.Release.TrySetResult();
            await validator.Finished.Task.WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(
                ReferenceEquals(harness.Server.Principal, before),
                "a late accept replaced the principal"
            );
            var next = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(next is null, $"the close was preceded by {next?.Type}");
        }
        finally
        {
            validator.Release.TrySetResult();
        }
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task RefreshValidationRefusalKeepsSession(SessionTransportKind transport)
    {
        var validator = new ScriptedValidator();
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.Principal;
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("refused").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        Expect.That(harness.Server.CloseCode is null, "a refusal closed the session");
        Expect.That(ReferenceEquals(harness.Server.Principal, before), "a refusal replaced it");
        harness.Time.Advance(
            TimeSpan.FromSeconds(SessionLimits.RefreshValidationDeadlineSeconds + 1)
        );
        Expect.That(harness.Server.CloseCode is null, "the finished wait closed the session later");
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var message = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task RefreshPolicyBlockingClosesInternalErrorAtTheDeadline(
        SessionTransportKind transport
    )
    {
        var policy = new BlockingPolicy();
        await using var harness = SessionHarness.StartReady(transport: transport, policy: policy);
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var before = harness.Server.Principal;
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            await policy.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(
                TimeSpan.FromMilliseconds(SessionLimits.RefreshValidationDeadlineSeconds * 1000 - 1)
            );
            Expect.That(
                harness.Server.CloseCode is null,
                "closed before refreshValidationDeadline"
            );
            harness.Time.Advance(TimeSpan.FromMilliseconds(1));
            await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
            ExpectCloseReasonIsTheCodeName(harness);
            policy.Release.TrySetResult();
            await policy.Finished.Task.WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(
                ReferenceEquals(harness.Server.Principal, before),
                "a late accept replaced the principal"
            );
            var next = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(next is null, $"the close was preceded by {next?.Type}");
        }
        finally
        {
            policy.Release.TrySetResult();
        }
    }

    [Test]
    public async Task RefreshDeadlineCoversValidationAndPolicyTogether()
    {
        var validator = new ScriptedValidator { HangOnCall = 2 };
        var policy = new BlockingPolicy();
        await using var harness = SessionHarness.StartReady(validator: validator, policy: policy);
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            await validator.HungCall.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(6));
            validator.Release.TrySetResult();
            await policy.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
            // The deadline started with step 2 and is not renewed for step 5: six seconds went to the
            // validator, so the hook has the four that are left.
            harness.Time.Advance(TimeSpan.FromMilliseconds(3999));
            Expect.That(
                harness.Server.CloseCode is null,
                "closed before refreshValidationDeadline"
            );
            harness.Time.Advance(TimeSpan.FromMilliseconds(1));
            await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
            ExpectCloseReasonIsTheCodeName(harness);
        }
        finally
        {
            validator.Release.TrySetResult();
            policy.Release.TrySetResult();
        }
    }

    [Test]
    public async Task RefreshHonoursAConfiguredDeadline()
    {
        var validator = new ScriptedValidator { HangOnCall = 2 };
        await using var harness = SessionHarness.StartReady(
            validator: validator,
            refreshValidationDeadline: TimeSpan.FromSeconds(30)
        );
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            await validator.HungCall.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(TimeSpan.FromSeconds(29));
            Expect.That(harness.Server.CloseCode is null, "closed at the 10 s default");
            harness.Time.Advance(TimeSpan.FromSeconds(1));
            await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
            ExpectCloseReasonIsTheCodeName(harness);
        }
        finally
        {
            validator.Release.TrySetResult();
        }
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport, false)]
    [Arguments(SessionTransportKind.WebTransport, true)]
    [Arguments(SessionTransportKind.WebSocket, false)]
    [Arguments(SessionTransportKind.WebSocket, true)]
    public Task RefreshValidatorThrowOnEitherPathClosesInternalError(
        SessionTransportKind transport,
        bool synchronous
    ) =>
        RefreshFaultClosesAsync(
            transport,
            new FaultOnRefreshValidator(
                new InvalidOperationException("validator failed for member-renewed"),
                synchronous
            )
        );

    [Test]
    [Arguments(SessionTransportKind.WebTransport, false)]
    [Arguments(SessionTransportKind.WebTransport, true)]
    [Arguments(SessionTransportKind.WebSocket, false)]
    [Arguments(SessionTransportKind.WebSocket, true)]
    public Task RefreshValidatorCancellationNotCausedByTheDeadlineClosesInternalError(
        SessionTransportKind transport,
        bool synchronous
    ) =>
        RefreshFaultClosesAsync(
            transport,
            new FaultOnRefreshValidator(
                new OperationCanceledException("not the deadline"),
                synchronous
            )
        );

    private static async Task RefreshFaultClosesAsync(
        SessionTransportKind transport,
        ICredentialValidator validator
    )
    {
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.Principal;
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
        ExpectCloseReasonIsTheCodeName(harness);
        Expect.That(ReferenceEquals(harness.Server.Principal, before), "the refresh was applied");
        var next = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(next is null, $"a fault wrote {next?.Type}");
    }

    /// <summary>
    /// The transport takes the code and writes the code's name as the reason, so a text of the exception or the
    /// token cannot reach it (OT-SES-240, OT-SES-261).
    /// </summary>
    private static void ExpectCloseReasonIsTheCodeName(SessionHarness harness)
    {
        var reason = harness.Duplex.Server.CloseCode?.ToReason();
        Expect.That(reason == "internal-error", $"close reason {reason ?? "null"}");
    }

    [Test]
    public async Task RefreshPolicyThrowClosesWithoutReplacingThePrincipal()
    {
        await using var harness = SessionHarness.StartReady(policy: new ThrowingPolicy());
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.Principal;
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
        ExpectCloseReasonIsTheCodeName(harness);
        Expect.That(ReferenceEquals(harness.Server.Principal, before), "the refresh was applied");
        var next = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(next is null, $"a fault wrote {next?.Type}");
    }

    [Test]
    public async Task MayReadBlocksOnTheRejudgeDeadlineNotTheControlLoop()
    {
        var hub = new BoardHub(SessionCodecKind.MessagePack);
        hub.Seed(BoardHub.PlanId, "Plan", 0);
        hub.MayReadGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        hub.MayReadEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        try
        {
            await harness.HandshakeAsync().ConfigureAwait(false);
            var stream = await harness
                .OpenOperationAsync(
                    BoardHub.Key,
                    new OpenParameter("id", new SlotValue.UuidValue(BoardHub.PlanId))
                )
                .ConfigureAwait(false);
            var opened = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(opened is { Type: FrameType.Message }, $"got {opened?.Type}");
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
            await hub.MayReadEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(
                TimeSpan.FromMilliseconds((SessionLimits.RejudgeDeadlineSeconds * 1000) - 1)
            );
            Expect.That(stream.PeerReset is null, "the stream reset inside the deadline");
            harness.Time.Advance(TimeSpan.FromMilliseconds(1));
            var raw = await stream
                .ReadAsync(CancellationToken.None)
                .AsTask()
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            Expect.That(raw.Length == 0, "the deadline wrote a frame");
            Expect.That(
                stream.PeerReset == StreamResetCode.InternalError,
                stream.PeerReset?.ToReason() ?? "null"
            );
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var again = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(
                again is { Type: FrameType.Refreshed },
                $"control loop stuck, got {again?.Type}"
            );
        }
        finally
        {
            hub.MayReadGate?.TrySetResult();
        }
    }

    [Test]
    public async Task RecordOpenThrowIsInternalErrorAndReleasesTheSlot()
    {
        var hub = new ThrowingHub { ThrowOnOpen = true };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(
                BoardHub.Key,
                new OpenParameter("id", new SlotValue.UuidValue(BoardHub.PlanId))
            )
            .ConfigureAwait(false);
        var problem = await ReadProblemAsync(harness, stream).ConfigureAwait(false);
        Expect.That(
            problem.Status == 500 && problem.Title == "internal-error",
            $"{problem.Status} {problem.Title}"
        );
        Expect.That(problem.Detail is null, problem.Detail ?? "null");
        await WaitIdleAsync(harness).ConfigureAwait(false);
        Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
        Expect.That(harness.Server.CloseCode is null, "the session closed");
        _ = await harness
            .OpenOperationAsync(
                "v1/items/get/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
        await WaitIdleAsync(harness).ConfigureAwait(false);
    }

    [Test]
    [NotInParallel]
    public async Task ObservedTasksIgnoreAFaultThatWasLeakedBeforeTheObservationStarted()
    {
        LeakAFaultedTask();
        await WithObservedTasks(() => Task.CompletedTask).ConfigureAwait(false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeakAFaultedTask() =>
        _ = Task.FromException(new InvalidOperationException("leaked by an earlier test"));

    [Test]
    [NotInParallel]
    public async Task HandlerThrowIsInternalErrorAndLeavesNoUnobservedTask()
    {
        await ExpectHandlerFailureIsInternalErrorAsync(new InvalidOperationException("failed"))
            .ConfigureAwait(false);
    }

    [Test]
    [NotInParallel]
    public async Task HandlerOwnCancellationExceptionIsInternalError()
    {
        await ExpectHandlerFailureIsInternalErrorAsync(new OperationCanceledException())
            .ConfigureAwait(false);
    }

    [Test]
    [NotInParallel]
    public async Task HandlerOwnTaskCanceledExceptionIsInternalError()
    {
        await ExpectHandlerFailureIsInternalErrorAsync(new TaskCanceledException())
            .ConfigureAwait(false);
    }

    [Test]
    [NotInParallel]
    public async Task HandlerCancelledBySessionShutdownWritesNothing()
    {
        await WithObservedTasks(async () =>
            {
                await using var harness = SessionHarness.StartReady();
                harness.Handler.Holds["v1/items/get/{id}"] = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                // Any server write on an operation stream enters this gate and completes the signal.
                harness.BlockOperationWrite = new TaskCompletionSource();
                harness.OperationWriteEntered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                await harness.HandshakeAsync().ConfigureAwait(false);
                var stream = await harness
                    .OpenOperationAsync(
                        "v1/items/get/{id}",
                        new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                    )
                    .ConfigureAwait(false);
                await harness.Handler.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
                await harness.Server.DisposeAsync().AsTask().WaitAsync(Bound).ConfigureAwait(false);
                await harness.Handler.HandleReturned.Task.WaitAsync(Bound).ConfigureAwait(false);
                await WaitIdleAsync(harness).ConfigureAwait(false);
                Expect.That(
                    !harness.OperationWriteEntered.Task.IsCompleted,
                    "the session wrote to a stream the shutdown cancelled"
                );
            })
            .ConfigureAwait(false);
    }

    [Test]
    [NotInParallel]
    public async Task HandlerThrowAfterAMessageWritesOneProblemThenFinishes()
    {
        await WithObservedTasks(async () =>
            {
                await using var harness = SessionHarness.StartReady();
                harness.Handler.ThrowAfterMessage = true;
                await harness.HandshakeAsync().ConfigureAwait(false);
                var stream = await harness
                    .OpenOperationAsync(
                        "v1/items/get/{id}",
                        new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                    )
                    .ConfigureAwait(false);
                var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
                Expect.That(
                    frames.Count == 2
                        && frames[0].Type == FrameType.Message
                        && frames[1].Type == FrameType.Problem,
                    FrameList(frames)
                );
                var body = harness.ReadProblem(frames[1]);
                Expect.That(
                    body.Status == 500 && body.Title == "internal-error" && body.Detail is null,
                    $"{body.Status} {body.Title} {body.Detail}"
                );
            })
            .ConfigureAwait(false);
    }

    [Test]
    [NotInParallel]
    public async Task HandlerWriteDuringTheInternalErrorWaitsThenIsRefused()
    {
        await WithObservedTasks(async () =>
            {
                await using var harness = SessionHarness.StartReady();
                harness.Handler.PumpThenThrow = true;
                var block = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                harness.BlockOperationWrite = block;
                harness.OperationWriteEntered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                await harness.HandshakeAsync().ConfigureAwait(false);
                var stream = await harness
                    .OpenOperationAsync(
                        "v1/items/get/{id}",
                        new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                    )
                    .ConfigureAwait(false);
                // The handler threw and the one PROBLEM is now held inside the transport write.
                await harness.OperationWriteEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
                // The pump writes while that PROBLEM is in flight. It must neither interleave with it nor follow it.
                harness.Handler.PumpGate.TrySetResult();
                block.TrySetResult();
                var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
                var outcome = await harness.Handler.Pump!.WaitAsync(Bound).ConfigureAwait(false);
                Expect.That(
                    outcome == "refused",
                    $"the pump {outcome} around the terminal PROBLEM"
                );
                Expect.That(
                    frames.Count == 1 && frames[0].Type == FrameType.Problem,
                    FrameList(frames)
                );
            })
            .ConfigureAwait(false);
    }

    private static async Task ExpectHandlerFailureIsInternalErrorAsync(Exception failure)
    {
        await WithObservedTasks(async () =>
            {
                await using var harness = SessionHarness.StartReady();
                harness.Handler.ThrowOnEntry = failure;
                await harness.HandshakeAsync().ConfigureAwait(false);
                var stream = await harness
                    .OpenOperationAsync(
                        "v1/items/get/{id}",
                        new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                    )
                    .ConfigureAwait(false);
                var problem = await ReadProblemAsync(harness, stream).ConfigureAwait(false);
                Expect.That(
                    problem.Status == 500 && problem.Title == "internal-error",
                    $"{problem.Status} {problem.Title}"
                );
                Expect.That(problem.Detail is null, problem.Detail ?? "null");
                await WaitIdleAsync(harness).ConfigureAwait(false);
                Expect.That(
                    harness.Server.QueuedBytes == 0,
                    $"queued {harness.Server.QueuedBytes}"
                );
                Expect.That(harness.Server.CloseCode is null, "the session closed");
                await StillRefreshesAsync(harness).ConfigureAwait(false);
            })
            .ConfigureAwait(false);
    }

    [Test]
    public async Task RecordApplyThrowReleasesTheWriterAndTheBudget()
    {
        var hub = new ThrowingHub { ThrowOnApply = true };
        await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(
                BoardHub.Key,
                new OpenParameter("id", new SlotValue.UuidValue(BoardHub.PlanId))
            )
            .ConfigureAwait(false);
        var opened = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(opened is { Type: FrameType.Message }, $"got {opened?.Type}");
        await stream
            .WriteAsync(
                FrameBytes.Encode(new SessionFrame(FrameType.Message, new byte[] { 1 })),
                CancellationToken.None
            )
            .AsTask()
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        var problem = await ReadProblemAsync(harness, stream).ConfigureAwait(false);
        Expect.That(
            problem.Status == 500 && problem.Title == "internal-error",
            $"{problem.Status} {problem.Title}"
        );
        Expect.That(problem.Detail is null, problem.Detail ?? "null");
        await WaitIdleAsync(harness).ConfigureAwait(false);
        Expect.That(harness.Server.QueuedBytes == 0, $"queued {harness.Server.QueuedBytes}");
        Expect.That(harness.Server.OpenOperations == 0, $"open {harness.Server.OpenOperations}");
        Expect.That(harness.Server.CloseCode is null, "the session closed");
    }

    [Test]
    [NotInParallel]
    public async Task RecordOpenThrowDuringRejudgeWritesOneForbidden()
    {
        await WithObservedTasks(async () =>
            {
                var hub = new GatedOpenHub();
                await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
                var waiting = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                harness.Server.OnRejudgeWaiting = () => waiting.TrySetResult();
                try
                {
                    await harness.HandshakeAsync().ConfigureAwait(false);
                    var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
                    await hub.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
                    harness.Time.Advance(TimeSpan.FromSeconds(150));
                    await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
                    var refreshed = await harness
                        .ReadControlAsync()
                        .WaitAsync(Bound)
                        .ConfigureAwait(false);
                    Expect.That(
                        refreshed is { Type: FrameType.Refreshed },
                        $"got {refreshed?.Type}"
                    );
                    // REFRESHED is written before StopAndCancel. Throw only after the re-judge owns the stream.
                    await waiting.Task.WaitAsync(Bound).ConfigureAwait(false);
                    hub.Release.TrySetResult();
                    var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
                    Expect.That(frames.Count == 1, FrameList(frames));
                    Expect.That(frames[0].Type == FrameType.Problem, FrameList(frames));
                    var body = harness.ReadProblem(frames[0]);
                    Expect.That(
                        body.Status == 403 && body.Title == "forbidden" && body.Detail is null,
                        $"{body.Status} {body.Title} {body.Detail}"
                    );
                    Expect.That(stream.PeerReset is null, stream.PeerReset?.ToReason() ?? "reset");
                    await StillRefreshesAsync(harness).ConfigureAwait(false);
                }
                finally
                {
                    hub.Release.TrySetResult();
                }
            })
            .ConfigureAwait(false);
    }

    [Test]
    [NotInParallel]
    public async Task RecordOpenThrowAfterDemoteResetWritesNothing()
    {
        await WithObservedTasks(async () =>
            {
                var hub = new GatedOpenHub();
                await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
                var waiting = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                var finished = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                harness.Server.OnRejudgeWaiting = () => waiting.TrySetResult();
                harness.Server.OnRejudgeFinished = () => finished.TrySetResult();
                try
                {
                    await harness.HandshakeAsync().ConfigureAwait(false);
                    var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
                    await hub.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
                    harness.Time.Advance(TimeSpan.FromSeconds(150));
                    await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
                    var refreshed = await harness
                        .ReadControlAsync()
                        .WaitAsync(Bound)
                        .ConfigureAwait(false);
                    Expect.That(
                        refreshed is { Type: FrameType.Refreshed },
                        $"got {refreshed?.Type}"
                    );
                    await waiting.Task.WaitAsync(Bound).ConfigureAwait(false);
                    harness.Time.Advance(
                        TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds)
                    );
                    await finished.Task.WaitAsync(Bound).ConfigureAwait(false);
                    Expect.That(
                        stream.PeerReset == StreamResetCode.InternalError,
                        stream.PeerReset?.ToReason() ?? "null"
                    );
                    hub.Release.TrySetResult();
                    await WaitIdleAsync(harness).ConfigureAwait(false);
                    var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
                    Expect.That(frames.Count == 0, FrameList(frames));
                    Expect.That(
                        stream.PeerReset == StreamResetCode.InternalError,
                        stream.PeerReset?.ToReason() ?? "null"
                    );
                    await StillRefreshesAsync(harness).ConfigureAwait(false);
                }
                finally
                {
                    hub.Release.TrySetResult();
                }
            })
            .ConfigureAwait(false);
    }

    [Test]
    [NotInParallel]
    public async Task RecordOpenThrowAtTheDemoteDeadlineWritesOneEnding()
    {
        await WithObservedTasks(async () =>
            {
                var hub = new GatedOpenHub();
                await using var harness = SessionHarness.StartReady(recordHubs: [hub]);
                var finished = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                harness.Server.OnRejudgeWaiting = () =>
                {
                    hub.Release.TrySetResult();
                    harness.Time.Advance(
                        TimeSpan.FromSeconds(SessionLimits.RejudgeDeadlineSeconds)
                    );
                };
                harness.Server.OnRejudgeFinished = () => finished.TrySetResult();
                try
                {
                    await harness.HandshakeAsync().ConfigureAwait(false);
                    var stream = await OpenBoardAsync(harness).ConfigureAwait(false);
                    await hub.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
                    harness.Time.Advance(TimeSpan.FromSeconds(150));
                    await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
                    var refreshed = await harness
                        .ReadControlAsync()
                        .WaitAsync(Bound)
                        .ConfigureAwait(false);
                    Expect.That(
                        refreshed is { Type: FrameType.Refreshed },
                        $"got {refreshed?.Type}"
                    );
                    await finished.Task.WaitAsync(Bound).ConfigureAwait(false);
                    await WaitIdleAsync(harness).ConfigureAwait(false);
                    var frames = await ReadFramesAsync(harness, stream).ConfigureAwait(false);
                    Expect.That(frames.Count == 0, FrameList(frames));
                    Expect.That(
                        stream.PeerReset == StreamResetCode.InternalError,
                        stream.PeerReset?.ToReason() ?? "null"
                    );
                    await StillRefreshesAsync(harness).ConfigureAwait(false);
                }
                finally
                {
                    hub.Release.TrySetResult();
                }
            })
            .ConfigureAwait(false);
    }

    [Test]
    public void RolesAreCopied()
    {
        var roles = new List<string> { "member" };
        var principal = new SessionPrincipal("s1", "https://issuer.example", roles, null);
        var operation = new OperationDescriptor("v1/items/get/{id}", CallShape.Unary, [], roles);
        roles.Clear();
        roles.Add("admin");
        Expect.That(principal.HoldsAny(["member"]), "the principal followed the caller's list");
        Expect.That(!principal.HoldsAny(["admin"]), "the principal gained a role");
        Expect.That(!principal.HoldsAny([]), "empty roles must deny all callers (OT-SES-312)");
        Expect.That(
            operation.Roles is { Count: 1 } && operation.Roles[0] == "member",
            "the descriptor followed the caller"
        );
        Expect.That(
            new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], null).Roles is null,
            "null roles marks an operation anonymous"
        );
    }

    [Test]
    public async Task OverflowingExpiresInClosesProtocolViolation()
    {
        await using var client = await HandshakeClientAsync(300_000_000).ConfigureAwait(false);
        var refresh = await SendRefreshAsync(client).ConfigureAwait(false);
        await WriteServerFrameAsync(
                client.Transport,
                FrameType.Refreshed,
                (codec, output) =>
                    ProtocolCodec.WriteRefreshed(codec, output, new Refreshed(long.MaxValue / 10))
            )
            .ConfigureAwait(false);
        await WaitForCloseAsync(client.Client).ConfigureAwait(false);
        Expect.That(
            await EndOfAsync(refresh).ConfigureAwait(false) is SessionClosedException,
            "the refresh did not end with the session"
        );
        Expect.That(
            client.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            client.Client.CloseCode?.ToReason() ?? "null"
        );
    }

    [Test]
    public async Task NonPositiveExpiresInClosesProtocolViolation()
    {
        await using var client = await HandshakeClientAsync(300_000_000).ConfigureAwait(false);
        var refresh = await SendRefreshAsync(client).ConfigureAwait(false);
        await WriteServerFrameAsync(
                client.Transport,
                FrameType.Refreshed,
                (codec, output) => ProtocolCodec.WriteRefreshed(codec, output, new Refreshed(0))
            )
            .ConfigureAwait(false);
        await WaitForCloseAsync(client.Client).ConfigureAwait(false);
        Expect.That(
            await EndOfAsync(refresh).ConfigureAwait(false) is SessionClosedException,
            "the refresh did not end with the session"
        );
        Expect.That(
            client.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            client.Client.CloseCode?.ToReason() ?? "null"
        );
    }

    [Test]
    public async Task AuthenticatedOverflowClosesBeforeTheSchedule()
    {
        var pair = new MemoryDuplexPair();
        var time = new ManualTimeProvider(SessionHarness.Start);
        await using var client = new SessionClient(
            pair.Client,
            ClientOptions(time),
            (_, _) => new ValueTask<string?>("member")
        );
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await ReadOneAsync(pair.Server.Control).ConfigureAwait(false);
        await WriteServerFrameAsync(
                pair.Server,
                FrameType.Hello,
                (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
            )
            .ConfigureAwait(false);
        await ReadOneAsync(pair.Server.Control).ConfigureAwait(false);
        await WriteServerFrameAsync(
                pair.Server,
                FrameType.Authenticated,
                (codec, output) =>
                    ProtocolCodec.WriteAuthenticated(
                        codec,
                        output,
                        new Authenticated(long.MaxValue / 10)
                    )
            )
            .ConfigureAwait(false);
        HandshakeFailedException? thrown = null;
        try
        {
            await handshake.WaitAsync(Bound).ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.ProtocolViolation,
            $"handshake threw {thrown}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            client.CloseCode?.ToReason() ?? "null"
        );
    }

    /// <summary>OT-SES-111: <c>expiresIn</c> is at most 86,400,000,000 microseconds, the 24 hours of OT-SES-224.</summary>
    [Test]
    public async Task OtSes111_AnAuthenticatedLifetimeOneAboveTheCeilingClosesProtocolViolation()
    {
        var pair = new MemoryDuplexPair();
        var time = new ManualTimeProvider(SessionHarness.Start);
        await using var client = new SessionClient(
            pair.Client,
            ClientOptions(time),
            (_, _) => new ValueTask<string?>("member")
        );
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await ReadOneAsync(pair.Server.Control).ConfigureAwait(false);
        await WriteServerFrameAsync(
                pair.Server,
                FrameType.Hello,
                (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
            )
            .ConfigureAwait(false);
        await ReadOneAsync(pair.Server.Control).ConfigureAwait(false);
        await WriteServerFrameAsync(
                pair.Server,
                FrameType.Authenticated,
                (codec, output) =>
                    ProtocolCodec.WriteAuthenticated(
                        codec,
                        output,
                        new Authenticated(86_400_000_001)
                    )
            )
            .ConfigureAwait(false);
        HandshakeFailedException? thrown = null;
        try
        {
            await handshake.WaitAsync(Bound).ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.ProtocolViolation,
            $"handshake threw {thrown}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            client.CloseCode?.ToReason() ?? "null"
        );
    }

    /// <summary>OT-SES-111: <c>expiresIn</c> is greater than zero.</summary>
    [Test]
    public async Task OtSes111_AnAuthenticatedLifetimeOfZeroClosesProtocolViolation()
    {
        var pair = new MemoryDuplexPair();
        var time = new ManualTimeProvider(SessionHarness.Start);
        await using var client = new SessionClient(
            pair.Client,
            ClientOptions(time),
            (_, _) => new ValueTask<string?>("member")
        );
        var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
        await ReadOneAsync(pair.Server.Control).ConfigureAwait(false);
        await WriteServerFrameAsync(
                pair.Server,
                FrameType.Hello,
                (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
            )
            .ConfigureAwait(false);
        await ReadOneAsync(pair.Server.Control).ConfigureAwait(false);
        await WriteServerFrameAsync(
                pair.Server,
                FrameType.Authenticated,
                (codec, output) =>
                    ProtocolCodec.WriteAuthenticated(codec, output, new Authenticated(0))
            )
            .ConfigureAwait(false);
        HandshakeFailedException? thrown = null;
        try
        {
            await handshake.WaitAsync(Bound).ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            thrown = ex;
        }

        Expect.That(
            thrown is not null
                && thrown.Problem is null
                && thrown.CloseCode == SessionCloseCode.ProtocolViolation,
            $"handshake threw {thrown}"
        );
        Expect.That(
            client.CloseCode == SessionCloseCode.ProtocolViolation,
            client.CloseCode?.ToReason() ?? "null"
        );
    }

    [Test]
    public async Task OtSes111_AnAuthenticatedLifetimeAtTheCeilingIsAccepted()
    {
        await using var client = await HandshakeClientAsync(86_400_000_000).ConfigureAwait(false);
        Expect.That(client.Client.CloseCode is null, client.Client.CloseCode?.ToReason() ?? "null");
    }

    [Test]
    public async Task OtSes111_ARefreshedLifetimeOneAboveTheCeilingClosesProtocolViolation()
    {
        await using var client = await HandshakeClientAsync(300_000_000).ConfigureAwait(false);
        var refresh = await SendRefreshAsync(client).ConfigureAwait(false);
        await WriteServerFrameAsync(
                client.Transport,
                FrameType.Refreshed,
                (codec, output) =>
                    ProtocolCodec.WriteRefreshed(codec, output, new Refreshed(86_400_000_001))
            )
            .ConfigureAwait(false);
        await WaitForCloseAsync(client.Client).ConfigureAwait(false);
        Expect.That(
            await EndOfAsync(refresh).ConfigureAwait(false) is SessionClosedException,
            "the refresh did not end with the session"
        );
        Expect.That(
            client.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            client.Client.CloseCode?.ToReason() ?? "null"
        );
    }

    [Test]
    public async Task OtSes111_ARefreshedLifetimeOfZeroClosesProtocolViolation()
    {
        await using var client = await HandshakeClientAsync(300_000_000).ConfigureAwait(false);
        var refresh = await SendRefreshAsync(client).ConfigureAwait(false);
        await WriteServerFrameAsync(
                client.Transport,
                FrameType.Refreshed,
                (codec, output) => ProtocolCodec.WriteRefreshed(codec, output, new Refreshed(0))
            )
            .ConfigureAwait(false);
        await WaitForCloseAsync(client.Client).ConfigureAwait(false);
        Expect.That(
            await EndOfAsync(refresh).ConfigureAwait(false) is SessionClosedException,
            "the refresh did not end with the session"
        );
        Expect.That(
            client.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            client.Client.CloseCode?.ToReason() ?? "null"
        );
    }

    [Test]
    public async Task OtSes111_ARefreshedLifetimeAtTheCeilingIsAccepted()
    {
        await using var client = await HandshakeClientAsync(300_000_000).ConfigureAwait(false);
        var refresh = await SendRefreshAsync(client).ConfigureAwait(false);
        await WriteServerFrameAsync(
                client.Transport,
                FrameType.Refreshed,
                (codec, output) =>
                    ProtocolCodec.WriteRefreshed(codec, output, new Refreshed(86_400_000_000))
            )
            .ConfigureAwait(false);
        await refresh.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(client.Client.Lifetime == TimeSpan.FromHours(24), $"{client.Client.Lifetime}");
        Expect.That(client.Client.CloseCode is null, client.Client.CloseCode?.ToReason() ?? "null");
    }

    [Test]
    public async Task ProblemStatusOutsideTheTableIsProtocolViolation()
    {
        await using var client = await HandshakeClientAsync(300_000_000).ConfigureAwait(false);
        var failed = 0;
        client.Client.AuthenticationRefreshFailed += _ => failed++;
        var refresh = await SendRefreshAsync(client).ConfigureAwait(false);
        await WriteServerFrameAsync(
                client.Transport,
                FrameType.Problem,
                (codec, output) =>
                    ProtocolCodec.WriteProblem(
                        codec,
                        output,
                        new Problem(null, [], 418, "teapot", ProblemCodes.TypePrefix + "teapot")
                    )
            )
            .ConfigureAwait(false);
        await WaitForCloseAsync(client.Client).ConfigureAwait(false);
        Expect.That(
            await EndOfAsync(refresh).ConfigureAwait(false) is SessionClosedException,
            "the refresh did not end with the session"
        );
        Expect.That(
            client.Client.CloseCode == SessionCloseCode.ProtocolViolation,
            client.Client.CloseCode?.ToReason() ?? "null"
        );
        Expect.That(failed == 0, $"refresh refusal {failed}");
    }

    [Test]
    public async Task LegalRefreshProblemStaysARefusal()
    {
        await using var client = await HandshakeClientAsync(300_000_000).ConfigureAwait(false);
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Client.AuthenticationRefreshFailed += _ => failed.TrySetResult();
        var refresh = await SendRefreshAsync(client).ConfigureAwait(false);
        await WriteServerFrameAsync(
                client.Transport,
                FrameType.Problem,
                (codec, output) =>
                    ProtocolCodec.WriteProblem(codec, output, ProblemCodes.Unauthenticated)
            )
            .ConfigureAwait(false);
        await failed.Task.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            await EndOfAsync(refresh).ConfigureAwait(false) is InvalidOperationException,
            "the refusal did not end the refresh"
        );
        Expect.That(client.Client.CloseCode is null, client.Client.CloseCode?.ToReason() ?? "open");
    }

    // The client sends a REFRESH, so that the PROBLEM or REFRESHED the test writes next answers one (OT-SES-262).
    private static async Task<Task> SendRefreshAsync(HeldClient client)
    {
        var refresh = client.Client.RefreshAuthenticationAsync(CancellationToken.None).AsTask();
        await ReadOneAsync(client.Transport.Control).ConfigureAwait(false);
        return refresh;
    }

    private static async Task<Exception?> EndOfAsync(Task refresh)
    {
        try
        {
            await refresh.WaitAsync(Bound).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            return ex;
        }
    }

    private static async Task<Problem> ReadProblemAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        var frame = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(frame is { Type: FrameType.Problem }, $"got {frame?.Type}");
        var problem = harness.ReadProblem(frame!);
        var text = System.Text.Encoding.UTF8.GetString(frame!.Payload.Span);
        Expect.That(
            !text.Contains(Secret, StringComparison.Ordinal),
            "the problem echoed a secret"
        );
        return problem;
    }

    private static async Task WaitIdleAsync(SessionHarness harness)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (harness.Server.OpenOperations != 0)
        {
            await Task.Yield();
            bound.Token.ThrowIfCancellationRequested();
        }
    }

    private static async Task WaitForCloseAsync(SessionClient client)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (client.CloseCode is null)
        {
            await Task.Yield();
            bound.Token.ThrowIfCancellationRequested();
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "HeldClient owns the client and disposes it. The finally disposes it when the handshake fails first."
    )]
    private static async Task<HeldClient> HandshakeClientAsync(long microseconds)
    {
        var pair = new MemoryDuplexPair();
        var time = new ManualTimeProvider(SessionHarness.Start);
        SessionClient? client = new SessionClient(
            pair.Client,
            ClientOptions(time),
            (_, _) => new ValueTask<string?>("member-" + Guid.NewGuid())
        );
        try
        {
            var handshake = client.HandshakeAsync(CancellationToken.None).AsTask();
            await ReadOneAsync(pair.Server.Control).ConfigureAwait(false);
            await WriteServerFrameAsync(
                    pair.Server,
                    FrameType.Hello,
                    (codec, output) => ProtocolCodec.WriteHello(codec, output, new Hello("2.1"))
                )
                .ConfigureAwait(false);
            await ReadOneAsync(pair.Server.Control).ConfigureAwait(false);
            await WriteServerFrameAsync(
                    pair.Server,
                    FrameType.Authenticated,
                    (codec, output) =>
                        ProtocolCodec.WriteAuthenticated(
                            codec,
                            output,
                            new Authenticated(microseconds)
                        )
                )
                .ConfigureAwait(false);
            await handshake.WaitAsync(Bound).ConfigureAwait(false);
            var held = new HeldClient(client, pair.Server);
            client = null;
            return held;
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static SessionClientOptions ClientOptions(TimeProvider time) =>
        new()
        {
            CatalogVersion = "2.1",
            TimeProvider = time,
            EnableAutoRefresh = true,
        };

    private static Task WriteServerFrameAsync(
        IDuplexSession server,
        FrameType type,
        Func<SessionCodecKind, IBufferWriter<byte>, WireReason> write
    ) =>
        server
            .Control.WriteAsync(
                FrameBytes.Encode(type, server.Codec, write),
                CancellationToken.None
            )
            .AsTask();

    private static async Task ReadOneAsync(IDuplexStream stream)
    {
        var raw = await stream
            .ReadAsync(CancellationToken.None)
            .AsTask()
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        Expect.That(raw.Length > 0, "the client wrote nothing");
    }

    private sealed class HeldClient : IAsyncDisposable
    {
        internal HeldClient(SessionClient client, IDuplexSession transport)
        {
            Client = client;
            Transport = transport;
        }

        internal SessionClient Client { get; }

        internal IDuplexSession Transport { get; }

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    private sealed class ScriptedValidator : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();
        private int _calls;

        internal bool Hang { get; init; }

        internal bool Throw { get; init; }

        internal int ThrowOnCall { get; init; }

        internal int HangOnCall { get; init; }

        /// <summary>Completes when the call numbered <see cref="HangOnCall"/> has started.</summary>
        internal TaskCompletionSource HungCall { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Finished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            var call = Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            try
            {
                if (Throw || call == ThrowOnCall)
                {
                    throw new InvalidOperationException("validator failed for " + token);
                }

                if (call == HangOnCall)
                {
                    HungCall.TrySetResult();
                }

                if (Hang || call == HangOnCall)
                {
                    await Release.Task.ConfigureAwait(false);
                }

                return await _inner
                    .ValidateAsync(token, now, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                Finished.TrySetResult();
            }
        }
    }

    /// <summary>Answers the handshake, then faults the refresh validation, before or after it returns a task.</summary>
    private sealed class FaultOnRefreshValidator(Exception fault, bool synchronous)
        : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();
        private int _calls;

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            if (Interlocked.Increment(ref _calls) < 2)
            {
                return _inner.ValidateAsync(token, now, cancellationToken);
            }

            if (synchronous)
            {
                throw fault;
            }

            return ValueTask.FromException<CredentialValidation>(fault);
        }
    }

    /// <summary>A policy that blocks its caller's thread and ignores everything until released.</summary>
    private sealed class BlockingPolicy : IRefreshPolicy
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Finished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Accept(SessionPrincipal previous, SessionPrincipal incoming)
        {
            Entered.TrySetResult();
            try
            {
                Release.Task.GetAwaiter().GetResult();
                return true;
            }
            finally
            {
                Finished.TrySetResult();
            }
        }
    }

    private sealed class ThrowingPolicy : IRefreshPolicy
    {
        public bool Accept(SessionPrincipal previous, SessionPrincipal incoming) =>
            throw new InvalidOperationException("policy failed for " + incoming.Subject);
    }

    private sealed class ThrowingHub : IRecordHub
    {
        private static readonly byte[] Payload = [1, 2, 3];

        internal bool ThrowOnOpen { get; init; }

        internal bool ThrowOnApply { get; init; }

        public string OperationKey => BoardHub.Key;

        public ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            _ = id;
            _ = principal;
            _ = codec;
            _ = cancellationToken;
            if (ThrowOnOpen)
            {
                throw new InvalidOperationException("open failed " + Secret);
            }

            return new ValueTask<RecordOpenResult>(
                RecordOpenResult.Opened(BoardHub.PlanId, Payload)
            );
        }

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            _ = id;
            _ = message;
            _ = principal;
            _ = codec;
            _ = cancellationToken;
            if (ThrowOnApply)
            {
                throw new InvalidOperationException("apply failed " + Secret);
            }

            return new ValueTask<RecordApplyResult>(RecordApplyResult.Snapshot(Payload));
        }

        public bool MayRead(Guid id, SessionPrincipal principal)
        {
            _ = id;
            _ = principal;
            return true;
        }
    }

    /// <summary>
    /// Holds <see cref="OpenAsync"/> until <see cref="Release"/>, then throws a non-cancellation
    /// exception. The release source runs its continuation inline so a re-judge hook can throw on
    /// the same stack as the deadline.
    /// </summary>
    private sealed class GatedOpenHub : IRecordHub
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } = new();

        public string OperationKey => BoardHub.Key;

        public async ValueTask<RecordOpenResult> OpenAsync(
            Guid? id,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            _ = id;
            _ = principal;
            _ = codec;
            _ = cancellationToken;
            Entered.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            throw new InvalidOperationException("open failed " + Secret);
        }

        public ValueTask<RecordApplyResult> ApplyAsync(
            Guid id,
            ReadOnlyMemory<byte> message,
            SessionPrincipal principal,
            SessionCodecKind codec,
            CancellationToken cancellationToken
        )
        {
            _ = id;
            _ = message;
            _ = principal;
            _ = codec;
            _ = cancellationToken;
            return new ValueTask<RecordApplyResult>(RecordApplyResult.Snapshot(new byte[] { 1 }));
        }

        public bool MayRead(Guid id, SessionPrincipal principal)
        {
            _ = id;
            _ = principal;
            return false;
        }
    }

    private static async Task<IDuplexStream> OpenBoardAsync(SessionHarness harness) =>
        await harness
            .OpenOperationAsync(
                BoardHub.Key,
                new OpenParameter("id", new SlotValue.UuidValue(BoardHub.PlanId))
            )
            .ConfigureAwait(false);

    private static async Task<List<SessionFrame>> ReadFramesAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        var frames = new List<SessionFrame>();
        while (true)
        {
            var frame = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(Bound)
                .ConfigureAwait(false);
            if (frame is null)
            {
                return frames;
            }

            frames.Add(frame);
        }
    }

    private static string FrameList(List<SessionFrame> frames)
    {
        if (frames.Count == 0)
        {
            return "no frames";
        }

        return string.Join(',', frames.ConvertAll(static frame => frame.Type.ToString()));
    }

    private static async Task StillRefreshesAsync(SessionHarness harness)
    {
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.RefreshMinIntervalSeconds));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"control loop {refreshed?.Type}");
        Expect.That(
            harness.Server.CloseCode is null,
            harness.Server.CloseCode?.ToReason() ?? "set"
        );
    }

    /// <summary>
    /// Runs <paramref name="body"/> and fails when an unobserved task fault is finalized during its window.
    /// The observation is process-wide, so it is narrowed in two ways: the tests that call it are
    /// <c>[NotInParallel]</c>, which keeps every other test from running during the window, and a
    /// collection before the handler is subscribed finalizes the faults that earlier tests had already
    /// leaked. It does not cover a background task of an earlier test that is still running and faults
    /// inside the window: that fault is counted against this test.
    /// </summary>
    private static async Task WithObservedTasks(Func<Task> body)
    {
        AppContext.SetSwitch("System.Threading.Tasks.ThrowUnobservedTaskExceptions", true);
        CollectFinalizableTasks();
        var faults = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            _ = sender;
            Interlocked.Increment(ref faults);
            args.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await body().ConfigureAwait(false);
            CollectFinalizableTasks();
            Expect.That(faults == 0, $"unobserved tasks {faults}");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    private static void CollectFinalizableTasks()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }
}
