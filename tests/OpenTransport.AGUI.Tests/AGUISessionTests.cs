// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AGUI.Abstractions;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.AGUI.Tests;

internal sealed class AGUISessionTests
{
    [Test]
    public async Task RunAsyncStreamsEncodedEventsForValidInput()
    {
        var input = AGUIJson.ToJsonNode(
            new RunAgentInput
            {
                ThreadId = "t-1",
                RunId = "r-1",
                ProtocolVersion = "1.0",
                Messages = [new AGUIUserMessage { Id = "m-1", Content = "hello" }],
            }
        );

        var received = new List<BaseEvent>();
        await foreach (var node in AGUISession.RunAsync(input, EmitSimpleRunAsync))
        {
            received.Add(AGUIJson.ReadBaseEvent(node));
        }

        if (received.Count != 2)
        {
            throw new InvalidOperationException($"Expected 2 events, got {received.Count}.");
        }

        if (received[0] is not RunStartedEvent || received[1] is not RunFinishedEvent)
        {
            throw new InvalidOperationException("Unexpected event sequence.");
        }
    }

    [Test]
    public async Task RunAsyncRefusesInvalidInputWith400BeforeHandlerStarts()
    {
        JsonNode[] invalidInputs =
        [
            JsonNode.Null,
            JsonNode.FromString("not-an-object"),
            AGUIJson.ParseUtf8Json("{}"u8),
            AGUIJson.ParseUtf8Json("{\"threadId\":\"t\",\"runId\":\"r\"}"u8),
            AGUIJson.ParseUtf8Json("{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":null}"u8),
            AGUIJson.ParseUtf8Json(
                "{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":[],\"state\":null}"u8
            ),
            AGUIJson.ParseUtf8Json(
                "{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":[],\"forwardedProps\":null}"u8
            ),
            AGUIJson.ParseUtf8Json("{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":[null]}"u8),
            AGUIJson.ParseUtf8Json(
                "{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":[],\"tools\":null}"u8
            ),
            AGUIJson.ParseUtf8Json(
                "{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":[],\"tools\":[null]}"u8
            ),
            AGUIJson.ParseUtf8Json(
                "{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":[{\"role\":\"tool\",\"content\":\"x\"}]}"u8
            ),
            AGUIJson.ParseUtf8Json(
                "{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":[{\"role\":\"user\"}]}"u8
            ),
            AGUIJson.ParseUtf8Json(
                "{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":[{\"role\":\"system\",\"id\":null,\"content\":null}]}"u8
            ),
            AGUIJson.ParseUtf8Json(
                "{\"threadId\":\"t\",\"runId\":\"r\",\"messages\":[{\"id\":\"a1\",\"role\":\"assistant\",\"toolCalls\":[null]}]}"u8
            ),
        ];

        foreach (var bad in invalidInputs)
        {
            await AssertRefusedBeforeHandlerAsync(bad);
        }
    }

    [Test]
    public async Task RunAsyncRefusesUpstreamInvalidFixturesBeforeHandlerStarts()
    {
        var fixturesRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ag-ui");
        var tested = 0;
        foreach (
            var path in Directory.EnumerateFiles(
                fixturesRoot,
                "*.json",
                SearchOption.AllDirectories
            )
        )
        {
            if (path.EndsWith(".expect.json", StringComparison.Ordinal))
            {
                continue;
            }

            var relative = Path.GetRelativePath(fixturesRoot, path).Replace('\\', '/');
            if (relative.StartsWith("conformance/", StringComparison.Ordinal))
            {
                continue;
            }

            var utf8 = await File.ReadAllBytesAsync(path);
            var fragment = AGUIJson.ParseUtf8Json(utf8);
            var input = WrapFixtureAsRunAgentInput(relative, fragment);
            await AssertRefusedBeforeHandlerAsync(input);
            tested++;
        }

        if (tested != 17)
        {
            throw new InvalidOperationException($"Expected 17 invalid fixtures, ran {tested}.");
        }
    }

    [Test]
    public async Task RunAsyncPropagatesHandlerExceptionWithoutSynthesizingRunFinished()
    {
        var input = AGUIJson.ToJsonNode(
            new RunAgentInput
            {
                ThreadId = "t-2",
                RunId = "r-2",
                Messages = [],
            }
        );

        var seen = new List<BaseEvent>();
        var threw = false;
        try
        {
            await foreach (var node in AGUISession.RunAsync(input, EmitThenFailAsync))
            {
                seen.Add(AGUIJson.ReadBaseEvent(node));
            }
        }
        catch (InvalidOperationException ex) when (ex.Message == "agent boom")
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException("Expected handler exception to propagate.");
        }

        if (seen.Count != 1 || seen[0] is not RunStartedEvent)
        {
            throw new InvalidOperationException("Expected only RUN_STARTED before failure.");
        }
    }

    [Test]
    public async Task RunAsyncRefusesUnencodableWholeNumberOutsideInt64AsWireEncodeException()
    {
        var input = AGUIJson.ToJsonNode(
            new RunAgentInput
            {
                ThreadId = "t-3",
                RunId = "r-3",
                Messages = [],
            }
        );

        var threw = false;
        try
        {
            await foreach (var _ in AGUISession.RunAsync(input, EmitHugeNumberCustomEventAsync))
            {
                throw new InvalidOperationException("Expected WireEncodeException for 1e+21.");
            }
        }
        catch (WireEncodeException ex) when (ex.Reason == WireReason.Range)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected WireEncodeException(Range) for whole float >= 2^63."
            );
        }
    }

    [Test]
    public async Task RunAsyncRefusesUnpairedSurrogateInAgentOutputAsWireEncodeException()
    {
        var input = AGUIJson.ToJsonNode(
            new RunAgentInput
            {
                ThreadId = "t-4",
                RunId = "r-4",
                Messages = [],
            }
        );

        var threw = false;
        try
        {
            await foreach (var _ in AGUISession.RunAsync(input, EmitLoneSurrogateCustomEventAsync))
            {
                throw new InvalidOperationException("Expected WireEncodeException.");
            }
        }
        catch (WireEncodeException ex) when (ex.Reason == WireReason.UnpairedSurrogate)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected WireEncodeException(UnpairedSurrogate) for a lone surrogate."
            );
        }
    }

    [Test]
    public void ParseUtf8JsonNormalizesExactZeroWithLargeExponent()
    {
        foreach (var text in new[] { "{\"n\":0e10001}", "{\"n\":0.0e-10001}" })
        {
            var members = AGUIJson.ParseUtf8Json(Encoding.UTF8.GetBytes(text)).Members;
            if (
                members.Length != 1
                || members[0].Value.Kind != JsonKind.WholeNumber
                || members[0].Value.AsInteger != 0
            )
            {
                throw new InvalidOperationException($"Expected {text} to normalize to integer 0.");
            }
        }
    }

    [Test]
    public void ParseUtf8JsonNormalizesIntegralFloatToInteger()
    {
        var node = AGUIJson.ParseUtf8Json("{\"n\":1.0}"u8);
        var members = node.Members;
        if (
            members.Length != 1
            || members[0].Value.Kind != JsonKind.WholeNumber
            || members[0].Value.AsInteger != 1
        )
        {
            throw new InvalidOperationException("Expected 1.0 to normalize to integer 1.");
        }
    }

    [Test]
    public void ParseUtf8JsonHandlesLongTrailingZeroFractionAndEdgeScales()
    {
        var longWhole = "{\"n\":1." + new string('0', 20_000) + "}";
        var longMembers = AGUIJson.ParseUtf8Json(Encoding.UTF8.GetBytes(longWhole)).Members;
        if (
            longMembers.Length != 1
            || longMembers[0].Value.Kind != JsonKind.WholeNumber
            || longMembers[0].Value.AsInteger != 1
        )
        {
            throw new InvalidOperationException(
                "Expected long trailing-zero fraction to normalize to integer 1."
            );
        }

        var cases = new (string Json, long Expected)[]
        {
            ("{\"n\":0.005e3}", 5),
            ("{\"n\":1.23e2}", 123),
            ("{\"n\":10000000000000000000e-2}", 100_000_000_000_000_000L),
            ("{\"n\":9223372036854775807.0}", long.MaxValue),
            ("{\"n\":-9223372036854775808.0}", long.MinValue),
        };
        foreach (var (text, expected) in cases)
        {
            var members = AGUIJson.ParseUtf8Json(Encoding.UTF8.GetBytes(text)).Members;
            if (
                members.Length != 1
                || members[0].Value.Kind != JsonKind.WholeNumber
                || members[0].Value.AsInteger != expected
            )
            {
                throw new InvalidOperationException(
                    $"Expected {text} to parse as integer {expected}."
                );
            }
        }
    }

    [Test]
    public void ParseUtf8JsonKeepsExactWholeFloatAboveTwoPow53()
    {
        var node = AGUIJson.ParseUtf8Json("{\"n\":9007199254740993.0}"u8);
        var members = node.Members;
        if (
            members.Length != 1
            || members[0].Value.Kind != JsonKind.WholeNumber
            || members[0].Value.AsInteger != 9007199254740993L
        )
        {
            throw new InvalidOperationException(
                "Expected 9007199254740993.0 to stay exact as integer 9007199254740993."
            );
        }
    }

    [Test]
    public void ParseUtf8JsonRefusesDuplicateKeysAndDepthOver64()
    {
        var dupThrew = false;
        try
        {
            _ = AGUIJson.ParseUtf8Json("{\"a\":1,\"a\":2}"u8);
        }
        catch (FormatException)
        {
            dupThrew = true;
        }

        if (!dupThrew)
        {
            throw new InvalidOperationException("Expected FormatException for duplicate keys.");
        }

        var deep = Encoding.UTF8.GetBytes(new string('[', 65) + new string(']', 65));
        var depthThrew = false;
        try
        {
            _ = AGUIJson.ParseUtf8Json(deep);
        }
        catch (FormatException)
        {
            depthThrew = true;
        }

        if (!depthThrew)
        {
            throw new InvalidOperationException("Expected FormatException for depth 65.");
        }
    }

    [Test]
    public void ToJsonNodeRefusesUnpairedSurrogateInTypedString()
    {
        var evt = new TextMessageContentEvent { MessageId = "m1", Delta = "a\uD800b" };

        var threw = false;
        try
        {
            _ = AGUIJson.ToJsonNode(evt);
        }
        catch (AguiJsonEncodeException ex) when (ex.Reason == WireReason.UnpairedSurrogate)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected unpaired-surrogate refusal for TextMessageContentEvent.Delta."
            );
        }
    }

    [Test]
    public void ToJsonNodeAcceptsJsonElementAtTotalWireDepth64()
    {
        // CUSTOM object (1) + Value nest 63 = total wire depth 64, the OpenTransport json ceiling.
        using var doc = JsonDocument.Parse(NestedArrayJson(63));
        var evt = new CustomEvent { Name = "depth-64", Value = doc.RootElement.Clone() };
        _ = AGUIJson.ToJsonNode(evt);
    }

    [Test]
    public void ToJsonNodeRefusesJsonElementAtTotalWireDepth65WithWireReasonDepth()
    {
        // CUSTOM object (1) + Value nest 64 = total wire depth 65. WriterOptions.MaxDepth=64 must
        // refuse here (CurrentDepth >= MaxDepth) before buffering past the ParseUtf8Json ceiling.
        using var doc = JsonDocument.Parse(NestedArrayJson(64));
        var evt = new CustomEvent { Name = "depth-65", Value = doc.RootElement.Clone() };

        var threw = false;
        try
        {
            _ = AGUIJson.ToJsonNode(evt);
        }
        catch (AguiJsonEncodeException ex) when (ex.Reason == WireReason.Depth)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected AguiJsonEncodeException(WireReason.Depth) for total wire nesting depth 65."
            );
        }
    }

    [Test]
    public void ToJsonNodeRefusesJsonElementNestedPastWriterDefaultWithWireReasonDepth()
    {
        // Depth above Utf8JsonWriter's uncapped default (1000): without MaxDepth=MAX_DEPTH this
        // threw InvalidOperationException from the writer instead of AguiJsonEncodeException(Depth).
        using var doc = JsonDocument.Parse(
            NestedArrayJson(1001),
            new JsonDocumentOptions { MaxDepth = 1050 }
        );
        var evt = new CustomEvent { Name = "depth-1001", Value = doc.RootElement.Clone() };

        var threw = false;
        try
        {
            _ = AGUIJson.ToJsonNode(evt);
        }
        catch (AguiJsonEncodeException ex) when (ex.Reason == WireReason.Depth)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected AguiJsonEncodeException(WireReason.Depth) for JsonElement nesting depth 1001."
            );
        }
    }

    [Test]
    public async Task RunAsyncMapsDepth65EncodeFailureToWireEncodeException()
    {
        var input = AGUIJson.ToJsonNode(
            new RunAgentInput
            {
                ThreadId = "t-depth",
                RunId = "r-depth",
                Messages = [],
            }
        );

        var threw = false;
        try
        {
            await foreach (var _ in AGUISession.RunAsync(input, EmitDepth65CustomEventAsync))
            {
                throw new InvalidOperationException(
                    "Expected WireEncodeException before any yield."
                );
            }
        }
        catch (WireEncodeException ex) when (ex.Reason == WireReason.Depth)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected WireEncodeException(WireReason.Depth) from AGUISession.RunAsync."
            );
        }
    }

    [Test]
    public async Task RunAsyncMapsDepthPastWriterDefaultToWireEncodeException()
    {
        var input = AGUIJson.ToJsonNode(
            new RunAgentInput
            {
                ThreadId = "t-depth-deep",
                RunId = "r-depth-deep",
                Messages = [],
            }
        );

        var threw = false;
        try
        {
            await foreach (var _ in AGUISession.RunAsync(input, EmitDepth1001CustomEventAsync))
            {
                throw new InvalidOperationException(
                    "Expected WireEncodeException before any yield."
                );
            }
        }
        catch (WireEncodeException ex) when (ex.Reason == WireReason.Depth)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected WireEncodeException(WireReason.Depth) for nesting past the writer default."
            );
        }
    }

    [Test]
    public void ToJsonNodeRefusesEscapedLoneSurrogateInJsonElementString()
    {
        using var doc = JsonDocument.Parse("{\"v\":\"\\uD800\"}");
        var evt = new CustomEvent { Name = "x", Value = doc.RootElement.Clone() };

        var threw = false;
        try
        {
            _ = AGUIJson.ToJsonNode(evt);
        }
        catch (AguiJsonEncodeException ex) when (ex.Reason == WireReason.UnpairedSurrogate)
        {
            threw = true;
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                "Expected unpaired-surrogate refusal for an escaped lone surrogate."
            );
        }
    }

    [Test]
    public async Task RunAsyncRefusesNonObjectContentPartMetadataBeforeHandlerStarts()
    {
        var input = MustObject([
            new(
                "messages",
                JsonNode.FromArray([
                    MustObject([
                        new(
                            "content",
                            JsonNode.FromArray([
                                MustObject([
                                    new("metadata", JsonNode.FromString("not-an-object")),
                                    new("text", JsonNode.FromString("hi")),
                                    new("type", JsonNode.FromString("text")),
                                ]),
                            ])
                        ),
                        new("id", JsonNode.FromString("m1")),
                        new("role", JsonNode.FromString("user")),
                    ]),
                ])
            ),
            new("runId", JsonNode.FromString("r1")),
            new("threadId", JsonNode.FromString("t1")),
        ]);

        await AssertRefusedBeforeHandlerAsync(input);
    }

    [Test]
    public async Task RunAsyncForwardsCancellationToHandler()
    {
        var input = AGUIJson.ToJsonNode(
            new RunAgentInput
            {
                ThreadId = "t-cancel",
                RunId = "r-cancel",
                Messages = [],
            }
        );

        using var cts = new CancellationTokenSource();
        var observedCancel = false;

        try
        {
            await foreach (var _ in AGUISession.RunAsync(input, EmitAndWaitAsync, cts.Token))
            {
                await cts.CancelAsync();
            }
        }
        catch (OperationCanceledException)
        {
            observedCancel = true;
        }

        if (!observedCancel)
        {
            throw new InvalidOperationException("Expected OperationCanceledException.");
        }
    }

    private static async Task AssertRefusedBeforeHandlerAsync(JsonNode bad)
    {
        var started = false;
        var threw400 = false;
        try
        {
            await foreach (
                var _ in AGUISession.RunAsync(
                    bad,
                    (_, _) =>
                    {
                        started = true;
                        return EmitEmptyAsync();
                    }
                )
            )
            {
                throw new InvalidOperationException("Expected refusal before any event.");
            }
        }
        catch (ProblemException ex) when (ex.Problem.Status == 400)
        {
            threw400 = true;
        }

        if (!threw400)
        {
            throw new InvalidOperationException("Expected ProblemException with status 400.");
        }

        if (started)
        {
            throw new InvalidOperationException("Handler must not start on invalid input.");
        }
    }

    private static JsonNode WrapFixtureAsRunAgentInput(string relativePath, JsonNode fragment)
    {
        if (relativePath.StartsWith("RunAgentInput/", StringComparison.Ordinal))
        {
            return fragment;
        }

        if (
            relativePath.StartsWith("UserMessage/", StringComparison.Ordinal)
            || relativePath.StartsWith("ToolMessage/", StringComparison.Ordinal)
        )
        {
            return MustObject([
                new("messages", JsonNode.FromArray([fragment])),
                new("runId", JsonNode.FromString("r1")),
                new("threadId", JsonNode.FromString("t1")),
            ]);
        }

        if (relativePath.StartsWith("Tool/", StringComparison.Ordinal))
        {
            return MustObject([
                new("messages", JsonNode.FromArray([])),
                new("runId", JsonNode.FromString("r1")),
                new("threadId", JsonNode.FromString("t1")),
                new("tools", JsonNode.FromArray([fragment])),
            ]);
        }

        if (relativePath.StartsWith("ResumeEntry/", StringComparison.Ordinal))
        {
            return MustObject([
                new("messages", JsonNode.FromArray([])),
                new("resume", JsonNode.FromArray([fragment])),
                new("runId", JsonNode.FromString("r1")),
                new("threadId", JsonNode.FromString("t1")),
            ]);
        }

        throw new InvalidOperationException($"Unexpected fixture path '{relativePath}'.");
    }

    private static JsonNode MustObject(KeyValuePair<string, JsonNode>[] members)
    {
        var reason = JsonNode.TryFromObject(members, out var node);
        if (reason != WireReason.None || node is null)
        {
            throw new InvalidOperationException(
                $"Failed to build fixture object ({reason.ToCode()})."
            );
        }

        return node;
    }

    private static async IAsyncEnumerable<BaseEvent> EmitSimpleRunAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        yield return new RunFinishedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
    }

    private static async IAsyncEnumerable<BaseEvent> EmitEmptyAsync()
    {
        await Task.CompletedTask;
        yield break;
    }

    private static async IAsyncEnumerable<BaseEvent> EmitThenFailAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        throw new InvalidOperationException("agent boom");
    }

    private static async IAsyncEnumerable<BaseEvent> EmitHugeNumberCustomEventAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        _ = input;
        using var doc = JsonDocument.Parse("1e+21");
        yield return new CustomEvent { Name = "huge", Value = doc.RootElement.Clone() };
    }

    private static async IAsyncEnumerable<BaseEvent> EmitLoneSurrogateCustomEventAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        _ = input;
        yield return new CustomEvent { Name = "a\uD800b" };
    }

    private static async IAsyncEnumerable<BaseEvent> EmitDepth65CustomEventAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        _ = input;
        // Value nest 64 + CUSTOM object = total wire depth 65.
        using var doc = JsonDocument.Parse(NestedArrayJson(64));
        yield return new CustomEvent { Name = "depth-65", Value = doc.RootElement.Clone() };
    }

    private static async IAsyncEnumerable<BaseEvent> EmitDepth1001CustomEventAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        _ = input;
        using var doc = JsonDocument.Parse(
            NestedArrayJson(1001),
            new JsonDocumentOptions { MaxDepth = 1050 }
        );
        yield return new CustomEvent { Name = "depth-1001", Value = doc.RootElement.Clone() };
    }

    private static async IAsyncEnumerable<BaseEvent> EmitAndWaitAsync(
        RunAgentInput input,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        yield return new RunStartedEvent { ThreadId = input.ThreadId, RunId = input.RunId };
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    /// <summary>Builds a nested JSON array of exactly <paramref name="depth"/> levels: <c>[[...[]]]</c>.</summary>
    private static string NestedArrayJson(int depth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        return new string('[', depth) + new string(']', depth);
    }
}
