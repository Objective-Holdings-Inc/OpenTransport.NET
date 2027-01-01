// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class HandshakeTests
{
    [Test]
    public async Task OtSes200_FirstControlFrameMustBeHello()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes211_ServerAnswersHelloBeforeAuthenticate()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteHelloAsync().ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        Expect.That(!harness.Server.IsReady, "ready before AUTHENTICATE");
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        var authenticated = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"got {authenticated?.Type}"
        );
        Expect.That(harness.Server.IsReady, "not ready");
    }

    [Test]
    public async Task OtSes111_202_MalformedHelloVersionClosesWithoutAnswering()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteHelloAsync("2.01").ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
        Expect.That(!harness.Server.IsReady, "ready after malformed HELLO");
    }

    [Test]
    public async Task OtSes210_VersionMismatchAnswersHelloThenCloses()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteHelloAsync("3.0").ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        await harness.WaitClosedAsync(SessionCloseCode.VersionMismatch).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes210_SameMajorDifferentMinorIsAccepted()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteHelloAsync("2.0").ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var authenticated = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"got {authenticated?.Type}"
        );
        Expect.That(harness.Server.IsReady, "not ready");
    }

    [Test]
    public async Task OtSes221_RefusedTokenIs401ThenUnauthenticatedClose()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("refused").ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401, $"{body.Status}");
        Expect.That(body.Title == "unauthenticated", body.Title);
        await harness.WaitClosedAsync(SessionCloseCode.Unauthenticated).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes221_AuthenticatedExpiresInIsThreeHundredSeconds()
    {
        await using var harness = SessionHarness.StartReady();
        var authenticated = await harness.HandshakeAsync().ConfigureAwait(false);
        var body = harness.ReadAuthenticated(authenticated);
        Expect.That(body.ExpiresInMicroseconds == 300_000_000, $"{body.ExpiresInMicroseconds}");
        Expect.That(harness.Server.Principal is { Subject: "s1" }, "subject");
    }

    [Test]
    public async Task OtSes224_TokenWithoutExpiryGetsTheCap()
    {
        await using var harness = SessionHarness.StartReady();
        var authenticated = await harness.HandshakeAsync("member-no-expiry").ConfigureAwait(false);
        var body = harness.ReadAuthenticated(authenticated);
        Expect.That(body.ExpiresInMicroseconds == 3_600_000_000, $"{body.ExpiresInMicroseconds}");
    }

    /// <summary>
    /// A token's <c>expiresIn</c> is the remaining lifetime of its credential (OT-SES-221, OT-SES-224), so for a token
    /// without an expiry it is the cap less the time between the server's acceptance and the send, never more than the
    /// cap. Only the anonymous session carries exactly the cap (OT-SES-226, <c>AnonymousSessionTests</c>). The validator
    /// moves the clock five seconds, after the server read it and before it sends.
    /// </summary>
    [Test]
    public async Task OtSes224_TokenWithoutExpiryExpiresInIsTheRemainingTimeOfTheCap()
    {
        var validator = new ClockMovingValidator(TimeSpan.FromSeconds(5));
        await using var harness = SessionHarness.StartReady(validator: validator);
        validator.Clock = harness.Time;
        var authenticated = await harness.HandshakeAsync("member-no-expiry").ConfigureAwait(false);
        var body = harness.ReadAuthenticated(authenticated);
        Expect.That(body.ExpiresInMicroseconds == 3_595_000_000, $"{body.ExpiresInMicroseconds}");
        Expect.That(
            harness.Server.Expiry == SessionHarness.Start.AddHours(1),
            $"expiry {harness.Server.Expiry}"
        );
    }

    [Test]
    public void OtSes225_ExpiryGraceAboveThirtySecondsThrows()
    {
        Expect.Throws<ArgumentOutOfRangeException>(static () =>
            new SessionOptions { ExpiryGrace = TimeSpan.FromSeconds(31) }.Validate()
        );
    }

    [Test]
    public void OtSes259_RejudgeDeadlineMustBeGreaterThanZero()
    {
        Expect.Throws<ArgumentOutOfRangeException>(static () =>
            new SessionOptions { RejudgeDeadline = TimeSpan.Zero }.Validate()
        );
        Expect.Throws<ArgumentOutOfRangeException>(static () =>
            new SessionOptions { RejudgeDeadline = TimeSpan.FromSeconds(-1) }.Validate()
        );
    }

    [Test]
    public void OtSes259_RejudgeDeadlineAboveThirtySecondsThrows()
    {
        Expect.Throws<ArgumentOutOfRangeException>(static () =>
            new SessionOptions { RejudgeDeadline = TimeSpan.FromSeconds(31) }.Validate()
        );
    }

    [Test]
    public void OtSes259_RejudgeDeadlineMaxValueThrowsBeforeServe()
    {
        Expect.Throws<ArgumentOutOfRangeException>(static () =>
            new SessionOptions { RejudgeDeadline = TimeSpan.MaxValue }.Validate()
        );
    }

    [Test]
    public void OtSes259_RejudgeDeadlineAtCeilingAndAboveZeroIsAccepted()
    {
        new SessionOptions { RejudgeDeadline = TimeSpan.FromSeconds(30) }.Validate();
        new SessionOptions { RejudgeDeadline = TimeSpan.FromMilliseconds(1) }.Validate();
    }

    [Test]
    public void OtSes261_RefreshValidationDeadlineDefaultsToTenSeconds()
    {
        Expect.That(
            new SessionOptions().RefreshValidationDeadline == TimeSpan.FromSeconds(10),
            "unset refreshValidationDeadline is not 10 s"
        );
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(31_000)]
    [Arguments(30_001)]
    public void OtSes261_RefreshValidationDeadlineOutsideTheRangeIsRefused(int milliseconds)
    {
        var deadline = TimeSpan.FromMilliseconds(milliseconds);
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            new SessionOptions { RefreshValidationDeadline = deadline }.Validate()
        );
        Expect.Throws<ArgumentOutOfRangeException>(() =>
            SessionHarness.Create(refreshValidationDeadline: deadline)
        );
    }

    [Test]
    public void OtSes261_RefreshValidationDeadlineMaxValueIsRefused()
    {
        Expect.Throws<ArgumentOutOfRangeException>(static () =>
            new SessionOptions { RefreshValidationDeadline = TimeSpan.MaxValue }.Validate()
        );
    }

    [Test]
    public void OtSes261_RefreshValidationDeadlineAtTheBoundsIsAccepted()
    {
        new SessionOptions { RefreshValidationDeadline = TimeSpan.FromSeconds(30) }.Validate();
        new SessionOptions { RefreshValidationDeadline = TimeSpan.FromMilliseconds(1) }.Validate();
    }

    [Test]
    public async Task OtSes222_HandshakeTimeoutAfterTenSeconds()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteHelloAsync().ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WaitClosedAsync(SessionCloseCode.HandshakeTimeout).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes222_SecondAuthenticateIsFrameOrder()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("admin").ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes223_StreamBeforeReadyIsResetRefused()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = SessionHarness.Create(holdAuthentication: hold.Task);
        harness.Server.Start();
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WaitPeerResetAsync(stream, StreamResetCode.Refused).ConfigureAwait(false);
        Expect.That(!harness.Handler.Entered.Task.IsCompleted, "handler ran before ready");
        hold.TrySetResult();
        var authenticated = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"got {authenticated?.Type}"
        );
    }

    [Test]
    public async Task OtSes020_DatagramClosesProtocolViolation()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        await harness
            .Duplex.Client.SendDatagramAsync(new byte[] { 1 }, CancellationToken.None)
            .ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes200_HelloOnOperationStreamClosesSession()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .Duplex.Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await stream
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Hello,
                    harness.Duplex.Client.Codec,
                    (c, o) => ProtocolCodec.WriteHello(c, o, new Hello("2.1"))
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_SessionClosesAuthExpiredAtExpiryPlusGrace()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(305));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    /// <summary>
    /// A peer that never lets the <c>AUTHENTICATED</c> write finish (no flow-control credit) must not get a session that
    /// outlives its credential: the expiry timer runs from the moment the session is ready, not from the end of that
    /// write.
    /// </summary>
    [Test]
    public async Task OtSes225_ASessionWhoseAuthenticatedWriteNeverFinishesStillClosesAuthExpired()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteHelloAsync().ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        harness.HoldServerControlWrites = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerControlWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        await harness
            .ServerControlWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(harness.Server.IsReady, "server is not ready");
        harness.Time.Advance(TimeSpan.FromSeconds(305));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_RevokeClosesAuthExpiredAtOnce()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        await harness.Server.RevokeAsync(CancellationToken.None).ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes201_ControlStreamEndIsProtocolViolation()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        await harness
            .Duplex.Client.Control.FinishAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes201_ControlStreamEndDuringHandshakeIsProtocolViolation()
    {
        await using var harness = SessionHarness.StartReady();
        await harness
            .Duplex.Client.Control.FinishAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes201_ControlStreamEndAfterHelloIsProtocolViolation()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.WriteHelloAsync().ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        await harness
            .Duplex.Client.Control.FinishAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes104_UnknownControlFrameClosesSession()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        await harness
            .WriteControlFrameAsync(new SessionFrame((FrameType)0x07, ReadOnlyMemory<byte>.Empty))
            .ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes230_DrainRefusesNewStreamsThenClosesGoingAway()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Handler.Holds["v1/items/watch/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var watch = await harness
            .OpenOperationAsync(
                "v1/items/watch/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var drain = harness.Server.DrainAsync(CancellationToken.None).AsTask();
        var drainFrame = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(drainFrame is { Type: FrameType.Drain }, $"got {drainFrame?.Type}");
        var late = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WaitPeerResetAsync(late, StreamResetCode.Refused).ConfigureAwait(false);
        harness.Handler.Holds["v1/items/watch/{id}"].TrySetResult();
        var message = await harness.ReadStreamAsync(watch).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        await drain.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.GoingAway).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes951_TheNinetyNinthOperationStreamIsResetRefused()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Handler.Holds["v1/items/watch/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        for (var i = 0; i < SessionLimits.OperationStreams; i++)
        {
            await harness
                .OpenOperationAsync(
                    "v1/items/watch/{id}",
                    new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
                )
                .ConfigureAwait(false);
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (
            harness.Server.OpenOperations != SessionLimits.OperationStreams
            && DateTime.UtcNow < deadline
        )
        {
            await Task.Yield();
        }

        Expect.That(
            harness.Server.OpenOperations == SessionLimits.OperationStreams,
            $"open {harness.Server.OpenOperations}"
        );
        var extra = await harness
            .OpenOperationAsync(
                "v1/items/watch/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.WaitPeerResetAsync(extra, StreamResetCode.Refused).ConfigureAwait(false);
        Expect.That(
            harness.Server.OpenOperations == SessionLimits.OperationStreams,
            $"open after extra {harness.Server.OpenOperations}"
        );
    }

    [Test]
    public async Task OtSes230_DrainRefusesANewStreamBeforeTheDrainFrameIsWritten()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.HoldServerControlWrites = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerControlWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var drain = harness.Server.DrainAsync(CancellationToken.None).AsTask();
        await harness
            .ServerControlWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(harness.Server.OpenOperations == 0, $"open {harness.Server.OpenOperations}");
        var late = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WaitPeerResetAsync(late, StreamResetCode.Refused).ConfigureAwait(false);
        Expect.That(
            harness.Server.OpenOperations == 0,
            $"open after late {harness.Server.OpenOperations}"
        );
        harness.HoldServerControlWrites.TrySetResult();
        var drainFrame = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(drainFrame is { Type: FrameType.Drain }, $"got {drainFrame?.Type}");
        await drain.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.GoingAway).ConfigureAwait(false);
    }

    /// <summary>
    /// OT-SES-202/221: after AUTHENTICATE is accepted (handshake timer disposed) a held server HELLO
    /// write that aborts must close <c>ProtocolViolation</c>, never <c>HandshakeTimeout</c>.
    /// </summary>
    [Test]
    public async Task PostAuthenticateControlFin_ClosesProtocolViolationNotHandshakeTimeout()
    {
        var wait = TimeSpan.FromSeconds(2);
        await using var harness = SessionHarness.Create();
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;
        var becameReady = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.Server.OnBecameReady = () => becameReady.TrySetResult();
        harness.Server.Start();

        var handshake = harness.HandshakeAsync();
        await writeEntered.Task.WaitAsync(wait).ConfigureAwait(false);
        await becameReady.Task.WaitAsync(wait).ConfigureAwait(false);
        Expect.That(
            harness.Server.CloseCode is null && harness.Duplex.Server.CloseCode is null,
            "session closed before the held HELLO abort"
        );
        write.TrySetCanceled();
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
        Expect.That(
            harness.Server.CloseCode != SessionCloseCode.HandshakeTimeout,
            "post-AUTHENTICATE HELLO abort must not close HandshakeTimeout"
        );
        try
        {
            await handshake.WaitAsync(wait).ConfigureAwait(false);
        }
        catch (SessionClosedException)
        {
            // Handshake ends with the protocol-violation close.
        }
        catch (OperationCanceledException)
        {
            // Held HELLO write was cancelled.
        }
        catch (InvalidOperationException)
        {
            // Control read returns empty after the close.
        }
    }

    /// <summary>The fixture validator, which moves the clock the server reads after it was asked and before it answers.</summary>
    private sealed class ClockMovingValidator(TimeSpan step) : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();

        internal ManualTimeProvider? Clock { get; set; }

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            Clock!.Advance(step);
            return _inner.ValidateAsync(token, now, cancellationToken);
        }
    }
}
