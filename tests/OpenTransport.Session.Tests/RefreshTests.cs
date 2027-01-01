// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class RefuseRefreshPolicy : IRefreshPolicy
{
    public bool Accept(SessionPrincipal previous, SessionPrincipal incoming)
    {
        _ = previous;
        _ = incoming;
        return false;
    }
}

/// <summary>
/// A static opaque secret: one token, one principal, no <c>exp</c> and no <c>iat</c>. The server's maximum
/// credential lifetime supplies each expiry (OT-SES-224).
/// </summary>
internal sealed class StaticSecretValidator : ICredentialValidator
{
    internal const string Secret = "static-opaque-secret";

    public ValueTask<CredentialValidation> ValidateAsync(
        string token,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        _ = now;
        _ = cancellationToken;
        return new ValueTask<CredentialValidation>(
            string.Equals(token, Secret, StringComparison.Ordinal)
                ? CredentialValidation.Accept(
                    new SessionPrincipal("operator", "https://issuer.example", ["manager"], null),
                    null
                )
                : CredentialValidation.Refused
        );
    }
}

internal sealed class RefreshTests
{
    /// <summary>
    /// The server accepts a REFRESH that carries the very token the session authenticated with, and the same token
    /// again after that, when the validator reports no expiry and no <c>iat</c> and the maximum credential lifetime
    /// is one hour: each expiry is the cap from the moment of acceptance, so it is later than the one before
    /// (OT-SES-224, OT-SES-252 checks 1 to 5). A refused same-token REFRESH here would be a 409 or a 403. That the
    /// client sends no token twice (OT-SES-258) is a client rule, tested in <c>SignalRParityTests</c>.
    /// </summary>
    [Test]
    public async Task OtSes252_AStaticOpaqueTokenIsRefreshedUnderTheOneHourCap()
    {
        await using var harness = SessionHarness.StartReady(validator: new StaticSecretValidator());
        var authenticated = await harness
            .HandshakeAsync(StaticSecretValidator.Secret)
            .ConfigureAwait(false);
        var hour = (long)TimeSpan.FromHours(1).TotalMicroseconds;
        Expect.That(
            harness.ReadAuthenticated(authenticated).ExpiresInMicroseconds == hour,
            "authenticated expiresIn"
        );
        for (var round = 1; round <= 2; round++)
        {
            harness.Time.Advance(TimeSpan.FromMinutes(30));
            await harness.WriteRefreshAsync(StaticSecretValidator.Secret).ConfigureAwait(false);
            var answer = await harness.ReadControlAsync().ConfigureAwait(false);
            Expect.That(answer is { Type: FrameType.Refreshed }, $"round {round}: {answer?.Type}");
            Expect.That(
                harness.ReadRefreshed(answer!).ExpiresInMicroseconds == hour,
                $"round {round}: expiresIn"
            );
            Expect.That(
                harness.Server.Expiry == SessionHarness.Start.AddMinutes(30 * round).AddHours(1),
                $"round {round}: expiry {harness.Server.Expiry}"
            );
        }

        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    [Test]
    public async Task OtSes252_AcceptedRefreshAnswersRefreshed()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var body = harness.ReadRefreshed(refreshed!);
        Expect.That(body.ExpiresInMicroseconds == 300_000_000, $"{body.ExpiresInMicroseconds}");
        Expect.That(harness.Server.Principal is { Subject: "s1" }, "subject");
    }

