// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Linq;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// A hub whose <c>security.roles</c> is <c>null</c> (format <c>1.1</c>, OT-CAT-120, 121): its operations inherit
/// anonymous unless they state their own roles. Scenarios <c>session.json::anonymous-hub</c>,
/// <c>anonymous-hub-streams</c> and <c>operations.json::zero-role-principal-calls-anonymous-hub</c>.
/// </summary>
internal sealed class AnonymousHubTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Scenario <c>session.json::anonymous-hub</c>: <c>v1/lounge/hello</c> is served on an anonymous session;
    /// <c>v1/lounge/members</c> is 401; the hub has no client channel.
    /// </summary>
    [Test]
    public async Task AnonymousSessionServesInheritedNullHubRoles_OtSes316()
    {
        await using var harness = SessionHarness.StartReady(allowAnonymous: true);
        await harness.HandshakeAsync(null).ConfigureAwait(false);

        var hello = await harness.OpenOperationAsync("v1/lounge/hello").ConfigureAwait(false);
        await harness.WriteEndAsync(hello).ConfigureAwait(false);
        await ExpectStringAsync(harness, hello, "hello").ConfigureAwait(false);
        Expect.That(
            harness.Handler.LastPrincipal is null,
            "the anonymous call carries a principal"
        );

        var members = await harness.OpenOperationAsync("v1/lounge/members").ConfigureAwait(false);
        await harness.WriteEndAsync(members).ConfigureAwait(false);
        await ExpectUnauthenticatedAsync(harness, members).ConfigureAwait(false);

        var channel = await harness.OpenOperationAsync("v1/lounge/client").ConfigureAwait(false);
        await harness.WriteEndAsync(channel).ConfigureAwait(false);
        await ExpectUnknownOperationAsync(harness, channel).ConfigureAwait(false);
    }

    /// <summary>
    /// Scenario <c>session.json::anonymous-hub-streams</c>: a server stream and a duplex that inherit null hub roles
    /// run with no principal.
    /// </summary>
    [Test]
    public async Task AnonymousSessionOpensInheritedNullHubStreams_OtSes316()
    {
        await using var harness = SessionHarness.StartReady(allowAnonymous: true);
        await harness.HandshakeAsync(null).ConfigureAwait(false);

        var feed = await harness.OpenOperationAsync("v1/lounge/feed").ConfigureAwait(false);
        await harness.WriteEndAsync(feed).ConfigureAwait(false);
        var feedEnd = await harness.ReadStreamAsync(feed).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(feedEnd is { Type: FrameType.End }, $"got {feedEnd?.Type}");
        Expect.That(harness.Handler.LastPrincipal is null, "feed principal");

        var talk = await harness.OpenOperationAsync("v1/lounge/talk").ConfigureAwait(false);
        await harness.WriteEndAsync(talk).ConfigureAwait(false);
        var talkEnd = await harness.ReadStreamAsync(talk).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(talkEnd is { Type: FrameType.End }, $"got {talkEnd?.Type}");
        Expect.That(harness.Handler.LastPrincipal is null, "talk principal");
    }

    /// <summary>
    /// Scenario <c>operations.json::zero-role-principal-calls-anonymous-hub</c>: an authenticated caller with zero
    /// roles may call an operation that inherits null hub roles, and is 403 on an operation of that hub with roles.
    /// </summary>
    [Test]
    public async Task ZeroRolePrincipalCallsInheritedNullHubRoles_OtSes316()
    {
        await using var harness = SessionHarness.StartReady(allowAnonymous: false);
        await harness.HandshakeAsync("outsider").ConfigureAwait(false);

        var hello = await harness.OpenOperationAsync("v1/lounge/hello").ConfigureAwait(false);
        await harness.WriteEndAsync(hello).ConfigureAwait(false);
        await ExpectStringAsync(harness, hello, "hello").ConfigureAwait(false);
        Expect.That(
            harness.Handler.LastPrincipal?.Subject == "s3",
            harness.Handler.LastPrincipal?.Subject ?? "null"
        );

        var members = await harness.OpenOperationAsync("v1/lounge/members").ConfigureAwait(false);
        await harness.WriteEndAsync(members).ConfigureAwait(false);
        await ExpectForbiddenAsync(harness, members).ConfigureAwait(false);
    }

    private static async Task ExpectStringAsync(
        SessionHarness harness,
        IDuplexStream stream,
        string value
    )
    {
        var message = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        Expect.That(
            message!.Payload.Span.SequenceEqual(
                ScriptableHandler.StringPayload(SessionCodecKind.MessagePack, value).Span
            ),
            "payload"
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

    private static async Task ExpectForbiddenAsync(SessionHarness harness, IDuplexStream stream)
    {
        var problem = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", $"{body.Status} {body.Title}");
    }

    private static async Task ExpectUnknownOperationAsync(
        SessionHarness harness,
        IDuplexStream stream
    )
    {
        var problem = await harness.ReadStreamAsync(stream).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(
            body.Status == 404 && body.Title == "unknown-operation",
            $"{body.Status} {body.Title}"
        );
    }
}
