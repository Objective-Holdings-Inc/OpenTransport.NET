// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

/// <summary>
/// OT-SES-835: the credential validation of a request is bounded, and one without a result is answered 500
/// <c>internal-error</c>, or nothing when the client is gone. A revocation applies once the validator has returned
/// its subject.
/// </summary>
internal sealed partial class RestExpiryTests
{
    [Test]
    public async Task TheCredentialValidationDeadlineDefaultsToTenSeconds()
    {
        var rig = new Rig();
        await using var lifetime = rig.Host.ConfigureAwait(false);
        Expect.That(
            rig.Host.CredentialValidationDeadline == TimeSpan.FromSeconds(10),
            "default " + rig.Host.CredentialValidationDeadline
        );
    }

    [Test]
    [Arguments(0L)]
    [Arguments(-1L)]
    [Arguments(30L * TimeSpan.TicksPerSecond + 1)]
    [Arguments(long.MaxValue)]
    public void ACredentialValidationDeadlineOutsideTheRangeIsRefused(long ticks)
    {
        var rig = new Rig();
        try
        {
            _ = RestHost.Start(
                new RestHostOptions([], rig, rig.Clock),
                credentialValidationDeadline: TimeSpan.FromTicks(ticks)
            );
        }
        catch (ArgumentOutOfRangeException ex)
        {
            Expect.That(ex.ParamName == "credentialValidationDeadline", ex.ParamName!);
            return;
        }

        Expect.That(false, "accepted");
    }

    [Test]
    [Arguments(1L)]
    [Arguments(30L * TimeSpan.TicksPerSecond)]
    public async Task ACredentialValidationDeadlineAtTheBoundsIsAccepted(long ticks)
    {
        var rig = new Rig();
        var host = RestHost.Start(
            new RestHostOptions([], rig, rig.Clock),
            credentialValidationDeadline: TimeSpan.FromTicks(ticks)
        );
        await using var lifetime = host.ConfigureAwait(false);
        Expect.That(host.CredentialValidationDeadline == TimeSpan.FromTicks(ticks), "not kept");
    }

    // "slow" heeds its token, "deaf" and "blocks" do not.
    [Test]
    [Arguments("slow", null)]
    [Arguments("deaf", null)]
    [Arguments("deaf", 2)]
    [Arguments("blocks", null)]
    public async Task AValidationPastItsDeadlineIsAnswered500(string token, int? seconds)
    {
        var rig = new Rig(
            validationDeadline: seconds is { } value ? TimeSpan.FromSeconds(value) : null
        );
        using var exchange = rig.Get(token);
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(seconds ?? 10) - TimeSpan.FromMilliseconds(1));
        Expect.That(!rig.ValidationToken.IsCancellationRequested, "cancelled early");
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        Expect.That(rig.ValidationToken.IsCancellationRequested, "not cancelled");
        ExpectInternalError(exchange);

