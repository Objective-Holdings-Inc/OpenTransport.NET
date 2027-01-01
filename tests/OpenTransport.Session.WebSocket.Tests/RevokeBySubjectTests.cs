using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

[NotInParallel("session-websocket")]
internal sealed class RevokeBySubjectTests
{
    [Test]
    public async Task OtSes225_RevokeBySubjectClosesMatchingSessionsAndLeavesOthersOpen()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        loop.Tokens.Next = "member";
        await using var first = await loop.OpenAsync().ConfigureAwait(false);
        await using var second = await loop.OpenAsync().ConfigureAwait(false);
        loop.Tokens.Next = "admin";
        await using var otherSubject = await loop.OpenAsync().ConfigureAwait(false);
        loop.Tokens.Next = "member-other-issuer";
        await using var otherIssuer = await loop.OpenAsync().ConfigureAwait(false);

        Expect.That(
            loop.CountBySubject("s1", FixtureValidator.Issuer) == 2,
            $"count s1={loop.CountBySubject("s1", FixtureValidator.Issuer)}"
        );
        Expect.That(
            loop.CountBySubject("s2", FixtureValidator.Issuer) == 1,
            $"count s2={loop.CountBySubject("s2", FixtureValidator.Issuer)}"
        );
        Expect.That(
            loop.CountBySubject("s1", FixtureValidator.OtherIssuer) == 1,
            $"count other issuer={loop.CountBySubject("s1", FixtureValidator.OtherIssuer)}"
        );
        Expect.That(
            loop.CountBySubject("missing", FixtureValidator.Issuer) == 0,
            "unknown subject count was non-zero"
        );

