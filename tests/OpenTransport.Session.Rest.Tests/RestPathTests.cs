using System;
using OpenTransport.Serialization;
using OpenTransport.Session;
using TUnit.Core;

namespace OpenTransport.Session.Rest.Tests;

internal sealed class RestPathTests
{
    [Test]
    public void EncodedUnreservedIsNonCanonical()
    {
        var reason = RestPath.DecodeSegment("%61", out _);
        Expect.That(reason == WireReason.NonCanonicalText, reason.ToString());
    }

    [Test]
    public void LowercaseHexIsNonCanonical()
    {
        var reason = RestPath.DecodeSegment("%2f", out _);
        Expect.That(reason == WireReason.NonCanonicalText, reason.ToString());
    }

    [Test]
    public void EncodedSlashStaysOneSegment()
    {
        var template = RestPath.ParseTemplate("v1/items/label/{text}");
        Expect.That(
            RestPath.TryMatch("/v1/items/label/a%2Fb", template, out var captured),
            "match"
        );
        Expect.That(captured is { Length: 1 }, "one parameter");
        Expect.That(captured![0] == "a%2Fb", captured[0]);
        var decode = RestPath.DecodeSegment(captured[0].AsSpan(), out var utf8);
        Expect.That(decode == WireReason.None, decode.ToString());
        Expect.That(System.Text.Encoding.UTF8.GetString(utf8) == "a/b", "decoded slash");
    }

    [Test]
    public void RawNonUnreservedIsNonCanonical()
    {
        var reason = RestPath.DecodeSegment("a b", out _);
        Expect.That(reason == WireReason.NonCanonicalText, reason.ToString());
    }

    [Test]
    public void UppercaseUuidIsNonCanonicalAtTheKind()
    {
        var decode = RestPath.DecodeSegment(
            "0B9E3F2A-4C1D-4E8F-9A7B-1C2D3E4F5A6B".AsSpan(),
            out var utf8
        );
        Expect.That(decode == WireReason.None, "unreserved uuid letters");
        var parse = RestPath.ParseSlot(SlotKind.Uuid, utf8, out _);
        Expect.That(parse == WireReason.NonCanonicalText, parse.ToString());
    }

    [Test]
    public void LeadingZeroIntegerIsSyntax()
    {
        var decode = RestPath.DecodeSegment("07".AsSpan(), out var utf8);
        Expect.That(decode == WireReason.None, "digits are unreserved");
        var parse = RestPath.ParseSlot(SlotKind.Int32, utf8, out _);
        Expect.That(parse == WireReason.Syntax, parse.ToString());
    }
}
