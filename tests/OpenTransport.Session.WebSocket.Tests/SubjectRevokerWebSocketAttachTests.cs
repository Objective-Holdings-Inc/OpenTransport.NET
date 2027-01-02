// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.WebSocket.Tests;

[NotInParallel("session-websocket")]
internal sealed class SubjectRevokerWebSocketAttachTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    [Test]
    public async Task MapOpenTransportWebSocketAttachesSubjectRevokerFromServices()
    {
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.StartAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(revoker);
        var app = builder.Build();
        app.UseWebSockets();
        await using var mapped = app.MapOpenTransportWebSocket(
            "desk",
            new SessionOptions(),
            new FixtureValidator(),
            new DeskCatalog(),
            maxSessions: 4
        );
        try
        {
            await app.StartAsync();
            Expect.That(mapped is not null, "host mapped");
            var host = mapped!;
            Expect.That(
                revoker.AttachedHostCount == 1,
                "MapOpenTransportWebSocket attached the DI revoker"
            );
            await using var other = new SubjectRevoker(
                new InMemoryBackplane(),
                static (_, _, _) => ValueTask.FromResult(false)
            );
            try
            {
                host.AttachSubjectRevoker(other);
                Expect.That(false, "second distinct revoker must throw after Map attach");
            }
            catch (InvalidOperationException)
            {
                // expected
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Test]
    public async Task AttachSubjectRevokerRejectsSecondDistinctRevoker()
    {
        await using var a = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var b = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var host = WebSocketSessionHost.Create(
            "desk",
            new SessionOptions(),
            new FixtureValidator(),
            new DeskCatalog(),
            handler: null,
            recordHubs: null,
            maxSessions: 8
        );
        host.AttachSubjectRevoker(a);
        try
        {
            host.AttachSubjectRevoker(b);
            Expect.That(false, "second distinct revoker must throw");
        }
        catch (InvalidOperationException)
        {
            // expected
        }

        host.AttachSubjectRevoker(a);
    }

    [Test]
    public async Task SubjectRevokerRevokesReadyWebSocketSessionAndDetachesOnHostDispose()
    {
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.StartAsync();

        await using var loop = await Loopback.StartAsync().ConfigureAwait(false);
        loop.Host.AttachSubjectRevoker(revoker);
        loop.Tokens.Next = "member";
        await using var session = await loop.OpenAsync().ConfigureAwait(false);

        await revoker.RevokeBySubjectAsync("s1", FixtureValidator.Issuer).ConfigureAwait(false);
        await session.Server.Transport.WhenClosed.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            session.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
            $"close {session.Server.Server.CloseCode}"
        );
        Expect.That(
            SessionCloseCode.AuthExpired.ToReason() == "auth-expired",
            "wire close reason is the fixed auth-expired token without subject/issuer"
        );

        Expect.That(revoker.AttachedHostCount == 1, "ws host attached");
        await loop.DisposeHostAsync().ConfigureAwait(false);
        Expect.That(revoker.AttachedHostCount == 0, "ws host dispose detached");
    }

    [Test]
    public async Task SubjectRevokerClosesHeldPostAuthHandshakeAndCollectsPendingPrincipal()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.StartAsync();

        await using var loop = await Loopback
            .StartAsync(holdAuthentication: hold.Task)
            .ConfigureAwait(false);
        loop.Host.AttachSubjectRevoker(revoker);
        loop.Tokens.Next = "member";
        var opening = loop.OpenAsync();

        await WaitUntilAsync(
                () =>
                {
                    var subjects = new HashSet<(string Subject, string Issuer)>();
                    loop.Host.CollectActiveSubjects(subjects);
                    return subjects.Contains(("s1", FixtureValidator.Issuer));
                },
                Bound
            )
            .ConfigureAwait(false);

        await revoker.RevokeBySubjectAsync("s1", FixtureValidator.Issuer).ConfigureAwait(false);
        hold.TrySetResult();
        try
        {
            await using var session = await opening.ConfigureAwait(false);
            await session.Server.Transport.WhenClosed.WaitAsync(Bound).ConfigureAwait(false);
            Expect.That(
                session.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
                $"held handshake close {session.Server.Server.CloseCode}"
            );
        }
        catch (HandshakeFailedException ex)
        {
            Expect.That(
                ex.Message.Contains("auth-expired", StringComparison.Ordinal),
                $"client saw auth-expired handshake failure: {ex.Message}"
            );
        }
    }

    [Test]
    public async Task MidValidationCollectRaceSchedulesFollowUpRecovery()
    {
        var validateGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var recoveryChecks = 0;
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            (subject, issuer, _) =>
            {
                Interlocked.Increment(ref recoveryChecks);
                return ValueTask.FromResult(subject == "s1" && issuer == FixtureValidator.Issuer);
            }
        );
        await revoker.StartAsync();

        var validator = new GatedValidator(validateGate.Task);
        await using var loop = await Loopback
            .StartAsync(validator: validator)
            .ConfigureAwait(false);
        loop.Host.AttachSubjectRevoker(revoker);
        loop.Tokens.Next = "member";
        var opening = loop.OpenAsync();
        await validator.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);

        // Collect while ValidateAsync is in flight (generation bump), then finish validation.
        var subjects = new HashSet<(string Subject, string Issuer)>();
        loop.Host.CollectActiveSubjects(subjects);
        Expect.That(subjects.Count == 0, "pre-auth collect must miss the in-flight principal");
        validateGate.TrySetResult();
        await using var session = await opening.ConfigureAwait(false);

        await WaitUntilAsync(() => Volatile.Read(ref recoveryChecks) >= 1, Bound)
            .ConfigureAwait(false);
        await session.Server.Transport.WhenClosed.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            session.Server.Server.CloseCode == SessionCloseCode.AuthExpired,
            "TOCTOU recovery closed the session that validated after collect"
        );
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan bound)
    {
        using var cts = new CancellationTokenSource(bound);
        while (!predicate())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(10, cts.Token).ConfigureAwait(false);
        }
    }

    private sealed class GatedValidator(Task gate) : ICredentialValidator
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            Entered.TrySetResult();
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await new FixtureValidator()
                .ValidateAsync(token, now, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
