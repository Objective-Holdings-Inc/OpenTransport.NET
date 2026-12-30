// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>The ends of a call that meet a write, a revoker, a validation or a request body (OT-SES-824).</summary>
internal sealed partial class RestExpiryTests
{
    private const string MessagePackFrames = "application/vnd.opentransport.msgpack-frames";

    [Test]
    public async Task ACallIsEndedBeforeItsHandlerCanSeeTheCancellation()
    {
        var rig = new Rig();
        var cancelledFirst = false;
        rig.Host.BetweenEndSteps = call =>
            cancelledFirst = call.Token.IsCancellationRequested && !call.Ended.IsCompleted;
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        Expect.That(!cancelledFirst, "a handler could end its call before the call had ended");
    }

    [Test]
    public async Task RevocationsKeptForValidatingCallsDoNotGrowWithTheCallsOrWithRepeats()
    {
        var rig = new Rig();
        using var first = rig.Get("slow");
        using var second = rig.Get("slow");
        var servingFirst = rig.ServeAsync(first);
        var servingSecond = rig.ServeAsync(second);
        for (var i = 0; i < 100; i++)
        {
            await rig.Host.RevokeBySubjectAsync("s9", Rig.Issuer).ConfigureAwait(false);
        }

        await rig.Host.RevokeBySubjectAsync("s8", Rig.Issuer).ConfigureAwait(false);
        var kept = rig.Host.PendingRevocations;
        Expect.That(kept == 2, "kept " + kept);
        rig.Return();
        rig.Validate();
        await Task.WhenAll(servingFirst, servingSecond).WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(first.StatusCode == 200 && second.StatusCode == 200, "status");
        Expect.That(rig.Host.PendingRevocations == 0, "kept after the validations");
    }

    [Test]
    public async Task ARevocationRefusesTheRequestsThatHadArrivedAndNoLaterOne()
    {
        var rig = new Rig();
        using var before = rig.Get("slow");
        var servingBefore = rig.ServeAsync(before);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        using var after = rig.Get("slow");
        var servingAfter = rig.ServeAsync(after);
        rig.Return();
        rig.Validate();
        await TakenAsync(rig, before, servingBefore).ConfigureAwait(false);
        await servingAfter.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnauthenticated(before);
        Expect.That(after.StatusCode == 200, "status " + after.StatusCode);
    }

