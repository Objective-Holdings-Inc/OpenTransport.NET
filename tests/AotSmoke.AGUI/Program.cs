// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AGUI.Abstractions;
using AGUI.Client;
using Microsoft.Extensions.AI;
using OpenTransport.AGUI;
using OpenTransport.Serialization;

// Exercises one AG-UI run in each direction under Native AOT across both MessagePack and JSON codecs.
var transport = new AGUISessionTransport(RoundTripThroughBothWiresAsync);
using var chat = new AGUIChatClient(new AGUIChatClientOptions { Transport = transport });

var text = new StringBuilder();
await foreach (
    var update in chat.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "ping")])
        .ConfigureAwait(false)
)
{
    if (update.Text is not null)
    {
        text.Append(update.Text);
    }
}

return string.Equals(text.ToString(), "pong", StringComparison.Ordinal) ? 0 : 1;

static async IAsyncEnumerable<JsonNode> RoundTripThroughBothWiresAsync(
    JsonNode input,
    [EnumeratorCancellation] CancellationToken cancellationToken
)
{
    var requestOnWire = RoundTripJsonAndMsgPack(input);
    await foreach (
        var evt in AGUISession
            .RunAsync(requestOnWire, HandleAsync, cancellationToken)
            .ConfigureAwait(false)
    )
    {
        yield return RoundTripJsonAndMsgPack(evt);
    }
}

static JsonNode RoundTripJsonAndMsgPack(JsonNode value)
{
    var mpBuffer = new ArrayBufferWriter<byte>();
    var mpWriter = new MessagePackWriter(mpBuffer);
    if (mpWriter.WriteJsonValue(value) != WireReason.None)
    {
        throw new InvalidOperationException("MessagePack write failed.");
    }

    var mpReader = new MessagePackReader(mpBuffer.WrittenSpan);
    if (
        mpReader.ReadJsonValue(out var fromMsgPack) != WireReason.None
        || mpReader.Finish() != WireReason.None
        || fromMsgPack is null
    )
    {
        throw new InvalidOperationException("MessagePack read failed.");
    }

    var jsonBuffer = new ArrayBufferWriter<byte>();
    var jsonWriter = new JsonWriter(jsonBuffer);
    if (jsonWriter.WriteJsonValue(fromMsgPack) != WireReason.None)
    {
        throw new InvalidOperationException("JSON write failed.");
    }

    var jsonReader = new JsonReader(jsonBuffer.WrittenSpan);
    if (
        jsonReader.ReadJsonValue(out var fromJson) != WireReason.None
        || jsonReader.Finish() != WireReason.None
        || fromJson is null
    )
    {
        throw new InvalidOperationException("JSON read failed.");
    }

    return fromJson;
}

static async IAsyncEnumerable<BaseEvent> HandleAsync(
    RunAgentInput input,
    [EnumeratorCancellation] CancellationToken cancellationToken
)
{
    await Task.CompletedTask.ConfigureAwait(false);
    cancellationToken.ThrowIfCancellationRequested();
    yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
    yield return new TextMessageStartEvent { MessageId = "m-1", Role = AGUIRoles.Assistant };
    yield return new TextMessageContentEvent { MessageId = "m-1", Delta = "pong" };
    yield return new TextMessageEndEvent { MessageId = "m-1" };
    yield return new RunFinishedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
}
