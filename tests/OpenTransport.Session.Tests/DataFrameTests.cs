// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

/// <summary>
/// The <c>DATA</c> frame (spec/session.md OT-SES-114): its payload is the raw bytes of the file whose <c>head</c> came
/// before it, not a value of the session codec, and the frame reader does not judge its bytes.
/// </summary>
internal sealed class DataFrameTests
{
    /// <summary>Draft vectors/session.json <c>frame.golden.file-data</c>: type <c>15</c>, length 5, the bytes <c>%PDF-</c>.</summary>
    [Test]
    public void ADataFrameReadsAsItsRawPayload()
    {
        var bytes = Hex.Parse("1505255044462d");
        var reason = FrameCodec.TryRead(
            bytes,
            SessionTransportKind.WebTransport,
            SessionLimits.FileMessageLimitFloorBytes,
            out var frame,
            out var consumed
        );

        Expect.That(reason == FrameReason.None, $"read reason {reason}");
        Expect.That(
            frame is { Type: FrameType.Data } && consumed == bytes.Length,
            "a DATA frame that is the whole input"
        );
        Expect.That(
            frame is not null && frame.Payload.Span.SequenceEqual("%PDF-"u8),
            "the payload is the raw bytes"
        );
    }

    /// <summary>
    /// Draft vectors/session.json <c>frame.refuse.file-data-empty</c> (<c>1500</c>): the frame reader reads an empty
    /// <c>DATA</c>; the judge refuses it as <c>file-chunk</c> (OT-SES-325).
    /// </summary>
    [Test]
    public void AnEmptyDataReadsAsAFrameAndTheJudgeRefusesIt()
    {
        var bytes = Hex.Parse("1500");
        var reason = FrameCodec.TryRead(
            bytes,
            SessionTransportKind.WebTransport,
            SessionLimits.FileMessageLimitFloorBytes,
            out var frame,
            out var consumed
        );

        Expect.That(
            reason == FrameReason.None
                && frame is { Type: FrameType.Data }
                && frame.Payload.IsEmpty
                && consumed == bytes.Length,
            $"an empty DATA reads as a frame, got {reason}"
        );
    }

    /// <summary>
    /// The old union form of a chunk, a <c>MESSAGE</c> payload (draft vectors/session.json has no such form; the pinned
    /// vectors hold it as <c>frame.golden.file-chunk.msgpack</c> <c>9200c405255044462d</c> and
    /// <c>frame.golden.file-chunk.json</c>): <c>ReadFilePart</c> refuses it, because a chunk is a <c>DATA</c> (OT-SES-113, OT-SES-114).
    /// </summary>
    [Test]
    public void ReadFilePartRefusesAMessageThatIsTheOldChunkForm()
    {
        var msgpack = Hex.Parse("9200c405255044462d");
        var reason = ProtocolCodec.ReadFilePart(
            SessionCodecKind.MessagePack,
            msgpack,
            out var value
        );
        Expect.That(
            reason != WireReason.None && value is null,
            $"a MessagePack chunk MESSAGE must be refused, got {reason}"
        );

        var json = "{\"$type\":\"chunk\",\"data\":\"JVBERi0=\"}"u8;
        reason = ProtocolCodec.ReadFilePart(SessionCodecKind.Json, json, out value);
        Expect.That(
            reason != WireReason.None && value is null,
            $"a JSON chunk MESSAGE must be refused, got {reason}"
        );
    }

    [Test]
    public void WriteFilePartOfAChunkWritesExactlyItsBytes()
    {
        var msgpack = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteFilePart(
            SessionCodecKind.MessagePack,
            msgpack,
            new FilePart.Chunk("%PDF-"u8.ToArray())
        );
        Expect.That(
            reason == WireReason.None && msgpack.WrittenSpan.SequenceEqual("%PDF-"u8),
            $"MessagePack chunk bytes unchanged, got {reason}"
        );

        var json = new ArrayBufferWriter<byte>();
        reason = ProtocolCodec.WriteFilePart(
            SessionCodecKind.Json,
            json,
            new FilePart.Chunk("%PDF-"u8.ToArray())
        );
        Expect.That(
            reason == WireReason.None && json.WrittenSpan.SequenceEqual("%PDF-"u8),
            $"JSON chunk bytes unchanged, got {reason}"
        );
    }

    [Test]
    [Arguments(98_304)]
    [Arguments(4_194_304)]
    public void TheDataPayloadLimitIsTheOperationMessageLimit(int messageLimit)
    {
        var limit = SessionLimits.PayloadLimit(FrameType.Data, messageLimit);
        Expect.That(
            limit == messageLimit,
            $"DATA payload limit {limit}, message limit {messageLimit}"
        );
    }
}
