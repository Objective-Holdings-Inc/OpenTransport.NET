// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class SubjectRevokerRestAttachTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    [Test]
    public async Task MapOpenTransportRestAttachesSubjectRevokerFromServices()
    {
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.StartAsync();

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Services.AddSingleton(revoker);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        await using var mapped = RestHost.Start(new RestHostOptions(new RestValidator()));
        app.MapOpenTransportRest(
            new RestOperation(
                "GET",
                "v1/public/welcome",
                new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], ["member"]),
                static (invocation, _) =>
                {
                    invocation.CompleteUnary(Wires.JsonString("ok"));
                    return ValueTask.CompletedTask;
                }
            ),
            mapped
        );
        await app.StartAsync();
        Expect.That(revoker.AttachedHostCount == 1, "MapOpenTransportRest attached the DI revoker");
        await using var other = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        try
        {
            mapped.AttachSubjectRevoker(other);
            Expect.That(false, "second distinct revoker must throw after Map attach");
        }
        catch (InvalidOperationException)
        {
            // expected
        }
    }

    [Test]
    public async Task MapOpenTransportRestOperationsAttachesSubjectRevokerFromServices()
    {
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.StartAsync();

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddOpenTransportRest();
        builder.Services.AddSingleton(revoker);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        await using var host = RestHost.Start(new RestHostOptions(new RestValidator()));
        var op = new RestOperation(
            "GET",
            "v1/public/welcome",
            new OperationDescriptor("v1/public/welcome", CallShape.Unary, [], ["member"]),
            static (invocation, _) =>
            {
                invocation.CompleteUnary(Wires.JsonString("ok"));
                return ValueTask.CompletedTask;
            }
        );
        app.MapOpenTransportRestOperations([op], host);
        await app.StartAsync();
        Expect.That(
            revoker.AttachedHostCount == 1,
            "MapOpenTransportRestOperations attached the DI revoker"
        );
        await using var other = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        try
        {
            host.AttachSubjectRevoker(other);
            Expect.That(false, "second distinct revoker must throw after MapOperations attach");
        }
        catch (InvalidOperationException)
        {
            // expected
        }
    }

    [Test]
    public async Task AttachSubjectRevokerRejectsSecondDistinctRevokerAndIsIdempotent()
    {
        await using var a = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var b = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var host = RestHost.Start(new RestHostOptions(new RestValidator()));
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
    public async Task HostDisposeDetachesFromSubjectRevoker()
    {
        await using var revoker = new SubjectRevoker(
            new InMemoryBackplane(),
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await using var host = RestHost.Start(new RestHostOptions(new RestValidator()));
        host.AttachSubjectRevoker(revoker);
        Expect.That(revoker.AttachedHostCount == 1, "attached");
        await host.DisposeAsync();
        Expect.That(revoker.AttachedHostCount == 0, "host dispose detached");
    }

    [Test]
    public async Task RestHostMidValidationRaceSchedulesRecoveryAndCollectsActiveSubjects()
    {
        var recoveryChecks = 0;
        var checkEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var checkRelease = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var revoker = new SubjectRevoker(
            new InMemoryBackplane(),
            async (subject, issuer, cancellationToken) =>
            {
                Interlocked.Increment(ref recoveryChecks);
                checkEntered.TrySetResult();
                await checkRelease.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return subject == "s1" && issuer == RestValidator.Issuer;
            }
        );
        await revoker.StartAsync();

        var validateGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handlerGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handlerEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var validator = new GatedRestValidator(validateGate.Task);
        await using var host = RestHost.Start(new RestHostOptions(validator));
        host.AttachSubjectRevoker(revoker);

        var op = new RestOperation(
            "GET",
            "v1/items",
            new OperationDescriptor("v1/items", CallShape.Unary, [], ["member"]),
            async (invocation, cancellationToken) =>
            {
                handlerEntered.TrySetResult();
                await handlerGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                invocation.CompleteUnary(Wires.JsonString("ok"));
            }
        );

        using var exchange = new HeldExchange("GET", "/v1/items", "member");
        var serving = RestEndpointRuntime.HandleAsync(exchange.Context, op, host);
        await validator.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);

        var gen = host.CaptureRecoveryGeneration();
        var subjectsDuringValidation = new HashSet<(string Subject, string Issuer)>();
        host.CollectActiveSubjects(subjectsDuringValidation);
        Expect.That(
            subjectsDuringValidation.Count == 0,
            "collect during validation misses the call"
        );
        Expect.That(
            host.CaptureRecoveryGeneration() != gen,
            "CollectActiveSubjects bumps recovery generation"
        );

        // Finish validation while the handler stays held so recovery still sees the live call.
        validateGate.TrySetResult();
        await handlerEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
        await checkEntered.Task.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(
            Volatile.Read(ref recoveryChecks) >= 1,
            "NotifyAuthRaceIfNeeded scheduled recovery after mid-validation collect"
        );

        // Recovery is blocked inside isRevokedAsync, so the authenticated call is still collectable.
        var subjectsAfterAuth = new HashSet<(string Subject, string Issuer)>();
        host.CollectActiveSubjects(subjectsAfterAuth);
        Expect.That(
            subjectsAfterAuth.Contains(("s1", RestValidator.Issuer)),
            "CollectActiveSubjects sees the authenticated call"
        );

        checkRelease.TrySetResult();
        handlerGate.TrySetResult();
        await serving.WaitAsync(Bound).ConfigureAwait(false);
    }

    private sealed class GatedRestValidator(Task gate) : ICredentialValidator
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
            return await new RestValidator()
                .ValidateAsync(token, now, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
