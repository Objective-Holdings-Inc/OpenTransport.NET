// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// <see cref="ProtocolCodec.ReadPush"/> walks a general wire value on both codecs without imposing <c>json</c>-kind
/// restrictions, while enforcing depth, shortest-form headers, RFC 8259 syntax and envelope bounds (OT-SES-611,
/// OT-SES-613).
/// </summary>
internal sealed class ReadPushTests
{
    private static readonly ObjectShape TypedPushShape = new(["id", "data", "ratio"]);

    [Test]
    public void OtSes611_MessagePackReadPushAcceptsTypedWireTokens()
    {
        var uuid = Guid.Parse("01234567-89ab-7cde-8f01-23456789abcd");
        var decimal128 = OtDecimal.FromSystemDecimal(123.45m);
        var timestamp = new DateTimeOffset(2026, 12, 29, 11, 0, 0, TimeSpan.Zero);

        // Object carrying uuid (fixext16), decimal128 (fixext16), datetime (str), bin, float32, integral float64,
        // uint64 > long.MaxValue, int128 (fixext16), nil, bool, and a map with uuid keys.
        var value = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(value);
        Expect.That(writer.WriteArrayHeader(11) == WireReason.None, "array");
        writer.WriteUuid(uuid);
        Expect.That(writer.WriteDecimal128(decimal128) == WireReason.None, "decimal128");
        Expect.That(writer.WriteDateTime(timestamp) == WireReason.None, "datetime");
        writer.WriteBytes([0xde, 0xad, 0xbe, 0xef]);
        Expect.That(writer.WriteBinary32(3.5f) == WireReason.None, "float32");
        Expect.That(writer.WriteBinary64(42.0) == WireReason.None, "integral float64");
        writer.WriteUInt64(ulong.MaxValue);
        writer.WriteInt128(Int128.MaxValue);
        writer.WriteNull();
        writer.WriteBoolean(true);
        Expect.That(writer.WriteMapHeader(1) == WireReason.None, "map");
        writer.WriteUuid(uuid);
        Expect.That(writer.WriteString("ok") == WireReason.None, "map value");
        writer.EndContainer();
        writer.EndContainer();

        var frame = WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", value.WrittenSpan);
        var reason = ProtocolCodec.ReadPush(SessionCodecKind.MessagePack, frame, out var push);
        Expect.That(reason == WireReason.None && push is not null, $"got {reason}");
        Expect.That(push!.Operation == "v1/items/notify", push.Operation);
        Expect.That(push.ValuePayload.Span.SequenceEqual(value.WrittenSpan), "raw bytes");
    }

    [Test]
    public void OtSes611_MessagePackReadPushAcceptsValidExtHeaders()
    {
        // ext8 length 0 (0xc7 0x00 0x20), ext8 length 3 (0xc7 0x03 0x20 1 2 3),
        // fixext1 (0xd4 0x20 0x01), ext16 length 256.
        byte[][] payloads =
        [
            [0xc7, 0x00, 0x20],
            [0xc7, 0x03, 0x20, 0x01, 0x02, 0x03],
            [0xd4, 0x20, 0x01],
            BuildExt16(256),
        ];

        foreach (var raw in payloads)
        {
            var frame = WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", raw);
            var reason = ProtocolCodec.ReadPush(SessionCodecKind.MessagePack, frame, out var push);
            Expect.That(
                reason == WireReason.None && push is not null,
                $"len={raw.Length}: {reason}"
            );
            Expect.That(push!.ValuePayload.Span.SequenceEqual(raw), $"len={raw.Length} bytes");
        }
    }

