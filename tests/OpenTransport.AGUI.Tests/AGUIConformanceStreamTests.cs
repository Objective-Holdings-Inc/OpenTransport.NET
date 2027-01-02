// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AGUI.Abstractions;
using AGUI.Client;
using Microsoft.Extensions.AI;
using OpenTransport.Session;
using TUnit.Core;
using StjJsonNode = System.Text.Json.Nodes.JsonNode;

namespace OpenTransport.AGUI.Tests;

/// <summary>
/// Replays AG-UI's 68 conformance streams through a real session into
/// <see cref="AGUIChatClient"/> / <see cref="AGUISessionTransport"/>, asserting the .NET lane's
/// expectations (including <c>expectOverrides.dotnet</c>).
/// </summary>
[NotInParallel("trace-listeners")]
internal sealed class AGUIConformanceStreamTests
{
    private static readonly JsonSerializerOptions Options = AGUIJsonSerializerContext
        .Default
        .Options;

    private static readonly string StreamsDir = Path.Combine(
        AppContext.BaseDirectory,
        "Fixtures",
        "ag-ui",
        "conformance",
        "streams"
    );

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

    [Test]
    public void HasSixtyEightFixtures()
    {
        var count = Directory.GetFiles(StreamsDir, "*.json").Length;
        if (count != 68)
        {
            throw new InvalidOperationException($"Expected 68 conformance streams, found {count}.");
        }
    }