    [Test]
    public async Task OtSes252_TooSoonIs429()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var first = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Refreshed }, $"got {first?.Type}");
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 429 && body.Title == "too-many-calls", body.Title);
        harness.Time.Advance(TimeSpan.FromSeconds(5));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var second = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(second is { Type: FrameType.Refreshed }, $"got {second?.Type}");
    }

    [Test]
    public async Task OtSes252_ExpiredTokenIs401()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-expired").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 401 && body.Title == "unauthenticated", body.Title);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    [Test]
    public async Task OtSes252_254_OtherSubjectClosesSubjectChanged()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("admin").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "subject-changed", body.Title);
        await harness.WaitClosedAsync(SessionCloseCode.SubjectChanged).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes252_OtherIssuerIsAnotherSubject()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        await harness.WriteRefreshAsync("member-other-issuer").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "subject-changed", body.Title);
        await harness.WaitClosedAsync(SessionCloseCode.SubjectChanged).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes252_StaleCredentialIs409AndSessionContinues()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-stale").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 409 && body.Title == "stale-credential", body.Title);
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var message = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    [Test]
    public async Task OtSes252_PolicyRefuseIs403AndSessionContinues()
    {
        await using var harness = SessionHarness.StartReady(new RefuseRefreshPolicy());
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    [Test]
    public async Task OtSes252_OldIatIsForbidden()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-old-iat").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    [Test]
    public async Task OtSes256_EleventhRefreshInSixtySecondsClosesOverloaded()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var first = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(first is { Type: FrameType.Refreshed }, $"got {first?.Type}");
        for (var i = 0; i < 9; i++)
        {
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            var problem = await harness.ReadControlAsync().ConfigureAwait(false);
            Expect.That(problem is { Type: FrameType.Problem }, $"n={i} {problem?.Type}");
            var body = harness.ReadProblem(problem!);
            Expect.That(body.Title == "too-many-calls", $"n={i} {body.Title}");
        }

        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes258_ReplayedTokenIsStale()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-replay").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-replay").ConfigureAwait(false);
        var problem = await harness.ReadControlAsync().ConfigureAwait(false);
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 409 && body.Title == "stale-credential", body.Title);
    }

    [Test]
    public async Task OtSes250_RefreshBeforeReadyIsProtocolViolation()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = SessionHarness.Create(holdAuthentication: hold.Task);
        harness.Server.Start();
        await harness.WriteHelloAsync().ConfigureAwait(false);
        await harness.WriteAuthenticateAsync("member").ConfigureAwait(false);
        var hello = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(hello is { Type: FrameType.Hello }, $"got {hello?.Type}");
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.ProtocolViolation).ConfigureAwait(false);
        hold.TrySetResult();
    }

    [Test]
    public async Task OtSes253_UnaryKeepsThePrincipalAtOpen()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Handler.Holds["v1/items/get/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        var opened = harness.Handler.LastPrincipal;
        Expect.That(opened is { Subject: "s1" }, "open principal");
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        harness.Handler.Holds["v1/items/get/{id}"].TrySetResult();
        var message = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        Expect.That(
            ReferenceEquals(harness.Handler.LastPrincipal, opened),
            "unary principal replaced"
        );
    }

    [Test]
    public async Task OtSes253_DemoteEndsALongLivedStream()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var stream = await harness
            .OpenOperationAsync(
                "v1/boards/open/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        harness.Handler.Holds["v1/boards/open/{id}"].TrySetCanceled();
    }

    [Test]
    public async Task OtSes253_DemoteCancelsTheHandlerThenWritesProblem()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(
                "v1/boards/open/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        await harness
            .Handler.HandleReturned.Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(
            !harness.Handler.Holds["v1/boards/open/{id}"].Task.IsCompleted,
            "handler ran after PROBLEM without being cancelled"
        );
        Expect.That(harness.Server.CloseCode is null, "session closed");
    }

    [Test]
    public async Task OtSes260_ThrowingHookStillRejudgesThenClosesInternalError()
    {
        await using var harness = SessionHarness.StartReady(onCredentialRefreshed: static _ =>
            throw new InvalidOperationException("hook failed")
        );
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(
                "v1/boards/open/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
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

    [Test]
    public async Task OtSes253_PromoteAppliesToLaterCalls()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var forbidden = await harness.OpenOperationAsync("v1/alerts/raise").ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(forbidden).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        harness.Time.Advance(TimeSpan.FromSeconds(60));
        await harness.WriteRefreshAsync("member-promoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var allowed = await harness.OpenOperationAsync("v1/alerts/raise").ConfigureAwait(false);
        var end = await harness.ReadStreamAsync(allowed).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    [Test]
    public async Task OtSes224_225_RefreshWithinGraceIsAccepted()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(303));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var body = harness.ReadRefreshed(refreshed!);
        Expect.That(body.ExpiresInMicroseconds == 300_000_000, $"{body.ExpiresInMicroseconds}");
    }

    [Test]
    public async Task OtSes225_AcceptedRefreshIsNotClosedByTheOldExpiryTimer()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(303));
        harness.HoldServerControlWrites = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerControlWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await harness
            .ServerControlWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        harness.Time.Advance(TimeSpan.FromSeconds(2));
        harness.HoldServerControlWrites.TrySetResult();
        var refreshed = await harness
            .ReadControlAsync()
            .WaitAsync(TimeSpan.FromSeconds(2))
            .ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        Expect.That(
            harness.Server.CloseCode is null && harness.Duplex.Server.CloseCode is null,
            $"closed {harness.Server.CloseCode?.ToReason() ?? "null"}"
        );
        harness.Time.Advance(TimeSpan.FromSeconds(303));
        await harness.WaitClosedAsync(SessionCloseCode.AuthExpired).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes253_FinishedStreamsLeaveTheLiveSet()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        for (var i = 0; i < 20; i++)
        {
            var stream = await harness.OpenGetAsync().ConfigureAwait(false);
            await harness.WriteEndAsync(stream).ConfigureAwait(false);
            var message = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
            Expect.That(message is { Type: FrameType.Message }, $"n={i} {message?.Type}");
            var end = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
            Expect.That(end is { Type: FrameType.End }, $"n={i} {end?.Type}");
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (harness.Handler.CompletedCalls < 20 && DateTime.UtcNow < deadline)
        {
            await Task.Yield();
        }

        Expect.That(
            harness.Handler.CompletedCalls == 20,
            $"completed {harness.Handler.CompletedCalls}"
        );
        deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (harness.Server.LiveCount != 0 && DateTime.UtcNow < deadline)
        {
            await Task.Yield();
        }

        Expect.That(harness.Server.LiveCount == 0, $"live {harness.Server.LiveCount}");
        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        Expect.That(
            harness.Server.LiveCount == 0,
            $"live after refresh {harness.Server.LiveCount}"
        );
    }

    [Test]
    public async Task OtSes253_StalledRefreshedWriteStillRejudgesLiveStreamAndChannel()
    {
        var wait = TimeSpan.FromSeconds(2);
        await using var harness = SessionHarness.StartReady();
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);
        var stream = await harness
            .OpenOperationAsync(
                "v1/boards/open/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(wait).ConfigureAwait(false);

        var channelReady = harness
            .Server.WhenClientChannelReadyAsync("v1/alerts", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        Expect.That(await channelReady.WaitAsync(wait).ConfigureAwait(false), "channel not ready");

        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;
        try
        {
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
            await writeEntered.Task.WaitAsync(wait).ConfigureAwait(false);

            var streamProblem = await harness
                .ReadStreamAsync(stream)
                .WaitAsync(wait)
                .ConfigureAwait(false);
            Expect.That(
                streamProblem is { Type: FrameType.Problem },
                $"stream got {streamProblem?.Type}"
            );
            var streamBody = harness.ReadProblem(streamProblem!);
            Expect.That(
                streamBody.Status == 403 && streamBody.Title == "forbidden",
                streamBody.Title
            );

            var channelProblem = await harness
                .ReadStreamAsync(channel)
                .WaitAsync(wait)
                .ConfigureAwait(false);
            Expect.That(
                channelProblem is { Type: FrameType.Problem },
                $"channel got {channelProblem?.Type}"
            );
            var channelBody = harness.ReadProblem(channelProblem!);
            Expect.That(
                channelBody.Status == 403 && channelBody.Title == "forbidden",
                channelBody.Title
            );

            Expect.That(harness.Server.CloseCode is null, "session closed");
        }
        finally
        {
            write.TrySetResult();
            harness.Handler.Holds["v1/boards/open/{id}"].TrySetCanceled();
        }

        var refreshed = await harness.ReadControlAsync().WaitAsync(wait).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
    }

    [Test]
    public async Task OtSes253_StalledRefreshedWriteStillRunsScopeRefreshHook()
    {
        var wait = TimeSpan.FromSeconds(2);
        var hookEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.Create();
        harness.Server.UseScopeRefresh(
            (_, _) =>
            {
                hookEntered.TrySetResult();
                return ValueTask.CompletedTask;
            }
        );
        harness.Server.Start();
        await harness.HandshakeAsync().ConfigureAwait(false);

        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;
        try
        {
            harness.Time.Advance(TimeSpan.FromSeconds(10));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            await writeEntered.Task.WaitAsync(wait).ConfigureAwait(false);

            await hookEntered.Task.WaitAsync(wait).ConfigureAwait(false);
            Expect.That(harness.Server.CloseCode is null, "session closed");
        }
        finally
        {
            write.TrySetResult();
        }

        var refreshed = await harness.ReadControlAsync().WaitAsync(wait).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
    }

    [Test]
    public async Task OtSes253_StalledRefreshedWriteStillRunsOnCredentialRefreshedHook()
    {
        var wait = TimeSpan.FromSeconds(2);
        var hookEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(onCredentialRefreshed: _ =>
            hookEntered.TrySetResult()
        );
        await harness.HandshakeAsync().ConfigureAwait(false);

        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;
        try
        {
            harness.Time.Advance(TimeSpan.FromSeconds(10));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            await writeEntered.Task.WaitAsync(wait).ConfigureAwait(false);

            await hookEntered.Task.WaitAsync(wait).ConfigureAwait(false);
            Expect.That(harness.Server.CloseCode is null, "session closed");
        }
        finally
        {
            write.TrySetResult();
        }

        var refreshed = await harness.ReadControlAsync().WaitAsync(wait).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
    }

    [Test]
    public async Task OtSes253_StalledDemotedProblemStillRunsOnCredentialRefreshedHookFirst()
    {
        var wait = TimeSpan.FromSeconds(2);
        var hookEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var opWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var problemEnteredBeforeHook = false;
        await using var harness = SessionHarness.StartReady(onCredentialRefreshed: _ =>
        {
            problemEnteredBeforeHook = opWriteEntered.Task.IsCompleted;
            hookEntered.TrySetResult();
        });
        await harness.HandshakeAsync("member-promoted").ConfigureAwait(false);

        var channelReady = harness
            .Server.WhenClientChannelReadyAsync("v1/alerts", CancellationToken.None)
            .AsTask();
        var channel = await harness.OpenOperationAsync("v1/alerts/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        Expect.That(await channelReady.WaitAsync(wait).ConfigureAwait(false), "channel not ready");

        harness.BlockOperationWrite = opWrite;
        harness.OperationWriteEntered = opWriteEntered;
        try
        {
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
            await opWriteEntered.Task.WaitAsync(wait).ConfigureAwait(false);

            await hookEntered.Task.WaitAsync(wait).ConfigureAwait(false);
            Expect.That(
                !problemEnteredBeforeHook,
                "re-judge wrote PROBLEM before OnCredentialRefreshed ran"
            );
            Expect.That(harness.Server.CloseCode is null, "session closed");
        }
        finally
        {
            opWrite.TrySetResult();
        }

        var refreshed = await harness.ReadControlAsync().WaitAsync(wait).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        var problem = await harness.ReadStreamAsync(channel).WaitAsync(wait).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
    }

    [Test]
    public async Task OtSes260_ThrowingHookWithStalledRefreshedWriteClosesInternalErrorAtOnce()
    {
        var wait = TimeSpan.FromSeconds(2);
        var hookEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var rejudgeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var harness = SessionHarness.StartReady(onCredentialRefreshed: _ =>
        {
            hookEntered.TrySetResult();
            throw new InvalidOperationException("hook failed");
        });
        harness.Handler.Holds["v1/boards/open/{id}"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        _ = await harness
            .OpenOperationAsync(
                "v1/boards/open/{id}",
                new OpenParameter("id", new SlotValue.UuidValue(SessionHarness.ItemId))
            )
            .ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(wait).ConfigureAwait(false);

        harness.Server.OnRejudgeFinished = () => rejudgeStarted.TrySetResult();

        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;
        try
        {
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
            await writeEntered.Task.WaitAsync(wait).ConfigureAwait(false);
            await hookEntered.Task.WaitAsync(wait).ConfigureAwait(false);

            // OT-SES-260 / N18: close internal-error at once while REFRESHED is untaken; no re-judge wait.
            await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
            Expect.That(
                !rejudgeStarted.Task.IsCompleted,
                "re-judge ran despite stalled REFRESHED and throwing hook"
            );
            // The close cancels the call token (OT-SES-241); the handler leaves without completing the hold TCS.
            await harness.Handler.HandleReturned.Task.WaitAsync(wait).ConfigureAwait(false);
            Expect.That(
                !harness.Handler.Holds["v1/boards/open/{id}"].Task.IsCompleted,
                "demoted call was not cancelled by the close"
            );
        }
        finally
        {
            write.TrySetResult();
            harness.Handler.Holds["v1/boards/open/{id}"].TrySetCanceled();
        }
    }

    [Test]
    public async Task OtSes945_StalledHelloWriteClosesOverloadedAtThirtySeconds()
    {
        // HandshakeAsync sends HELLO and AUTHENTICATE: AUTHENTICATE arrived, so OT-SES-222 does not fire; the untaken
        // server HELLO write closes overloaded at 30 s (OT-SES-945).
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
        // AUTHENTICATE must be processed (handshake timer disposed) before advancing past 10 s.
        await becameReady.Task.WaitAsync(wait).ConfigureAwait(false);

        // HELLO write is held: advance just under 30 s — session stays open.
        harness.Time.Advance(
            TimeSpan.FromSeconds(SessionLimits.ControlStreamWriteSeconds)
                - TimeSpan.FromMilliseconds(1)
        );
        Expect.That(harness.Server.CloseCode is null, "closed before the 30 s bound");

        harness.Time.Advance(TimeSpan.FromMilliseconds(1));
        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
        write.TrySetResult();
        try
        {
            await handshake.WaitAsync(wait).ConfigureAwait(false);
        }
        catch (SessionClosedException)
        {
            // The handshake ends with the overloaded close.
        }
        catch (OperationCanceledException)
        {
            // The held write is cancelled by the close.
        }
        catch (InvalidOperationException)
        {
            // Held HELLO never reached the client: control read returns empty after the overloaded close.
        }
    }

    [Test]
    public async Task OtSes945_StalledRefreshedWriteClosesOverloadedAtThirtySeconds()
    {
        var wait = TimeSpan.FromSeconds(2);
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);

        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;
        try
        {
            harness.Time.Advance(TimeSpan.FromSeconds(150));
            await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
            await writeEntered.Task.WaitAsync(wait).ConfigureAwait(false);

            harness.Time.Advance(
                TimeSpan.FromSeconds(SessionLimits.ControlStreamWriteSeconds)
                    - TimeSpan.FromMilliseconds(1)
            );
            Expect.That(harness.Server.CloseCode is null, "closed before the 30 s bound");

            harness.Time.Advance(TimeSpan.FromMilliseconds(1));
            await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
        }
        finally
        {
            write.TrySetResult();
        }
    }

    [Test]
    public async Task OtSes260_ThrowingCredentialRefreshedHookWithFaultedRefreshedWriteClosesInternalErrorAtOnce()
    {
        // B4: a faulted (not merely stalled) refreshedWrite with a throwing hook closes internal-error
        // without waiting for the OT-SES-945 30 s bound. Pre-fault the hold so WriteControlAsync's task
        // is already completed-faulted when OnCredentialRefreshed runs (IsCompletedSuccessfully is false
        // while IsCompleted is true — the B4 discrimination).
        var wait = TimeSpan.FromSeconds(2);
        await using var harness = SessionHarness.StartReady(onCredentialRefreshed: _ =>
            throw new InvalidOperationException("refresh-boom")
        );
        await harness.HandshakeAsync().ConfigureAwait(false);

        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        write.TrySetException(new IOException("control-write-fault"));
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;
        harness.Time.Advance(TimeSpan.FromSeconds(10));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await writeEntered.Task.WaitAsync(wait).ConfigureAwait(false);
        await harness.WaitClosedAsync(SessionCloseCode.InternalError).ConfigureAwait(false);
        Expect.That(
            harness.Server.CloseCode == SessionCloseCode.InternalError,
            $"closed {harness.Server.CloseCode} without waiting for OT-SES-945"
        );
    }

    [Test]
    public async Task OtSes945_DrainQueuedBehindOverloadedWriteCompletesWithoutDrainDeadline()
    {
        // S2: DRAIN queued behind a 945-overloaded control write returns when overloaded closes
        // (DrainAsync must not wait DrainDeadline after OT-SES-945).
        var wait = TimeSpan.FromSeconds(2);
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);

        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldServerControlWrites = write;
        harness.ServerControlWriteEntered = writeEntered;

        harness.Time.Advance(TimeSpan.FromSeconds(150));
        await harness.WriteRefreshAsync("member-renewed").ConfigureAwait(false);
        await writeEntered.Task.WaitAsync(wait).ConfigureAwait(false);

        var drain = harness.Server.DrainAsync(CancellationToken.None).AsTask();
        Expect.That(
            !drain.IsCompleted,
            "DRAIN completed while still behind the held REFRESHED write"
        );

        harness.Time.Advance(TimeSpan.FromSeconds(SessionLimits.ControlStreamWriteSeconds));
        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
        await drain.WaitAsync(wait).ConfigureAwait(false);
        write.TrySetResult();
    }
}