    [Test]
    [Arguments(new byte[] { 0xcc, 0x01 })] // uint8 for fixint
    [Arguments(new byte[] { 0xcd, 0x00, 0xff })] // uint16 for uint8
    [Arguments(new byte[] { 0xce, 0x00, 0x00, 0xff, 0xff })] // uint32 for uint16
    [Arguments(new byte[] { 0xcf, 0x00, 0x00, 0x00, 0x00, 0xff, 0xff, 0xff, 0xff })] // uint64 for uint32
    [Arguments(new byte[] { 0xd0, 0xe0 })] // int8 for neg fixint (-32)
    [Arguments(new byte[] { 0xd1, 0xff, 0x80 })] // int16 for int8 (-128)
    [Arguments(new byte[] { 0xd2, 0xff, 0xff, 0x80, 0x00 })] // int32 for int16 (-32768)
    [Arguments(new byte[] { 0xd3, 0xff, 0xff, 0xff, 0xff, 0x80, 0x00, 0x00, 0x00 })] // int64 for int32
    [Arguments(new byte[] { 0xd9, 0x01, 0x61 })] // str8 for fixstr
    [Arguments(new byte[] { 0xc5, 0x00, 0x01, 0x00 })] // bin16 for bin8
    [Arguments(new byte[] { 0xdc, 0x00, 0x01, 0x00 })] // array16 for fixarray
    [Arguments(new byte[] { 0xde, 0x00, 0x01, 0x00, 0x00 })] // map16 for fixmap
    [Arguments(new byte[] { 0xc7, 0x01, 0x11, 0x00 })] // ext8 len 1 (fixext1)
    [Arguments(new byte[] { 0xc7, 0x02, 0x11, 0x00, 0x00 })] // ext8 len 2 (fixext2)
    [Arguments(new byte[] { 0xc7, 0x04, 0x11, 0, 0, 0, 0 })] // ext8 len 4 (fixext4)
    [Arguments(new byte[] { 0xc7, 0x08, 0x11, 0, 0, 0, 0, 0, 0, 0, 0 })] // ext8 len 8 (fixext8)
    [Arguments(new byte[] { 0xc7, 0x10, 0x11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 })] // ext8 len 16 (fixext16)
    public void OtSes611_MessagePackReadPushRefusesNonShortestHeaders(byte[] raw)
    {
        var frame = WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", raw);
        var reason = ProtocolCodec.ReadPush(SessionCodecKind.MessagePack, frame, out var push);
        Expect.That(reason == WireReason.NonShortest && push is null, $"got {reason}");
    }

    [Test]
    public void OtSes611_MessagePackReadPushRefusesNonShortestExt16AndExt32()
    {
        var ext16Short = new byte[4 + 255];
        ext16Short[0] = 0xc8;
        ext16Short[1] = 0x00;
        ext16Short[2] = 0xff;
        ext16Short[3] = 0x20;
        var reason16 = ProtocolCodec.ReadPush(
            SessionCodecKind.MessagePack,
            WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", ext16Short),
            out _
        );
        Expect.That(reason16 == WireReason.NonShortest, $"ext16: {reason16}");

        var ext32Short = new byte[6 + 65535];
        ext32Short[0] = 0xc9;
        ext32Short[3] = 0xff;
        ext32Short[4] = 0xff;
        ext32Short[5] = 0x20;
        var reason32 = ProtocolCodec.ReadPush(
            SessionCodecKind.MessagePack,
            WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", ext32Short),
            out _
        );
        Expect.That(reason32 == WireReason.NonShortest, $"ext32: {reason32}");
    }

    [Test]
    public void OtSes611_MessagePackReadPushRefusesNeverUsedTruncationTrailingAndDepth()
    {
        // 0xc1 (never used)
        var neverUsed = ProtocolCodec.ReadPush(
            SessionCodecKind.MessagePack,
            WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", [0xc1]),
            out _
        );
        Expect.That(neverUsed == WireReason.Syntax, $"0xc1: {neverUsed}");

        // Truncated float32
        var truncated = ProtocolCodec.ReadPush(
            SessionCodecKind.MessagePack,
            WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", [0xca, 0x00, 0x00]),
            out _
        );
        Expect.That(truncated == WireReason.UnderRead, $"truncated: {truncated}");

        // Trailing byte after valid value
        var withTrailing = WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", [0x01, 0x02]);
        var trailing = ProtocolCodec.ReadPush(SessionCodecKind.MessagePack, withTrailing, out _);
        Expect.That(trailing == WireReason.TrailingBytes, $"trailing: {trailing}");

        // Depth 64 accepted (envelope is depth 1 + 63 nested arrays), depth 65 refused
        var depth63 = NestedMsgPackArrays(63);
        Expect.That(
            ProtocolCodec.ReadPush(
                SessionCodecKind.MessagePack,
                WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", depth63),
                out _
            ) == WireReason.None,
            "depth 64"
        );
        var depth64 = NestedMsgPackArrays(64);
        Expect.That(
            ProtocolCodec.ReadPush(
                SessionCodecKind.MessagePack,
                WrapPush(SessionCodecKind.MessagePack, "v1/items/notify", depth64),
                out _
            ) == WireReason.Depth,
            "depth 65"
        );
    }

