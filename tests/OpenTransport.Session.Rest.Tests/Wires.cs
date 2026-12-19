using System;
using System.Buffers;
using OpenTransport.Serialization;
using OpenTransport.Session;

namespace OpenTransport.Session.Rest.Tests;

internal static class Wires
{
    internal static readonly Guid ItemId = Guid.Parse("0b9e3f2a-4c1d-4e8f-9a7b-1c2d3e4f5a6b");
    internal static readonly Guid MissingId = Guid.Parse("c3d4e5f6-a7b8-4c9d-8e0f-112233445566");
    internal static readonly Guid UndeclaredProblemId = Guid.Parse(
        "d4e5f6a7-b8c9-4d0e-9f10-223344556677"
    );

    internal static byte[] Item(SessionCodecKind codec, Guid id, string text)
    {
        var writer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteItem(codec, writer, id, text);
        Expect.That(reason == WireReason.None, reason.ToString());
        return writer.WrittenMemory.ToArray();
    }

    internal static byte[] Tick(SessionCodecKind codec, long count)
    {
        var writer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteTick(codec, writer, count);
        Expect.That(reason == WireReason.None, reason.ToString());
        return writer.WrittenMemory.ToArray();
    }

    internal static byte[] Empty(SessionCodecKind codec)
    {
        var writer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteEmpty(codec, writer);
        Expect.That(reason == WireReason.None, reason.ToString());
        return writer.WrittenMemory.ToArray();
    }

    internal static byte[] Problem(SessionCodecKind codec, Problem problem)
    {
        var writer = new ArrayBufferWriter<byte>();
        var reason = ProtocolCodec.WriteProblem(codec, writer, problem);
        Expect.That(reason == WireReason.None, reason.ToString());
        return writer.WrittenMemory.ToArray();
    }

    internal static byte[] JsonString(string value)
    {
        var writer = new ArrayBufferWriter<byte>();
        var json = new JsonWriter(writer);
        var reason = json.WriteString(value);
        Expect.That(reason == WireReason.None, reason.ToString());
        return writer.WrittenMemory.ToArray();
    }

    internal static byte[] Frames(SessionCodecKind codec, params ReadOnlyMemory<byte>[] messages)
    {
        var writer = new ArrayBufferWriter<byte>();
        foreach (var message in messages)
        {
            FrameCodec.Write(writer, new SessionFrame(FrameType.Message, message));
        }

        FrameCodec.Write(writer, SessionFrame.End);
        _ = codec;
        return writer.WrittenMemory.ToArray();
    }

    internal static byte[] MessageOnly(ReadOnlyMemory<byte> payload)
    {
        var writer = new ArrayBufferWriter<byte>();
        FrameCodec.Write(writer, new SessionFrame(FrameType.Message, payload));
        return writer.WrittenMemory.ToArray();
    }
}
