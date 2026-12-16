using System.IO;
using System.Text;
using System.Text.Json;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// OT-SES-354: the walk that counts the values of a payload, run over <c>conformance/session/message-values.json</c> of the
/// spec: the counts of 33 payloads, both codecs, the cut, the refused and the trailing ones included.
/// </summary>
internal sealed class MessageWalkVectorTests
{
    private const int Cases = 33;

    [Test]
    public void OtSes354_TheWalkCountsEveryPayloadOfTheVectorsAsTheSpecDoes()
    {
        var ran = 0;
        foreach (var vector in Vectors())
        {
            var counted = MessageWalk.Count(vector.Codec, vector.Payload);
            Expect.That(
                counted == vector.Values,
                $"{vector.Id}: the walk counted {counted}, the vector says {vector.Values}"
            );
            ran++;
        }

        Expect.That(ran == Cases, $"expected {Cases} vectors, ran {ran}");
    }

    [Test]
    public void OtSes353_TheChargeOfAPayloadIsItsLengthPlus64ForEachValue()
    {
        foreach (var vector in Vectors())
        {
            var charge = MessageWalk.Charge(vector.Codec, vector.Payload);
            Expect.That(
                charge == vector.Payload.Length + (64 * vector.Values),
                $"{vector.Id}: the charge was {charge}"
            );
        }
    }

    /// <summary>Every payload of the vectors with its codec and its count, read from the pinned spec.</summary>
    internal static System.Collections.Generic.IEnumerable<(
        string Id,
        SessionCodecKind Codec,
        byte[] Payload,
        long Values
    )> Vectors()
    {
        using var document = JsonDocument.Parse(
            File.ReadAllBytes(
                Path.Combine(SpecLocator.Find(), "conformance", "session", "message-values.json")
            )
        );
        foreach (var element in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            var codec = element.GetProperty("codec").GetString() switch
            {
                "msgpack" => SessionCodecKind.MessagePack,
                "json" => SessionCodecKind.Json,
                var unknown => throw new System.InvalidOperationException(
                    "the vector codec " + unknown
                ),
            };
            var payload = element.TryGetProperty("hex", out var hex)
                ? Hex.Parse(hex.GetString()!)
                : Encoding.UTF8.GetBytes(element.GetProperty("text").GetString()!);
            yield return (
                element.GetProperty("id").GetString()!,
                codec,
                payload,
                element.GetProperty("values").GetInt64()
            );
        }
    }
}
