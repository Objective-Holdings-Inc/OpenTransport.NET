// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// Anonymous hub scenarios (OT-CAT-120, OT-CAT-121, OT-SES-226, OT-SES-253, OT-SES-316):
/// <c>session.json::anonymous-hub</c>, <c>session.json::anonymous-hub-streams</c>,
/// <c>operations.json::zero-role-principal-calls-anonymous-hub</c>, and
/// <c>refresh.json::refresh-demotes-keeps-inherited-null-roles-stream</c>.
/// </summary>
internal sealed class AnonymousHubTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(2);

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task AnonymousHub_SessionJson(SessionTransportKind transport)
    {
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            allowAnonymous: true
        );
        _ = await harness.HandshakeAsync(null).ConfigureAwait(false);

        var hello = await harness.OpenOperationAsync("v1/lounge/hello").ConfigureAwait(false);
        await harness.WriteEndAsync(hello).ConfigureAwait(false);
        var reply = await harness.ReadStreamAsync(hello).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(reply is { Type: FrameType.Message }, $"got {reply?.Type}");
        var end = await harness.ReadStreamAsync(hello).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
        Expect.That(harness.Handler.LastPrincipal is null, "anonymous hub had a principal");

        var members = await harness.OpenOperationAsync("v1/lounge/members").ConfigureAwait(false);
        var membersProblem = await harness
            .ReadStreamAsync(members)
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        Expect.That(membersProblem is { Type: FrameType.Problem }, $"got {membersProblem?.Type}");
        var membersRefusal = harness.ReadProblem(membersProblem!);
        Expect.That(
            membersRefusal.Status == 401 && membersRefusal.Title == "unauthenticated",
            $"{membersRefusal.Status} {membersRefusal.Title}"
        );

        var channel = await harness.OpenOperationAsync("v1/lounge/client").ConfigureAwait(false);
        var channelProblem = await harness
            .ReadStreamAsync(channel)
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        Expect.That(channelProblem is { Type: FrameType.Problem }, $"got {channelProblem?.Type}");
        var channelRefusal = harness.ReadProblem(channelProblem!);
        Expect.That(
            channelRefusal.Status == 404 && channelRefusal.Title == "unknown-operation",
            $"{channelRefusal.Status} {channelRefusal.Title}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task AnonymousHubStreams_SessionJson(SessionTransportKind transport)
    {
        await using var harness = SessionHarness.StartReady(
            transport: transport,
            allowAnonymous: true
        );
        _ = await harness.HandshakeAsync(null).ConfigureAwait(false);

        var feed = await harness.OpenOperationAsync("v1/lounge/feed").ConfigureAwait(false);
        await harness.WriteEndAsync(feed).ConfigureAwait(false);
        var feedEnd = await harness.ReadStreamAsync(feed).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(feedEnd is { Type: FrameType.End }, $"feed got {feedEnd?.Type}");

        var talk = await harness.OpenOperationAsync("v1/lounge/talk").ConfigureAwait(false);
        await harness.WriteEndAsync(talk).ConfigureAwait(false);
        var talkEnd = await harness.ReadStreamAsync(talk).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(talkEnd is { Type: FrameType.End }, $"talk got {talkEnd?.Type}");
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task ZeroRolePrincipalCallsAnonymousHub_OperationsJson(
        SessionTransportKind transport
    )
    {
        await using var harness = SessionHarness.StartReady(transport: transport);
        _ = await harness.HandshakeAsync("outsider").ConfigureAwait(false);

        var hello = await harness.OpenOperationAsync("v1/lounge/hello").ConfigureAwait(false);
        await harness.WriteEndAsync(hello).ConfigureAwait(false);
        var reply = await harness.ReadStreamAsync(hello).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(reply is { Type: FrameType.Message }, $"got {reply?.Type}");
        var end = await harness.ReadStreamAsync(hello).WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");

        var members = await harness.OpenOperationAsync("v1/lounge/members").ConfigureAwait(false);
        var membersProblem = await harness
            .ReadStreamAsync(members)
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        Expect.That(membersProblem is { Type: FrameType.Problem }, $"got {membersProblem?.Type}");
        var membersRefusal = harness.ReadProblem(membersProblem!);
        Expect.That(
            membersRefusal.Status == 403 && membersRefusal.Title == "forbidden",
            $"{membersRefusal.Status} {membersRefusal.Title}"
        );
    }

    [Test]
    [Arguments(SessionTransportKind.WebTransport)]
    [Arguments(SessionTransportKind.WebSocket)]
    public async Task RefreshDemotesKeepsInheritedNullRolesStream_RefreshJson(
        SessionTransportKind transport
    )
    {
        await using var harness = SessionHarness.StartReady(transport: transport);
        harness.Handler.Holds["v1/lounge/feed"] = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _ = await harness.HandshakeAsync("member").ConfigureAwait(false);

        var ready = harness
            .Server.WhenClientChannelReadyAsync("v1/items", CancellationToken.None)
            .AsTask();
        var items = await harness.OpenOperationAsync("v1/items/client").ConfigureAwait(false);
        await harness.WriteEndAsync(items).ConfigureAwait(false);
        Expect.That(await ready.WaitAsync(Bound).ConfigureAwait(false), "channel is not ready");

        var feed = await harness.OpenOperationAsync("v1/lounge/feed").ConfigureAwait(false);
        await harness.Handler.Entered.Task.WaitAsync(Bound).ConfigureAwait(false);
        var feedRead = harness.ReadStreamAsync(feed);

        var rejudged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Concurrent pass: wait for every branch, not one stream's finally (OT-SES-253).
        harness.Server.OnRejudgeLiveFinished = () => rejudged.TrySetResult();
        harness.Time.Advance(TimeSpan.FromMilliseconds(150_000));
        await harness.WriteRefreshAsync("member-demoted").ConfigureAwait(false);
        var refreshed = await harness.ReadControlAsync().WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(refreshed is { Type: FrameType.Refreshed }, $"got {refreshed?.Type}");
        await rejudged.Task.WaitAsync(Bound).ConfigureAwait(false);

        var itemsProblem = await harness
            .ReadStreamAsync(items)
            .WaitAsync(Bound)
            .ConfigureAwait(false);
        Expect.That(itemsProblem is { Type: FrameType.Problem }, $"got {itemsProblem?.Type}");
        var itemsRefusal = harness.ReadProblem(itemsProblem!);
        Expect.That(
            itemsRefusal.Status == 403 && itemsRefusal.Title == "forbidden",
            $"{itemsRefusal.Status} {itemsRefusal.Title}"
        );
        Expect.That(
            !feedRead.IsCompleted,
            "the inherited null-roles server-stream was ended on refresh"
        );

        harness.Handler.Holds["v1/lounge/feed"].TrySetResult();
        var end = await feedRead.WaitAsync(Bound).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }
}
