using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-353: what the application keeps of a call is charged to the per-session byte budget until the call ends, through
/// <see cref="OperationCall.TryRetain"/>; a charge that passes the budget closes the session <c>overloaded</c> (#150).
/// </summary>
internal sealed class OperationRetainTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(2);

    private sealed class RetainHandler(int[] charges) : IOperationHandler
    {
        internal List<bool> Results { get; } = [];

        internal int Refused { get; private set; }

        internal OperationCall? Call { get; private set; }

        internal TaskCompletionSource Retained { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource End { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask HandleAsync(
            OperationCall operation,
            CancellationToken cancellationToken
        )
        {
            Call = operation;
            foreach (var charge in charges)
            {
                try
                {
                    Results.Add(operation.TryRetain(charge));
                }
                catch (ArgumentOutOfRangeException)
                {
                    Refused++;
                }
            }

            Retained.TrySetResult();
            await End.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await operation
                .WriteMessageAsync(new byte[] { 0xC0 }, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OtSes353_WhatACallRetainsIsHeldUntilTheCallEnds()
    {
        var handler = new RetainHandler([400, 300]);
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            sessionBufferBytes: 4096
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.QueuedBytes;
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await handler.Retained.Task.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            handler.Results.Count == 2 && handler.Results[0] && handler.Results[1],
            string.Join(",", handler.Results)
        );
        Expect.That(
            harness.Server.QueuedBytes == before + 700,
            $"held {harness.Server.QueuedBytes}, expected {before + 700}"
        );

        handler.End.SetResult();
        _ = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => harness.Server.OpenOperations == 0).ConfigureAwait(false);
        Expect.That(
            harness.Server.QueuedBytes == before,
            $"held {harness.Server.QueuedBytes} after the call, expected {before}"
        );
    }

    [Test]
    public async Task OtSes353_ACallThatHasEndedRetainsNothingMore()
    {
        var handler = new RetainHandler([400]);
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            sessionBufferBytes: 4096
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        var before = harness.Server.QueuedBytes;
        var stream = await harness.OpenGetAsync().ConfigureAwait(false);
        await handler.Retained.Task.WaitAsync(Wait).ConfigureAwait(false);
        handler.End.SetResult();
        _ = await harness.ReadStreamAsync(stream).WaitAsync(Wait).ConfigureAwait(false);
        await WaitUntilAsync(() => harness.Server.OpenOperations == 0).ConfigureAwait(false);

        // A handler that kept its OperationCall past its return charges the session for nothing.
        var late = handler.Call!.TryRetain(100);

        Expect.That(!late, "a call that ended accepted a charge");
        Expect.That(
            harness.Server.QueuedBytes == before,
            $"held {harness.Server.QueuedBytes}, expected {before}"
        );
        Expect.That(harness.Server.CloseCode is null, $"closed {harness.Server.CloseCode}");
    }

    [Test]
    public async Task OtSes353_AChargeThatPassesTheBudgetIsRefusedAndClosesTheSessionOverloaded()
    {
        var handler = new RetainHandler([400, 400, 400]);
        await using var harness = SessionHarness.StartReady(
            handler: handler,
            sessionBufferBytes: 1000
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        _ = await harness.OpenGetAsync().ConfigureAwait(false);
        await handler.Retained.Task.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            handler.Results.Count == 3
                && handler.Results[0]
                && handler.Results[1]
                && !handler.Results[2],
            string.Join(",", handler.Results)
        );
        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
    }

    private sealed class RefuseAndEndHandler(bool throws) : IOperationHandler
    {
        public ValueTask HandleAsync(OperationCall operation, CancellationToken cancellationToken)
        {
            _ = operation.TryRetain(2000);
            return throws
                ? throw new InvalidOperationException("the budget is passed")
                : ValueTask.CompletedTask;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OtSes353_ARefusedChargeIsNotAnsweredWithAProblemOnTopOfTheClose(bool throws)
    {
        await using var harness = SessionHarness.StartReady(
            handler: new RefuseAndEndHandler(throws),
            sessionBufferBytes: 1000
        );
        await harness.HandshakeAsync().ConfigureAwait(false);
        // The close the refusal starts is held in the transport: the session is closing and its run has not ended, which is
        // the window in which the handler returns. Any write of the server to the call is held where the test sees it.
        harness.HoldServerClose = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.ServerCloseEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HeldOperationWriteEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.HoldNextOperationWrite = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _ = await harness.OpenGetAsync().ConfigureAwait(false);
        await harness.ServerCloseEntered.Task.WaitAsync(Wait).ConfigureAwait(false);

        // The handler returned or threw with nothing written: the server does not answer 500 internal-error to a call whose
        // session it is closing. A write would be held, and the operation would stay open until the deadline.
        await WaitUntilAsync(() => harness.Server.OpenOperations == 0).ConfigureAwait(false);
        Expect.That(
            !harness.HeldOperationWriteEntered.Task.IsCompleted,
            "the server wrote to a call whose session it is closing"
        );
        harness.HoldServerClose.TrySetResult();
        await harness.WaitClosedAsync(SessionCloseCode.Overloaded).ConfigureAwait(false);
    }

    [Test]
    public async Task OtSes353_ANegativeChargeIsRefused()
    {
        var handler = new RetainHandler([-1]);
        await using var harness = SessionHarness.StartReady(handler: handler);
        await harness.HandshakeAsync().ConfigureAwait(false);
        _ = await harness.OpenGetAsync().ConfigureAwait(false);
        await handler.Retained.Task.WaitAsync(Wait).ConfigureAwait(false);

        Expect.That(
            handler.Results.Count == 0 && handler.Refused == 1,
            $"refused {handler.Refused}"
        );
        handler.End.SetResult();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var bound = new CancellationTokenSource(Wait);
        while (!condition())
        {
            await Task.Yield();
            bound.Token.ThrowIfCancellationRequested();
        }
    }
}