    [Test]
    public void OtSes611_JsonReadPushAcceptsUnsortedMembersWideNumbersAndRfc8259Strings()
    {
        // Unsorted keys, uint64, int128, decimal128, 1.0, scientific notation, RFC 8259 escapes
        var raw =
            "{\"z\":18446744073709551615,\"a\":170141183460469231731687303715884105727,\"d\":1.234567890123456789012345678901234,\"f\":1.0,\"e\":1e+25,\"s\":\"a\\/b\\u0041\\n\\t\"}"u8;
        var frame = WrapPush(SessionCodecKind.Json, "v1/items/notify", raw);
        var reason = ProtocolCodec.ReadPush(SessionCodecKind.Json, frame, out var push);
        Expect.That(reason == WireReason.None && push is not null, $"got {reason}");
        Expect.That(push!.Operation == "v1/items/notify", push.Operation);
        Expect.That(push.ValuePayload.Span.SequenceEqual(raw), "raw bytes");
    }

    [Test]
    [Arguments("-")]
    [Arguments("01")]
    [Arguments("1.")]
    [Arguments("1e")]
    [Arguments("1e+")]
    [Arguments(".5")]
    [Arguments("+1")]
    [Arguments("\"\\x\"")]
    [Arguments("\"\\u123g\"")]
    [Arguments("\"a\u0001b\"")]
    [Arguments(" 1")]
    [Arguments("[1, 2]")]
    [Arguments("{\"a\": 1}")]
    public void OtSes611_JsonReadPushRefusesMalformedValues(string badValue)
    {
        var frame = WrapPush(
            SessionCodecKind.Json,
            "v1/items/notify",
            Encoding.UTF8.GetBytes(badValue)
        );
        var reason = ProtocolCodec.ReadPush(SessionCodecKind.Json, frame, out var push);
        Expect.That(reason == WireReason.Syntax && push is null, $"{badValue}: got {reason}");
    }

    [Test]
    public void OtSes611_JsonReadPushEnforcesEnvelopeAndDepth()
    {
        // Missing closing '}'
        var missingBrace = "{\"operation\":\"v1/items/notify\",\"value\":1"u8;
        Expect.That(
            ProtocolCodec.ReadPush(SessionCodecKind.Json, missingBrace, out _)
                == WireReason.UnderRead,
            "missing brace"
        );

        // Extra unknown member
        var extraMember = "{\"operation\":\"v1/items/notify\",\"value\":1,\"extra\":2}"u8;
        Expect.That(
            ProtocolCodec.ReadPush(SessionCodecKind.Json, extraMember, out _)
                == WireReason.UnknownMember,
            "extra member"
        );

        // Duplicate member
        var duplicateMember = "{\"operation\":\"v1/items/notify\",\"value\":1,\"value\":2}"u8;
        Expect.That(
            ProtocolCodec.ReadPush(SessionCodecKind.Json, duplicateMember, out _)
                == WireReason.DuplicateKey,
            "duplicate member"
        );

        // Escaped member names after value must report EscapedName at the first escape (OT-WIRE-023)
        var escapedMember = "{\"operation\":\"x\",\"value\":1,\"\\u0061\":2}"u8;
        Expect.That(
            ProtocolCodec.ReadPush(SessionCodecKind.Json, escapedMember, out _)
                == WireReason.EscapedName,
            "escaped member"
        );
        var escapedThenControl = "{\"operation\":\"x\",\"value\":1,\"\\u0061\x01"u8;
        Expect.That(
            ProtocolCodec.ReadPush(SessionCodecKind.Json, escapedThenControl, out _)
                == WireReason.EscapedName,
            "escaped member followed by control char"
        );
        var escapedTruncated = "{\"operation\":\"x\",\"value\":1,\"\\u0061"u8;
        Expect.That(
            ProtocolCodec.ReadPush(SessionCodecKind.Json, escapedTruncated, out _)
                == WireReason.EscapedName,
            "escaped member truncated after escape"
        );

        // Trailing byte after '}'
        var trailing = "{\"operation\":\"v1/items/notify\",\"value\":1} "u8;
        Expect.That(
            ProtocolCodec.ReadPush(SessionCodecKind.Json, trailing, out _) == WireReason.Syntax,
            "trailing"
        );

        // Truncated malformed number tokens at end of buffer must report Syntax (OT-WIRE-007, OT-WIRE-026)
        Expect.That(
            ProtocolCodec.ReadPush(
                SessionCodecKind.Json,
                "{\"operation\":\"x\",\"value\":-"u8,
                out _
            ) == WireReason.Syntax,
            "truncated minus"
        );
        Expect.That(
            ProtocolCodec.ReadPush(
                SessionCodecKind.Json,
                "{\"operation\":\"x\",\"value\":1."u8,
                out _
            ) == WireReason.Syntax,
            "truncated decimal point"
        );
        Expect.That(
            ProtocolCodec.ReadPush(
                SessionCodecKind.Json,
                "{\"operation\":\"x\",\"value\":1e+"u8,
                out _
            ) == WireReason.Syntax,
            "truncated exponent"
        );

        // Depth 64 accepted, depth 65 refused
        var depth63 = NestedJsonArrays(63);
        Expect.That(
            ProtocolCodec.ReadPush(
                SessionCodecKind.Json,
                WrapPush(SessionCodecKind.Json, "v1/items/notify", depth63),
                out _
            ) == WireReason.None,
            "depth 64"
        );
        var depth64 = NestedJsonArrays(64);
        Expect.That(
            ProtocolCodec.ReadPush(
                SessionCodecKind.Json,
                WrapPush(SessionCodecKind.Json, "v1/items/notify", depth64),
                out _
            ) == WireReason.Depth,
            "depth 65"
        );
    }

