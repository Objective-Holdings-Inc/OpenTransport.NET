// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AGUI.Abstractions;
using AGUI.Client;
using Microsoft.Extensions.AI;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.AGUI.Tests;

/// <summary>
/// Transport rules for <see cref="AGUISessionTransport"/> over a real session with the generated
/// <c>AgentHubClient</c>, on both codecs and both in-memory transports.
/// </summary>
internal sealed class AGUISessionTransportSessionTests
{
    private static readonly SessionTransportKind[] Transports =
    [
        SessionTransportKind.WebTransport,
        SessionTransportKind.WebSocket,
    ];

    private static readonly SessionCodecKind[] Codecs =
    [
        SessionCodecKind.MessagePack,
        SessionCodecKind.Json,
    ];

    private static readonly string[] CancelHow = ["token", "break"];

    [Test]
    public async Task RejectedInputSurfacesAsRemoteProblem400WithoutStartingTheAgent()
    {
        await ForEachMatrixAsync(
                async (transport, codec, ct) =>
                {
                    await using var session = await AGUISessionFixture
                        .ConnectAsync(transport, codec, ct)
                        .ConfigureAwait(false);
                    var agentStarted = 0;
                    session.Hub.UseAgent(
                        (input, token) =>
                        {
                            Interlocked.Increment(ref agentStarted);
                            return EmitGreetingAsync(input, token);
                        }
                    );

                    // The generated client carries any JsonNode; AGUISession refuses a missing RunAgentInput
                    // shape with PROBLEM 400 before the agent callback runs.
                    var observed = 0;
                    try
                    {
                        await foreach (
                            var _ in session
                                .HubClient.RunAsync(AGUIJson.ParseUtf8Json("{}"u8), ct)
                                .ConfigureAwait(false)
                        ) { }
                    }
                    catch (RemoteProblemException ex) when (ex.Problem.Status == 400)
                    {
                        observed = 400;
                    }

                    if (observed != 400)
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: expected RemoteProblemException 400."
                        );
                    }

                    if (agentStarted != 0)
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: the agent handler must not start."
                        );
                    }
                }
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task CancelAndEarlyBreakCancelTheServerHandlerToken()
    {
        await ForEachMatrixAsync(
                async (transport, codec, ct) =>
                {
                    foreach (var how in CancelHow)
                    {
                        await using var session = await AGUISessionFixture
                            .ConnectAsync(transport, codec, ct)
                            .ConfigureAwait(false);
                        var entered = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        );
                        var cancelled = new TaskCompletionSource(
                            TaskCreationOptions.RunContinuationsAsynchronously
                        );
                        session.Hub.UseAgent(
                            (input, token) =>
                                EmitUntilCancelledAsync(input, entered, cancelled, token)
                        );

                        using var call = new CancellationTokenSource();
                        await using var enumerator = session
                            .Transport.SendAsync(
                                new RunAgentInput
                                {
                                    ThreadId = "t-cancel",
                                    RunId = "r-cancel",
                                    Messages = [],
                                },
                                call.Token
                            )
                            .GetAsyncEnumerator(call.Token);

                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            throw new InvalidOperationException(
                                $"{Label(transport, codec)}/{how}: expected RUN_STARTED."
                            );
                        }

                        await entered
                            .Task.WaitAsync(TimeSpan.FromSeconds(10), ct)
                            .ConfigureAwait(false);

                        if (how == "token")
                        {
                            var next = enumerator.MoveNextAsync().AsTask();
                            await call.CancelAsync().ConfigureAwait(false);
                            var canceledMove = false;
                            try
                            {
                                _ = await next.WaitAsync(TimeSpan.FromSeconds(10), ct)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                                when (call.IsCancellationRequested && !ct.IsCancellationRequested)
                            {
                                canceledMove = true;
                            }

                            if (!canceledMove)
                            {
                                throw new InvalidOperationException(
                                    $"{Label(transport, codec)}/{how}: expected MoveNextAsync to throw OperationCanceledException."
                                );
                            }
                        }
                        else
                        {
                            await enumerator.DisposeAsync().ConfigureAwait(false);
                        }

                        await cancelled
                            .Task.WaitAsync(TimeSpan.FromSeconds(10), ct)
                            .ConfigureAwait(false);
                        if (!session.Hub.LastHandlerToken.IsCancellationRequested)
                        {
                            throw new InvalidOperationException(
                                $"{Label(transport, codec)}/{how}: the server handler token was not cancelled."
                            );
                        }
                    }
                }
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task MidRunFailurePropagatesWithoutSynthesizingRunFinished()
    {
        await ForEachMatrixAsync(
                async (transport, codec, ct) =>
                {
                    await using var session = await AGUISessionFixture
                        .ConnectAsync(transport, codec, ct)
                        .ConfigureAwait(false);
                    session.Hub.UseAgent(EmitThenFailAsync);

                    var events = new List<BaseEvent>();
                    var threw = false;
                    try
                    {
                        await foreach (
                            var evt in session
                                .Transport.SendAsync(
                                    new RunAgentInput
                                    {
                                        ThreadId = "t-fail",
                                        RunId = "r-fail",
                                        Messages = [],
                                    },
                                    ct
                                )
                                .ConfigureAwait(false)
                        )
                        {
                            events.Add(evt);
                        }
                    }
                    catch (RemoteProblemException ex) when (ex.Problem.Status == 500)
                    {
                        threw = true;
                    }

                    if (!threw)
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: expected RemoteProblemException 500 for the mid-run failure."
                        );
                    }

                    if (events.Exists(e => e is RunFinishedEvent))
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: must never synthesize RUN_FINISHED."
                        );
                    }
                }
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task LostSessionPropagatesWithoutSynthesizingRunFinished()
    {
        await ForEachMatrixAsync(
                async (transport, codec, ct) =>
                {
                    await using var session = await AGUISessionFixture
                        .ConnectAsync(transport, codec, ct)
                        .ConfigureAwait(false);
                    var started = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    session.Hub.UseAgent(
                        (input, token) => EmitThenHoldAsync(input, started, token)
                    );

                    var events = new List<BaseEvent>();
                    var threw = false;
                    var read = Task.Run(
                        async () =>
                        {
                            try
                            {
                                await foreach (
                                    var evt in session
                                        .Transport.SendAsync(
                                            new RunAgentInput
                                            {
                                                ThreadId = "t-loss",
                                                RunId = "r-loss",
                                                Messages = [],
                                            },
                                            CancellationToken.None
                                        )
                                        .ConfigureAwait(false)
                                )
                                {
                                    events.Add(evt);
                                }
                            }
                            catch (SessionClosedException)
                            {
                                threw = true;
                            }
                            catch (IOException)
                            {
                                threw = true;
                            }
                        },
                        CancellationToken.None
                    );

                    await started
                        .Task.WaitAsync(TimeSpan.FromSeconds(10), ct)
                        .ConfigureAwait(false);
                    ((ILostConnection)session.Pair.Client).LoseConnection();
                    await read.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

                    if (!threw)
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: expected session loss to propagate."
                        );
                    }

                    if (events.Exists(e => e is RunFinishedEvent))
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: must never synthesize RUN_FINISHED."
                        );
                    }
                }
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task TokenRefreshDuringARunLetsTheRunComplete()
    {
        await ForEachMatrixAsync(
                async (transport, codec, ct) =>
                {
                    var token = "user";
                    await using var session = await AGUISessionFixture
                        .ConnectAsync(
                            transport,
                            codec,
                            ct,
                            tokens: (_, _) => ValueTask.FromResult<string?>(token)
                        )
                        .ConfigureAwait(false);
                    var started = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    var release = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    session.Hub.UseAgent(
                        (input, handlerToken) =>
                            EmitGatedAsync(input, started, release.Task, handlerToken)
                    );

                    var events = new List<BaseEvent>();
                    var reading = Task.Run(
                        async () =>
                        {
                            await foreach (
                                var evt in session
                                    .Transport.SendAsync(
                                        new RunAgentInput
                                        {
                                            ThreadId = "t-refresh",
                                            RunId = "r-refresh",
                                            Messages = [],
                                        },
                                        CancellationToken.None
                                    )
                                    .ConfigureAwait(false)
                            )
                            {
                                events.Add(evt);
                            }
                        },
                        CancellationToken.None
                    );

                    await started
                        .Task.WaitAsync(TimeSpan.FromSeconds(10), ct)
                        .ConfigureAwait(false);
                    token = "user-renewed";
                    _ = await session.Client.RefreshAuthenticationAsync(ct).ConfigureAwait(false);
                    release.TrySetResult();
                    await reading.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

                    if (
                        events.Count < 2
                        || events[0] is not RunStartedEvent
                        || events[^1] is not RunFinishedEvent
                    )
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: expected a completed run across the refresh."
                        );
                    }
                }
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task InputOverFourMebibytesIsRefusedWith413()
    {
        await ForEachMatrixAsync(
                async (transport, codec, ct) =>
                {
                    await using var session = await AGUISessionFixture
                        .ConnectAsync(transport, codec, ct)
                        .ConfigureAwait(false);
                    session.Hub.UseAgent(EmitGreetingAsync);

                    // A single message whose UTF-8 content alone exceeds the 4 MiB MESSAGE payload.
                    var huge = new string('x', SessionLimits.MessagePayload + 64);
                    var observed = 0;
                    try
                    {
                        await foreach (
                            var _ in session
                                .Transport.SendAsync(
                                    new RunAgentInput
                                    {
                                        ThreadId = "t-big",
                                        RunId = "r-big",
                                        Messages =
                                        [
                                            new AGUIUserMessage { Id = "m-big", Content = huge },
                                        ],
                                    },
                                    ct
                                )
                                .ConfigureAwait(false)
                        ) { }
                    }
                    catch (RemoteProblemException ex) when (ex.Problem.Status == 413)
                    {
                        observed = 413;
                    }

                    if (observed != 413)
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: expected RemoteProblemException 413 for input over 4 MiB."
                        );
                    }
                }
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task TruncatedRunThroughChatClientCompletesWithoutTerminalEvent()
    {
        // Finding 5: the application must check for a terminal event; the adapter does not error.
        await ForEachMatrixAsync(
                async (transport, codec, ct) =>
                {
                    await using var session = await AGUISessionFixture
                        .ConnectAsync(transport, codec, ct)
                        .ConfigureAwait(false);
                    session.Hub.UseAgent(EmitTruncatedAsync);

                    using var chat = new AGUIChatClient(
                        new AGUIChatClientOptions { Transport = session.Transport }
                    );
                    var updates = new List<ChatResponseUpdate>();
                    await foreach (
                        var update in chat.GetStreamingResponseAsync(
                                [new ChatMessage(ChatRole.User, "hi")],
                                cancellationToken: ct
                            )
                            .ConfigureAwait(false)
                    )
                    {
                        updates.Add(update);
                    }

                    var sawFinished = updates.Exists(u => u.RawRepresentation is RunFinishedEvent);
                    var sawError = updates.Exists(u => u.RawRepresentation is RunErrorEvent);
                    if (sawFinished || sawError)
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: truncated run must not invent a terminal event."
                        );
                    }

                    var response = updates.ToChatResponse();
                    if (response.FinishReason is not null)
                    {
                        throw new InvalidOperationException(
                            $"{Label(transport, codec)}: truncated run must leave FinishReason unset."
                        );
                    }
                }
            )
            .ConfigureAwait(false);
    }

    private static async Task ForEachMatrixAsync(
        Func<SessionTransportKind, SessionCodecKind, CancellationToken, Task> body
    )
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        foreach (var transport in Transports)
        {
            foreach (var codec in Codecs)
            {
                await body(transport, codec, bound.Token).ConfigureAwait(false);
            }
        }
    }

    private static string Label(SessionTransportKind transport, SessionCodecKind codec) =>
        transport + "/" + codec;

    private static async IAsyncEnumerable<BaseEvent> EmitGreetingAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        yield return new TextMessageStartEvent { MessageId = "m-1", Role = AGUIRoles.Assistant };
        yield return new TextMessageContentEvent { MessageId = "m-1", Delta = "hello" };
        yield return new TextMessageEndEvent { MessageId = "m-1" };
        yield return new RunFinishedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
    }

    private static async IAsyncEnumerable<BaseEvent> EmitTruncatedAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
    }

    private static async IAsyncEnumerable<BaseEvent> EmitThenFailAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        throw new InvalidOperationException("mid-run boom");
    }

    private static async IAsyncEnumerable<BaseEvent> EmitUntilCancelledAsync(
        RunAgentInput input,
        TaskCompletionSource entered,
        TaskCompletionSource cancelled,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        entered.TrySetResult();
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled.TrySetResult();
            throw;
        }
    }

    private static async IAsyncEnumerable<BaseEvent> EmitThenHoldAsync(
        RunAgentInput input,
        TaskCompletionSource started,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        yield break;
    }

    private static async IAsyncEnumerable<BaseEvent> EmitGatedAsync(
        RunAgentInput input,
        TaskCompletionSource started,
        Task gate,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        started.TrySetResult();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        yield return new RunFinishedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
    }
}
