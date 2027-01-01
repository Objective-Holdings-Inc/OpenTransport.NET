// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;
using AGUI.Abstractions;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.AGUI.Tests;

internal sealed class AguiWireVectorTests
{
    private const int EXPECTED_GOLDEN_COUNT = 141;
    private const int EXPECTED_REFUSAL_COUNT = 18;

    [Test]
    public void EveryGoldenVectorRoundTripsByteIdenticallyOnBothWires()
    {
        var path = Path.Combine(SpecLocator.Find(), "vectors", "agui-wire-vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var cases = doc.RootElement.GetProperty("cases");
        var goldenCount = 0;

        foreach (var item in cases.EnumerateArray())
        {
            if (item.GetProperty("expect").GetString() != "golden")
            {
                continue;
            }

            goldenCount++;
            var id = item.GetProperty("id").GetString()!;
            var aguiJson = Encoding.UTF8.GetBytes(item.GetProperty("aguiJson").GetRawText());
            var expectedJson = Encoding.UTF8.GetBytes(item.GetProperty("otJson").GetString()!);
            var expectedMsgPack = Convert.FromHexString(item.GetProperty("otMsgPack").GetString()!);

            var node = AGUIJson.ParseUtf8Json(aguiJson);
            AssertWireRoundTrip(id, node, expectedJson, expectedMsgPack);
            AssertSdkRoundTripWhenApplicable(id, item.GetProperty("aguiJson"), node);
        }

        if (goldenCount != EXPECTED_GOLDEN_COUNT)
        {
            throw new InvalidOperationException(
                $"Expected {EXPECTED_GOLDEN_COUNT} golden AG-UI wire vectors, found {goldenCount}."
            );
        }
    }

    [Test]
    public void EveryRefusalVectorIsRefusedWithTheExpectedReason()
    {
        var path = Path.Combine(SpecLocator.Find(), "vectors", "agui-wire-vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var cases = doc.RootElement.GetProperty("cases");
        var refusalCount = 0;
        var aguiApplicable = 0;

        foreach (var item in cases.EnumerateArray())
        {
            if (item.GetProperty("expect").GetString() != "refuse")
            {
                continue;
            }

            refusalCount++;
            var id = item.GetProperty("id").GetString()!;
            var wire = item.GetProperty("wire").GetString()!;
            var input = item.GetProperty("input").GetString()!;
            var expectedReason = item.GetProperty("reason").GetString()!;

            WireReason actualReason;
            if (string.Equals(wire, "json", StringComparison.Ordinal))
            {
                var reader = new JsonReader(Encoding.UTF8.GetBytes(input));
                actualReason = reader.ReadJsonValue(out _);
                if (actualReason == WireReason.None)
                {
                    actualReason = reader.Finish();
                }

                if (IsAguiJsonApplicableRefusal(expectedReason))
                {
                    aguiApplicable++;
                    AssertAguiJsonRefusal(id, input, expectedReason);
                }
            }
            else if (string.Equals(wire, "msgpack", StringComparison.Ordinal))
            {
                var reader = new MessagePackReader(Convert.FromHexString(input));
                actualReason = reader.ReadJsonValue(out _);
                if (actualReason == WireReason.None)
                {
                    actualReason = reader.Finish();
                }
            }
            else
            {
                throw new InvalidOperationException($"{id}: unknown wire '{wire}'.");
            }

            if (!string.Equals(actualReason.ToCode(), expectedReason, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{id}: expected refusal '{expectedReason}', got '{actualReason.ToCode()}'."
                );
            }
        }

        if (refusalCount != EXPECTED_REFUSAL_COUNT)
        {
            throw new InvalidOperationException(
                $"Expected {EXPECTED_REFUSAL_COUNT} refusal vectors, found {refusalCount}."
            );
        }

        if (aguiApplicable == 0)
        {
            throw new InvalidOperationException(
                "No AGUIJson-applicable refusal vectors were exercised."
            );
        }
    }

    private static void AssertWireRoundTrip(
        string id,
        JsonNode node,
        byte[] expectedJson,
        byte[] expectedMsgPack
    )
    {
        var jsonBuffer = new ArrayBufferWriter<byte>();
        var jsonWriter = new JsonWriter(jsonBuffer);
        var jsonWriteReason = jsonWriter.WriteJsonValue(node);
        if (jsonWriteReason != WireReason.None)
        {
            throw new InvalidOperationException(
                $"{id}: JSON write refused with {jsonWriteReason.ToCode()}"
            );
        }

        if (!jsonBuffer.WrittenSpan.SequenceEqual(expectedJson))
        {
            throw new InvalidOperationException(
                $"{id}: JSON mismatch. Got {Encoding.UTF8.GetString(jsonBuffer.WrittenSpan)}, expected {Encoding.UTF8.GetString(expectedJson)}"
            );
        }

        var jsonReader = new JsonReader(expectedJson);
        var jsonReadReason = jsonReader.ReadJsonValue(out var fromJson);
        if (jsonReadReason != WireReason.None || jsonReader.Finish() != WireReason.None)
        {
            throw new InvalidOperationException(
                $"{id}: JSON read refused with {jsonReadReason.ToCode()}"
            );
        }

        if (!node.Equals(fromJson))
        {
            throw new InvalidOperationException($"{id}: JSON round-trip tree mismatch.");
        }

        var mpBuffer = new ArrayBufferWriter<byte>();
        var mpWriter = new MessagePackWriter(mpBuffer);
        var mpWriteReason = mpWriter.WriteJsonValue(node);
        if (mpWriteReason != WireReason.None)
        {
            throw new InvalidOperationException(
                $"{id}: MessagePack write refused with {mpWriteReason.ToCode()}"
            );
        }

        if (!mpBuffer.WrittenSpan.SequenceEqual(expectedMsgPack))
        {
            throw new InvalidOperationException(
                $"{id}: MessagePack mismatch. Got {Convert.ToHexStringLower(mpBuffer.WrittenSpan)}, expected {Convert.ToHexStringLower(expectedMsgPack)}"
            );
        }

        var mpReader = new MessagePackReader(expectedMsgPack);
        var mpReadReason = mpReader.ReadJsonValue(out var fromMsgPack);
        if (mpReadReason != WireReason.None || mpReader.Finish() != WireReason.None)
        {
            throw new InvalidOperationException(
                $"{id}: MessagePack read refused with {mpReadReason.ToCode()}"
            );
        }

        if (!node.Equals(fromMsgPack))
        {
            throw new InvalidOperationException($"{id}: MessagePack round-trip tree mismatch.");
        }
    }

    private static void AssertSdkRoundTripWhenApplicable(
        string id,
        JsonElement aguiJson,
        JsonNode node
    )
    {
        if (LooksLikeBaseEvent(aguiJson))
        {
            BaseEvent evt;
            try
            {
                evt = AGUIJson.ReadBaseEvent(node);
            }
            catch (AGUIUnknownEventTypeException)
            {
                return;
            }

            // SDK serializers may omit null optional members; prove encode works and is wire-stable.
            var again = AGUIJson.ToJsonNode(evt);
            AssertSelfWireRoundTrip(id + "#sdk-event", again);
            return;
        }

        if (LooksLikeRunAgentInput(aguiJson))
        {
            AguiRunAgentInputValidation.Validate(node);
            var input = AGUIJson.ReadRunAgentInput(node);
            var again = AGUIJson.ToJsonNode(input);
            AssertSelfWireRoundTrip(id + "#sdk-input", again);
        }
    }

    private static void AssertSelfWireRoundTrip(string id, JsonNode node)
    {
        var jsonBuffer = new ArrayBufferWriter<byte>();
        var jsonWriteReason = new JsonWriter(jsonBuffer).WriteJsonValue(node);
        if (jsonWriteReason != WireReason.None)
        {
            throw new InvalidOperationException(
                $"{id}: JSON write refused with {jsonWriteReason.ToCode()}"
            );
        }

        var mpBuffer = new ArrayBufferWriter<byte>();
        var mpWriteReason = new MessagePackWriter(mpBuffer).WriteJsonValue(node);
        if (mpWriteReason != WireReason.None)
        {
            throw new InvalidOperationException(
                $"{id}: MessagePack write refused with {mpWriteReason.ToCode()}"
            );
        }

        AssertWireRoundTrip(
            id,
            node,
            jsonBuffer.WrittenSpan.ToArray(),
            mpBuffer.WrittenSpan.ToArray()
        );
    }

    private static bool LooksLikeBaseEvent(JsonElement aguiJson)
    {
        if (
            aguiJson.ValueKind != JsonValueKind.Object
            || !aguiJson.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String
        )
        {
            return false;
        }

        var text = type.GetString();
        return text is { Length: > 0 } && IsEventType(text);
    }

    private static bool LooksLikeRunAgentInput(JsonElement aguiJson) =>
        aguiJson.ValueKind == JsonValueKind.Object
        && aguiJson.TryGetProperty("threadId", out _)
        && aguiJson.TryGetProperty("runId", out _)
        && aguiJson.TryGetProperty("messages", out _);

    private static bool IsEventType(string type)
    {
        foreach (var c in type)
        {
            if (c is not ((>= 'A' and <= 'Z') or '_' or (>= '0' and <= '9')))
            {
                return false;
            }
        }

        return type.Length > 0;
    }

    private static bool IsAguiJsonApplicableRefusal(string reason) =>
        reason is "range" or "depth" or "duplicate-key";

    private static void AssertAguiJsonRefusal(string id, string input, string expectedReason)
    {
        var threw = false;
        try
        {
            _ = AGUIJson.ParseUtf8Json(Encoding.UTF8.GetBytes(input));
        }
        catch (AguiJsonEncodeException ex)
        {
            threw = true;
            if (!string.Equals(ex.Reason.ToCode(), expectedReason, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{id}: AGUIJson expected '{expectedReason}', got '{ex.Reason.ToCode()}'."
                );
            }
        }
        catch (FormatException ex)
        {
            threw = true;
            if (!ex.Message.Contains($"({expectedReason})", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{id}: AGUIJson FormatException did not name '{expectedReason}': {ex.Message}"
                );
            }
        }

        if (!threw)
        {
            throw new InvalidOperationException(
                $"{id}: AGUIJson was expected to refuse '{expectedReason}'."
            );
        }
    }
}
