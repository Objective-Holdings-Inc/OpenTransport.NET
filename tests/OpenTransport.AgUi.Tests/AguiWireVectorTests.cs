using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.AgUi.Tests;

internal sealed class AguiWireVectorTests
{
    private static JsonNode LoadVectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Vectors", "agui-wire-vectors.json");
        var text = File.ReadAllText(path);
        return AguiJsonCodec.ReadJson(text);
    }

    private static JsonNode GetMember(JsonNode record, string key)
    {
        foreach (var member in record.Members)
        {
            if (string.Equals(member.Key, key, StringComparison.Ordinal))
            {
                return member.Value;
            }
        }

        throw new InvalidOperationException($"Missing vector section '{key}'.");
    }

    [Test]
    public void All31EventTypesRoundTripFromSharedVectors()
    {
        var vectors = LoadVectors();
        var eventNodes = GetMember(vectors, "events").Items;
        var seenTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in eventNodes)
        {
            var rawJson = AguiJsonCodec.WriteJson(item);
            var decoded = AguiJsonCodec.DecodeEvent(rawJson);
            seenTypes.Add(decoded.Type);

            var reencoded = AguiJsonCodec.EncodeEvent(decoded);
            var roundTripped = AguiJsonCodec.DecodeEvent(reencoded);
            Expect.That(
                AguiJsonCodec.ToJsonNode(roundTripped).Equals(AguiJsonCodec.ToJsonNode(decoded)),
                $"round-trip mismatch for {decoded.Type}"
            );
        }

        Expect.That(seenTypes.Count == AguiEventTypes.All.Count, $"seen {seenTypes.Count}");
        foreach (var expectedType in AguiEventTypes.All)
        {
            Expect.That(seenTypes.Contains(expectedType), $"missing event type {expectedType}");
        }
    }

    [Test]
    public void ContentPartsAndSourcesRoundTripFromSharedVectors()
    {
        var vectors = LoadVectors();
        var partNodes = GetMember(vectors, "contentParts").Items;
        var seenPartTypes = new HashSet<string>(StringComparer.Ordinal);
        var seenSourceTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var item in partNodes)
        {
            var json = AguiJsonCodec.WriteJson(item);
            var decoded = AguiJsonCodec.DecodeContentPart(json);
            seenPartTypes.Add(decoded.Type);

            var reencoded = AguiJsonCodec.EncodeContentPart(decoded);
            var again = AguiJsonCodec.DecodeContentPart(reencoded);
            Expect.That(
                AguiJsonCodec.ToJsonNode(again).Equals(AguiJsonCodec.ToJsonNode(decoded)),
                $"content part round-trip mismatch for {decoded.Type}"
            );

            PartSource? source = decoded switch
            {
                ImagePart img => img.Source,
                AudioPart aud => aud.Source,
                VideoPart vid => vid.Source,
                DocumentPart doc => doc.Source,
                _ => null,
            };
            if (source is not null)
            {
                seenSourceTypes.Add(source.Type);
                var sourceJson = AguiJsonCodec.EncodePartSource(source);
                var sourceAgain = AguiJsonCodec.DecodePartSource(sourceJson);
                Expect.That(
                    sourceAgain.Equals(source),
                    $"source round-trip mismatch for {source.Type}"
                );
            }
        }

        Expect.That(seenPartTypes.Count == 5, $"expected 5 part types, got {seenPartTypes.Count}");
        Expect.That(
            seenSourceTypes.Count == 3,
            $"expected 3 source types, got {seenSourceTypes.Count}"
        );
    }

    [Test]
    public void CapabilitiesAndRunInputRoundTripAndOmitAbsentOptionalFields()
    {
        var vectors = LoadVectors();

        var capJson = AguiJsonCodec.WriteJson(GetMember(vectors, "capabilities"));
        var capabilities = AguiJsonCodec.DecodeCapabilities(capJson);
        var capReencoded = AguiJsonCodec.EncodeCapabilities(capabilities);
        var capAgain = AguiJsonCodec.DecodeCapabilities(capReencoded);
        Expect.That(
            AguiJsonCodec.ToJsonNode(capAgain).Equals(AguiJsonCodec.ToJsonNode(capabilities)),
            "capabilities round-trip"
        );

        var inputJson = AguiJsonCodec.WriteJson(GetMember(vectors, "runInput"));
        var input = AguiJsonCodec.DecodeInput(inputJson);
        Expect.That(
            string.Equals(input.ProtocolVersion, AguiProtocol.Version, StringComparison.Ordinal),
            "protocolVersion carried in-band"
        );
        var inputReencoded = AguiJsonCodec.EncodeInput(input);
        var inputAgain = AguiJsonCodec.DecodeInput(inputReencoded);
        Expect.That(
            AguiJsonCodec.ToJsonNode(inputAgain).Equals(AguiJsonCodec.ToJsonNode(input)),
            "runInput round-trip"
        );

        var minimalEvent = new StepStartedEvent { StepName = "only-required" };
        var minimalJson = AguiJsonCodec.EncodeEvent(minimalEvent);
        Expect.That(
            !minimalJson.Contains("timestamp", StringComparison.Ordinal)
                && !minimalJson.Contains("metadata", StringComparison.Ordinal)
                && !minimalJson.Contains("rawEvent", StringComparison.Ordinal)
                && !minimalJson.Contains("subagentRunId", StringComparison.Ordinal),
            $"absent optional fields must be omitted: {minimalJson}"
        );
    }

    [Test]
    public void RefusalVectorsAndDepthLimitAreEnforced()
    {
        var vectors = LoadVectors();
        var refusals = GetMember(vectors, "refusals");

        ExpectThrowsInvalidData(() =>
            AguiJsonCodec.TryDecodeEvent(
                GetMember(refusals, "missingDiscriminator").AsString,
                out _
            )
        );
        ExpectThrowsInvalidData(() =>
            AguiJsonCodec.TryDecodeEvent(GetMember(refusals, "unknownPatchOp").AsString, out _)
        );
        ExpectThrowsInvalidData(() =>
            AguiJsonCodec.TryDecodeEvent(GetMember(refusals, "nonObjectMetadata").AsString, out _)
        );
        ExpectThrowsInvalidData(() =>
            AguiJsonCodec.TryDecodeEvent(
                GetMember(refusals, "nonObjectActivityContent").AsString,
                out _
            )
        );

        var unknownEvent = GetMember(refusals, "unknownEventType").AsString;
        Expect.That(
            !AguiJsonCodec.TryDecodeEvent(unknownEvent, out var evt) && evt is null,
            "unknown event type returns false"
        );
        ExpectThrowsInvalidData(() => AguiJsonCodec.DecodeEvent(unknownEvent));

        var unknownOutcome = GetMember(refusals, "unknownOutcomeType").AsString;
        Expect.That(
            !AguiJsonCodec.TryDecodeEvent(unknownOutcome, out var outcomeEvt) && outcomeEvt is null,
            "unknown outcome type returns false"
        );
        ExpectThrowsInvalidData(() => AguiJsonCodec.DecodeEvent(unknownOutcome));

        var unknownRole = GetMember(refusals, "unknownMessageRole").AsString;
        Expect.That(
            !AguiJsonCodec.TryDecodeEvent(unknownRole, out var roleEvt) && roleEvt is null,
            "unknown message role returns false"
        );
        ExpectThrowsInvalidData(() => AguiJsonCodec.DecodeEvent(unknownRole));

        var deep = new StringBuilder();
        deep.Append("{\"type\":\"STATE_SNAPSHOT\",\"snapshot\":");
        for (var i = 0; i < 65; i++)
        {
            deep.Append('[');
        }

        deep.Append('0');
        for (var i = 0; i < 65; i++)
        {
            deep.Append(']');
        }

        deep.Append('}');
        ExpectThrowsInvalidData(() => AguiJsonCodec.DecodeEvent(deep.ToString()));
    }

    [Test]
    public void DecodeEventsSkipsUnknownTypesInArray()
    {
        var arrayJson =
            "[{\"type\":\"STEP_STARTED\",\"stepName\":\"a\"},{\"type\":\"UNKNOWN_FUTURE\"},{\"type\":\"STEP_FINISHED\",\"stepName\":\"a\"}]";
        var events = AguiJsonCodec.DecodeEvents(arrayJson);
        Expect.That(events.Count == 2, $"expected 2 known events, got {events.Count}");
        Expect.That(events[0] is StepStartedEvent, "first is StepStartedEvent");
        Expect.That(events[1] is StepFinishedEvent, "second is StepFinishedEvent");
    }

    private static void ExpectThrowsInvalidData(Action action)
    {
        var threw = false;
        try
        {
            action();
        }
        catch (InvalidDataException)
        {
            threw = true;
        }

        Expect.That(threw, "expected InvalidDataException");
    }
}
