// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class OperationTests
{
    [Test]
    public async Task OtSes310_UnknownOperationIs404()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/nope").ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 404 && body.Title == "unknown-operation", body.Title);
    }

    [Test]
    public async Task OtSes310_PushOpenIs405()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/items/notify").ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 405 && body.Title == "not-allowed", body.Title);
    }

    [Test]
    public async Task OtSes311_MissingParametersIsInvalidData()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/items/get/{id}").ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 400 && body.Title == "invalid-data", body.Title);
    }

    [Test]
    public async Task OtSes312_ForbiddenRoleIs403()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/alerts/raise").ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
    }

    /// <summary>Scenario <c>operations.json::empty-roles-denies-all</c> (OT-SES-312).</summary>
    [Test]
    public async Task OtSes312_EmptyRolesDeniesAllAuthenticatedCallers()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync("admin").ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/public/locked").ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        var body = harness.ReadProblem(problem!);
        Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        Expect.That(harness.Handler.EnteredCount == 0, "handler must not run");
    }

    /// <summary>Scenarios <c>operations.json::operation-role-override-forbidden</c> and <c>operation-role-override-allowed</c>.</summary>
    [Test]
    public async Task OtSes312_OperationRoleOverrideGovernsAccess()
    {
        await using (var denied = SessionHarness.StartReady())
        {
            await denied.HandshakeAsync("member").ConfigureAwait(false);
            var stream = await denied.OpenOperationAsync("v1/items/audit").ConfigureAwait(false);
            var problem = await denied.ReadStreamAsync(stream).ConfigureAwait(false);
            var body = denied.ReadProblem(problem!);
            Expect.That(body.Status == 403 && body.Title == "forbidden", body.Title);
        }

        await using var allowed = SessionHarness.StartReady();
        await allowed.HandshakeAsync("admin").ConfigureAwait(false);
        var ok = await allowed.OpenOperationAsync("v1/items/audit").ConfigureAwait(false);
        await allowed.WriteEndAsync(ok).ConfigureAwait(false);
        var message = await allowed.ReadStreamAsync(ok).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        var end = await allowed.ReadStreamAsync(ok).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    [Test]
    public async Task OtSes221_ReadyUnaryReturnsItemThenEnd()
    {
        await using var harness = SessionHarness.StartReady();
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var message = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
        var end = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(end is { Type: FrameType.End }, $"got {end?.Type}");
    }

    [Test]
    public async Task OtSes210_JsonCodecHandshakeAndCall()
    {
        await using var harness = SessionHarness.StartReady(codec: SessionCodecKind.Json);
        var authenticated = await harness.HandshakeAsync().ConfigureAwait(false);
        var body = harness.ReadAuthenticated(authenticated);
        Expect.That(body.ExpiresInMicroseconds == 300_000_000, $"{body.ExpiresInMicroseconds}");
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var message = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(message is { Type: FrameType.Message }, $"got {message?.Type}");
    }

    [Test]
    public async Task OtSes332_AHandlerProblemBeforeTheClientsEndStopsTheClientsSending()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.EchoProblem = ProblemCodes.InternalError;
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/echo").ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        await harness.Handler.HandleReturned.Task.ConfigureAwait(false);
        Expect.That(
            stream.PeerReset == StreamResetCode.Cancel,
            $"the server sent no STOP_SENDING cancel: {stream.PeerReset}"
        );
    }

    [Test]
    public async Task OtSes332_AHandlerProblemAfterTheClientsEndSendsNoStopSending()
    {
        await using var harness = SessionHarness.StartReady();
        harness.Handler.EchoProblem = ProblemCodes.InternalError;
        harness.Handler.EchoProblemAfterEnd = true;
        await harness.HandshakeAsync().ConfigureAwait(false);
        var stream = await harness.OpenOperationAsync("v1/echo").ConfigureAwait(false);
        await harness.WriteEndAsync(stream).ConfigureAwait(false);
        var problem = await harness.ReadStreamAsync(stream).ConfigureAwait(false);
        Expect.That(problem is { Type: FrameType.Problem }, $"got {problem?.Type}");
        await harness.Handler.HandleReturned.Task.ConfigureAwait(false);
        Expect.That(
            stream.PeerReset is null,
            $"the server stopped a finished direction: {stream.PeerReset}"
        );
    }
}
