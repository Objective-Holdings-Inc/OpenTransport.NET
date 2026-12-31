// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Tests.Shared;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The origin decision of <see cref="SessionConnect.AcceptAsync"/> (OT-SES-012, OT-SES-832): the static list, the
/// own origin, and the policy the host passes in. Matching rules of a real deployment belong to the CORS layer.
/// </summary>
internal sealed class OriginPolicyAcceptTests
{
    private const string MOUNT = "desk/.well-known/desk";
    private const string APP = "https://app.example";
    private const string OTHER = "https://other.example";
    private static readonly string[] MSGPACK = [ProtocolTokens.MessagePack];

    [Test]
    public async Task PolicyAllowingTheOriginAccepts()
    {
        var response = await AcceptAsync(APP, OriginPolicyFakes.Exact(APP), takingSessions: true)
            .ConfigureAwait(false);
        Expect.That(response.Status == 200, $"status {response.Status}");
    }

    [Test]
    public async Task PolicyRefusingTheOriginIs403()
    {
        var response = await AcceptAsync(OTHER, OriginPolicyFakes.Exact(APP), takingSessions: true)
            .ConfigureAwait(false);
        Expect.That(response.Status == 403, $"status {response.Status}");
    }

    [Test]
    public async Task NoOriginIsNotRefusedByThePolicy()
    {
        var response = await AcceptAsync(null, OriginPolicyFakes.Exact(), takingSessions: true)
            .ConfigureAwait(false);
        Expect.That(response.Status == 200, $"status {response.Status}");
    }

    [Test]
    public async Task NoPolicyAndNoStaticMatchIs403()
    {
        var response = await AcceptAsync(OTHER, originPolicy: null, takingSessions: true)
            .ConfigureAwait(false);
        Expect.That(response.Status == 403, $"status {response.Status}");
    }

    [Test]
    public async Task StaticListAllowsWithoutAPolicy()
    {
        var response = await AcceptAsync(
                APP,
                originPolicy: null,
                takingSessions: true,
                staticOrigins: [APP]
            )
            .ConfigureAwait(false);
        Expect.That(response.Status == 200, $"status {response.Status}");
    }

    [Test]
    public async Task OwnOriginIsAllowedWithoutAPolicy()
    {
        var response = await AcceptAsync(
                APP,
                originPolicy: null,
                takingSessions: true,
                ownOrigin: APP
            )
            .ConfigureAwait(false);
        Expect.That(response.Status == 200, $"status {response.Status}");
    }

    [Test]
    public async Task PolicyThatThrowsPropagatesToTheHost()
    {
        var threw = false;
        try
        {
            _ = await AcceptAsync(APP, new ThrowingPolicy(), takingSessions: true)
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        Expect.That(
            threw,
            "the host must see the policy's exception to report it (SessionTelemetry)"
        );
    }

    [Test]
    public async Task AllowedOriginWhileNotTakingSessionsIs503()
    {
        var response = await AcceptAsync(APP, OriginPolicyFakes.Exact(APP), takingSessions: false)
            .ConfigureAwait(false);
        Expect.That(response.Status == 503, $"status {response.Status}");
    }

    [Test]
    public void SessionOptionsKeepsThePolicyThroughWithers()
    {
        var policy = OriginPolicyFakes.Exact(APP);
        var options = new SessionOptions().WithOriginPolicy(policy);
        Expect.That(
            ReferenceEquals(options.OriginPolicy, policy),
            "WithOriginPolicy must store the policy"
        );
        Expect.That(
            ReferenceEquals(options.WithExceptionMapper(null).OriginPolicy, policy),
            "WithExceptionMapper dropped OriginPolicy"
        );
    }

    private static ValueTask<SessionConnectResponse> AcceptAsync(
        string? origin,
        IOpenTransportOriginPolicy? originPolicy,
        bool takingSessions,
        string[]? staticOrigins = null,
        string? ownOrigin = null
    ) =>
        SessionConnect.AcceptAsync(
            new SessionConnectRequest(
                SessionTransportKind.WebTransport,
                "/" + MOUNT,
                MSGPACK,
                origin,
                false,
                ownOrigin
            ),
            MOUNT,
            staticOrigins ?? [],
            originPolicy,
            takingSessions,
            CancellationToken.None
        );

    private sealed class ThrowingPolicy : IOpenTransportOriginPolicy
    {
        public ValueTask<bool> IsAllowedAsync(
            SessionConnectRequest request,
            CancellationToken cancellationToken
        ) => throw new InvalidOperationException("policy failure");
    }
}
