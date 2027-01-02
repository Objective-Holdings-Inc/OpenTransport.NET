// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AGUI.Abstractions;
using AGUI.Client;
using Microsoft.Extensions.AI;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.AGUI.Tests;

internal sealed class AGUISessionTransportTests
{
    [Test]
    public async Task ChatClientRoundTripsThroughSessionTransportAndServer()
    {
        var transport = new AGUISessionTransport(
            (input, ct) => AGUISession.RunAsync(input, EmitGreetingAsync, ct)
        );
        using var chat = new AGUIChatClient(new AGUIChatClientOptions { Transport = transport });

        var updates = new List<ChatResponseUpdate>();
        await foreach (
            var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])
        )
        {
            updates.Add(update);
        }

        var text = new StringBuilder();
        foreach (var update in updates)
        {
            if (update.Text is not null)
            {
                text.Append(update.Text);
            }
        }

        if (!string.Equals(text.ToString(), "hello!", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected 'hello!', got '{text}'.");
        }
    }

    [Test]
    [NotInParallel("trace-listeners")]
    public async Task UnknownEventTypeIsSkippedAndStreamCompletes()
    {
        using var listener = new CaptureTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            var transport = new AGUISessionTransport(EmitWithUnknownEventAsync);
            var events = new List<BaseEvent>();
            await foreach (
                var evt in transport.SendAsync(
                    new RunAgentInput
                    {
                        ThreadId = "t-unk",
                        RunId = "r-unk",
                        Messages = [],
                    },
                    CancellationToken.None
                )
            )
            {
                events.Add(evt);
            }

            if (
                events.Count != 2
                || events[0] is not RunStartedEvent
                || events[1] is not RunFinishedEvent
            )
            {
                throw new InvalidOperationException(
                    $"Expected RUN_STARTED then RUN_FINISHED, got {events.Count} event(s)."
                );
            }

            if (!listener.Contains("[ag-ui] Skipped an event of unrecognised type."))
            {
                throw new InvalidOperationException("Expected the constant unknown-type warning.");
            }

            if (listener.Contains("FUTURE_EVENT"))
            {
                throw new InvalidOperationException(
                    "The unknown-type warning must not include the peer-chosen type name."
                );
            }
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    [Test]
    [NotInParallel("trace-listeners")]
    public async Task UnknownEventTypeWarnsAtMostOncePerSendAsyncCall()
    {
        using var listener = new CaptureTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            var transport = new AGUISessionTransport(EmitManyUnknownEventsAsync);
            await foreach (
                var _ in transport.SendAsync(
                    new RunAgentInput
                    {
                        ThreadId = "t-many",
                        RunId = "r-many",
                        Messages = [],
                    },
                    CancellationToken.None
                )
            ) { }

            var warnings = listener.CountContaining(
                "[ag-ui] Skipped an event of unrecognised type."
            );
            if (warnings != 1)
            {
                throw new InvalidOperationException(
                    $"Expected exactly one unknown-type warning per SendAsync call, got {warnings}."
                );
            }

            if (listener.Contains("\r") || listener.Contains("\n<forged"))
            {
                throw new InvalidOperationException(
                    "A hostile type name must not reach the trace output."
                );
            }
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    [Test]
    public async Task MalformedEventMissingTypePropagatesWithoutSynthesizingRunFinished()
    {
        var transport = new AGUISessionTransport(EmitWithMissingTypeAsync);
        var events = new List<BaseEvent>();
        var threw = false;

        try
        {
            await foreach (
                var evt in transport.SendAsync(
                    new RunAgentInput
                    {
                        ThreadId = "t-mal",
                        RunId = "r-mal",
                        Messages = [],
                    },
                    CancellationToken.None
                )
            )
            {
                events.Add(evt);
            }
        }
        catch (JsonException)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected JsonException for a missing event type discriminator."
            );
        }

        if (events.Count != 1 || events[0] is not RunStartedEvent)
        {
            throw new InvalidOperationException(
                "Expected only RUN_STARTED before the malformed event failed."
            );
        }

        if (events.Exists(e => e is RunFinishedEvent))
        {
            throw new InvalidOperationException("Must never synthesize RUN_FINISHED.");
        }
    }

    [Test]
    public async Task MalformedEventNonStringTypePropagatesWithoutSynthesizingRunFinished()
    {
        var transport = new AGUISessionTransport(EmitWithNonStringTypeAsync);
        var events = new List<BaseEvent>();
        var threw = false;

        try
        {
            await foreach (
                var evt in transport.SendAsync(
                    new RunAgentInput
                    {
                        ThreadId = "t-nst",
                        RunId = "r-nst",
                        Messages = [],
                    },
                    CancellationToken.None
                )
            )
            {
                events.Add(evt);
            }
        }
        catch (JsonException)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected JsonException for a non-string event type discriminator."
            );
        }

        if (events.Exists(e => e is RunFinishedEvent))
        {
            throw new InvalidOperationException("Must never synthesize RUN_FINISHED.");
        }
    }

    [Test]
    public async Task UnencodableInputSurfacesAsInvalidOperationExceptionBeforeSend()
    {
        var transport = new AGUISessionTransport(
            (_, _) =>
                throw new InvalidOperationException(
                    "The send delegate must not run when input encoding fails."
                )
        );

        var threw = false;
        try
        {
            await foreach (
                var _ in transport.SendAsync(
                    new RunAgentInput
                    {
                        ThreadId = "t-enc",
                        RunId = "r-enc",
                        Messages = [new AGUIUserMessage { Id = "m-1", Content = "a\uD800b" }],
                    },
                    CancellationToken.None
                )
            )
            {
                throw new InvalidOperationException("Expected InvalidOperationException.");
            }
        }
        catch (InvalidOperationException ex)
            when (ex.Message == WireReason.UnpairedSurrogate.ToCode()
                && ex.InnerException is not null
            )
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected InvalidOperationException with the UnpairedSurrogate reason code."
            );
        }
    }

    [Test]
    public async Task RemoteProblemsPropagateWithoutSynthesizingRunFinished()
    {
        int[] statuses = [400, 413, 500];
        foreach (var status in statuses)
        {
            var problem = ProblemCodes.Create(
                status,
                status == 400 ? "invalid-data"
                    : status == 413 ? "payload-too-large"
                    : "internal-error"
            );
            var transport = new AGUISessionTransport(
                (_, ct) =>
                    EmitThenThrowAsync(new RemoteProblemException(problem), status == 500, ct)
            );
            var events = new List<BaseEvent>();
            var observedStatus = 0;

            try
            {
                await foreach (
                    var evt in transport.SendAsync(
                        new RunAgentInput
                        {
                            ThreadId = "t-prob",
                            RunId = "r-prob",
                            Messages = [],
                        },
                        CancellationToken.None
                    )
                )
                {
                    events.Add(evt);
                }
            }
            catch (RemoteProblemException ex)
            {
                observedStatus = ex.Problem.Status;
            }

            if (observedStatus != status)
            {
                throw new InvalidOperationException(
                    $"Expected RemoteProblemException {status}, got {observedStatus}."
                );
            }

            if (events.Exists(e => e is RunFinishedEvent))
            {
                throw new InvalidOperationException("Must never synthesize RUN_FINISHED.");
            }
        }
    }

    [Test]
    public async Task TruncatedStreamDoesNotSynthesizeRunFinished()
    {
        var transport = new AGUISessionTransport(EmitTruncatedAsync);
        var events = new List<BaseEvent>();
        await foreach (
            var evt in transport.SendAsync(
                new RunAgentInput
                {
                    ThreadId = "t-trunc",
                    RunId = "r-trunc",
                    Messages = [],
                },
                CancellationToken.None
            )
        )
        {
            events.Add(evt);
        }

        if (events.Count != 1 || events[0] is not RunStartedEvent)
        {
            throw new InvalidOperationException(
                "Expected only RUN_STARTED with no synthetic RUN_FINISHED."
            );
        }
    }

    [Test]
    public async Task TruncatedStreamThroughChatClientLeavesFinishReasonUnset()
    {
        // Finding 5: the application must check for a terminal event; the adapter does not error.
        var transport = new AGUISessionTransport(EmitTruncatedAsync);
        using var chat = new AGUIChatClient(new AGUIChatClientOptions { Transport = transport });
        var updates = new List<ChatResponseUpdate>();
        await foreach (
            var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])
        )
        {
            updates.Add(update);
        }

        if (updates.Exists(u => u.RawRepresentation is RunFinishedEvent or RunErrorEvent))
        {
            throw new InvalidOperationException("Must not invent a terminal event.");
        }

        if (updates.ToChatResponse().FinishReason is not null)
        {
            throw new InvalidOperationException("Truncated run must leave FinishReason unset.");
        }
    }

    [Test]
    public async Task PinsSdkClientGapEmptyRequiredStringsAreAccepted()
    {
        // G3 pin: AGUI.Abstractions event models have no [JsonRequired] members; required strings
        // default to "" and null members are accepted. The adapter leaves that to the SDK.
        var transport = new AGUISessionTransport(EmitEmptyRequiredMembersAsync);
        var events = new List<BaseEvent>();
        await foreach (
            var evt in transport.SendAsync(
                new RunAgentInput
                {
                    ThreadId = "t-empty",
                    RunId = "r-empty",
                    Messages = [],
                },
                CancellationToken.None
            )
        )
        {
            events.Add(evt);
        }

        if (
            events.Count != 3
            || events[0] is not RunStartedEvent started
            || events[1] is not TextMessageContentEvent content
            || events[2] is not RunFinishedEvent
        )
        {
            throw new InvalidOperationException(
                "Expected RUN_STARTED, TEXT_MESSAGE_CONTENT and RUN_FINISHED for empty required members."
            );
        }

        if (started.ThreadId is not "" || content.Delta is not "")
        {
            throw new InvalidOperationException(
                "AGUI.Client now refuses empty required members — review and update the G3 gap documentation."
            );
        }
    }

    [Test]
    public async Task SessionLossPropagatesWithoutSynthesizingRunFinished()
    {
        var transport = new AGUISessionTransport(
            (_, ct) =>
                EmitThenThrowAsync(new IOException("connection lost"), emitStartFirst: true, ct)
        );
        var events = new List<BaseEvent>();
        var threw = false;
        try
        {
            await foreach (
                var evt in transport.SendAsync(
                    new RunAgentInput
                    {
                        ThreadId = "t-loss",
                        RunId = "r-loss",
                        Messages = [],
                    },
                    CancellationToken.None
                )
            )
            {
                events.Add(evt);
            }
        }
        catch (IOException)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException("Expected IOException to propagate.");
        }

        if (events.Exists(e => e is RunFinishedEvent))
        {
            throw new InvalidOperationException("Must never synthesize RUN_FINISHED.");
        }
    }

    [Test]
    public async Task PinsSdkClientGapChunksAreNotAssembled()
    {
        // G3 pin: AGUI.Client 1.0.1 EventStreamConverter does not assemble TEXT_MESSAGE_CHUNK
        // or TOOL_CALL_CHUNK into messages; they pass through as RawRepresentation with no Contents.
        var transport = new AGUISessionTransport(EmitChunksAsync);
        using var chat = new AGUIChatClient(new AGUIChatClientOptions { Transport = transport });

        var sawTextChunk = false;
        var sawToolChunk = false;
        var assembledText = new StringBuilder();
        var assembledCalls = 0;

        await foreach (
            var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])
        )
        {
            if (update.RawRepresentation is TextMessageChunkEvent)
            {
                sawTextChunk = true;
            }
            else if (update.RawRepresentation is ToolCallChunkEvent)
            {
                sawToolChunk = true;
            }

            if (update.Text is not null)
            {
                assembledText.Append(update.Text);
            }

            foreach (var content in update.Contents)
            {
                if (content is FunctionCallContent)
                {
                    assembledCalls++;
                }
            }
        }

        if (!sawTextChunk || !sawToolChunk)
        {
            throw new InvalidOperationException("Expected chunk events in RawRepresentation.");
        }

        if (assembledText.Length != 0 || assembledCalls != 0)
        {
            throw new InvalidOperationException(
                "AGUI.Client now assembles chunks — review and update the G3 gap documentation."
            );
        }
    }

    [Test]
    [NotInParallel("trace-listeners")]
    public async Task PinsSdkClientGapUnknownPropertyIsIgnoredWithoutWarning()
    {
        // G3 pin: AGUI.Abstractions / AGUI.Client have no strip-and-warn stage for unknown
        // properties on known events; System.Text.Json ignores them silently.
        using var listener = new CaptureTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            var transport = new AGUISessionTransport(EmitUnknownPropertyAsync);
            using var chat = new AGUIChatClient(
                new AGUIChatClientOptions { Transport = transport }
            );

            var text = new StringBuilder();
            await foreach (
                var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])
            )
            {
                if (update.Text is not null)
                {
                    text.Append(update.Text);
                }
            }

            if (!string.Equals(text.ToString(), "content survives", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unexpected text '{text}'.");
            }

            if (listener.Contains("futureProp"))
            {
                throw new InvalidOperationException(
                    "AGUI.Client now warns on unknown properties — review and update the G3 gap documentation."
                );
            }
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    private static async IAsyncEnumerable<BaseEvent> EmitGreetingAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        yield return new TextMessageStartEvent { MessageId = "m-1", Role = AGUIRoles.Assistant };
        yield return new TextMessageContentEvent { MessageId = "m-1", Delta = "hello" };
        yield return new TextMessageContentEvent { MessageId = "m-1", Delta = "!" };
        yield return new TextMessageEndEvent { MessageId = "m-1" };
        yield return new RunFinishedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
    }

    private static async IAsyncEnumerable<JsonNode> EmitWithUnknownEventAsync(
        JsonNode input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        var run = AGUIJson.ReadRunAgentInput(input);
        yield return AGUIJson.ToJsonNode(
            new RunStartedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
        yield return AGUIJson.ParseUtf8Json("{\"somethingNew\":true,\"type\":\"FUTURE_EVENT\"}"u8);
        yield return AGUIJson.ToJsonNode(
            new RunFinishedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
    }

    private static async IAsyncEnumerable<JsonNode> EmitManyUnknownEventsAsync(
        JsonNode input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        var run = AGUIJson.ReadRunAgentInput(input);
        yield return AGUIJson.ToJsonNode(
            new RunStartedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
        // Hostile name with CR/LF, an oversized name, and many unknown events: the adapter must
        // warn once with a constant message and never echo the peer-chosen text.
        yield return AGUIJson.ParseUtf8Json("{\"type\":\"X\\r\\n<forged log line>\"}"u8);
        yield return AGUIJson.ParseUtf8Json(
            Encoding.UTF8.GetBytes("{\"type\":\"" + new string('A', 256) + "\"}").AsSpan()
        );
        for (var i = 0; i < 8; i++)
        {
            yield return AGUIJson.ParseUtf8Json(
                Encoding.UTF8.GetBytes("{\"type\":\"FUTURE_" + i + "\"}").AsSpan()
            );
        }

        yield return AGUIJson.ToJsonNode(
            new RunFinishedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
    }

    private static async IAsyncEnumerable<JsonNode> EmitEmptyRequiredMembersAsync(
        JsonNode input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        _ = AGUIJson.ReadRunAgentInput(input);
        // Missing threadId / runId / delta: the SDK models default required strings to "".
        yield return AGUIJson.ParseUtf8Json("{\"type\":\"RUN_STARTED\"}"u8);
        yield return AGUIJson.ParseUtf8Json("{\"type\":\"TEXT_MESSAGE_CONTENT\"}"u8);
        yield return AGUIJson.ParseUtf8Json(
            "{\"runId\":\"r-empty\",\"threadId\":\"t-empty\",\"type\":\"RUN_FINISHED\"}"u8
        );
    }

    private static async IAsyncEnumerable<JsonNode> EmitWithMissingTypeAsync(
        JsonNode input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        var run = AGUIJson.ReadRunAgentInput(input);
        yield return AGUIJson.ToJsonNode(
            new RunStartedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
        yield return AGUIJson.ParseUtf8Json("{\"messageId\":\"m-1\"}"u8);
        yield return AGUIJson.ToJsonNode(
            new RunFinishedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
    }

    private static async IAsyncEnumerable<JsonNode> EmitWithNonStringTypeAsync(
        JsonNode input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        var run = AGUIJson.ReadRunAgentInput(input);
        yield return AGUIJson.ToJsonNode(
            new RunStartedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
        yield return AGUIJson.ParseUtf8Json("{\"type\":1}"u8);
        yield return AGUIJson.ToJsonNode(
            new RunFinishedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
    }

    private static async IAsyncEnumerable<JsonNode> EmitThenThrowAsync(
        Exception failure,
        bool emitStartFirst,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        if (emitStartFirst)
        {
            yield return AGUIJson.ToJsonNode(
                new RunStartedEvent { ThreadId = "t-err", RunId = "r-err" }
            );
        }

        throw failure;
    }

    private static async IAsyncEnumerable<JsonNode> EmitTruncatedAsync(
        JsonNode input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        var run = AGUIJson.ReadRunAgentInput(input);
        yield return AGUIJson.ToJsonNode(
            new RunStartedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
    }

    private static async IAsyncEnumerable<JsonNode> EmitChunksAsync(
        JsonNode input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        var run = AGUIJson.ReadRunAgentInput(input);
        yield return AGUIJson.ToJsonNode(
            new RunStartedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
        yield return AGUIJson.ToJsonNode(
            new TextMessageChunkEvent
            {
                MessageId = "c-1",
                Role = AGUIRoles.Assistant,
                Delta = "chunk text",
            }
        );
        yield return AGUIJson.ToJsonNode(
            new ToolCallChunkEvent
            {
                ToolCallId = "tc-1",
                ToolCallName = "lookup",
                Delta = "{}",
            }
        );
        yield return AGUIJson.ToJsonNode(
            new RunFinishedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
    }

    private static async IAsyncEnumerable<JsonNode> EmitUnknownPropertyAsync(
        JsonNode input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        var run = AGUIJson.ReadRunAgentInput(input);
        yield return AGUIJson.ToJsonNode(
            new RunStartedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
        yield return AGUIJson.ToJsonNode(
            new TextMessageStartEvent { MessageId = "m-u", Role = AGUIRoles.Assistant }
        );
        yield return AGUIJson.ParseUtf8Json(
            "{\"delta\":\"content survives\",\"futureProp\":1,\"messageId\":\"m-u\",\"type\":\"TEXT_MESSAGE_CONTENT\"}"u8
        );
        yield return AGUIJson.ToJsonNode(new TextMessageEndEvent { MessageId = "m-u" });
        yield return AGUIJson.ToJsonNode(
            new RunFinishedEvent { ThreadId = run.ThreadId, RunId = run.RunId }
        );
    }

    private sealed class CaptureTraceListener : TraceListener
    {
        private readonly List<string> _messages = [];

        public override void Write(string? message)
        {
            if (message is not null)
            {
                _messages.Add(message);
            }
        }

        public override void WriteLine(string? message)
        {
            if (message is not null)
            {
                _messages.Add(message);
            }
        }

        public bool Contains(string fragment) =>
            _messages.Exists(m => m.Contains(fragment, StringComparison.Ordinal));

        public int CountContaining(string fragment) =>
            _messages.Count(m => m.Contains(fragment, StringComparison.Ordinal));
    }
}
