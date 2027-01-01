// Copyright (c) 2026 Objective Holdings Inc.
// SPDX-License-Identifier: LicenseRef-Objective-Holdings-SAL-1.0
// Source-available, not open source. Use is subject to LICENSE.md in the repository root.
using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text.Json;
using OpenTransport.Serialization;
using TUnit.Core;

namespace OpenTransport.Session.Tests;

internal sealed class VectorTests
{
    [Test]
    public void OtSes100_106_ReplaySessionJson()
    {
        using var document = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(SpecLocator.Find(), "vectors", "session.json"))
        );
        var catalog = new DeskCatalog();
        var ran = 0;
        foreach (var element in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            RunCase(element, catalog);
            ran++;
        }

        Expect.That(ran == 108, $"expected 108 session.json cases, ran {ran}");
    }

    [Test]
    public void OtSes100_NonShortestLengthIsRefused()
    {
        var bytes = Hex.Parse("1140029101");
        var reason = FrameCodec.TryRead(
            bytes,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.NonShortest, reason.ToCode());
    }

    [Test]
    public void OtSes101_LengthAboveLimitIsFrameTooLargeBeforePayload()
    {
        var bytes = Hex.Parse("1180400001");
        var reason = FrameCodec.TryRead(
            bytes,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.FrameTooLarge, reason.ToCode());
    }

    [Test]
    public void OtSes102_CutPayloadIsUnderRead()
    {
        var bytes = Hex.Parse("110591a3");
        var reason = FrameCodec.TryRead(
            bytes,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.UnderRead, reason.ToCode());
    }

    [Test]
    public void OtSes103_EndWithPayloadIsFrameLength()
    {
        var bytes = Hex.Parse("120100");
        var reason = FrameCodec.TryRead(
            bytes,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.FrameLength, reason.ToCode());
    }

    [Test]
    public void OtSes104_UnknownTypeIsUnknownFrame()
    {
        var bytes = Hex.Parse("00");
        var reason = FrameCodec.TryRead(
            bytes,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.UnknownFrame, reason.ToCode());
    }

    [Test]
    public void OtSes105_ResetOnWebTransportIsFrameOrder()
    {
        var bytes = Hex.Parse("200100");
        var reason = FrameCodec.TryRead(
            bytes,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.FrameOrder, reason.ToCode());
    }

    [Test]
    public void OtSes106_NonShortestBeatsFrameLength()
    {
        var bytes = Hex.Parse("124000");
        var reason = FrameCodec.TryRead(
            bytes,
            SessionTransportKind.WebTransport,
            SessionLimits.MessagePayload,
            out _,
            out _
        );
        Expect.That(reason == FrameReason.NonShortest, reason.ToCode());
    }

    [Test]
    public void OtSes900_WebsocketExtraBytesAreFrameLength()
    {
        var bytes = Hex.Parse("01120000");
        var reason = WebsocketMessage.TryRead(bytes, SessionLimits.MessagePayload, out _, out _);
        Expect.That(reason == FrameReason.FrameLength, reason.ToCode());
    }

    private static void RunCase(JsonElement element, IOperationCatalog catalog)
    {
        var id = element.GetProperty("id").GetString()!;
        var expect = element.GetProperty("expect").GetString()!;
        var transport =
            element.GetProperty("transport").GetString() == "websocket"
                ? SessionTransportKind.WebSocket
                : SessionTransportKind.WebTransport;
        var hex = element.GetProperty("hex").GetString()!;
        var bytes = Hex.Parse(hex);
        var limit = SessionLimits.MessagePayload;
        if (element.TryGetProperty("limit", out var limitElement))
        {
            limit = limitElement.GetInt32();
        }

        if (element.TryGetProperty("payload", out var payloadKind))
        {
            var kind = payloadKind.GetString();
            if (kind == "fileHead")
            {
                RunFilePartCase(element, transport, bytes, limit, id, hex);
                return;
            }

            if (kind == "fileData")
            {
                RunFileDataCase(element, transport, bytes, limit, id, hex);
                return;
            }
        }

        if (expect == "refuse")
        {
            var wanted = element.GetProperty("reason").GetString();
            FrameReason reason;
            if (transport == SessionTransportKind.WebSocket)
            {
                reason = WebsocketMessage.TryRead(bytes, limit, out _, out _);
            }
            else
            {
                reason = FrameCodec.TryRead(bytes, transport, limit, out _, out _);
            }

            Expect.That(reason.ToCode() == wanted, $"{id}: wanted {wanted}, got {reason.ToCode()}");
            return;
        }

        var frameJson = element.GetProperty("frame");
        var typeName = frameJson.GetProperty("type").GetString()!;
        if (frameJson.TryGetProperty("payloadLength", out var lengthElement))
        {
            var length = lengthElement.GetInt32();
            var written = FrameBytes.Encode(new SessionFrame(MapType(typeName), new byte[length]));
            Expect.That(Hex.Format(written) == hex, $"{id}: length golden write mismatch");
            var readReason = FrameCodec.TryRead(
                bytes,
                transport,
                limit,
                out var lengthFrame,
                out _
            );
            Expect.That(readReason == FrameReason.None, $"{id}: {readReason.ToCode()}");
            Expect.That(
                lengthFrame is not null && lengthFrame.Payload.Length == length,
                $"{id}: payload length {lengthFrame?.Payload.Length}"
            );
            return;
        }

        if (transport == SessionTransportKind.WebSocket)
        {
            var wsReason = WebsocketMessage.TryRead(
                bytes,
                limit,
                out var streamId,
                out var wsFrame
            );
            Expect.That(wsReason == FrameReason.None, $"{id}: {wsReason.ToCode()}");
            Expect.That(wsFrame is not null, $"{id}: no frame");
            var stream = element.GetProperty("stream").GetInt32();
            Expect.That((int)streamId == stream, $"{id}: stream {streamId}");
            var wsOutput = new ArrayBufferWriter<byte>();
            WebsocketMessage.Write(wsOutput, streamId, wsFrame!);
            Expect.That(Hex.Format(wsOutput.WrittenSpan) == hex, $"{id}: websocket write mismatch");
            if (element.TryGetProperty("codec", out _))
            {
                EncodeGolden(element, catalog, hex, id);
            }

            return;
        }

        var frameReason = FrameCodec.TryRead(
            bytes,
            transport,
            limit,
            out var frame,
            out var consumed
        );
        Expect.That(frameReason == FrameReason.None, $"{id}: {frameReason.ToCode()}");
        Expect.That(frame is not null, $"{id}: no frame");
        Expect.That(consumed == bytes.Length, $"{id}: consumed {consumed}");
        Expect.That(frame!.Type == MapType(typeName), $"{id}: type {frame.Type}");
        var output = new ArrayBufferWriter<byte>();
        FrameCodec.Write(output, frame);
        Expect.That(Hex.Format(output.WrittenSpan) == hex, $"{id}: raw write mismatch");
        if (element.TryGetProperty("codec", out _) || frameJson.TryGetProperty("value", out _))
        {
            EncodeGolden(element, catalog, hex, id);
        }
    }

    /// <summary>
    /// A frame whose message is a file part: a golden part round-trips through <c>ProtocolCodec</c> to its bytes; a
    /// refused part gives its wire reason, or, for a file-level rule, the reason <see cref="FileTransferJudge"/> answers.
    /// </summary>
    private static void RunFilePartCase(
        JsonElement element,
        SessionTransportKind transport,
        byte[] bytes,
        int limit,
        string id,
        string hex
    )
    {
        var codec =
            element.TryGetProperty("codec", out var codecElement)
            && codecElement.GetString() == "json"
                ? SessionCodecKind.Json
                : SessionCodecKind.MessagePack;
        var frameReason = FrameCodec.TryRead(
            bytes,
            transport,
            limit,
            out var frame,
            out var consumed
        );
        Expect.That(frameReason == FrameReason.None, $"{id}: {frameReason.ToCode()}");
        Expect.That(frame is not null && consumed == bytes.Length, $"{id}: no frame");
        Expect.That(frame!.Type == FrameType.Message, $"{id}: type {frame.Type}");
        var payload = frame.Payload;

        var contract = FileContract.ForUpload(
            ["application/pdf", "image/png", "text/plain"],
            maxFileBytes: 1_048_576,
            maxTotalBytes: 1_048_576,
            minFiles: 1,
            maxFiles: 2
        );

        if (element.GetProperty("expect").GetString() == "refuse")
        {
            var wanted = element.GetProperty("reason").GetString();
            var wire = ProtocolCodec.ReadFilePart(codec, payload.Span, out var refused);
            if (wire != WireReason.None)
            {
                Expect.That(wire.ToCode() == wanted, $"{id}: wanted {wanted}, got {wire.ToCode()}");
                return;
            }

            var judge = new FileTransferJudge(contract, isDownload: false);
            if (refused is FilePart.Chunk)
            {
                // A chunk is judged inside a file, so a valid head opens one first.
                Expect.That(
                    judge.OnPart(new FilePart.Head(null, "application/pdf", null)) is null,
                    $"{id}: the head before the chunk was refused"
                );
            }

            var problem = judge.OnPart(refused!);
            Expect.That(
                problem?.Detail == wanted,
                $"{id}: wanted {wanted}, got {problem?.Detail ?? "accepted"}"
            );
            return;
        }

        var expected = ReadFilePartValue(element.GetProperty("frame").GetProperty("value"));
        var decodeReason = ProtocolCodec.ReadFilePart(codec, payload.Span, out var decoded);
        Expect.That(decodeReason == WireReason.None, $"{id}: {decodeReason.ToCode()}");
        Expect.That(decoded is not null && SamePart(decoded, expected), $"{id}: decoded part");
        var written = new ArrayBufferWriter<byte>();
        var writeReason = ProtocolCodec.WriteFilePart(codec, written, expected);
        Expect.That(writeReason == WireReason.None, $"{id}: write {writeReason.ToCode()}");
        var framed = FrameBytes.Encode(new SessionFrame(FrameType.Message, written.WrittenMemory));
        Expect.That(Hex.Format(framed) == hex, $"{id}: golden write mismatch");
    }

    private static void RunFileDataCase(
        JsonElement element,
        SessionTransportKind transport,
        byte[] bytes,
        int limit,
        string id,
        string hex
    )
    {
        SessionFrame frame;
        if (transport == SessionTransportKind.WebSocket)
        {
            var wsReason = WebsocketMessage.TryRead(
                bytes,
                limit,
                out var streamId,
                out var wsFrame
            );
            Expect.That(wsReason == FrameReason.None, $"{id}: {wsReason.ToCode()}");
            Expect.That(wsFrame is not null, $"{id}: no frame");
            var stream = element.GetProperty("stream").GetInt32();
            Expect.That((int)streamId == stream, $"{id}: stream {streamId}");
            frame = wsFrame!;
        }
        else
        {
            var frameReason = FrameCodec.TryRead(
                bytes,
                transport,
                limit,
                out var readFrame,
                out var consumed
            );
            Expect.That(frameReason == FrameReason.None, $"{id}: {frameReason.ToCode()}");
            Expect.That(readFrame is not null && consumed == bytes.Length, $"{id}: no frame");
            frame = readFrame!;
        }

        Expect.That(frame.Type == FrameType.Data, $"{id}: type {frame.Type}");
        if (element.GetProperty("expect").GetString() == "refuse")
        {
            var wanted = element.GetProperty("reason").GetString();
            var contract = FileContract.ForUpload(
                ["application/pdf"],
                maxFileBytes: 1_048_576,
                maxTotalBytes: 1_048_576
            );
            var judge = new FileTransferJudge(contract, isDownload: false);
            Expect.That(
                judge.OnPart(new FilePart.Head(null, "application/pdf", null)) is null,
                $"{id}: head refused"
            );
            var problem = judge.OnPart(new FilePart.Chunk(frame.Payload));
            Expect.That(
                problem?.Detail == wanted,
                $"{id}: wanted {wanted}, got {problem?.Detail ?? "accepted"}"
            );
            return;
        }

        var expectedData = Convert.FromBase64String(
            element.GetProperty("frame").GetProperty("data").GetString()!
        );
        Expect.That(frame.Payload.Span.SequenceEqual(expectedData), $"{id}: payload mismatch");
        var outFrame = new SessionFrame(FrameType.Data, expectedData);
        if (transport == SessionTransportKind.WebSocket)
        {
            var stream = (ulong)element.GetProperty("stream").GetInt32();
            var ws = new ArrayBufferWriter<byte>();
            WebsocketMessage.Write(ws, stream, outFrame);
            Expect.That(Hex.Format(ws.WrittenSpan) == hex, $"{id}: websocket write mismatch");
        }
        else
        {
            var written = FrameBytes.Encode(outFrame);
            Expect.That(Hex.Format(written) == hex, $"{id}: raw write mismatch");
        }
    }

    private static FilePart ReadFilePartValue(JsonElement value)
    {
        if (value.TryGetProperty("$type", out var typeProp))
        {
            var kind = typeProp.GetString();
            if (kind == "chunk")
            {
                return new FilePart.Chunk(
                    Convert.FromBase64String(value.GetProperty("data").GetString()!)
                );
            }
        }

        var length = value.GetProperty("contentLength");
        var name = value.TryGetProperty("fileName", out var fileName) ? fileName : default;
        return new FilePart.Head(
            length.ValueKind == JsonValueKind.Null ? null : length.GetInt64(),
            value.GetProperty("contentType").GetString()!,
            name.ValueKind is JsonValueKind.String ? name.GetString() : null
        );
    }

    private static bool SamePart(FilePart left, FilePart right) =>
        (left, right) switch
        {
            (FilePart.Head a, FilePart.Head b) => a.ContentLength == b.ContentLength
                && a.ContentType == b.ContentType
                && a.FileName == b.FileName,
            (FilePart.Chunk a, FilePart.Chunk b) => a.Data.Span.SequenceEqual(b.Data.Span),
            _ => false,
        };

    private static void EncodeGolden(
        JsonElement element,
        IOperationCatalog catalog,
        string hex,
        string id
    )
    {
        var frameJson = element.GetProperty("frame");
        var typeName = frameJson.GetProperty("type").GetString()!;
        var codec =
            element.TryGetProperty("codec", out var codecElement)
            && codecElement.GetString() == "json"
                ? SessionCodecKind.Json
                : SessionCodecKind.MessagePack;
        var payload = new ArrayBufferWriter<byte>();
        if (typeName is "drain" or "end")
        {
            var empty = FrameBytes.Encode(
                typeName == "drain" ? SessionFrame.Drain : SessionFrame.End
            );
            Expect.That(Hex.Format(empty) == hex, $"{id}: empty frame mismatch");
            return;
        }

        if (typeName == "reset")
        {
            var code = frameJson.GetProperty("code").GetString() switch
            {
                "cancel" => StreamResetCode.Cancel,
                _ => StreamResetCode.InternalError,
            };
            var reset = FrameBytes.Encode(SessionFrame.Reset(code));
            var transport = element.GetProperty("transport").GetString();
            if (transport == "websocket")
            {
                var stream = (ulong)element.GetProperty("stream").GetInt32();
                var ws = new ArrayBufferWriter<byte>();
                WebsocketMessage.Write(ws, stream, SessionFrame.Reset(code));
                Expect.That(Hex.Format(ws.WrittenSpan) == hex, $"{id}: reset write mismatch");
            }
            else
            {
                Expect.That(Hex.Format(reset) == hex, $"{id}: reset write mismatch");
            }

            return;
        }

        var value = frameJson.GetProperty("value");
        var reason = typeName switch
        {
            "hello" => ProtocolCodec.WriteHello(
                codec,
                payload,
                new Hello(value.GetProperty("version").GetString()!)
            ),
            "authenticate" => ProtocolCodec.WriteAuthenticate(
                codec,
                payload,
                new Authenticate(
                    value.TryGetProperty("token", out var token)
                    && token.ValueKind != JsonValueKind.Null
                        ? token.GetString()
                        : null
                )
            ),
            "authenticated" => ProtocolCodec.WriteAuthenticated(
                codec,
                payload,
                new Authenticated(value.GetProperty("expiresIn").GetInt64())
            ),
            "refresh" => ProtocolCodec.WriteRefresh(
                codec,
                payload,
                new Refresh(value.GetProperty("token").GetString()!)
            ),
            "refreshed" => ProtocolCodec.WriteRefreshed(
                codec,
                payload,
                new Refreshed(value.GetProperty("expiresIn").GetInt64())
            ),
            "open" => ProtocolCodec.WriteOpen(codec, payload, ReadOpen(value, catalog)),
            "message" => WriteMessage(codec, payload, value),
            "problem" => ProtocolCodec.WriteProblem(codec, payload, ReadProblem(value)),
            "push" => ProtocolCodec.WritePushTick(
                codec,
                payload,
                value.GetProperty("operation").GetString()!,
                value.GetProperty("value").GetProperty("count").GetInt64()
            ),
            _ => throw new InvalidOperationException($"{id}: unknown golden type {typeName}"),
        };
        Expect.That(reason == WireReason.None, $"{id}: encode {reason.ToCode()}");
        var encoded = FrameBytes.Encode(new SessionFrame(MapType(typeName), payload.WrittenMemory));
        if (element.GetProperty("transport").GetString() == "websocket")
        {
            var stream = (ulong)element.GetProperty("stream").GetInt32();
            var ws = new ArrayBufferWriter<byte>();
            WebsocketMessage.Write(
                ws,
                stream,
                new SessionFrame(MapType(typeName), payload.WrittenMemory)
            );
            Expect.That(Hex.Format(ws.WrittenSpan) == hex, $"{id}: encoded websocket mismatch");
            return;
        }

        Expect.That(Hex.Format(encoded) == hex, $"{id}: encoded mismatch {Hex.Format(encoded)}");
    }

    private static Open ReadOpen(JsonElement value, IOperationCatalog catalog)
    {
        var operation = value.GetProperty("operation").GetString()!;
        Expect.That(catalog.TryGet(operation, out var descriptor), $"catalog miss {operation}");
        var parametersJson = value.GetProperty("parameters");
        var parameters = new OpenParameter[descriptor!.Parameters.Count];
        for (var i = 0; i < descriptor.Parameters.Count; i++)
        {
            var slot = descriptor.Parameters[i];
            var member = parametersJson.GetProperty(slot.Name);
            parameters[i] = new OpenParameter(slot.Name, ReadSlot(slot.Kind, member));
        }

        return new Open(operation, parameters);
    }

    private static SlotValue ReadSlot(SlotKind kind, JsonElement member) =>
        kind switch
        {
            SlotKind.Uuid => new SlotValue.UuidValue(Guid.Parse(member.GetString()!)),
            SlotKind.NullableUuid => member.ValueKind == JsonValueKind.Null
                ? SlotValue.NullValue.Instance
                : new SlotValue.UuidValue(Guid.Parse(member.GetString()!)),
            SlotKind.Int32 => new SlotValue.Int32Value(member.GetInt32()),
            SlotKind.Date => new SlotValue.DateValue(
                DateOnly.Parse(member.GetString()!, CultureInfo.InvariantCulture)
            ),
            SlotKind.String => new SlotValue.StringValue(member.GetString()!),
            _ => throw new InvalidOperationException($"slot {kind}"),
        };

    private static WireReason WriteMessage(
        SessionCodecKind codec,
        IBufferWriter<byte> payload,
        JsonElement value
    )
    {
        if (value.ValueKind == JsonValueKind.Object && value.EnumerateObject().MoveNext() == false)
        {
            return ProtocolCodec.WriteEmpty(codec, payload);
        }

        if (value.TryGetProperty("text", out var text))
        {
            return ProtocolCodec.WriteItem(
                codec,
                payload,
                Guid.Parse(value.GetProperty("id").GetString()!),
                text.GetString()!
            );
        }

        if (value.TryGetProperty("$type", out var type))
        {
            if (type.GetString() == "board")
            {
                return ProtocolCodec.WriteBoard(
                    codec,
                    payload,
                    Guid.Parse(value.GetProperty("id").GetString()!),
                    value.GetProperty("title").GetString()!,
                    value.GetProperty("votes").GetInt32()
                );
            }

            if (type.GetString() == "boardPatch")
            {
                string? title = null;
                int? votes = null;
                if (
                    value.TryGetProperty("title", out var titleJson)
                    && titleJson.ValueKind != JsonValueKind.Null
                )
                {
                    title = titleJson.GetString();
                }

                if (
                    value.TryGetProperty("votes", out var votesJson)
                    && votesJson.ValueKind != JsonValueKind.Null
                )
                {
                    votes = votesJson.GetInt32();
                }

                return ProtocolCodec.WriteBoardPatch(codec, payload, title, votes);
            }
        }

        throw new InvalidOperationException("unknown MESSAGE value");
    }

    private static Problem ReadProblem(JsonElement value)
    {
        string? detail = null;
        if (
            value.TryGetProperty("detail", out var detailJson)
            && detailJson.ValueKind != JsonValueKind.Null
        )
        {
            detail = detailJson.GetString();
        }

        var errorsJson = value.GetProperty("errors");
        var errors = new ProblemError[errorsJson.GetArrayLength()];
        var i = 0;
        foreach (var error in errorsJson.EnumerateArray())
        {
            errors[i++] = new ProblemError(
                error.GetProperty("message").GetString()!,
                error.GetProperty("path").GetString()!
            );
        }

        return new Problem(
            detail,
            errors,
            value.GetProperty("status").GetInt32(),
            value.GetProperty("title").GetString()!,
            value.GetProperty("type").GetString()!
        );
    }

    private static FrameType MapType(string name) =>
        name switch
        {
            "hello" => FrameType.Hello,
            "authenticate" => FrameType.Authenticate,
            "authenticated" => FrameType.Authenticated,
            "drain" => FrameType.Drain,
            "refresh" => FrameType.Refresh,
            "refreshed" => FrameType.Refreshed,
            "open" => FrameType.Open,
            "message" => FrameType.Message,
            "end" => FrameType.End,
            "problem" => FrameType.Problem,
            "push" => FrameType.Push,
            "data" => FrameType.Data,
            "reset" => FrameType.Reset,
            _ => throw new InvalidOperationException(name),
        };
}
