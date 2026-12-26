using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization.Tests;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.AgUi.Tests;

internal sealed class AguiRunSessionTests
{
    private static CallContext ContextFor(string subject) =>
        new(
            "agui/agent/run",
            new SessionPrincipal(subject, "test-issuer", ["User"], DateTimeOffset.UtcNow),
            CallTransportKind.WebTransport,
            SessionCodecKind.Json
        );

    private static RunAgentInput ValidInput(string runId) =>
        new()
        {
            ThreadId = "thread-1",
            RunId = runId,
            Messages = [],
        };

    private sealed class TestRunSession : AguiRunSession
    {
        private readonly Func<
            RunAgentInput,
            CallContext?,
            CancellationToken,
            IAsyncEnumerable<AguiEvent>
        > _body;

        public TestRunSession(
            AguiRunRegistry registry,
            Func<
                RunAgentInput,
                CallContext?,
                CancellationToken,
                IAsyncEnumerable<AguiEvent>
            > body
        )
            : base(registry) => _body = body;

        protected override IAsyncEnumerable<AguiEvent> ExecuteRunAsync(
            RunAgentInput input,
            CallContext? context,
            CancellationToken cancellationToken
        ) => _body(input, context, cancellationToken);
    }

    [Test]
    public async Task LeadingRunStartedEmittedAndDuplicateSuppressed()
    {
        var registry = new AguiRunRegistry();
        var session = new TestRunSession(registry, DuplicateRunStartedBody);

        var events = new List<AguiEvent>();
        await foreach (
            var evt in session
                .RunAsync(ValidInput("run-1"), ContextFor("alice"), CancellationToken.None)
                .ConfigureAwait(false)
        )
        {
            events.Add(evt);
        }

        Expect.That(events.Count == 3, $"expected 3 events, got {events.Count}");
        Expect.That(
            events[0] is RunStartedEvent started
                && string.Equals(started.RunId, "run-1", StringComparison.Ordinal)
                && string.Equals(
                    started.ProtocolVersion,
                    AguiProtocol.Version,
                    StringComparison.Ordinal
                ),
            "leading RunStartedEvent carries protocol version 1.1"
        );
        Expect.That(events[1] is StepStartedEvent, "duplicate RunStartedEvent was skipped");
        Expect.That(events[2] is RunFinishedEvent, "final RunFinishedEvent emitted");

        static async IAsyncEnumerable<AguiEvent> DuplicateRunStartedBody(
            RunAgentInput input,
            CallContext? context,
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            _ = context;
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
            yield return new StepStartedEvent { StepName = "work" };
            yield return new RunFinishedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        }
    }

    [Test]
    public async Task InvalidInputAndInvalidCancelThrowProblemException400()
    {
        var session = new TestRunSession(new AguiRunRegistry(), EmptyBody);

        var runRejected = false;
        try
        {
            _ = session.RunAsync(
                new RunAgentInput
                {
                    ThreadId = " ",
                    RunId = "run-1",
                    Messages = [],
                },
                null,
                CancellationToken.None
            );
        }
        catch (ProblemException ex) when (ex.Problem.Status == 400)
        {
            runRejected = true;
        }

        Expect.That(runRejected, "invalid RunAgentInput must throw ProblemException 400");

        var cancelRejected = false;
        try
        {
            _ = await session
                .CancelRunAsync(
                    new CancelRunRequest { RunId = "" },
                    null,
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Status == 400)
        {
            cancelRejected = true;
        }

        Expect.That(cancelRejected, "invalid CancelRunRequest must throw ProblemException 400");

        static async IAsyncEnumerable<AguiEvent> EmptyBody(
            RunAgentInput input,
            CallContext? context,
            [EnumeratorCancellation] CancellationToken cancellationToken
        )
        {
            _ = input;
            _ = context;
            _ = cancellationToken;
            await Task.CompletedTask.ConfigureAwait(false);
            yield break;
        }
    }

    [Test]
    public async Task SingleActiveRunCancelsPreviousRunOnSameSession()
    {
        var firstEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var firstCancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var session = new TestRunSession(
            new AguiRunRegistry(),
            (input, _, ct) => WaitBody(input, firstEntered, firstCancelled, ct)
        );

        var firstTask = Task.Run(async () =>
        {
            await foreach (
                var _ in session
                    .RunAsync(ValidInput("run-first"), ContextFor("alice"), CancellationToken.None)
                    .ConfigureAwait(false)
            )
            {
            }
        });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        await using var secondEnum = session
            .RunAsync(ValidInput("run-second"), ContextFor("alice"), CancellationToken.None)
            .GetAsyncEnumerator();
        var hasStart = await secondEnum.MoveNextAsync().ConfigureAwait(false);
        Expect.That(hasStart, "second run yielded RunStartedEvent");

        await firstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await firstTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        static async IAsyncEnumerable<AguiEvent> WaitBody(
            RunAgentInput input,
            TaskCompletionSource entered,
            TaskCompletionSource cancelled,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            if (string.Equals(input.RunId, "run-first", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelled.TrySetResult();
                    yield break;
                }
            }

            yield return new RunFinishedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        }
    }

    [Test]
    public async Task CrossInstanceCancelRequiresSameSubject()
    {
        var registry = new AguiRunRegistry();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var sessionA = new TestRunSession(
            registry,
            (_, _, ct) => BlockingBody(entered, cancelled, ct)
        );
        var sessionB = new TestRunSession(
            registry,
            (_, _, ct) => BlockingBody(entered, cancelled, ct)
        );

        var runTask = Task.Run(async () =>
        {
            await foreach (
                var _ in sessionA
                    .RunAsync(ValidInput("run-shared"), ContextFor("alice"), CancellationToken.None)
                    .ConfigureAwait(false)
            )
            {
            }
        });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        // Another subject must NOT cancel alice's run.
        var bobAck = await sessionB
            .CancelRunAsync(
                new CancelRunRequest { RunId = "run-shared" },
                ContextFor("bob"),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(!bobAck.Ok, "bob must not be able to cancel alice's run");
        Expect.That(!cancelled.Task.IsCompleted, "alice's run must still be active");

        // Same subject on a different hub instance MUST cancel alice's run.
        var aliceAck = await sessionB
            .CancelRunAsync(
                new CancelRunRequest { RunId = "run-shared" },
                ContextFor("alice"),
                CancellationToken.None
            )
            .ConfigureAwait(false);
        Expect.That(aliceAck.Ok, "alice should cancel her own run across instances");

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await runTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        static async IAsyncEnumerable<AguiEvent> BlockingBody(
            TaskCompletionSource enteredTcs,
            TaskCompletionSource cancelledTcs,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            enteredTcs.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelledTcs.TrySetResult();
                yield break;
            }

            yield break;
        }
    }
}
