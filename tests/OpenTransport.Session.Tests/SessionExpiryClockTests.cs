// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-223, OT-SES-224 and OT-SES-225 on the server's clocks and timers. The deadline of a credential is counted on
/// the monotonic clock from the send of its lifetime, so a step of the wall clock neither extends nor shortens a
/// session, and a wait that a system timer cannot take is split. The fixture credential lives 300 s and the grace is
/// 5 s: the deadline is 305 s after the send.
/// </summary>
internal sealed class SessionExpiryClockTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(305);

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    // A test that proves a thing did not happen waits this long for it. When the code is wrong the thing happens at once,
    // so a slow host can only make the test less sharp, never fail it.
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan LongestTimerWait = TimeSpan.FromMilliseconds(
        uint.MaxValue - 1
    );

    [Test]
    public async Task OtSes225_AWallClockStepBackNearTheDeadlineDoesNotExtendTheSession()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(200));
        harness.Time.StepWallClock(TimeSpan.FromSeconds(-100));
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");

        harness.Time.Advance(TimeSpan.FromSeconds(105));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    /// <summary>
    /// A timer that fires early reads a wall clock that stepped forward: the session must not end before its deadline on
    /// the monotonic clock.
    /// </summary>
    [Test]
    public async Task OtSes225_AWallClockStepForwardDoesNotEndTheSessionEarly()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.TimerEarliness = TimeSpan.FromMilliseconds(100);
        harness.Time.StepWallClock(TimeSpan.FromSeconds(100));
        harness.Time.Advance(Deadline - TimeSpan.FromMilliseconds(50));
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");

        harness.Time.Advance(TimeSpan.FromMilliseconds(50));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_AWallClockStepBackAfterARefreshDoesNotExtendTheRefreshedSession()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(100));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");

        // The refreshed credential lives 300 s from the send, so the deadline is at 405 s on the monotonic clock.
        harness.Time.StepWallClock(TimeSpan.FromSeconds(-100));
        harness.Time.Advance(TimeSpan.FromSeconds(304));
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    /// <summary>
    /// OT-SES-224: the cap counts from the moment the credential was accepted. A wall clock that steps back while the
    /// validator runs must not stretch it: the lifetime sent is the cap less the time that passed on the monotonic
    /// clock, and the session ends at it.
    /// </summary>
    [Test]
    public async Task OtSes224_AWallClockStepBackWhileTheCredentialIsValidatedDoesNotStretchTheCap()
    {
        var validator = new StepBackValidator(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(-1000));
        await using var harness = SessionHarness.StartReady(
            validator: validator,
            maximumCredentialLifetime: TimeSpan.FromSeconds(300)
        );
        validator.Clock = harness.Time;
        var authenticated = await harness.HandshakeAsync("capped").ConfigureAwait(false);
        var lifetime = TimeSpan.FromTicks(
            harness.ReadAuthenticated(authenticated).ExpiresInMicroseconds
                * TimeSpan.TicksPerMicrosecond
        );

        // 5 s passed on the monotonic clock between the acceptance and the send.
        Expect.That(lifetime == TimeSpan.FromSeconds(295), $"expiresIn {lifetime.TotalSeconds}");
        harness.Time.Advance(TimeSpan.FromSeconds(299));
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    /// <summary>
    /// A lifetime longer than a system timer waits (about 49.7 days) is waited in parts. Without that the timer throws
    /// <see cref="ArgumentOutOfRangeException"/> when the handshake arms it.
    /// </summary>
    [Test]
    public async Task OtSes225_ALifetimeLongerThanTheLongestTimerWaitIsWaitedInParts()
    {
        var lifetime = TimeSpan.FromDays(100);
        await using var harness = SessionHarness.StartReady(
            allowAnonymous: true,
            maximumCredentialLifetime: lifetime
        );
        await harness.HandshakeAsync(token: null).ConfigureAwait(false);
        var created = harness.Time.TimersCreated;

        harness.Time.Advance(LongestTimerWait);
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");
        Expect.That(
            harness.Time.TimersCreated == created + 1,
            $"the first part armed {harness.Time.TimersCreated - created} timers"
        );

        harness.Time.Advance(lifetime - LongestTimerWait + TimeSpan.FromSeconds(4));
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    /// <summary>
    /// A maximum lifetime that reaches past the last instant a clock value holds ends there; it neither throws in the
    /// handshake nor changes a cap that fits.
    /// </summary>
    [Test]
    public void OtSes224_ACapPastTheLastInstantEndsAtThatInstant()
    {
        var now = SessionHarness.Start;
        Expect.That(
            CredentialExpiry.Cap(now, null, TimeSpan.MaxValue) == DateTimeOffset.MaxValue,
            "TimeSpan.MaxValue"
        );
        Expect.That(
            CredentialExpiry.Cap(now, null, DateTimeOffset.MaxValue - now)
                == DateTimeOffset.MaxValue,
            "the exact distance"
        );
        Expect.That(
            CredentialExpiry.Cap(now, null, TimeSpan.FromHours(1)) == now.AddHours(1),
            "one hour"
        );
        Expect.That(
            CredentialExpiry.Cap(now, now.AddMinutes(5), TimeSpan.MaxValue) == now.AddMinutes(5),
            "a token's own expiry under the cap"
        );
    }

    /// <summary>
    /// The longest lifetime a client of this library accepts is the ceiling of the option, and a value above it is
    /// refused when the server is built, not in the handshake.
    /// </summary>
    [Test]
    public void OtSes224_AMaximumLifetimeAboveTheLongestALifetimeTheClientAcceptsIsRefused()
    {
        var ceiling = TimeSpan.FromTicks(
            RefreshSchedule.MaximumLifetimeMicroseconds * TimeSpan.TicksPerMicrosecond
        );
        new SessionOptions { MaximumCredentialLifetime = ceiling }.Validate();
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            new SessionOptions
            {
                MaximumCredentialLifetime = ceiling + TimeSpan.FromTicks(10),
            }.Validate()
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            new SessionOptions { MaximumCredentialLifetime = TimeSpan.MaxValue }.Validate()
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            SessionHarness.Create(maximumCredentialLifetime: TimeSpan.MaxValue)
        );
    }

    /// <summary>The lifetime at the ceiling is sent as it is and the session waits for it in parts.</summary>
    [Test]
    public async Task OtSes224_ALifetimeAtTheCeilingIsSentAndWaitedInParts()
    {
        var ceiling = TimeSpan.FromTicks(
            RefreshSchedule.MaximumLifetimeMicroseconds * TimeSpan.TicksPerMicrosecond
        );
        await using var harness = SessionHarness.StartReady(
            allowAnonymous: true,
            maximumCredentialLifetime: ceiling
        );
        var authenticated = await harness.HandshakeAsync(token: null).ConfigureAwait(false);
        Expect.That(
            harness.ReadAuthenticated(authenticated).ExpiresInMicroseconds
                == RefreshSchedule.MaximumLifetimeMicroseconds,
            "expiresIn"
        );
        harness.Time.Advance(LongestTimerWait);
        Expect.That(harness.Server.CloseCode is null, "closed before the deadline");
    }

    /// <summary>
    /// The peer closed the session, so the run ended without a close of its own and the session was not marked
    /// closing. The dispose and an expiry callback that has not yet taken the lock must still find the session closing
    /// and arm no timer, or the timer would fire on a disposed server.
    /// </summary>
    [Test]
    public async Task OtSes225_AnExpiryCallbackThatEntersAfterAPeerCloseAndDisposeArmsNoTimer()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.TimerEarliness = TimeSpan.FromMilliseconds(100);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.BeforeExpiryCommit = () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };
        var advancing = Task.Run(() =>
            harness.Time.Advance(Deadline - TimeSpan.FromMilliseconds(50))
        );
        await entered.Task.WaitAsync(Wait).ConfigureAwait(false);

        await harness
            .Duplex.Client.CloseAsync(SessionCloseCode.Done, CancellationToken.None)
            .ConfigureAwait(false);
        await harness.Duplex.Server.WhenClosed.WaitAsync(Wait).ConfigureAwait(false);
        await harness.Server.DisposeAsync().ConfigureAwait(false);
        var created = harness.Time.TimersCreated;
        release.TrySetResult();
        await advancing.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            harness.Time.TimersCreated == created,
            "the callback armed a timer after dispose"
        );
    }

    /// <summary>
    /// The write of <c>AUTHENTICATED</c> fails (the peer aborted the control stream): the run faults, and the session
    /// is marked closing and its timers stopped by the run itself, before any dispose, so no timer is left to fire on a
    /// dead session for the rest of the credential's life.
    /// </summary>
    [Test]
    public async Task OtSes225_AFailedRunLeavesNoExpiryTimerBeforeAnyDispose()
    {
        await using var harness = SessionHarness.Create();
        var run = harness.Server.RunAsync(CancellationToken.None);
        await harness.WriteHelloAsync().ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.HoldServerControlWrites = hold;
        harness.ServerControlWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        await harness.ServerControlWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
        hold.TrySetException(new IOException("the control stream was aborted"));

        var failure = await FailureOfAsync(() => new ValueTask(run.WaitAsync(Wait)))
            .ConfigureAwait(false);
        Expect.That(failure is IOException, $"run ended with {failure?.GetType().Name}");

        var created = harness.Time.TimersCreated;
        harness.Time.Advance(Deadline);
        Expect.That(harness.Time.TimersCreated == created, "a timer armed after the run failed");
        Expect.That(
            harness.Duplex.Server.CloseCode != SessionCloseCode.AuthExpired,
            "an expiry timer closed the dead session"
        );
    }

    /// <summary>
    /// The expiry marked the session closing and its close is still in flight: a stream that arrives now is refused,
    /// not served.
    /// </summary>
    [Test]
    public async Task OtSes225_AStreamThatArrivesWhileTheSessionIsClosingIsRefused()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldServerClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerCloseEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Time.Advance(Deadline);
        await harness.ServerCloseEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WaitPeerResetAsync(stream, StreamResetCode.Refused).ConfigureAwait(false);
        Expect.That(!harness.Handler.Entered.Task.IsCompleted, "the handler ran while closing");
        Expect.That(harness.Server.OpenOperations == 0, $"open {harness.Server.OpenOperations}");
        harness.HoldServerClose.TrySetResult();
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    /// <summary>
    /// OT-SES-223: a stream that arrives while the write of <c>AUTHENTICATED</c> is held is not read and not served.
    /// When the write completes it is served.
    /// </summary>
    [Test]
    public async Task OtSes223_AStreamThatArrivesWhileTheAuthenticatedWriteIsPendingIsNotServedUntilItCompletes()
    {
        await using var harness = SessionHarness.StartReady();
        await HoldAuthenticatedWriteAsync(harness).ConfigureAwait(false);

        var early = await harness.OpenGetAsync().ConfigureAwait(false);
        await Task.Delay(Quiet).ConfigureAwait(false);
        Expect.That(!harness.Handler.Entered.Task.IsCompleted, "the handler ran before the send");
        Expect.That(early.PeerReset is null, $"reset {early.PeerReset?.ToReason()}");

        harness.HoldServerControlWrites!.TrySetResult();
        var authenticated = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"got {authenticated?.Type}"
        );
        var answer = await harness.ReadStreamAsync(early).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(answer is { Type: FrameType.Message }, $"got {answer?.Type}");
        var end = await harness.ReadStreamAsync(early).WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
        Expect.That(harness.Handler.EnteredCount == 1, "the handler did not run once");
    }

    /// <summary>
    /// A stream whose <c>AUTHENTICATED</c> write is still held when its 10 s for the <c>OPEN</c> run out was never read:
    /// it is reset <c>refused</c>, so the call can be repeated (OT-SES-502).
    /// </summary>
    [Test]
    public async Task OtSes223_AStreamWaitingForAHeldAuthenticatedWriteIsRefusedWhenItsOpenBudgetEnds()
    {
        await using var harness = SessionHarness.StartReady();
        await HoldAuthenticatedWriteAsync(harness).ConfigureAwait(false);
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Server.OnOpenDeadlineArmed = () => armed.TrySetResult();

        var early = await harness.OpenGetAsync().ConfigureAwait(false);
        await armed.Task.WaitAsync(Wait).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.OpenTimeoutSeconds));

        await harness.WaitPeerResetAsync(early, StreamResetCode.Refused).ConfigureAwait(false);
        Expect.That(!harness.Handler.Entered.Task.IsCompleted, "the handler ran before the send");
    }

    private static async Task HoldAuthenticatedWriteAsync(SessionHarness harness)
    {
        await harness.WriteHelloAsync().ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().WaitAsync(Wait).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        harness.HoldServerControlWrites = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerControlWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        await harness.ServerControlWriteEntered.Task.WaitAsync(Wait).ConfigureAwait(false);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "The test reports whichever exception the run ends with."
    )]
    private static async Task<Exception?> FailureOfAsync(Func<ValueTask> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    /// <summary>The fixture validator for the token <c>capped</c>: it has no expiry, takes 5 s and puts the wall clock back.</summary>
    private sealed class StepBackValidator(TimeSpan elapsed, TimeSpan step) : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();

        internal ManualTimeProvider? Clock { get; set; }

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            if (token != "capped")
            {
                return _inner.ValidateAsync(token, now, cancellationToken);
            }

            Clock!.Advance(elapsed);
            Clock.StepWallClock(step);
            return new ValueTask<CredentialValidation>(
                CredentialValidation.Accept(
                    new SessionPrincipal("s1", FixtureValidator.ISSUER, ["member"], now),
                    expiry: null
                )
            );
        }
    }
}