    [Test]
    [Arguments(SessionCodecKind.MessagePack)]
    [Arguments(SessionCodecKind.Json)]
    public async Task OtSes611_EndToEndClientPushDeliversTypedUuidBytesAndBinary32Payload(
        SessionCodecKind codec
    )
    {
        var expectedId = Guid.Parse("01960c9e-1234-7000-8000-abcdef012345");
        byte[] expectedBytes = [0x00, 0x01, 0xfe, 0xff];
        const float expectedRatio = 0.25f;

        var pair = new MemoryDuplexPair(codec: codec);
        var clientStream = await pair
            .Client.OpenStreamAsync(CancellationToken.None)
            .ConfigureAwait(false);
        await using var accepted = pair
            .Server.AcceptStreamsAsync(CancellationToken.None)
            .GetAsyncEnumerator();
        Expect.That(await accepted.MoveNextAsync().ConfigureAwait(false), "server accepted");
        var serverStream = accepted.Current;

        var encodedValue = new ArrayBufferWriter<byte>();
        WriteTypedPushPayload(codec, encodedValue, expectedId, expectedBytes, expectedRatio);

        await serverStream
            .WriteAsync(
                FrameBytes.Encode(
                    FrameType.Push,
                    codec,
                    (c, output) =>
                        ProtocolCodec.WritePush(
                            c,
                            output,
                            "v1/items/notify",
                            encodedValue.WrittenSpan
                        )
                ),
                CancellationToken.None
            )
            .ConfigureAwait(false);

        var channel = new SessionClientChannel(
            clientStream,
            codec,
            pair.Client.Transport,
            new HashSet<string>(StringComparer.Ordinal) { "v1/items/notify" }
        );
        var frame = await channel.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        Expect.That(
            frame is { Type: FrameType.Push },
            $"{codec}: client channel refused valid typed push ({frame?.Type})"
        );
        var pushReason = ProtocolCodec.ReadPush(codec, frame!.Payload.Span, out var push);
        Expect.That(pushReason == WireReason.None && push is not null, $"{codec}: {pushReason}");
        Expect.That(push!.Operation == "v1/items/notify", push.Operation);
        Expect.That(serverStream.PeerReset is null, $"unexpected reset: {serverStream.PeerReset}");

        var (actualId, actualBytes, actualRatio) = ReadTypedPushPayload(
            codec,
            push.ValuePayload.Span
        );
        Expect.That(actualId == expectedId, $"{codec}: id mismatch");
        Expect.That(actualBytes.AsSpan().SequenceEqual(expectedBytes), $"{codec}: bytes mismatch");
        Expect.That(actualRatio == expectedRatio, $"{codec}: ratio mismatch");
    }

