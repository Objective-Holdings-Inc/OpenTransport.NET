// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using OpenTransport.Session.Tests;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// OT-SES-824: an authenticated REST call ends when its token expires or is revoked. The clock is a test's, so no test
/// waits for time to pass; a timeout only fails a test whose call never ends.
/// </summary>
[SuppressMessage(
    "Reliability",
    "CA2025:Ensure tasks using 'IDisposable' instances complete before the instances are disposed",
    Justification = "Every test awaits the serving task of an exchange before the exchange leaves its scope."
)]
internal sealed partial class RestExpiryTests
{
    // member tokens live 300 s; the default grace is 5 s.
    private static readonly TimeSpan ToDeadline = TimeSpan.FromMilliseconds(305_000);
    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Test]
    [Arguments("expired-in-tolerance")]
    [Arguments("expires-now")]
    public async Task ATokenAlreadyExpiredIsRefusedWhateverTheValidatorTolerates(string token)
    {
        var rig = new Rig();
        using var exchange = rig.Get(token);
        var serving = rig.ServeAsync(exchange);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
        Expect.That(rig.Calls == 0, "handler ran");
        Expect.That(rig.Host.TrackedCalls == 0, "tracked");
    }

    [Test]
    public async Task AnUnaryCallEndsAtExpiryPlusGraceAndNotAMillisecondBefore()
    {
        var rig = new Rig();
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline - Millisecond);
        Expect.That(!serving.IsCompleted && !rig.HandlerToken.IsCancellationRequested, "early");
        rig.Clock.Advance(Millisecond);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
        Expect.That(rig.HandlerToken.IsCancellationRequested, "not cancelled");
        Expect.That(rig.Host.TrackedCalls == 0, "tracked");
    }

    [Test]
    public async Task AnUnaryCallThatAnswersInsideTheGraceIs200()
    {
        var rig = new Rig();
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline - Millisecond);
        rig.Return();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == 200 && !exchange.Truncated, "status");
        Expect.That(Text(exchange) == "\"done\"", Text(exchange));
    }

    [Test]
    public async Task ATokenWithoutAnExpiryEndsAtTheMaximumCredentialLifetime()
    {
        var rig = new Rig(lifetime: TimeSpan.FromSeconds(60));
        using var exchange = rig.Get("no-expiry");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(65) - Millisecond);
        Expect.That(!serving.IsCompleted && !rig.HandlerToken.IsCancellationRequested, "early");
        rig.Clock.Advance(Millisecond);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
    }

    [Test]
    public async Task AServerStreamWithoutAFrameReadyExpiresAs401()
    {
        var rig = new Rig();
        using var exchange = rig.Watch("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
    }

    [Test]
    public async Task AServerStreamExpiresWithAProblemAfterItsMessages()
    {
        var rig = new Rig();
        using var exchange = rig.Watch("member");
        rig.Items.Writer.TryWrite(1);
        var serving = rig.ServeAsync(exchange);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline - Millisecond);
        Expect.That(!serving.IsCompleted && !rig.HandlerToken.IsCancellationRequested, "early");
        rig.Clock.Advance(Millisecond);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == 200 && !exchange.Truncated, "status");
        ExpectFrames(exchange.Taken, 1);
        Expect.That(rig.HandlerToken.IsCancellationRequested, "not cancelled");
    }

    [Test]
    public async Task SubjectRevokerRevokesActiveRestCallAndDetachesOnHostDispose()
    {
        var backplane = new InMemoryBackplane();
        await using var revoker = new SubjectRevoker(
            backplane,
            static (_, _, _) => ValueTask.FromResult(false)
        );
        await revoker.StartAsync().ConfigureAwait(false);

        var rig = new Rig();
        rig.Host.AttachSubjectRevoker(revoker);
        using var matching = rig.Watch("member");
        rig.Items.Writer.TryWrite(1);
        var servingMatching = rig.ServeAsync(matching);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(rig.Host.CountBySubject("s1", Rig.Issuer) == 1, "active rest call");

        await revoker.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        await TakenAsync(rig, matching, servingMatching).ConfigureAwait(false);
        Expect.That(rig.Host.CountBySubject("s1", Rig.Issuer) == 0, "revoked via SubjectRevoker");

        Expect.That(revoker.AttachedHostCount == 1, "rest host attached");
        await rig.Host.DisposeAsync().ConfigureAwait(false);
        Expect.That(revoker.AttachedHostCount == 0, "rest host dispose detached");
    }

    [Test]
    public async Task RevocationEndsOnlyTheMatchingSubjectAndNeverAnAnonymousCall()
    {
        var rig = new Rig();
        using var matching = rig.Watch("member");
        using var other = rig.Watch("other");
        using var anonymous = rig.Open(null);
        rig.Items.Writer.TryWrite(1);
        var servingMatching = rig.ServeAsync(matching);
        // The first stream takes the one item, and has its 200, before the others start.
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        var servingOther = rig.ServeAsync(other);
        var servingAnonymous = rig.ServeAsync(anonymous);
        await rig.AllWaiting(2).WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(rig.Host.CountBySubject("s1", Rig.Issuer) == 1, "s1");
        Expect.That(rig.Host.CountBySubject("s1", "https://elsewhere.example") == 0, "issuer");
        Expect.That(rig.Host.CountBySubject("s2", Rig.Issuer) == 1, "s2");

        Expect.That(
            await rig.Host.RevokeBySubjectAsync("s1", "nobody").ConfigureAwait(false) == 0,
            "0"
        );
        var revoked = await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        Expect.That(revoked == 1, "revoked " + revoked);
        Expect.That(rig.Host.CountBySubject("s1", Rig.Issuer) == 0, "an ending call counted");
        Expect.That(
            await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false) == 0,
            "revoked twice"
        );
        var ended = await Task.WhenAny(matching.Over, other.Over, anonymous.Over)
            .WaitAsync(Patience)
            .ConfigureAwait(false);
        Expect.That(ended == matching.Over, "another call ended");
        await TakenAsync(rig, matching, servingMatching).ConfigureAwait(false);
        Expect.That(matching.StatusCode == 200 && !matching.Truncated, "status");
        ExpectFrames(matching.Taken, 1);

        // The anonymous stream runs on past the maximum credential lifetime.
        rig.Clock.Advance(TimeSpan.FromHours(25));
        await TakenAsync(rig, other, servingOther).ConfigureAwait(false);
        Expect.That(!servingAnonymous.IsCompleted, "anonymous ended");
        rig.Items.Writer.Complete();
        await servingAnonymous.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(
            !Text(anonymous).Contains("unauthenticated", StringComparison.Ordinal),
            "ended"
        );
        Expect.That(rig.Host.TrackedCalls == 0, "tracked");
    }

    [Test]
    public async Task ARevocationWhileTheTokenIsValidatedRefusesTheRequest()
    {
        var rig = new Rig();
        using var exchange = rig.Get("slow");
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(rig.Host.CountBySubject("s1", Rig.Issuer) == 0, "counted while validating");
        Expect.That(
            await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false) == 0,
            "count"
        );
        rig.Validate();
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
        Expect.That(rig.Calls == 0, "handler ran");
    }

    [Test]
    public async Task AnotherSubjectRevokedDuringValidationLeavesTheRequestAlone()
    {
        var rig = new Rig();
        using var exchange = rig.Get("slow");
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s2", Rig.Issuer).ConfigureAwait(false);
        rig.Validate();
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Return();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == 200, "status " + exchange.StatusCode);
    }

    [Test]
    public async Task AResultGivenAfterTheEndIsNotUsed()
    {
        var rig = new Rig(ignoresCancellation: true);
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        // The 401 is not written beside the handler.
        Expect.That(exchange.Taken.Length == 0 && !serving.IsCompleted, "did not wait");
        rig.Return();
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
    }

    [Test]
    public async Task AHandlerThatDoesNotReturnIsAbandonedAtTheDeadlineWith401()
    {
        var rig = new Rig(ignoresCancellation: true);
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(4999));
        Expect.That(!serving.IsCompleted && exchange.Taken.Length == 0, "early");
        rig.Clock.Advance(Millisecond);
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        // The request, and with it its services, lasts as long as the handler does.
        Expect.That(!serving.IsCompleted, "the request ended under its handler");
        rig.Return();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(rig.Host.TrackedCalls == 0, "tracked");
    }

    [Test]
    public async Task A401ThatIsNotTakenAfterAbandonmentIsAbortedAfterOneFurtherDeadline()
    {
        var rig = new Rig(ignoresCancellation: true);
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        exchange.Hold();
        rig.Clock.Advance(ToDeadline);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(4999));
        Expect.That(!exchange.Aborted && !exchange.Over.IsCompleted, "early");
        rig.Clock.Advance(Millisecond);
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.Truncated, "not aborted");
        rig.Return();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
    }

    [Test]
    public async Task AServerStreamHandlerThatDoesNotReturnIsAbortedWithoutAProblem()
    {
        var rig = new Rig(ignoresCancellation: true);
        using var exchange = rig.Watch("member");
        rig.Items.Writer.TryWrite(1);
        var serving = rig.ServeAsync(exchange);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(4999));
        Expect.That(!exchange.Aborted, "early");
        rig.Clock.Advance(Millisecond);
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.Truncated, "not aborted");
        ExpectMessagesOnly(exchange.Taken, 1);
        rig.Items.Writer.Complete();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AMessageTheTransportHasNotTakenIsAbortedAtOnce(bool revoked)
    {
        var rig = new Rig();
        using var exchange = rig.Watch("member");
        exchange.Hold();
        rig.Items.Writer.TryWrite(1);
        var serving = rig.ServeAsync(exchange);
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        if (revoked)
        {
            await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        }
        else
        {
            rig.Clock.Advance(ToDeadline);
        }

        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.Truncated && exchange.Taken.Length == 0, "not aborted");
    }

    [Test]
    public async Task TheNextItemIsAskedForOnlyAfterTheWriteOfTheLastOneIsTaken()
    {
        var rig = new Rig();
        using var exchange = rig.Watch("member");
        exchange.Hold();
        rig.Items.Writer.TryWrite(1);
        rig.Items.Writer.TryWrite(2);
        var serving = rig.ServeAsync(exchange);
        var waiting = rig.Waiting;
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        // The stream's iterator runs synchronously up to its next yield, so a runtime that asked for the next item
        // before writing this one would already have taken item 2 from the channel. Item 2 must still be there, and
        // nothing may be taken yet.
        Expect.That(
            rig.Items.Reader.TryPeek(out var next) && next == 2 && exchange.Taken.Length == 0,
            "the next item was asked for before the write of the first was taken"
        );
        exchange.Release();
        await waiting.WaitAsync(Patience).ConfigureAwait(false);
        ExpectMessagesOnly(exchange.Taken, 2);
        rig.Items.Writer.Complete();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AProblemFrameIsAbortedWhenNotTakenByTheDeadline(bool taken)
    {
        var rig = new Rig();
        using var exchange = rig.Watch("member");
        rig.Items.Writer.TryWrite(1);
        var serving = rig.ServeAsync(exchange);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        exchange.Hold();
        rig.Clock.Advance(ToDeadline);
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(4999));
        Expect.That(!exchange.Aborted && !exchange.Over.IsCompleted, "early");
        if (taken)
        {
            exchange.Release();
        }
        else
        {
            rig.Clock.Advance(Millisecond);
        }

        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        Expect.That(exchange.Truncated != taken, "aborted " + exchange.Truncated);
        if (taken)
        {
            ExpectFrames(exchange.Taken, 1);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AnUnaryResponseBeingWrittenCompletesInsideTheDeadlineElseIsAborted(bool taken)
    {
        var rig = new Rig();
        using var exchange = rig.Get("member");
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        exchange.Hold();
        rig.Return();
        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(4999));
        Expect.That(!exchange.Aborted && !exchange.Over.IsCompleted, "early");
        if (taken)
        {
            exchange.Release();
        }
        else
        {
            rig.Clock.Advance(Millisecond);
        }

        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == 200, "status");
        Expect.That(exchange.Truncated != taken, "aborted " + exchange.Truncated);
        Expect.That(Text(exchange) == (taken ? "\"done\"" : ""), Text(exchange));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TheEndOfTheCredentialWinsOverARequestTimeout(bool revoked)
    {
        var rig = new Rig(ignoresCancellation: true);
        using var exchange = rig.Get("member");
        // As a request-timeout middleware does: its own token as RequestAborted, and 503 for the cancellation it caused.
        using var timeout = new CancellationTokenSource();
        exchange.Context.RequestAborted = timeout.Token;
        var serving = rig.ServeAsync(exchange);
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        if (revoked)
        {
            await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        }

        await timeout.CancelAsync().ConfigureAwait(false);
        rig.Return();
        if (revoked)
        {
            await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
            ExpectUnauthenticated(exchange);
        }
        else
        {
            await Expect
                .ThrowsAsync<OperationCanceledException>(() => serving.WaitAsync(Patience))
                .ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ACallWhoseRequestBodyIsStillArrivingExpiresAs401()
    {
        var rig = new Rig();
        using var exchange = rig.Watch("member");
        var body = new Pipe();
        exchange.Context.Features.Set<IRequestBodyPipeFeature>(new BodyPipe(body.Reader));
        var serving = rig.ServeAsync(exchange);
        await rig.Admitted.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
        Expect.That(!rig.Entered.IsCompleted, "handler ran");
    }

    [Test]
    public async Task AThrowOfTheHandlerAfterTheEndIsNoAnswerAndIsNotMapped()
    {
        var mapper = new RecordingMapper();
        var rig = new Rig(mapper: mapper);
        using var exchange = rig.Open("member", "v1/logout/throws");
        var serving = rig.ServeAsync(exchange);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
        Expect.That(mapper.Calls == 0, "mapped");
    }

    [Test]
    public async Task ACallOfARolesNullOperationThatCarriedATokenExpires()
    {
        var rig = new Rig();
        using var exchange = rig.Open("member");
        rig.Items.Writer.TryWrite(1);
        var serving = rig.ServeAsync(exchange);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectFrames(exchange.Taken, 1);
    }

    [Test]
    public async Task AnEmptyStreamIsItsEndAlone()
    {
        var rig = new Rig();
        using var exchange = rig.Watch("member");
        rig.Items.Writer.Complete();
        await rig.ServeAsync(exchange).WaitAsync(Patience).ConfigureAwait(false);
        var expected = new ArrayBufferWriter<byte>();
        FrameCodec.Write(expected, SessionFrame.End);
        Expect.That(exchange.StatusCode == 200, "status " + exchange.StatusCode);
        Expect.That(BytesEqual.Of(exchange.Taken, expected.WrittenMemory.ToArray()), "frames");
    }

    [Test]
    public async Task AHandlerMayRevokeItsOwnSubject()
    {
        var rig = new Rig();
        using var exchange = rig.Open("revokes-itself", "v1/logout");
        var serving = rig.ServeAsync(exchange);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectUnauthenticated(exchange);
    }

    [Test]
    public void TheServerOptionsKeepTheirBounds()
    {
        var options = new RestHostOptions(new RestValidator());
        var host = RestHost.Start(options);
        Expect.That(host.MaximumCredentialLifetime == TimeSpan.FromHours(1), "lifetime");
        Expect.That(host.ExpiryGrace == TimeSpan.FromSeconds(5), "grace");
        Expect.That(host.TerminalWriteDeadline == TimeSpan.FromSeconds(5), "deadline");
        _ = RestHost.Start(options, TimeSpan.FromSeconds(30), TimeSpan.Zero, TimeSpan.FromTicks(1));
        _ = RestHost.Start(
            options,
            TimeSpan.FromHours(24),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromSeconds(30)
        );
        var tick = TimeSpan.FromTicks(1);
        Action[] refused =
        [
            () =>
                _ = RestHost.Start(
                    options,
                    maximumCredentialLifetime: TimeSpan.FromSeconds(30) - tick
                ),
            () =>
                _ = RestHost.Start(
                    options,
                    maximumCredentialLifetime: TimeSpan.FromHours(24) + tick
                ),
            () => _ = RestHost.Start(options, expiryGrace: -tick),
            () => _ = RestHost.Start(options, expiryGrace: TimeSpan.FromSeconds(30) + tick),
            () => _ = RestHost.Start(options, terminalWriteDeadline: TimeSpan.Zero),
            () =>
                _ = RestHost.Start(options, terminalWriteDeadline: TimeSpan.FromSeconds(30) + tick),
        ];
        foreach (var build in refused)
        {
            Expect.Throws<ArgumentOutOfRangeException>(build);
        }
    }

    [Test]
    public async Task OverKestrelAStreamEndsWithAProblemWhenItsTokenExpires()
    {
        var rig = new Rig();
        var app = await rig.ListenAsync().ConfigureAwait(false);
        await using var appLifetime = app.ConfigureAwait(false);
        using var client = Rig.Client(app);
        rig.Items.Writer.TryWrite(1);
        using var request = Rig.WatchRequest("member");
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(Patience)
            .ConfigureAwait(false);
        await rig.Waiting.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(ToDeadline);
        var body = await response
            .Content.ReadAsByteArrayAsync()
            .WaitAsync(Patience)
            .ConfigureAwait(false);
        Expect.That(response.StatusCode == HttpStatusCode.OK, "status");
        ExpectFrames(body, 1);
    }

    [Test]
    public async Task OverKestrelAMessageAPeerDoesNotReadIsAborted()
    {
        // Larger than the buffers of a loopback connection, so the write stays in flight while nothing is read.
        var rig = new Rig(payload: 64 * 1024 * 1024);
        var app = await rig.ListenAsync().ConfigureAwait(false);
        await using var appLifetime = app.ConfigureAwait(false);
        using var client = Rig.Client(app);
        rig.Items.Writer.TryWrite(1);
        using var request = Rig.WatchRequest("member");
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(Patience)
            .ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        await Expect
            .ThrowsAsync<HttpRequestException>(() =>
                response.Content.ReadAsByteArrayAsync().WaitAsync(Patience)
            )
            .ConfigureAwait(false);
    }

    // An ended call that answered is held until its client has had the deadline to take the response.
    private static async Task TakenAsync(Rig rig, HeldExchange exchange, Task serving)
    {
        await exchange.Over.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        await serving.WaitAsync(Patience).ConfigureAwait(false);
    }

    private static string Text(HeldExchange exchange) => Encoding.UTF8.GetString(exchange.Taken);

    private static void ExpectUnauthenticated(HeldExchange exchange)
    {
        var headers = exchange.Context.Response.Headers;
        Expect.That(
            exchange.StatusCode == 401 && !exchange.Truncated,
            "status " + exchange.StatusCode
        );
        Expect.That(headers.WWWAuthenticate == "Bearer", "WWW-Authenticate");
        Expect.That(headers.CacheControl == "no-store", "Cache-Control");
        Expect.That(headers.ContentType == "application/problem+json", "Content-Type");
        var problem = RestHttp.ReadProblem(exchange.Taken);
        Expect.That(
            problem is { Status: 401, Title: "unauthenticated", Detail: null },
            "problem " + problem.Title
        );
    }

    // The MESSAGE frames, then PROBLEM 401 unauthenticated and nothing after it.
    private static void ExpectFrames(byte[] body, int messages)
    {
        var expected = new ArrayBufferWriter<byte>();
        for (var i = 1; i <= messages; i++)
        {
            FrameCodec.Write(
                expected,
                new SessionFrame(FrameType.Message, Wires.Tick(SessionCodecKind.Json, i))
            );
        }

        var encoded = ProblemCodes.EncodeOrInternal(
            SessionCodecKind.Json,
            ProblemCodes.Unauthenticated
        );
        FrameCodec.Write(expected, new SessionFrame(FrameType.Problem, encoded.Payload));
        Expect.That(BytesEqual.Of(body, expected.WrittenMemory.ToArray()), "frames");
    }

    private static void ExpectMessagesOnly(byte[] body, int messages)
    {
        var expected = new ArrayBufferWriter<byte>();
        for (var i = 1; i <= messages; i++)
        {
            FrameCodec.Write(
                expected,
                new SessionFrame(FrameType.Message, Wires.Tick(SessionCodecKind.Json, i))
            );
        }

        Expect.That(BytesEqual.Of(body, expected.WrittenMemory.ToArray()), "messages");
    }

    private sealed class BodyPipe(PipeReader reader) : IRequestBodyPipeFeature
    {
        public PipeReader Reader { get; } = reader;
    }

    private sealed class RecordingMapper : IOpenTransportExceptionMapper
    {
        internal int Calls { get; private set; }

        public ValueTask<Problem?> MapAsync(
            Exception exception,
            CallContext context,
            CancellationToken cancellationToken
        )
        {
            Calls++;
            return ValueTask.FromResult<Problem?>(null);
        }
    }

    /// <summary>One REST host, its clock, its validator and three operations whose handlers a test steers.</summary>
    private sealed class Rig : ICredentialValidator, IOpenTransportRateLimiter
    {
        internal const string Issuer = "https://issuer.example";

        private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly TaskCompletionSource _entered = Signal();
        private readonly TaskCompletionSource _validating = Signal();
        private readonly TaskCompletionSource _validated = Signal();
        private readonly TaskCompletionSource _validatorReturned = Signal();
        private readonly TaskCompletionSource _return = Signal();
        private readonly Channel<bool> _waiting = Channel.CreateUnbounded<bool>();
        private readonly bool _ignoresCancellation;
        private readonly int _payload;

        internal Rig(
            TimeSpan? lifetime = null,
            bool ignoresCancellation = false,
            int payload = 0,
            IOpenTransportExceptionMapper? mapper = null,
            TimeSpan? validationDeadline = null
        )
        {
            _ignoresCancellation = ignoresCancellation;
            _payload = payload;
            var options = new RestHostOptions(this, Clock)
            {
                ExceptionMapper = mapper,
                RateLimiter = this,
            };
            Host = RestHost.Start(
                options,
                maximumCredentialLifetime: lifetime,
                credentialValidationDeadline: validationDeadline
            );
        }

        private readonly TaskCompletionSource<Exception?> _readAgain = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource<bool> _scopeDisposed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        private readonly TaskCompletionSource _callbackRunning = Signal();

        private readonly TaskCompletionSource _admitted = Signal();

        /// <summary>A call passed authentication and authorization; its body is read next.</summary>
        internal Task Admitted => _admitted.Task;

        public ValueTask<bool> AllowAsync(
            CallRateLimitContext context,
            CancellationToken cancellationToken
        )
        {
            _admitted.TrySetResult();
            return ValueTask.FromResult(true);
        }

        internal Task<Exception?> ReadAgain => _readAgain.Task;

        internal Task CallbackRunning => _callbackRunning.Task;

        internal Task<bool> ScopeDisposedUnderHandler => _scopeDisposed.Task;

        internal ManualTimeProvider Clock { get; } = new(Start);

        internal RestHost Host { get; }

        internal Channel<int> Items { get; } = Channel.CreateUnbounded<int>();

        internal int Calls { get; private set; }

        internal CancellationToken HandlerToken { get; private set; }

        internal Task Entered => _entered.Task;

        internal Task Validating => _validating.Task;

        internal CancellationToken ValidationToken { get; private set; }

        /// <summary>A server stream has written what it had and waits for its next item.</summary>
        internal Task Waiting => AllWaiting(1);

        internal async Task AllWaiting(int streams)
        {
            for (var i = 0; i < streams; i++)
            {
                _ = await _waiting.Reader.ReadAsync().ConfigureAwait(false);
            }
        }

        internal void Return() => _return.TrySetResult();

        internal void Validate() => _validated.TrySetResult();

        internal Task ValidatorReturned => _validatorReturned.Task;

        internal HeldExchange Get(string token, bool kestrel = true) =>
            new("GET", "/v1/items", token, kestrel);

        internal HeldExchange Watch(string token) => new("POST", "/v1/watch", token);

        internal HeldExchange Open(string? token, string path = "v1/open/watch") =>
            new(
                path.StartsWith("v1/logout", StringComparison.Ordinal) ? "GET" : "POST",
                "/" + path,
                token
            );

        internal HeldExchange Upload(string path)
        {
            var exchange = new HeldExchange("POST", "/" + path, "member");
            exchange.Context.Request.ContentType = "application/vnd.opentransport.json-frames";
            exchange.Context.Request.Headers.Accept = "application/json";
            var frames = new ArrayBufferWriter<byte>();
            FrameCodec.Write(frames, SessionFrame.End);
            exchange.Context.Request.Body = new System.IO.MemoryStream(
                frames.WrittenSpan.ToArray()
            );
            return exchange;
        }

        internal Task ServeAsync(HeldExchange exchange)
        {
            var path = exchange.Context.Request.Path.Value![1..];
            return RestEndpointRuntime.HandleAsync(exchange.Context, Operation(path), Host);
        }

        internal async Task<WebApplication> ListenAsync(
            HttpProtocols protocols = HttpProtocols.Http1,
            string path = "v1/watch",
            Action<IServiceCollection>? services = null,
            Action<WebApplication>? use = null
        )
        {
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddOpenTransportRest();
            services?.Invoke(builder.Services);
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(kestrel =>
            {
                // Only this library ends a response no client takes.
                kestrel.Limits.MinResponseDataRate = null;
                kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = protocols);
            });
            var app = builder.Build();
            use?.Invoke(app);
            app.MapOpenTransportRest(Operation(path), Host);
            await app.StartAsync().ConfigureAwait(false);
            return app;
        }

        internal static Uri Address(WebApplication app) =>
            new(
                app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!
                    .Addresses.First()
            );

        internal static HttpClient Client(WebApplication app) =>
            new() { BaseAddress = Address(app) };

        internal static HttpRequestMessage GetRequest(string token, string path = "/v1/items")
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }

        internal static HttpRequestMessage WatchRequest(string token)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/v1/watch")
            {
                Content = new ByteArrayContent("{}"u8.ToArray()),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/vnd.opentransport.json-frames");
            return request;
        }

        public async ValueTask<CredentialValidation> ValidateAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            try
            {
                return await JudgeAsync(token, now, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _validatorReturned.TrySetResult();
            }
        }

        // Holds the calling thread until Validate.
        private void Block() => _validated.Task.GetAwaiter().GetResult();

        private async Task<CredentialValidation> JudgeAsync(
            string token,
            DateTimeOffset now,
            CancellationToken cancellationToken
        )
        {
            ValidationToken = cancellationToken;
            // A validator that ignores the annotation of its interface.
            if (token == "null")
            {
                return null!;
            }

            if (token == "slow")
            {
                _validating.TrySetResult();
                await _validated.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            // A validator whose exception quotes the token: at once, after a wait, and instead of a cancellation.
            if (token.StartsWith("throws", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("cannot read " + token);
            }

            if (token.StartsWith("late-throws", StringComparison.Ordinal))
            {
                _validating.TrySetResult();
                await _validated.Task.ConfigureAwait(false);
                throw new InvalidOperationException("cannot read " + token);
            }

            if (token.StartsWith("turns", StringComparison.Ordinal))
            {
                _validating.TrySetResult();
                try
                {
                    await _validated.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw new InvalidOperationException("cannot read " + token);
                }
            }

            // A callback on its token that throws.
            if (token.StartsWith("calls-back", StringComparison.Ordinal))
            {
                _ = cancellationToken.Register(() =>
                    throw new InvalidOperationException("callback of " + token)
                );
                _validating.TrySetResult();
                await _validated.Task.ConfigureAwait(false);
            }

            // A validator that blocks its thread.
            if (token == "blocks")
            {
                _validating.TrySetResult();
                Block();
            }

            // A validator that does not heed its token.
            if (token.StartsWith("deaf", StringComparison.Ordinal))
            {
                _validating.TrySetResult();
                await _validated.Task.ConfigureAwait(false);
                if (token == "deaf-refused")
                {
                    return CredentialValidation.Refused;
                }
            }

            var subject = token == "other" ? "s2" : "s1";
            DateTimeOffset? expiry = token switch
            {
                "no-expiry" => null,
                "expires-now" or "deaf-expired" => now,
                "expired-in-tolerance" => now.AddSeconds(-1),
                "other" => now.AddHours(2),
                _ => now.AddSeconds(300),
            };
            return CredentialValidation.Accept(
                new SessionPrincipal(subject, Issuer, ["member"], now),
                expiry
            );
        }

        private RestOperation Upload(string path, bool reads) =>
            new(
                "POST",
                path,
                new OperationDescriptor(path, CallShape.ClientStream, [], ["member"]),
                async (invocation, cancellation) =>
                {
                    HandlerToken = cancellation;
                    _entered.TrySetResult();
                    if (!reads)
                    {
                        await (
                            _ignoresCancellation
                                ? _return.Task
                                : _return.Task.WaitAsync(cancellation)
                        ).ConfigureAwait(false);
                    }

                    if (reads || _ignoresCancellation)
                    {
                        try
                        {
                            await foreach (var _ in invocation.RequestFrames.ConfigureAwait(false))
                            { }
                            _readAgain.TrySetResult(null);
                        }
                        catch (Exception ex)
                        {
                            _readAgain.TrySetResult(ex);
                            throw;
                        }
                    }

                    invocation.CompleteUnary(Wires.JsonString("done"));
                }
            );

        // A callback on the handler's token that throws, after the test lets it when it blocks.
        private RestOperation Registers(string path, bool blocks) =>
            new(
                "GET",
                path,
                new OperationDescriptor(path, CallShape.Unary, [], ["member"]),
                async (invocation, cancellation) =>
                {
                    await using var registration = cancellation.Register(() =>
                    {
                        _callbackRunning.TrySetResult();
                        if (blocks)
                        {
                            _return.Task.Wait(Patience);
                        }

                        throw new InvalidOperationException("callback");
                    });
                    _waiting.Writer.TryWrite(true);
                    await _return.Task.ConfigureAwait(false);
                }
            );

        private RestOperation Operation(string path) =>
            path switch
            {
                "v1/upload" => Upload(path, reads: false),
                "v1/upload/reads" => Upload(path, reads: true),
                "v1/logout/register" => Registers(path, blocks: false),
                "v1/logout/register/blocks" => Registers(path, blocks: true),
                "v1/watch/fails" => new RestOperation(
                    "POST",
                    path,
                    new OperationDescriptor(path, CallShape.ServerStream, [], ["member"]),
                    (invocation, cancellation) =>
                    {
                        invocation.CompleteServerStream(FailsAsync());
                        return ValueTask.CompletedTask;
                    }
                ),
                "v1/scoped" => new RestOperation(
                    "GET",
                    path,
                    new OperationDescriptor(path, CallShape.Unary, [], ["member"]),
                    async (invocation, cancellation) =>
                    {
                        var scoped = invocation.RequestServices.GetRequiredService<Scoped>();
                        _entered.TrySetResult();
                        await _return.Task.ConfigureAwait(false);
                        _scopeDisposed.TrySetResult(scoped.Disposed);
                    }
                ),
                "v1/items" => new RestOperation(
                    "GET",
                    path,
                    new OperationDescriptor(path, CallShape.Unary, [], ["member"]),
                    async (invocation, cancellation) =>
                    {
                        Calls++;
                        HandlerToken = cancellation;
                        _entered.TrySetResult();
                        await (
                            _ignoresCancellation
                                ? _return.Task
                                : _return.Task.WaitAsync(cancellation)
                        ).ConfigureAwait(false);
                        invocation.CompleteUnary(Wires.JsonString("done"));
                    }
                ),
                "v1/logout" => new RestOperation(
                    "GET",
                    path,
                    new OperationDescriptor(path, CallShape.Unary, [], ["member"]),
                    async (invocation, cancellation) =>
                    {
                        _ = await Host.RevokeBySubjectAsync("s1", Issuer, CancellationToken.None)
                            .ConfigureAwait(false);
                        invocation.CompleteUnary(Wires.JsonString("out"));
                    }
                ),
                "v1/logout/throws" => new RestOperation(
                    "GET",
                    path,
                    new OperationDescriptor(path, CallShape.Unary, [], ["member"]),
                    async (invocation, cancellation) =>
                    {
                        _ = await Host.RevokeBySubjectAsync("s1", Issuer, CancellationToken.None)
                            .ConfigureAwait(false);
                        throw new InvalidOperationException("after the end");
                    }
                ),
                _ => new RestOperation(
                    "POST",
                    path,
                    new OperationDescriptor(
                        path,
                        CallShape.ServerStream,
                        [],
                        path == "v1/open/watch" ? null : ["member"]
                    ),
                    (invocation, cancellation) =>
                    {
                        _entered.TrySetResult();
                        if (invocation.Principal?.Subject != "s2")
                        {
                            HandlerToken = cancellation;
                        }

                        invocation.CompleteServerStream(WatchAsync(cancellation));
                        return ValueTask.CompletedTask;
                    }
                ),
            };

        // One item per stream that reads the channel; the three concurrent streams of one test share its items.
        private async IAsyncEnumerable<ReadOnlyMemory<byte>> WatchAsync(
            [EnumeratorCancellation] CancellationToken cancellation
        )
        {
            var token = _ignoresCancellation ? CancellationToken.None : cancellation;
            while (true)
            {
                if (!Items.Reader.TryRead(out var item))
                {
                    _waiting.Writer.TryWrite(true);
                    if (!await Items.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                    {
                        yield break;
                    }

                    continue;
                }

                yield return _payload == 0
                    ? Wires.Tick(SessionCodecKind.Json, item)
                    : new byte[_payload];
            }
        }

        private static async IAsyncEnumerable<ReadOnlyMemory<byte>> FailsAsync()
        {
            await Task.Yield();
            yield return Fail();
        }

        private static ReadOnlyMemory<byte> Fail() =>
            throw new InvalidOperationException("no first item");

        private static TaskCompletionSource Signal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
