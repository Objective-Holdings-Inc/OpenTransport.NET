// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The operation the catalog marks anonymous (<c>security.anonymous</c>, OT-CAT-120): an anonymous session opens it with
/// no principal and no role gate, every other <c>OPEN</c> and the client channel of a hub stay 401 (OT-SES-226,
/// OT-SES-316), and an authenticated session calls it like any other. The descriptor refuses what the catalog refuses.
/// </summary>
internal sealed class AnonymousOperationTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Scenario <c>session.json::anonymous-operation</c>, step by step: <c>v1/public/welcome</c> is served to an
    /// anonymous session with no principal, <c>v1/items/get/{id}</c> and the client channel <c>v1/items/client</c> are
    /// <c>PROBLEM</c> 401 <c>unauthenticated</c>, and the refusals leave the session open.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.Json)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.Json)]
    public async Task AnonymousSessionServesTheAnonymousOperationAndRefusesTheRest_OtSes316(
        SessionTransportKind transport,
        SessionCodecKind codec
    )
    {
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            codec: codec,
            allowAnonymous: true
        );
        await harness.HandshakeAsync(null).ConfigureAwait(false);
        Expect.That(harness.Server.Principal is null, "an anonymous session has a principal");

        var welcome = await harness.OpenOperationAsync("v1/public/welcome").ConfigureAwait(false);
        await harness.WriteEndAsync(welcome).ConfigureAwait(false);
        await ExpectWelcomeAsync(harness, welcome, codec).ConfigureAwait(false);
        Expect.That(harness.Handler.EnteredCount == 1, $"entered {harness.Handler.EnteredCount}");
        Expect.That(
            harness.Handler.LastPrincipal is null,
            "the anonymous call carries a principal"
        );

        var get = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(get).ConfigureAwait(false);
        await ExpectUnauthenticatedAsync(harness, get).ConfigureAwait(false);

        var channel = await harness.OpenOperationAsync("v1/items/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        await ExpectUnauthenticatedAsync(harness, channel).ConfigureAwait(false);

        Expect.That(harness.Handler.EnteredCount == 1, "a refused OPEN ran the handler");
        Expect.That(harness.Server.CloseCode is null, "a refused OPEN closed the session");
    }

    /// <summary>
    /// Scenario <c>session.json::anonymous-operation-on-authenticated-session</c>: the mark lifts the need for a
    /// principal and adds no refusal, so a member calls the operation and the handler sees the member's principal.
    /// </summary>
    [Test]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebTransport, SessionCodecKind.Json)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.MessagePack)]
    [Arguments(SessionTransportKind.WebSocket, SessionCodecKind.Json)]
    public async Task AuthenticatedSessionCallsTheAnonymousOperationLikeAnyOther_OtSes316(
        SessionTransportKind transport,
        SessionCodecKind codec
    )
    {
        await using var harness = SessionHarness.StartReady(transport: transport, codec: codec);
        await harness.HandshakeAsync().ConfigureAwait(false);

        var welcome = await harness.OpenOperationAsync("v1/public/welcome").ConfigureAwait(false);
        await harness.WriteEndAsync(welcome).ConfigureAwait(false);
        await ExpectWelcomeAsync(harness, welcome, codec).ConfigureAwait(false);
        Expect.That(
            harness.Handler.LastPrincipal?.Subject == "s1",
            $"principal {harness.Handler.LastPrincipal?.Subject ?? "null"}"
        );
    }

    /// <summary>
    /// The mark is on the operation whatever its shape (OT-CAT-120): an anonymous session opens a server stream, a client
    /// stream and a duplex operation, and the handler runs with no principal. The stub handler answers each with
    /// <c>END</c>. The operations mirror the lobby of <c>conformance/catalog/anonymous.catalog.json</c>.
    /// </summary>
    [Test]
    [Arguments("v1/public/lobby/watch")]
    [Arguments("v1/public/lobby/upload")]
    [Arguments("v1/public/lobby/chat")]
    public async Task AnonymousSessionOpensTheStreamingShapesTheCatalogMarks_OtSes316(string key)
    {
        await using var harness = SessionHarness.StartReady(allowAnonymous: true);
        await harness.HandshakeAsync(null).ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync(key).ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var end = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
        Expect.That(harness.Handler.EnteredCount == 1, $"entered {harness.Handler.EnteredCount}");
        Expect.That(
            harness.Handler.LastPrincipal is null,
            "the anonymous call carries a principal"
        );
        Expect.That(harness.Server.CloseCode is null, "the session closed");
    }

    [Test]
    public void TheDescriptorRefusesWhatTheCatalogRefuses_OtCat120_OtCat121()
    {
        var anonymous = new OperationDescriptor("a", CallShape.Unary, [], null);
        Expect.That(anonymous.Roles is null, "null roles was lost");
        var denyAll = new OperationDescriptor("a", CallShape.Unary, [], []);
        Expect.That(denyAll.Roles is { Count: 0 }, "empty roles was lost");
        Expect.Throws<ArgumentException>(() =>
            _ = new OperationDescriptor("a/client", CallShape.ClientChannel, [], null, "a")
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new OperationDescriptor("a/p", CallShape.Push, [], null, "a")
        );
        Expect.Throws<ArgumentException>(() =>
            _ = new OperationDescriptor(
                "a/open",
                CallShape.Duplex,
                [new ParameterSlot("id", SlotKind.NullableUuid)],
                null,
                "a",
                recordHub: true
            )
        );
    }

    /// <summary>
    /// Scenario <c>operations.json::zero-role-principal-calls-null-roles-operation</c> and
    /// <c>operations.json::empty-roles-unauthenticated</c>: an authenticated caller with zero roles may still call a
    /// <c>roles: null</c> operation when <c>AllowAnonymous</c> is <see langword="false"/>, while an anonymous session
    /// calling a <c>roles: []</c> operation gets 401 <c>unauthenticated</c> before OT-SES-312.
    /// </summary>
    [Test]
    public async Task ZeroRolePrincipalCallsNullRolesAndEmptyRolesIs401Unauthenticated_OtSes316()
    {
        await using (var authed = SessionHarness.StartReady(allowAnonymous: false))
        {
            await authed.HandshakeAsync("outsider").ConfigureAwait(false);
            var welcome = await authed
                .OpenOperationAsync("v1/public/welcome")
                .ConfigureAwait(false);
            await authed.WriteEndAsync(welcome).ConfigureAwait(false);
            await ExpectWelcomeAsync(authed, welcome, SessionCodecKind.MessagePack)
                .ConfigureAwait(false);
            Expect.That(
                authed.Handler.LastPrincipal?.Subject == "s3",
                authed.Handler.LastPrincipal?.Subject ?? "null"
            );
        }

        await using var anon = SessionHarness.StartReady(allowAnonymous: true);
        await anon.HandshakeAsync(null).ConfigureAwait(false);
        var locked = await anon.OpenOperationAsync("v1/public/locked").ConfigureAwait(false);
        await anon.WriteEndAsync(locked).ConfigureAwait(false);
        await ExpectUnauthenticatedAsync(anon, locked).ConfigureAwait(false);
    }

    private static async Task ExpectWelcomeAsync(
        SessionHarness harness,
        IDuplexStream stream,
        SessionCodecKind codec
    )
    {
        var message = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        Expect.That(
            message!.Payload.Span.SequenceEqual(ScriptableHandler.WelcomePayload(codec).Span),
            "the welcome payload"
        );
        var end = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    private static async Task ExpectUnauthenticatedAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        var problem = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(
            body.Status == 401 && body.Title == "unauthenticated",
            $"{body.Status} {body.Title}"
        );
    }
}