        // A result that arrives later is discarded.
        rig.Validate();
        await rig.ValidatorReturned.WaitAsync(Patience).ConfigureAwait(false);
        ExpectNotServed(rig);
    }

    [Test]
    public async Task AValidatorThatReturnsNullIsAnswered500()
    {
        var rig = new Rig();
        using var exchange = rig.Get("null");
        var serving = rig.ServeAsync(exchange);
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectInternalError(exchange);
        Expect.That(rig.ValidationToken.IsCancellationRequested, "not cancelled");
        ExpectNotServed(rig);
    }

    // A deadline below the timer's millisecond is rounded up, not down to "at once".
    [Test]
    public async Task ADeadlineBelowAMillisecondWaitsAWholeOne()
    {
        var rig = new Rig(validationDeadline: TimeSpan.FromTicks(1));
        using var exchange = rig.Get("deaf");
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(!rig.ValidationToken.IsCancellationRequested, "cancelled at once");
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectInternalError(exchange);
        rig.Validate();
    }

    [Test]
    public async Task AResultJustInsideTheDeadlineIsUsedAndItsTokenIsLeftAlone()
    {
        var rig = new Rig();
        using var exchange = rig.Get("deaf");
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromMilliseconds(1));
        rig.Validate();
        await rig.Entered.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        Expect.That(!rig.ValidationToken.IsCancellationRequested, "cancelled after its result");
        rig.Return();
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.StatusCode == 200, "status " + exchange.StatusCode);
    }

    // The validator never names the revoked subject, so nobody's request may be answered with its 401.
    [Test]
    [Arguments("late-throws")]
    [Arguments("deaf")]
    public async Task ARevocationDuringAValidationWithoutAResultLeavesThe500(string token)
    {
        var rig = new Rig();
        using var exchange = rig.Get(token);
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
        if (token == "deaf")
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(10));
        }
        else
        {
            rig.Validate();
        }

        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        ExpectInternalError(exchange);
        // Cancelled for a validator that threw as for one left at its deadline.
        Expect.That(rig.ValidationToken.IsCancellationRequested, "not cancelled");
        ExpectNotServed(rig);
        rig.Validate();
    }

    [Test]
    [Arguments("throws", false, 500)]
    [Arguments("slow", true, 401)]
    [Arguments("expires-now", false, 401)]
    public async Task AnAnswerAfterValidationThatIsNotTakenIsAborted(
        string token,
        bool revoke,
        int status
    )
    {
        var rig = new Rig();
        using var exchange = rig.Get(token);
        exchange.Hold();
        var serving = rig.ServeAsync(exchange);
        if (revoke)
        {
            await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
            await rig.Host.RevokeBySubjectAsync("s1", Rig.Issuer).ConfigureAwait(false);
            rig.Validate();
        }

        await exchange.WriteHeld.Task.WaitAsync(Patience).ConfigureAwait(false);
        rig.Clock.Advance(TimeSpan.FromSeconds(5) - TimeSpan.FromMilliseconds(1));
        Expect.That(!exchange.Aborted, "aborted early");
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await serving.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.Aborted && exchange.Truncated, "not aborted");
        Expect.That(exchange.StatusCode == status, "status " + exchange.StatusCode);
        ExpectNotServed(rig);
    }

    // "deaf" accepts after the client has gone, "turns" makes an error of the cancellation.
    [Test]
    [Arguments("deaf")]
    [Arguments("turns")]
    public async Task AClientThatAbortsDuringValidationIsOwedNothing(string token)
    {
        var rig = new Rig();
        using var exchange = rig.Get(token);
        using var gone = new CancellationTokenSource();
        exchange.Context.RequestAborted = gone.Token;
        var serving = rig.ServeAsync(exchange);
        await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
        await gone.CancelAsync().ConfigureAwait(false);
        var cancelled = false;
        try
        {
            await serving.WaitAsync(Patience).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        Expect.That(cancelled, "the abort was not passed on");
        Expect.That(rig.ValidationToken.IsCancellationRequested, "not cancelled");
        rig.Validate();
        await rig.ValidatorReturned.WaitAsync(Patience).ConfigureAwait(false);
        Expect.That(exchange.Taken.Length == 0, Text(exchange));
        Expect.That(!rig.Admitted.IsCompleted, "judged after the abort");
        ExpectNotServed(rig);
    }

    [Test]
    [Arguments("throws-secret", "InvalidOperationException")]
    [Arguments("turns-secret", "InvalidOperationException")]
    [Arguments("calls-back-secret", "AggregateException")]
    public async Task AValidatorsExceptionIsLoggedByTypeOnly(string token, string type)
    {
        var rig = new Rig();
        using var logs = new EveryLog();
        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(logs))
            .BuildServiceProvider();
        await using var servicesLifetime = services.ConfigureAwait(false);
        using var exchange = rig.Get(token);
        exchange.Context.RequestServices = services;
        var serving = rig.ServeAsync(exchange);
        if (token.StartsWith("turns", StringComparison.Ordinal))
        {
            // Disposal ends the call, and the validator makes an error of the cancellation.
            await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
            _ = rig.Host.DisposeAsync().AsTask();
        }
        else if (token.StartsWith("calls-back", StringComparison.Ordinal))
        {
            await rig.Validating.WaitAsync(Patience).ConfigureAwait(false);
            rig.Clock.Advance(TimeSpan.FromSeconds(10));
        }

        await TakenAsync(rig, exchange, serving).ConfigureAwait(false);
        string entry;
        do
        {
            entry = await logs
                .Entries.ReadAsync()
                .AsTask()
                .WaitAsync(Patience)
                .ConfigureAwait(false);
            Expect.That(!entry.Contains(token, StringComparison.Ordinal), entry);
        } while (!entry.Contains(type, StringComparison.Ordinal));

        while (logs.Entries.TryRead(out var later))
        {
            Expect.That(!later.Contains(token, StringComparison.Ordinal), later);
        }

        rig.Validate();
    }

    private static void ExpectNotServed(Rig rig) =>
        Expect.That(
            rig.Calls == 0
                && rig.Host.TrackedCalls == 0
                && rig.Host.CountBySubject("s1", Rig.Issuer) == 0,
            "handler ran, or the call is still tracked or counted"
        );

    private static void ExpectInternalError(HeldExchange exchange)
    {
        var headers = exchange.Context.Response.Headers;
        Expect.That(
            exchange.StatusCode == 500 && !exchange.Truncated,
            "status " + exchange.StatusCode
        );
        Expect.That(headers.WWWAuthenticate.Count == 0, "WWW-Authenticate");
        Expect.That(headers.CacheControl == "no-store", "Cache-Control");
        var problem = RestHttp.ReadProblem(exchange.Taken);
        Expect.That(
            problem is { Status: 500, Title: "internal-error", Detail: null },
            "problem " + problem.Title
        );
    }

    /// <summary>Every log entry, with its exception's text.</summary>
    private sealed class EveryLog : ILoggerProvider, ILogger
    {
        private readonly Channel<string> _entries = Channel.CreateUnbounded<string>();

        internal ChannelReader<string> Entries => _entries.Reader;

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
        ) => _entries.Writer.TryWrite(formatter(state, exception) + " " + exception);

        public void Dispose() { }
    }
}