    [Test]
    [Arguments("conformant-run-is-quiet")]
    // The full matrix of 68 × 2 × 2 runs in ReplayAllFixturesOnEveryCodecAndTransport.
    public async Task SampleFixtureCompletesQuietly(string name)
    {
        await ReplayOneAsync(
                name,
                SessionTransportKind.WebTransport,
                SessionCodecKind.MessagePack,
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    [Test]
    public async Task ReplayAllFixturesOnEveryCodecAndTransport()
    {
        using var bound = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var names = Directory
            .GetFiles(StreamsDir, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        foreach (var transport in Transports)
        {
            foreach (var codec in Codecs)
            {
                foreach (var name in names)
                {
                    await ReplayOneAsync(name!, transport, codec, bound.Token)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task ReplayOneAsync(
        string name,
        SessionTransportKind transport,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        var path = Path.Combine(StreamsDir, name + ".json");
        var fixture =
            StjJsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken))?.AsObject()
            ?? throw new InvalidOperationException($"Fixture '{name}' is not a JSON object.");
        if (!string.Equals((string?)fixture["name"], name, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Fixture file name '{name}' does not match name.");
        }

        var expectation = ResolveExpectation(fixture);
        var result = await ReplayThroughSessionAsync(fixture, transport, codec, cancellationToken)
            .ConfigureAwait(false);
        AssertExpectation(name + " @ " + transport + "/" + codec, result, expectation);
    }

    private static JsonObject ResolveExpectation(JsonObject fixture)
    {
        var resolved = fixture["expect"]?.AsObject().DeepClone().AsObject() ?? [];
        if (fixture["expectOverrides"]?["dotnet"] is not JsonObject dotnet)
        {
            return resolved;
        }

        if (string.IsNullOrWhiteSpace((string?)dotnet["intentional"]))
        {
            throw new InvalidOperationException(
                "a dotnet override must state why the divergence is deliberate"
            );
        }

        foreach (var (key, value) in dotnet)
        {
            if (key == "intentional")
            {
                continue;
            }

            resolved[key] = value?.DeepClone();
        }

        return resolved;
    }

    private sealed class ReplayResult
    {
        public string Outcome { get; set; } = "completed";
        public string? Error { get; set; }
        public List<string> EventTypes { get; } = [];
        public List<BaseEvent> Events { get; } = [];
        public List<string> Warnings { get; } = [];
        public JsonArray Messages { get; set; } = [];
        public List<string> RunErrors { get; } = [];
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Conformance fixtures assert both expected failures and completions; the thrown message is recorded for expectation comparison."
    )]
    private static async Task<ReplayResult> ReplayThroughSessionAsync(
        JsonObject fixture,
        SessionTransportKind transport,
        SessionCodecKind codec,
        CancellationToken cancellationToken
    )
    {
        var result = new ReplayResult();
        var stream = fixture["stream"]?.AsArray() ?? [];
        await using var session = await AGUISessionFixture
            .ConnectAsync(transport, codec, cancellationToken)
            .ConfigureAwait(false);
        session.Hub.UseRaw((_, ct) => EmitFixtureStreamAsync(stream, ct));

        using var listener = new CaptureTraceListener();
        Trace.Listeners.Add(listener);
        try
        {
            using var chat = new AGUIChatClient(
                new AGUIChatClientOptions { Transport = session.Transport }
            );
            // Drive AGUIChatClient with a user turn; the server ignores the request body and emits
            // the fixture stream verbatim. Collect RawRepresentation and projected messages from
            // the streaming updates (the public surface of EventStreamConverter).
            var updates = new List<ChatResponseUpdate>();
            try
            {
                await foreach (
                    var update in chat.GetStreamingResponseAsync(
                            [new ChatMessage(ChatRole.User, "conformance")],
                            cancellationToken: cancellationToken
                        )
                        .ConfigureAwait(false)
                )
                {
                    updates.Add(update);
                }
            }
            catch (Exception thrown)
            {
                result.Outcome = "failed";
                result.Error = thrown.Message;
            }

            foreach (var update in updates)
            {
                if (update.RawRepresentation is BaseEvent delivered)
                {
                    result.EventTypes.Add(delivered.Type);
                    result.Events.Add(delivered);
                }

                if (update.RawRepresentation is RunErrorEvent runError)
                {
                    foreach (var error in update.Contents.OfType<ErrorContent>())
                    {
                        result.RunErrors.Add(error.Message ?? runError.Message ?? string.Empty);
                    }
                }
            }

            result.Messages = ProjectMessages(updates);
            result.Warnings.AddRange(listener.Messages);
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }

        return result;
    }

    private static async IAsyncEnumerable<OpenTransport.Serialization.JsonNode> EmitFixtureStreamAsync(
        JsonArray stream,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        foreach (var evt in stream)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Verbatim fixture JSON: the point of many fixtures is a shape typed models would repair.
            var utf8 = Encoding.UTF8.GetBytes(evt?.ToJsonString() ?? "null");
            yield return AGUIJson.ParseUtf8Json(utf8);
            await Task.Yield();
        }
    }

    private static JsonArray ProjectMessages(List<ChatResponseUpdate> updates)
    {
        var projected = new JsonArray();
        if (updates.Count == 0)
        {
            return projected;
        }

        var response = updates.ToChatResponse();
        var held = response.Messages.Where(message => message.Contents.Any(IsMessageMaterial));
        foreach (var message in held.AsAGUIMessages(Options))
        {
            projected.Add(
                JsonSerializer.SerializeToNode(message, Options.GetTypeInfo(typeof(AGUIMessage)))
            );
        }

        return projected;
    }

    private static bool IsMessageMaterial(AIContent content) =>
        content
            is TextContent
                or TextReasoningContent
                or FunctionCallContent
                or FunctionResultContent
                or DataContent
                or UriContent;

    private static void AssertExpectation(string name, ReplayResult result, JsonObject expectation)
    {
        if ((string?)expectation["outcome"] is { } outcome)
        {
            if (!string.Equals(result.Outcome, outcome, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"[{name}] expected the run to be {outcome}, it was {result.Outcome}"
                        + (result.Error is null ? string.Empty : $" — {result.Error}")
                );
            }
        }

        if (expectation["eventTypes"] is JsonArray expectedEventTypes)
        {
            var expectedTypes = expectedEventTypes
                .Select(type => (string?)type ?? string.Empty)
                .ToList();
            if (!expectedTypes.SequenceEqual(result.EventTypes, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"[{name}] events did not match:\nexpected [{string.Join(", ", expectedTypes)}]\nactual [{string.Join(", ", result.EventTypes)}]"
                );
            }
        }

        var absentTypes = new HashSet<string>(StringComparer.Ordinal);
        if (expectation["eventTypesAbsent"] is JsonArray absentEventTypes)
        {
            foreach (var absent in absentEventTypes)
            {
                var type = (string?)absent ?? string.Empty;
                if (type.Length > 0)
                {
                    absentTypes.Add(type);
                }

                if (result.EventTypes.Contains(type, StringComparer.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"[{name}] {type} must not reach application code."
                    );
                }
            }
        }

        if ((string?)expectation["errorContains"] is { Length: > 0 } errorContains)
        {
            if (
                result.Error is null
                || !result.Error.Contains(errorContains, StringComparison.Ordinal)
            )
            {
                throw new InvalidOperationException(
                    $"[{name}] expected error containing {errorContains}; saw {result.Error ?? "(none)"}."
                );
            }
        }

        if (expectation["runError"] is JsonValue runErrorValue)
        {
            if (runErrorValue.TryGetValue<bool>(out var anyRunError))
            {
                if (anyRunError != (result.RunErrors.Count > 0))
                {
                    throw new InvalidOperationException(
                        $"[{name}] expected runError={anyRunError}; saw [{string.Join(", ", result.RunErrors)}]."
                    );
                }
            }
            else
            {
                var substring = runErrorValue.GetValue<string>();
                if (!result.RunErrors.Exists(e => e.Contains(substring, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(
                        $"[{name}] expected run failure containing {substring}."
                    );
                }
            }
        }

        AssertWarnings(name, result, expectation, absentTypes);

        if ((int?)expectation["messageCount"] is { } messageCount)
        {
            if (result.Messages.Count != messageCount)
            {
                throw new InvalidOperationException(
                    $"[{name}] expected {messageCount} message(s), got {result.Messages.Count}."
                );
            }
        }

        if (expectation["messages"] is JsonArray expectedMessages)
        {
            if (!MatchesSubset(result.Messages, expectedMessages))
            {
                throw new InvalidOperationException(
                    $"[{name}] messages did not match subset {expectedMessages.ToJsonString()}."
                );
            }
        }

        // Delivered BaseEvent payloads are observable via ChatResponseUpdate.RawRepresentation.
        // Outside this harness's replay scope (deliberately not asserted):
        // - state (8 fixtures): AGUIChatClient does not expose the reduced agent state tree.
        // - request / requestAbsentPaths (5 era-* / current-peer-* fixtures): fixture["input"] is
        //   not fed into GetStreamingResponseAsync; the server emits the fixture stream verbatim
        //   and ignores the client turn body.
        AssertEventPaths(name, result, expectation);
    }

    private static void AssertEventPaths(
        string name,
        ReplayResult result,
        JsonObject expectation
    ) => AssertEventPaths(name, SerializeDeliveredEvents(result.Events), expectation);

    private static void AssertEventPaths(string name, JsonArray delivered, JsonObject expectation)
    {
        if (expectation["eventPaths"] is JsonObject eventPaths)
        {
            foreach (var (path, expected) in eventPaths)
            {
                var found = TryResolveEventPath(delivered, path, out var actual);
                if (!found || !EventPathEquals(actual, expected))
                {
                    throw new InvalidOperationException(
                        $"[{name}] eventPaths[{path}] expected {expected?.ToJsonString() ?? "null"}; saw {(found ? actual?.ToJsonString() ?? "null" : "(absent)")}."
                    );
                }
            }
        }

        if (expectation["eventAbsentPaths"] is JsonArray absentPaths)
        {
            foreach (var absent in absentPaths)
            {
                var path = (string?)absent ?? string.Empty;
                if (path.Length == 0)
                {
                    continue;
                }

                if (TryResolveEventPath(delivered, path, out _))
                {
                    throw new InvalidOperationException(
                        $"[{name}] eventAbsentPaths requires {path} to be absent on the delivered events."
                    );
                }
            }
        }
    }

    private static JsonArray SerializeDeliveredEvents(List<BaseEvent> events)
    {
        var array = new JsonArray();
        foreach (var delivered in events)
        {
            array.Add(
                JsonSerializer.SerializeToNode(delivered, Options.GetTypeInfo(delivered.GetType()))
            );
        }

        return array;
    }

    private static bool EventPathEquals(StjJsonNode? actual, StjJsonNode? expected)
    {
        if (expected is null)
        {
            return actual is null || actual.GetValueKind() == JsonValueKind.Null;
        }

        if (actual is null)
        {
            return expected.GetValueKind() == JsonValueKind.Null;
        }

        return StjJsonNode.DeepEquals(actual, expected);
    }

    /// <summary>
    /// Resolves a dotted event path such as <c>2.snapshot</c>. Returns <see langword="false"/> when
    /// any segment is missing; returns <see langword="true"/> with <paramref name="value"/> possibly
    /// <see langword="null"/> when the path ends on an explicit JSON <c>null</c>.
    /// </summary>
    private static bool TryResolveEventPath(JsonArray events, string path, out StjJsonNode? value)
    {
        value = null;
        var segments = path.Split('.', StringSplitOptions.None);
        if (
            segments.Length == 0
            || !int.TryParse(
                segments[0],
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var index
            )
            || index < 0
            || index >= events.Count
        )
        {
            return false;
        }

        StjJsonNode? current = events[index];
        for (var i = 1; i < segments.Length; i++)
        {
            if (current is null)
            {
                return false;
            }

            var segment = segments[i];
            if (
                int.TryParse(
                    segment,
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var at
                ) && current is JsonArray array
            )
            {
                if (at < 0 || at >= array.Count)
                {
                    return false;
                }

                current = array[at];
                continue;
            }

            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out current))
            {
                continue;
            }

            return false;
        }

        value = current;
        return true;
    }

    [Test]
    public void TryResolveEventPathDistinguishesAbsentFromExplicitNull()
    {
        var events = new JsonArray { new JsonObject { ["snapshot"] = null } };

        if (
            TryResolveEventPath(events, "0.missing", out var absentValue) || absentValue is not null
        )
        {
            throw new InvalidOperationException(
                "Absent property must return false with a null value."
            );
        }

        if (!TryResolveEventPath(events, "0.snapshot", out var nullValue) || nullValue is not null)
        {
            throw new InvalidOperationException(
                "Explicit JSON null must return true with a null value."
            );
        }

        var refusedExplicitNull = false;
        try
        {
            AssertEventPaths(
                "explicit-null",
                events,
                new JsonObject { ["eventAbsentPaths"] = new JsonArray("0.snapshot") }
            );
        }
        catch (InvalidOperationException ex)
            when (ex.Message.Contains("eventAbsentPaths", StringComparison.Ordinal))
        {
            refusedExplicitNull = true;
        }

        if (!refusedExplicitNull)
        {
            throw new InvalidOperationException(
                "eventAbsentPaths must reject an explicit JSON null at the path."
            );
        }

        AssertEventPaths(
            "explicit-null-paths",
            events,
            new JsonObject { ["eventPaths"] = new JsonObject { ["0.snapshot"] = null } }
        );

        var rejectedAbsentAsNull = false;
        try
        {
            AssertEventPaths(
                "missing-as-null",
                events,
                new JsonObject { ["eventPaths"] = new JsonObject { ["0.missing"] = null } }
            );
        }
        catch (InvalidOperationException ex)
            when (ex.Message.Contains("eventPaths", StringComparison.Ordinal)
                && ex.Message.Contains("(absent)", StringComparison.Ordinal)
            )
        {
            rejectedAbsentAsNull = true;
        }

        if (!rejectedAbsentAsNull)
        {
            throw new InvalidOperationException(
                "eventPaths must reject an absent path even when the expected value is null."
            );
        }
    }

    private static void AssertWarnings(
        string name,
        ReplayResult result,
        JsonObject expectation,
        HashSet<string> absentTypes
    )
    {
        // Finding 2: this adapter logs a constant unknown-type warning at most once per call, never
        // the peer-chosen name. Map AG-UI's SDK SSE warning expectations onto that contract.
        const string constantSkip = "[ag-ui] Skipped an event of unrecognised type.";
        var expectedSkips = 0;
        var forbiddenNames = new List<string>();
        var otherExpected = new List<string>();
        if (expectation["warnings"] is JsonArray warnings)
        {
            foreach (var expected in warnings)
            {
                var substring = (string?)expected ?? string.Empty;
                if (
                    substring.Contains(
                        "Skipped an event of unrecognised type",
                        StringComparison.Ordinal
                    )
                )
                {
                    expectedSkips++;
                    var firstQuote = substring.IndexOf('\'', StringComparison.Ordinal);
                    var lastQuote = substring.LastIndexOf('\'', StringComparison.Ordinal);
                    if (firstQuote >= 0 && lastQuote > firstQuote + 1)
                    {
                        forbiddenNames.Add(substring[(firstQuote + 1)..lastQuote]);
                    }
                }
                else if (absentTypes.Contains(substring))
                {
                    expectedSkips++;
                    forbiddenNames.Add(substring);
                }
                else
                {
                    otherExpected.Add(substring);
                }
            }
        }

        if (expectedSkips > 0)
        {
            var skipCount = result.Warnings.Count(w =>
                w.Contains(constantSkip, StringComparison.Ordinal)
            );
            if (skipCount != 1)
            {
                throw new InvalidOperationException(
                    $"[{name}] expected exactly one constant unknown-type warning; saw {skipCount}."
                );
            }

            foreach (var forbidden in forbiddenNames)
            {
                if (result.Warnings.Exists(w => w.Contains(forbidden, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(
                        $"[{name}] warning must not echo peer-chosen event type {forbidden}; saw [{string.Join(", ", result.Warnings)}]."
                    );
                }
            }
        }

        foreach (var substring in otherExpected)
        {
            if (!result.Warnings.Exists(w => w.Contains(substring, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"[{name}] expected a warning containing {substring}; saw [{string.Join(", ", result.Warnings)}]."
                );
            }
        }

        if ((bool?)expectation["noWarnings"] == true && result.Warnings.Count != 0)
        {
            throw new InvalidOperationException(
                $"[{name}] a quiet stream must not warn; saw [{string.Join(", ", result.Warnings)}]."
            );
        }
    }

    private static bool MatchesSubset(StjJsonNode? actual, StjJsonNode? expected)
    {
        if (expected is JsonArray expectedArray)
        {
            if (actual is not JsonArray actualArray || actualArray.Count != expectedArray.Count)
            {
                return false;
            }

            for (var index = 0; index < expectedArray.Count; index++)
            {
                if (!MatchesSubset(actualArray[index], expectedArray[index]))
                {
                    return false;
                }
            }

            return true;
        }

        if (expected is JsonObject expectedObject)
        {
            if (actual is not JsonObject actualObject)
            {
                return false;
            }

            foreach (var (key, expectedValue) in expectedObject)
            {
                if (!actualObject.ContainsKey(key))
                {
                    return false;
                }

                if (!MatchesSubset(actualObject[key], expectedValue))
                {
                    return false;
                }
            }

            return true;
        }

        return StjJsonNode.DeepEquals(actual, expected);
    }

    private sealed class CaptureTraceListener : TraceListener
    {
        public List<string> Messages { get; } = [];

        public override void Write(string? message)
        {
            if (message is not null)
            {
                Messages.Add(message);
            }
        }

        public override void WriteLine(string? message)
        {
            if (message is not null)
            {
                Messages.Add(message);
            }
        }
    }
}
