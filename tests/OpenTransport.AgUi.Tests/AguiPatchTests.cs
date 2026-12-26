using System;
using System.IO;
using OpenTransport.Serialization;
using OpenTransport.Serialization.Tests;
using TUnit.Core;

namespace OpenTransport.AgUi.Tests;

internal sealed class AguiPatchTests
{
    [Test]
    public void AddRemoveReplaceMoveCopyTestWorkOverImmutableJsonNode()
    {
        var initial = AguiJsonCodec.ReadJson("{\"a\":1,\"items\":[10,20]}");
        var patched = AguiJsonPatch.Apply(
            initial,
            [
                new AddOperation { Path = "/b", Value = JsonNode.FromString("hello") },
                new ReplaceOperation { Path = "/a", Value = JsonNode.FromInteger(2) },
                new AddOperation { Path = "/items/-", Value = JsonNode.FromInteger(30) },
                new AddOperation { Path = "/items/1", Value = JsonNode.FromInteger(15) },
                new CopyOperation { From = "/b", Path = "/c" },
                new MoveOperation { From = "/c", Path = "/d" },
                new TestOperation { Path = "/d", Value = JsonNode.FromString("hello") },
                new RemoveOperation { Path = "/b" },
            ]
        );

        Expect.That(patched is not null, "patched document is not null");
        var expected = AguiJsonCodec.ReadJson(
            "{\"a\":2,\"d\":\"hello\",\"items\":[10,15,20,30]}"
        );
        Expect.That(
            patched!.Equals(expected),
            $"unexpected patch result: {AguiJsonCodec.WriteJson(patched)}"
        );

        // Original tree must remain untouched (immutability).
        var originalExpected = AguiJsonCodec.ReadJson("{\"a\":1,\"items\":[10,20]}");
        Expect.That(initial.Equals(originalExpected), "original JsonNode mutated");
    }

    [Test]
    public void PointerEscapingAndValidationAreStrict()
    {
        var initial = AguiJsonCodec.ReadJson("{\"a/b\":1,\"m~n\":2}");
        var patched = AguiJsonPatch.Apply(
            initial,
            [
                new ReplaceOperation { Path = "/a~1b", Value = JsonNode.FromInteger(10) },
                new ReplaceOperation { Path = "/m~0n", Value = JsonNode.FromInteger(20) },
                new AddOperation { Path = "/~01", Value = JsonNode.FromString("tilde-one") },
            ]
        );

        var expected = AguiJsonCodec.ReadJson(
            "{\"a/b\":10,\"m~n\":20,\"~1\":\"tilde-one\"}"
        );
        Expect.That(patched!.Equals(expected), "RFC 6901 unescaping mismatch");

        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(initial, [new RemoveOperation { Path = "/bad~2escape" }])
        );
        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(initial, [new RemoveOperation { Path = "/trailing~" }])
        );
        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(initial, [new RemoveOperation { Path = "missing-slash" }])
        );
    }

    [Test]
    public void ArrayIndexLeadingZeroOutOfRangeAndMoveIntoSelfAreRefused()
    {
        var doc = AguiJsonCodec.ReadJson("{\"arr\":[1,2],\"nested\":{\"child\":{\"x\":1}}}");

        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(
                doc,
                [new ReplaceOperation { Path = "/arr/01", Value = JsonNode.FromInteger(9) }]
            )
        );
        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(
                doc,
                [new ReplaceOperation { Path = "/arr/5", Value = JsonNode.FromInteger(9) }]
            )
        );
        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(
                doc,
                [new ReplaceOperation { Path = "/arr/-", Value = JsonNode.FromInteger(9) }]
            )
        );
        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(
                doc,
                [new MoveOperation { From = "/nested", Path = "/nested/child/target" }]
            )
        );
        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(
                doc,
                [new TestOperation { Path = "/arr/0", Value = JsonNode.FromInteger(999) }]
            )
        );
    }

    [Test]
    public void DepthAndMaxOperationLimitsAreEnforced()
    {
        var tooMany = new JsonPatchOperation[AguiJsonPatch.MaxOperations + 1];
        for (var i = 0; i < tooMany.Length; i++)
        {
            tooMany[i] = new AddOperation { Path = "/x", Value = JsonNode.FromInteger(i) };
        }

        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(AguiJsonCodec.ReadJson("{}"), tooMany)
        );

        var deepNode = JsonNode.FromInteger(1);
        for (var i = 0; i < 65; i++)
        {
            deepNode = JsonNode.FromArray([deepNode]);
        }

        ExpectThrowsInvalidData(() =>
            AguiJsonPatch.Apply(
                AguiJsonCodec.ReadJson("{}"),
                [new AddOperation { Path = "/deep", Value = deepNode }]
            )
        );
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