    private static byte[] WrapPush(SessionCodecKind codec, string operation, ReadOnlySpan<byte> raw)
    {
        var buffer = new ArrayBufferWriter<byte>();
        Expect.That(
            ProtocolCodec.WritePush(codec, buffer, operation, raw) == WireReason.None,
            "write push"
        );
        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildExt16(int length)
    {
        var bytes = new byte[4 + length];
        bytes[0] = 0xc8;
        bytes[1] = (byte)(length >> 8);
        bytes[2] = (byte)(length & 0xff);
        bytes[3] = 0x20;
        return bytes;
    }

    private static byte[] NestedMsgPackArrays(int depth)
    {
        var bytes = new byte[depth];
        for (var i = 0; i < depth - 1; i++)
        {
            bytes[i] = 0x91; // fixarray(1)
        }

        bytes[depth - 1] = 0x90; // fixarray(0)
        return bytes;
    }

    private static byte[] NestedJsonArrays(int depth)
    {
        var bytes = new byte[depth * 2];
        for (var i = 0; i < depth; i++)
        {
            bytes[i] = (byte)'[';
            bytes[bytes.Length - 1 - i] = (byte)']';
        }

        return bytes;
    }

    private static void WriteTypedPushPayload(
        SessionCodecKind codec,
        IBufferWriter<byte> output,
        Guid id,
        ReadOnlySpan<byte> data,
        float ratio
    )
    {
        if (codec == SessionCodecKind.MessagePack)
        {
            var writer = new MessagePackWriter(output);
            Expect.That(writer.WriteObjectBegin(TypedPushShape) == WireReason.None, "obj");
            writer.WriteUuid(id);
            writer.WriteBytes(data);
            Expect.That(writer.WriteBinary32(ratio) == WireReason.None, "ratio");
            writer.EndContainer();
            return;
        }

        var json = new JsonWriter(output);
        Expect.That(json.WriteObjectStart() == WireReason.None, "obj");
        json.WriteMemberName(TypedPushShape, 0);
        json.WriteUuid(id);
        json.WriteMemberName(TypedPushShape, 1);
        json.WriteBytes(data);
        json.WriteMemberName(TypedPushShape, 2);
        Expect.That(json.WriteBinary32(ratio) == WireReason.None, "ratio");
        json.WriteObjectEnd();
    }

    private static (Guid Id, byte[] Data, float Ratio) ReadTypedPushPayload(
        SessionCodecKind codec,
        ReadOnlySpan<byte> payload
    )
    {
        if (codec == SessionCodecKind.MessagePack)
        {
            var reader = new MessagePackReader(payload);
            Expect.That(reader.ReadObjectBegin(TypedPushShape) == WireReason.None, "obj");
            Expect.That(reader.ReadUuid(out var id) == WireReason.None, "id");
            Expect.That(reader.ReadBytes(out var data) == WireReason.None, "data");
            Expect.That(reader.ReadBinary32(out var ratio) == WireReason.None, "ratio");
            reader.EndContainer();
            Expect.That(reader.Finish() == WireReason.None, "finish");
            return (id, data.ToArray(), ratio);
        }

        var json = new JsonReader(payload);
        Expect.That(json.ReadObjectBegin() == WireReason.None, "obj");
        Expect.That(json.ReadMemberName(TypedPushShape, 0) == WireReason.None, "id name");
        Expect.That(json.ReadUuid(out var jsonId) == WireReason.None, "id");
        Expect.That(json.ReadMemberName(TypedPushShape, 1) == WireReason.None, "data name");
        Expect.That(json.ReadBytes(out var jsonData) == WireReason.None, "data");
        Expect.That(json.ReadMemberName(TypedPushShape, 2) == WireReason.None, "ratio name");
        Expect.That(json.ReadBinary32(out var jsonRatio) == WireReason.None, "ratio");
        Expect.That(json.ReadObjectEnd(TypedPushShape) == WireReason.None, "end");
        Expect.That(json.Finish() == WireReason.None, "finish");
        return (jsonId, jsonData!, jsonRatio);
    }
}
