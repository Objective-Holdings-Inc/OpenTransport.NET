// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-224: the expiry is the token's own, never stretched by a validator's clock tolerance, and <c>expiresIn</c> is
/// the remaining lifetime at the moment the server sends the frame, always greater than zero (OT-SES-111).
/// </summary>
internal sealed class ExactExpiryTests
{
    // refresh.json::refresh-expired-in-tolerance, refresh.json::refresh-zero-lifetime
    [Test]
    [Arguments(SessionTransportKind.WebTransport, "member-expired-in-tolerance")]
    [Arguments(SessionTransportKind.WebSocket, "member-expired-in-tolerance")]
    [Arguments(SessionTransportKind.WebTransport, "member-zero-lifetime")]
    [Arguments(SessionTransportKind.WebSocket, "member-zero-lifetime")]
    public async Task OtSes224_ARefreshWithNoLifetimeLeftIs401(
        SessionTransportKind transport,
        string token
    )
    {
        await using var harness = SessionHarness.StartReady(transport: transport);
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync(token).ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    // refresh.json::authenticate-expired-in-tolerance, refresh.json::authenticate-zero-lifetime
    [Test]
    [Arguments(SessionTransportKind.WebTransport, "member-expired-in-tolerance")]
    [Arguments(SessionTransportKind.WebSocket, "member-expired-in-tolerance")]
    [Arguments(SessionTransportKind.WebTransport, "member-zero-lifetime")]
    [Arguments(SessionTransportKind.WebSocket, "member-zero-lifetime")]
    public async Task OtSes224_AnAuthenticateWithNoLifetimeLeftIs401ThenUnauthenticatedClose(
        SessionTransportKind transport,
        string token
    )
    {
        await using var harness = SessionHarness.StartReady(transport: transport);
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync(token).ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        await harness.WaitClosedAsync(SessionCloseCode.Unauthenticated).ConfigureAwait(false);
        Expect.That(!harness.Server.IsReady, "a token with no lifetime left made a ready session");
    }

    [Test]
    public void OtSes224_ALifetimeOfLessThanOneMicrosecondIsNotALifetime()
    {
        var now = SessionHarness.Start;
        Expect.That(
            !CredentialExpiry.IsLaterThan(now, now),
            "an expiry at the moment of judgment is a lifetime"
        );
        Expect.That(
            !CredentialExpiry.IsLaterThan(now.AddTicks(TimeSpan.TicksPerMicrosecond - 1), now),
            "an expiry under a microsecond away is a lifetime, but it encodes as 0"
        );
        Expect.That(
            CredentialExpiry.IsLaterThan(now.AddTicks(TimeSpan.TicksPerMicrosecond), now),
            "an expiry one microsecond away is not a lifetime"
        );
        Expect.That(
            CredentialExpiry.ExpiresInMicroseconds(now.AddTicks(TimeSpan.TicksPerMicrosecond), now)
                == 1,
            "one microsecond"
        );
    }

    /// <summary>
    /// The validator spends part of the interval: <c>expiresIn</c> counts from the send, not from the receipt of
    /// <c>REFRESH</c> (OT-SES-224).
    /// </summary>
    [Test]
    public async Task OtSes224_ARefreshedCountsTheLifetimeFromTheSend()
    {
        var validator = new SpendingValidator(
            TimeSpan.FromSeconds(300),
            TimeSpan.FromSeconds(300),
            TimeSpan.FromSeconds(7)
        );
        await using var harness = SessionHarness.StartReady(validator: validator);
        validator.Time = harness.Time;
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var body = harness.ReadRefreshed(refreshed!);
        Expect.That(body.ExpiresInMicroseconds == 293_000_000, $"{body.ExpiresInMicroseconds}");
    }

    /// <summary>
    /// A token that has less than a microsecond left when the frame is sent is refused: <c>REFRESHED</c> never
    /// carries an <c>expiresIn</c> of zero, which the client closes <c>protocol-violation</c> for (OT-SES-111).
    /// </summary>
    [Test]
    public async Task OtSes224_ARefreshWithLessThanAMicrosecondLeftAtTheSendIs401()
    {
        // The session ends at 20 s and its grace at 25 s. The refresh arrives at 1 s and gets 24 s, so its expiry is
        // later than the session's, and the validator spends all of them but 5 ticks, before the grace and the 30 s
        // deadline end.
        var validator = new SpendingValidator(
            TimeSpan.FromSeconds(20),
            TimeSpan.FromSeconds(24),
            TimeSpan.FromSeconds(24) - TimeSpan.FromTicks(5)
        );
        await using var harness = SessionHarness.StartReady(
            validator: validator,
            refreshValidationDeadline: TimeSpan.FromSeconds(30)
        );
        validator.Time = harness.Time;
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    /// <summary>
    /// OT-SES-224: when the untaken server <c>HELLO</c> write is held past the credential's lifetime, the remaining
    /// lifetime is judged only after that write finishes, so the answer is 401 and not a stale <c>expiresIn</c>.
    /// </summary>
    [Test]
    public async Task OtSes224_AuthenticateThatExpiresWhileHelloWriteIsHeldIs401()
    {
        var wait = TimeSpan.FromSeconds(2);
        var validator = new FixedLifetimeValidator(TimeSpan.FromSeconds(5));
        await using var harness = SessionHarness.StartReady(validator: validator);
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

        await harness.WriteHelloAsync().ConfigureAwait(false);
        await writeEntered.Task.WaitAsync(wait).ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        await becameReady.Task.WaitAsync(wait).ConfigureAwait(false);

        // Past the 5 s credential, still under the 10 s handshake deadline for the answering HELLO.
        harness.Time.Advance(TimeSpan.FromSeconds(6));
        write.TrySetResult();

        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        await harness.WaitClosedAsync(SessionCloseCode.Unauthenticated).ConfigureAwait(false);
        Expect.That(!harness.Server.IsReady, "an expired credential made a ready session");
    }

    /// <summary>
    /// Accepts the handshake token for <c>s1</c> with <paramref name="handshakeLifetime"/> to live; a refresh token gets <paramref name="lifetime"/>
    /// from the <c>now</c> it was given, and the test clock then moves by <paramref name="spend"/> before the answer
    /// returns, as a validator that calls an identity provider takes time.
    /// </summary>
    private sealed class SpendingValidator(
        TimeSpan handshakeLifetime,
        TimeSpan lifetime,
        TimeSpan spend
    ) : ICredentialValidator
    {
        private int _calls;

        internal ManualTimeProvider? Time { get; set; }

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            _ = token;
            _ = cancellationToken;
            var principal = new SessionPrincipal("s1", FixtureValidator.ISSUER, ["member"], now);
            var handshake = Interlocked.Increment(ref _calls) == 1;
            if (!handshake)
            {
                Time!.Advance(spend);
            }

            return new ValueTask<CredentialValidation>(
                CredentialValidation.Accept(
                    principal,
                    now + (handshake ? handshakeLifetime : lifetime)
                )
            );
        }
    }

    /// <summary>Accepts every token with a fixed remaining lifetime from the validator's <c>now</c>.</summary>
    private sealed class FixedLifetimeValidator(TimeSpan lifetime) : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            _ = token;
            _ = cancellationToken;
            var principal = new SessionPrincipal("s1", FixtureValidator.ISSUER, ["member"], now);
            return new ValueTask<CredentialValidation>(
                CredentialValidation.Accept(principal, now + lifetime)
            );
        }
    }
}