        var revoked = await loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer)
            .ConfigureAwait(false);
        Expect.That(revoked == 2, $"revoked {revoked}");

        await first.Server.Transport.WhenClosed.Bound().ConfigureAwait(false);
        await second.Server.Transport.WhenClosed.Bound().ConfigureAwait(false);
        await first.Client.Transport.WhenClosed.Bound().ConfigureAwait(false);
        await second.Client.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            first.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
            $"first close {first.Server.Server.CloseCode}"
        );
        Expect.That(
            second.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
            $"second close {second.Server.Server.CloseCode}"
        );
        Expect.That(
            first.Client.Client.CloseCode == SessionCloseCode.AuthExpired,
            $"first client close {first.Client.Client.CloseCode}"
        );
        Expect.That(
            second.Client.Client.CloseCode == SessionCloseCode.AuthExpired,
            $"second client close {second.Client.Client.CloseCode}"
        );

        Expect.That(
            otherSubject.Server.Server.CloseCode is null,
            $"other subject closed {otherSubject.Server.Server.CloseCode}"
        );
        Expect.That(
            otherIssuer.Server.Server.CloseCode is null,
            $"other issuer closed {otherIssuer.Server.Server.CloseCode}"
        );

        Expect.That(
            loop.CountBySubject("s1", FixtureValidator.Issuer) == 0,
            $"count after revoke={loop.CountBySubject("s1", FixtureValidator.Issuer)}"
        );
        Expect.That(
            loop.CountBySubject("s2", FixtureValidator.Issuer) == 1,
            "other subject count changed"
        );
        Expect.That(
            loop.CountBySubject("s1", FixtureValidator.OtherIssuer) == 1,
            "other issuer count changed"
        );

        var secondRevoke = await loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer)
            .ConfigureAwait(false);
        Expect.That(secondRevoke == 0, $"second revoke {secondRevoke}");
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectDoesNotWaitForStalledClose()
    {
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(gate: gate).ConfigureAwait(false);
        loop.Tokens.Next = "member";
        await using var first = await loop.OpenAsync().ConfigureAwait(false);
        await using var second = await loop.OpenAsync().ConfigureAwait(false);

        gate.Arm(holdPastCancel: true);
        var revoking = loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer).AsTask();
        try
        {
            await gate.Holding.Bound().ConfigureAwait(false);
            // Whichever target was not held by the gate must still close while the held flush stays stalled.
            var closed = await Task.WhenAny(
                    first.Server.Transport.WhenClosed,
                    second.Server.Transport.WhenClosed
                )
                .Bound()
                .ConfigureAwait(false);
            Expect.That(closed.IsCompletedSuccessfully, "non-stalled target did not close");
            var other = ReferenceEquals(closed, first.Server.Transport.WhenClosed)
                ? first.Server.Server
                : second.Server.Server;
            Expect.That(
                other.CloseCode == SessionCloseCode.AuthExpired,
                $"unblocked target close {other.CloseCode}"
            );
            Expect.That(
                loop.CountBySubject("s1", FixtureValidator.Issuer) == 0,
                "stalled target remained counted"
            );
        }
        finally
        {
            gate.Release();
        }

        var revoked = await revoking.Bound().ConfigureAwait(false);
        Expect.That(revoked == 2, $"revoked {revoked}");
        await first.Server.Transport.WhenClosed.Bound().ConfigureAwait(false);
        await second.Server.Transport.WhenClosed.Bound().ConfigureAwait(false);
        await first.Client.Transport.WhenClosed.Bound().ConfigureAwait(false);
        await second.Client.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            first.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
            $"first close {first.Server.Server.CloseCode}"
        );
        Expect.That(
            second.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
            $"second close {second.Server.Server.CloseCode}"
        );
        Expect.That(
            first.Client.Client.CloseCode == SessionCloseCode.AuthExpired,
            $"first client close {first.Client.Client.CloseCode}"
        );
        Expect.That(
            second.Client.Client.CloseCode == SessionCloseCode.AuthExpired,
            $"second client close {second.Client.Client.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectMidHandshakeBlocksMatchingAndAllowsOther()
    {
        var s1Entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var s2Entered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validator = new GatedValidator(s1Entered, s2Entered, release.Task);
        await using var loop = await Loopback
            .StartAsync(validator: validator)
            .ConfigureAwait(false);

        loop.Tokens.Next = "member";
        await using var client1 = await loop.ConnectClientAsync().ConfigureAwait(false);
        using var hs1Cts = new CancellationTokenSource(TestBounds.Limit);
        var hs1 = client1.Client.HandshakeAsync(hs1Cts.Token).AsTask();
        await s1Entered.Task.Bound().ConfigureAwait(false);

        loop.Tokens.Next = "admin";
        await using var client2 = await loop.ConnectClientAsync().ConfigureAwait(false);
        using var hs2Cts = new CancellationTokenSource(TestBounds.Limit);
        var hs2 = client2.Client.HandshakeAsync(hs2Cts.Token).AsTask();
        await s2Entered.Task.Bound().ConfigureAwait(false);

        var revoked = await loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer)
            .AsTask()
            .Bound()
            .ConfigureAwait(false);
        Expect.That(revoked == 0, $"mid-handshake revoke returned {revoked}");

        release.TrySetResult();
        await hs2.Bound().ConfigureAwait(false);
        Expect.That(
            loop.CountBySubject("s2", FixtureValidator.Issuer) == 1,
            "non-matching session was not ready"
        );

        HandshakeFailedException? hs1Fault = null;
        try
        {
            await hs1.Bound().ConfigureAwait(false);
        }
        catch (HandshakeFailedException ex)
        {
            hs1Fault = ex;
        }

        Expect.That(
            hs1Fault is not null
                && hs1Fault.Problem is null
                && hs1Fault.CloseCode == SessionCloseCode.AuthExpired,
            $"revoked handshake threw {hs1Fault}"
        );
        await client1.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(client1.Client.Lifetime is null, "revoked handshake received AUTHENTICATED");
        Expect.That(
            client1.Transport.CloseCode == SessionCloseCode.AuthExpired,
            $"client1 close {client1.Transport.CloseCode}"
        );
        Expect.That(
            loop.CountBySubject("s1", FixtureValidator.Issuer) == 0,
            "revoked session was counted"
        );
        Expect.That(
            client2.Client.Lifetime is not null,
            "non-matching handshake did not receive AUTHENTICATED"
        );
        Expect.That(
            client2.Transport.CloseCode is null,
            $"client2 closed {client2.Transport.CloseCode}"
        );
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectClosesQueuedSessionBeforeAcceptAsync()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        loop.Tokens.Next = "member";
        await using var client = await loop.ConnectClientAsync().ConfigureAwait(false);
        using var handshake = new CancellationTokenSource(TestBounds.Limit);
        await client.Client.HandshakeAsync(handshake.Token).Bound().ConfigureAwait(false);

        // Session is queued inside the host; caller has not invoked AcceptAsync yet.
        Expect.That(
            loop.CountBySubject("s1", FixtureValidator.Issuer) == 1,
            $"queued count={loop.CountBySubject("s1", FixtureValidator.Issuer)}"
        );
        var revoked = await loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer)
            .ConfigureAwait(false);
        Expect.That(revoked == 1, $"revoked {revoked}");

        await client.Transport.WhenClosed.Bound().ConfigureAwait(false);
        Expect.That(
            client.Transport.CloseCode == SessionCloseCode.AuthExpired,
            $"client close {client.Transport.CloseCode}"
        );
        Expect.That(
            loop.CountBySubject("s1", FixtureValidator.Issuer) == 0,
            "queued session remained counted after revoke"
        );
    }

    [Test]
    public async Task OtSes225_DisposeDuringRevokeCompletesCleanly()
    {
        var gate = new TransportGate();
        await using var loop = await Loopback.StartAsync(gate: gate).ConfigureAwait(false);
        loop.Tokens.Next = "member";
        await using var connected = await loop.OpenAsync().ConfigureAwait(false);

        gate.Arm(holdPastCancel: true);
        var revoking = loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer).AsTask();
        await gate.Holding.Bound().ConfigureAwait(false);

        var disposing = loop.DisposeAsync().AsTask();
        gate.Release();

        await revoking.Bound().ConfigureAwait(false);
        await disposing.Bound().ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectDuringHostDisposeStillClosesRemainingSessions()
    {
        var firstDisposing = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var releaseFirst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var scopes = 0;
        await using var loop = await Loopback
            .StartAsync(scopeFactory: () =>
            {
                var index = Interlocked.Increment(ref scopes);
                return new SessionHandlerScope(
                    handler: new ItemHandler(),
                    owner: index == 1 ? new StallingOwner(firstDisposing, releaseFirst.Task) : null
                );
            })
            .ConfigureAwait(false);

        loop.Tokens.Next = "member";
        await using var first = await loop.OpenAsync().ConfigureAwait(false);
        await using var second = await loop.OpenAsync().ConfigureAwait(false);

        var disposingHost = loop.DisposeHostAsync().AsTask();
        try
        {
            await firstDisposing.Task.Bound().ConfigureAwait(false);
            var revoked = await loop.RevokeBySubjectAsync("s1", FixtureValidator.Issuer)
                .AsTask()
                .Bound()
                .ConfigureAwait(false);
            Expect.That(revoked == 1, $"revoked {revoked} during host dispose");
            await second.Server.Transport.WhenClosed.Bound().ConfigureAwait(false);
            Expect.That(
                second.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
                $"second close {second.Server.Server.CloseCode}"
            );
        }
        finally
        {
            releaseFirst.TrySetResult();
            await disposingHost.Bound().ConfigureAwait(false);
        }
    }

    private sealed class StallingOwner : IAsyncDisposable
    {
        private readonly TaskCompletionSource _entered;
        private readonly Task _release;

        internal StallingOwner(TaskCompletionSource entered, Task release)
        {
            _entered = entered;
            _release = release;
        }

        public async ValueTask DisposeAsync()
        {
            _entered.TrySetResult();
            await _release.ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes225_RevokeBySubjectValidatesArguments()
    {
        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);

        await ExpectArgumentNullAsync(
                () =>
                {
                    _ = loop.CountBySubject(null!, FixtureValidator.Issuer);
                    return Task.CompletedTask;
                },
                "CountBySubject accepted null subject"
            )
            .ConfigureAwait(false);
        await ExpectArgumentNullAsync(
                () =>
                {
                    _ = loop.CountBySubject("s1", null!);
                    return Task.CompletedTask;
                },
                "CountBySubject accepted null issuer"
            )
            .ConfigureAwait(false);
        await ExpectArgumentNullAsync(
                () => loop.RevokeBySubjectAsync(null!, FixtureValidator.Issuer).AsTask(),
                "RevokeBySubjectAsync accepted null subject"
            )
            .ConfigureAwait(false);
        await ExpectArgumentNullAsync(
                () => loop.RevokeBySubjectAsync("s1", null!).AsTask(),
                "RevokeBySubjectAsync accepted null issuer"
            )
            .ConfigureAwait(false);
    }

    private static async Task ExpectArgumentNullAsync(Func<Task> action, string message)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (ArgumentNullException)
        {
            return;
        }

        Expect.That(false, message);
    }

    private sealed class GatedValidator : ICredentialValidator
    {
        private readonly FixtureValidator _inner = new();
        private readonly TaskCompletionSource _s1Entered;
        private readonly TaskCompletionSource _s2Entered;
        private readonly Task _release;

        internal GatedValidator(
            TaskCompletionSource s1Entered,
            TaskCompletionSource s2Entered,
            Task release
        )
        {
            _s1Entered = s1Entered;
            _s2Entered = s2Entered;
            _release = release;
        }

        public async ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            if (token == "member")
            {
                _s1Entered.TrySetResult();
            }
            else if (token == "admin")
            {
                _s2Entered.TrySetResult();
            }

            await _release.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await _inner.ValidateAsync(token, now, cancellationToken).ConfigureAwait(false);
        }
    }
}
