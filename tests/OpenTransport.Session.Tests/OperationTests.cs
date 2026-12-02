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
}
