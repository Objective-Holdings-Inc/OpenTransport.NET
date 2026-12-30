// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Threading.Tasks;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// A disposed host ends its authenticated calls with 503 <c>unavailable</c> and takes no new call. The specification
/// states the code for a REST request the server cannot take, not this end.
/// </summary>
internal sealed partial class RestExpiryTests
{
    [Test]
    public async Task DisposalEndsACallWithoutAStatusAs503()
    {
        var rig = new Rig();
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        var disposing = rig.Host.DisposeAsync().AsTask();
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnavailable(exchange);
        Expect.That(rig.HandlerToken.IsCancellationRequested, "not cancelled");
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await Task.WhenAll(serving, disposing).WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(rig.Host.TrackedCalls == 0, "tracked");
        await rig.Host.DisposeAsync().AsTask().WaitAsync(Patience).ConfigureAwait(false);
    }

    [Test]
    public async Task DisposalEndsAStreamWithAProblemAfterItsMessages()
    {
        var rig = new Rig();
        using var exchange = rig.Watch("member");
        rig.Items.Writer.TryWrite(1);
        var serving = rig.ServeAsync(exchange);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        var disposing = rig.Host.DisposeAsync().AsTask();
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await Task.WhenAll(serving, disposing).WaitAsync(Patience).ConfigureAwait(false);
        var expected = new ArrayBufferWriter<byte>();
        FrameCodec.Write(
            expected,
            new SessionFrame(FrameType.Message, Wires.Tick(SessionCodecKind.Json, 1))
        );
        FrameCodec.Write(
            expected,
            new SessionFrame(
                FrameType.Problem,
                ProblemCodes
                    .EncodeOrInternal(SessionCodecKind.Json, ProblemCodes.Unavailable)
                    .Payload
            )
        );
        Expect.That(exchange.StatusCode == 200 && !exchange.Truncated, "status");
        Expect.That(
            BytesEqual.Of(exchange.Taken, expected.WrittenMemory.ToArray()),
            Text(exchange)
        );
    }

    [Test]
    public async Task DisposalAnswersACallWhoseTokenIsStillBeingValidated()
    {
        var rig = new Rig();
        using var exchange = rig.Get("slow");
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        var disposing = rig.Host.DisposeAsync().AsTask();
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnavailable(exchange);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await Task.WhenAll(serving, disposing).WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(rig.Calls == 0 && rig.Host.TrackedCalls == 0, "handler ran or tracked");
    }

    [Test]
    [Arguments("member", 503)]
    [Arguments(null, 503)]
    public async Task ADisposedHostTakesNoNewCall(string? token, int status)
    {
        var rig = new Rig();
        await rig.Host.DisposeAsync().ConfigureAwait(false);
        using var exchange = rig.Open(token);
        await rig.ServeAsync(exchange).WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == status, "status " + exchange.StatusCode);
        Expect.That(!rig.Entered.IsCompleted, "handler ran");
    }

    [Test]
    public async Task ADisposedHostStillJudgesTheCredentialFirst()
    {
        var rig = new Rig();
        await rig.Host.DisposeAsync().ConfigureAwait(false);
        using var exchange = rig.Get("expires-now");
        var serving = rig.ServeAsync(exchange);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
    }

    [Test]
    public async Task ATokenExpiredWhenValidatedIsAnswered401ThoughTheHostIsDisposed()
    {
        var rig = new Rig();
        using var exchange = rig.Get("deaf-expired");
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        var disposing = rig.Host.DisposeAsync().AsTask();
        rig.Validate();
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        await disposing.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
    }

    [Test]
    public async Task DisposalDoesNotWaitForAHandlerThatDoesNotReturn()
    {
        var rig = new Rig(ignoresCancellation: true);
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        var disposing = rig.Host.DisposeAsync().AsTask();
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnavailable(exchange);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await disposing.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(!serving.IsCompleted, "the request ended under its handler");
        rig.Return();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
    }

    [Test]
    public async Task ARevocationOfACallThatDisposalIsEndingAnswers401()
    {
        var rig = new Rig(ignoresCancellation: true);
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        var disposing = rig.Host.DisposeAsync().AsTask();
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        rig.Return();
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        await disposing.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
    }

    [Test]
    public async Task AResponseBeingWrittenAtDisposalMayComplete()
    {
        var rig = new Rig();
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        exchange.Hold();
        rig.Return();
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        var disposing = rig.Host.DisposeAsync().AsTask();
        exchange.Release();
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        await disposing.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == 200 && Text(exchange) == "\"done\"", Text(exchange));
    }

    [Test]
    public async Task AServerThatDoesNotEndAResponseBeforeItsRequestIsNotAborted()
    {
        var rig = new Rig();
        using var exchange = rig.Get("member", kestrel: false);
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
        Expect.That(!exchange.Aborted, "aborted");
    }

    [Test]
    public async Task ARefusalThatComesAfterDisposalLeavesNoChallengeOnThe503()
    {
        var rig = new Rig();
        using var exchange = rig.Get("deaf-refused");
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        var disposing = rig.Host.DisposeAsync().AsTask();
        rig.Validate();
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        await disposing.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnavailable(exchange);
    }

    [Test]
    public async Task ASubjectRevokedWhileValidatingIsAnswered401ThoughTheHostIsDisposed()
    {
        var rig = new Rig();
        using var exchange = rig.Get("deaf");
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        var disposing = rig.Host.DisposeAsync().AsTask();
        rig.Validate();
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        await disposing.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
    }

    // A server whose completion only flushes (IIS) would otherwise leave the answer open while the handler runs.
    [Test]
    public async Task TheAnswerOfAnEndedCallStatesItsLength()
    {
        var rig = new Rig(ignoresCancellation: true);
        using var exchange = rig.Get("member", kestrel: false);
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(
            exchange.Context.Response.ContentLength == exchange.Taken.Length,
            "Content-Length " + exchange.Context.Response.ContentLength
        );
        rig.Return();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
    }

    private static void ExpectUnavailable(HeldExchange exchange)
    {
        var headers = exchange.Context.Response.Headers;
        Expect.That(
            exchange.StatusCode == 503 && !exchange.Truncated,
            "status " + exchange.StatusCode
        );
        Expect.That(headers.WWWAuthenticate.Count == 0, "WWW-Authenticate");
        Expect.That(headers.CacheControl == "no-store", "Cache-Control");
        var problem = RestHttp.ReadProblem(exchange.Taken);
        Expect.That(
            problem is { Status: 503, Title: "unavailable", Detail: null },
            "problem " + problem.Title
        );
    }
}