    [Test]
    public async Task AnUnaryWriteCutOffByTheRequestIsAbortedAndGetsNo401()
    {
        var rig = new Rig();
        using var exchange = rig.Get("member");
        using var gone = new CancellationTokenSource();
        exchange.Context.RequestAborted = gone.Token;
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        exchange.Hold();
        rig.Return();
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        await gone.CancelAsync().ConfigureAwait(false);
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.Truncated && exchange.StatusCode == 200, "not aborted");
        Expect.That(exchange.Taken.Length == 0, Text(exchange));
    }

    [Test]
    public async Task AStreamEndCutOffByTheRequestGetsNoProblemAfterIt()
    {
        var rig = new Rig();
        using var exchange = rig.Watch("member");
        using var gone = new CancellationTokenSource();
        exchange.Context.RequestAborted = gone.Token;
        exchange.Hold();
        rig.Items.Writer.Complete();
        var serving = rig.ServeAsync(exchange);
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        await gone.CancelAsync().ConfigureAwait(false);
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.Truncated && exchange.Taken.Length == 0, "not aborted");
    }

    [Test]
    public async Task EveryFailedCancellationCallbackReachesTheRevoker()
    {
        var rig = new Rig();
        using var first = rig.Open("member", "v1/logout/register");
        using var second = rig.Open("member", "v1/logout/register");
        var servingFirst = rig.ServeAsync(first);
        var servingSecond = rig.ServeAsync(second);
        await rig.AllWaiting(2).WaitAsync(Patience).ConfigureAwait(false);
        var thrown = await Expect
            .ThrowsAsync<AggregateException>(async () =>
                await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false)
            )
            .ConfigureAwait(false);
        Expect.That(thrown.InnerExceptions.Count == 2, "failures " + thrown.InnerExceptions.Count);
        rig.Return();
        // Both have answered before the deadline passes, so neither handler is abandoned.
        await second.Over.WaitAsync(Patience).ConfigureAwait(false);
        await TakenAsync(rig, first, servingFirst).ConfigureAwait(false);
        await servingSecond.WaitAsync(Patience).ConfigureAwait(false);
    }

    [Test]
    public async Task ACallbackThatFailsAfterTheRevokerStoppedWaitingIsLogged()
    {
        var rig = new Rig();
        using var log = new CapturedLog();
        var services = new ServiceCollection()
            .AddLogging(builder => builder.AddProvider(log))
            .BuildServiceProvider();
        await using var servicesLifetime = services.ConfigureAwait(false);
        using var exchange = rig.Open("member", "v1/logout/register/blocks");
        exchange.Context.RequestServices = services;
        var serving = rig.ServeAsync(exchange);
        await rig.AllWaiting(1).WaitAsync(Patience).ConfigureAwait(false);
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync().ConfigureAwait(false);
        await Expect
            .ThrowsAsync<OperationCanceledException>(async () =>
                await rig
                    .Host.RevokeBySubjectAsync("s1", Rig.Issuer, stopped.Token)
                    .ConfigureAwait(false)
            )
            .ConfigureAwait(false);
        // Before the handler returns: it would otherwise unregister a callback that has not started yet.
        await rig.CallbackRunning.WaitAsync(Patience).ConfigureAwait(false);
        rig.Return();
        await log.Failed.WaitAsync(Patience).ConfigureAwait(false);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
    }

    [Test]
    [Arguments("Basic dXNlcg==", null)]
    [Arguments("Bearer two words", null)]
    [Arguments("Bearer member", "?x=1")]
    public async Task EveryRefusalOfARequestThatCarriedAnAuthorizationIsNoStore(
        string authorization,
        string? query
    )
    {
        var rig = new Rig();
        using var exchange = rig.Get("member");
        exchange.Context.Request.Headers.Authorization = authorization;
        exchange.Context.Request.QueryString = new(query);
        await rig.ServeAsync(exchange).WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.StatusCode >= 400, "status " + exchange.StatusCode);
        Expect.That(exchange.Context.Response.Headers.CacheControl == "no-store", "Cache-Control");
    }

    [Test]
    public async Task AClientStreamCallExpiresBeforeTheStatus()
    {
        var rig = new Rig();
        using var exchange = rig.Upload("v1/upload");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
        Expect.That(rig.HandlerToken.IsCancellationRequested, "not cancelled");
    }

    [Test]
    public async Task AClientStreamHandlerThatReadsAStalledBodyExpiresAs401()
    {
        var rig = new Rig();
        using var exchange = rig.Upload("v1/upload/reads");
        var body = new Pipe();
        exchange.Context.Features.Set<IRequestBodyPipeFeature>(new BodyPipe(body.Reader));
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AClientStreamResponseBeingWrittenCompletesInsideTheDeadlineElseIsAborted(
        bool taken
    )
    {
        var rig = new Rig();
        using var exchange = rig.Upload("v1/upload");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        exchange.Hold();
        rig.Return();
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(4999));
        Expect.That(!exchange.Over.IsCompleted, "early");
        if (taken)
        {
            exchange.Release();
        }
        else
        {
            rig.Clock.Advance(Millisecond);
        }

        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == 200 && exchange.Truncated != taken, "aborted");
        Expect.That(Text(exchange) == (taken ? "\"done\"" : ""), Text(exchange));
    }

    [Test]
    public async Task AnAbandonedClientStreamHandlerThatReadsAgainIsCancelledWithoutTheRequest()
    {
        var rig = new Rig(ignoresCancellation: true);
        using var exchange = rig.Upload("v1/upload");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        var untouched = new Pipe();
        exchange.Context.Features.Set<IRequestBodyPipeFeature>(new BodyPipe(untouched.Reader));
        rig.Return();
        var read = await rig.ReadAgain.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(read is OperationCanceledException, "read " + read?.GetType().Name);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await serving.WaitAsync(Patience).ConfigureAwait(false);
    }

    [Test]
    public async Task AnEndedCallAnswersInTheMediaTypeTheCallerAccepts()
    {
        var rig = new Rig();
        using var unary = rig.Get("member");
        unary.Context.Request.Headers.Accept = "application/msgpack";
        var serving = rig.ServeAsync(unary);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        await TakenAsync(rig, unary, serving).ConfigureAwait(false);
        Expect.That(
            unary.Context.Response.ContentType == "application/problem+msgpack",
            unary.Context.Response.ContentType
        );
        var problem = RestHttp.ReadProblem(unary.Taken, SessionCodecKind.MessagePack);
        Expect.That(problem is { Status: 401 }, "problem");

        using var stream = rig.Watch("member");
        stream.Context.Request.Headers.Accept = MessagePackFrames;
        rig.Items.Writer.TryWrite(1);
        var streaming = rig.ServeAsync(stream);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        await TakenAsync(rig, stream, streaming).ConfigureAwait(false);
        var expected = new ArrayBufferWriter<byte>();
        FrameCodec.Write(
            expected,
            new SessionFrame(
                FrameType.Problem,
                ProblemCodes
                    .EncodeOrInternal(SessionCodecKind.MessagePack, ProblemCodes.Unauthenticated)
                    .Payload
            )
        );
        Expect.That(
            stream.Taken.AsSpan().EndsWith(expected.WrittenSpan),
            "PROBLEM not in MessagePack"
        );
    }

    [Test]
    public async Task AnUnary401ThatIsNotTakenIsAbortedAtTheDeadline()
    {
        var rig = new Rig();
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        exchange.Hold();
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(4999));
        Expect.That(!exchange.Aborted, "early");
        rig.Clock.Advance(Millisecond);
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.Truncated && exchange.StatusCode == 401, "not aborted");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AnErrorResponseOfAStreamBeingWrittenCompletesInsideTheDeadlineElseIsAborted(
        bool taken
    )
    {
        var rig = new Rig();
        using var exchange = rig.Open("member", "v1/watch/fails");
        exchange.Hold();
        var serving = rig.ServeAsync(exchange);
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(4999));
        Expect.That(!exchange.Over.IsCompleted, "early");
        if (taken)
        {
            exchange.Release();
        }
        else
        {
            rig.Clock.Advance(Millisecond);
        }

        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == 500 && exchange.Truncated != taken, "aborted");
    }

    [Test]
    public async Task AServerStreamOfATokenWithoutAnExpiryEndsAtTheMaximumCredentialLifetime()
    {
        var rig = new Rig();
        using var exchange = rig.Watch("no-expiry");
        rig.Items.Writer.TryWrite(1);
        var serving = rig.ServeAsync(exchange);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(3_605_000) - Millisecond);
        Expect.That(!exchange.Over.IsCompleted, "early");
        rig.Clock.Advance(Millisecond);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectFrames(exchange.Taken, 1);
    }

    [Test]
    public async Task AnAnonymousCallDoesNotExpire()
    {
        var rig = new Rig();
        using var exchange = rig.Open(null);
        rig.Items.Writer.TryWrite(1);
        var serving = rig.ServeAsync(exchange);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(3_606_000));
        Expect.That(!serving.IsCompleted, "ended");
        rig.Items.Writer.Complete();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == 200 && !exchange.Aborted, "status");
    }

    private sealed class CapturedLog : ILoggerProvider, ILogger
    {
        private readonly TaskCompletionSource _failed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        internal Task Failed => _failed.Task;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (exception?.GetBaseException().Message == "callback")
            {
                _failed.TrySetResult();
            }
        }

        public void Dispose() { }
    }
}
