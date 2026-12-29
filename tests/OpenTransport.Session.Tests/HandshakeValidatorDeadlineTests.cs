// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The handshake credential validation leaves the control loop at the 10 s budget even when the application's
/// <c>ValidateAsync</c> blocks its caller before it returns a task (OpenTransport.NET-archive#124). The validator is called off the control
/// loop, like the refresh validation of OT-SES-261, so its blocking holds a thread-pool thread and nothing else.
/// </summary>
internal sealed class HandshakeValidatorDeadlineTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    private const string Secret = "opaque-credential-value";

    private static readonly TimeSpan NearTheDeadline = TimeSpan.FromMilliseconds(9900);

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task HandshakeValidatorBlockingItsCallerClosesInternalErrorAtTheDeadline(
        SessionTransportKind transport
    )
    {
        using var validator = new BlockingCallerValidator();
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        try
        {
            await harness.WriteHelloAsync().ConfigureAwait(false);
            await harness.WriteAuthenticateAsync(Secret).ConfigureAwait(false);
            await validator.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
            harness.Time.Advance(
                TimeSpan.FromMilliseconds(SessionLimits.HandshakeTimeoutSeconds * 1000 - 1)
            );
            Expect.That(harness.Server.CloseCode is null, "closed before the handshake budget");
            harness.Time.Advance(TimeSpan.FromMilliseconds(1));
            await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
            ExpectCloseReasonIsTheCodeName(harness);

            validator.Unblock();
            await validator.Finished.Task.WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(harness.Server.Principal is null, "a late accept was applied");
            Expect.That(!harness.Server.IsReady, "the session became ready after the deadline");
            await ExpectOnlyTheServerHelloAsync(harness).ConfigureAwait(false);
        }
        finally
        {
            validator.Unblock();
        }
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task HandshakeValidatorThrowingBeforeItReturnsATaskClosesInternalError(
        SessionTransportKind transport
    )
    {
        var validator = new ThrowingCallerValidator();
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync(Secret).ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
        ExpectCloseReasonIsTheCodeName(harness);
        Expect.That(harness.Server.Principal is null, "the throw was applied");
        Expect.That(!harness.Server.IsReady, "the session became ready after a throw");
        await ExpectOnlyTheServerHelloAsync(harness).ConfigureAwait(false);
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task HandshakeValidatorAnsweringInsideTheBudgetIsUnchanged(
        SessionTransportKind transport
    )
    {
        await using var harness = SessionHarness.StartReady(transport: transport);
        var authenticated = await harness.HandshakeAsync().ConfigureAwait(false);
        var body = harness.ReadAuthenticated(authenticated);
        Expect.That(body.ExpiresInMicroseconds == 300_000_000, $"{body.ExpiresInMicroseconds}");
        Expect.That(harness.Server.Principal is { Subject: "s1" }, "subject");
        Expect.That(harness.Server.IsReady, "not ready");
        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.HandshakeTimeoutSeconds + 1));
        Expect.That(harness.Server.CloseCode is null, "the finished handshake closed the session");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task HandshakeValidatorRefusalInsideTheBudgetIsStill401ThenUnauthenticated(
        SessionTransportKind transport
    )
    {
        await using var harness = SessionHarness.StartReady(transport: transport);
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("refused").ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var problem = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        await harness.WaitClosedAsync(SessionCloseCode.Unauthenticated).ConfigureAwait(false);
        Expect.That(harness.Server.Principal is null, "a refusal set the principal");
    }

    /// <summary>
    /// OT-SES-227: a validator that answers 9,900 ms after the session was established (the harness sends
    /// <c>AUTHENTICATE</c> at once) is inside the handshake budget of 10 s, so the server judges its answer: <c>AUTHENTICATED</c>, not the close of a validation that missed its deadline.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes227_AValidatorThatAcceptsNearTheDeadlineIsServed(
        SessionTransportKind transport
    )
    {
        var validator = new DelayedValidator(NearTheDeadline);
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        validator.Clock = harness.Time;
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        await validator.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
        harness.Time.Advance(NearTheDeadline);

        var hello = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var authenticated = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            authenticated is { Type: FrameType.Authenticated },
            $"got {authenticated?.Type}"
        );
        Expect.That(harness.Server.IsReady, "not ready");
        Expect.That(harness.Server.CloseCode is null, "the session closed");
    }

    /// <summary>
    /// OT-SES-227: a refusal that arrives 9,900 ms after the session was established is judged as OT-SES-221 requires, a
    /// <c>PROBLEM</c> 401 and the close <c>unauthenticated</c>, not <c>internal-error</c> with no <c>PROBLEM</c>.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task OtSes227_AValidatorThatRefusesNearTheDeadlineIs401ThenUnauthenticated(
        SessionTransportKind transport
    )
    {
        var validator = new DelayedValidator(NearTheDeadline);
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            validator: validator
        );
        validator.Clock = harness.Time;
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("refused").ConfigureAwait(false);
        await validator.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
        harness.Time.Advance(NearTheDeadline);

        var hello = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        var problem = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        await harness.WaitClosedAsync(SessionCloseCode.Unauthenticated).ConfigureAwait(false);
    }

    /// <summary>The transport takes the code and writes the code's name as the reason (OT-SES-240).</summary>
    private static void ExpectCloseReasonIsTheCodeName(SessionHarness harness)
    {
        var reason = harness.Duplex.Server.CloseCode?.ToReason();
        Expect.That(reason == "internal-error", $"close reason {reason ?? "null"}");
    }

    /// <summary>The close is the only answer: after the server <c>HELLO</c> no <c>PROBLEM</c> or other frame follows.</summary>
    private static async Task ExpectOnlyTheServerHelloAsync(SessionHarness harness)
    {
        var hello = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"expected HELLO, got {hello?.Type}");
        var next = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(next is null, $"the close was preceded by {next?.Type}");
    }

    /// <summary>
    /// Blocks the calling thread inside <c>ValidateAsync</c>, before any task exists, until released, then accepts.
    /// </summary>
    private sealed class BlockingCallerValidator : ICredentialValidator, IDisposable
    {
        private readonly FixtureValidator _inner = new();
        private readonly ManualResetEventSlim _release = new(false);

        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Finished { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Unblock() => _release.Set();

        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            Entered.TrySetResult();
            try
            {
                // The validator under test ignores its token: only the release ends the wait.
                _release.Wait(CancellationToken.None);
                return _inner.ValidateAsync("member", now, cancellationToken);
            }
            finally
            {
                Finished.TrySetResult();
            }
        }

        public void Dispose() => _release.Dispose();
    }

    /// <summary>Throws before it returns a task, with the token in the text.</summary>
    private sealed class ThrowingCallerValidator : ICredentialValidator
    {
        public ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("validator failed for " + token);
    }

    /// <summary>Waits <c>delay</c> on the test clock, then answers as the fixture validator does.</summary>
    private sealed class DelayedValidator(TimeSpan delay) : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();

        internal TimeProvider? Clock { get; set; }

        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            // The timer exists before the test advances the clock.
            var wait = Task.Delay(delay, Clock!, cancellationToken);
            Entered.TrySetResult();
            await wait.ConfigureAwait(false);
            return await _inner.ValidateAsync(token, now, cancellationToken).ConfigureAwait(false);
        }
    }
}
